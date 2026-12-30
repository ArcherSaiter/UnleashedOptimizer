using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

/// <summary>
/// Replaces the genuinely worthwhile caches from Taranchuk.PerformanceOptimizer with thread-safe,
/// leak-free, version-validated, and 100%-lossless implementations across 6 independent sub-patches:
/// A. GenCelestial.CelestialSunGlow(Map, int): exact per-(Map.Tile, ticksAbs) cache.
/// B. QuestUtility.IsQuestLodger &amp; GetExtraFaction: active-part filtered, version-validated index.
/// C. PawnUtility.IsTeetotaler: version-validated ideo/trait/gene cache with bounded safety refresh.
/// D. HediffDef.PossibleToDevelopImmunityNaturally: lock-free O(1) HediffDef.index lookup.
/// E. Frame.WorkToBuild: bounded-TTL per-(entityDef, stuff) value cache (no Frame leaks).
/// F. StatWorker_MarketValue.CalculableRecipe: O(1) BuildableDef recipe cache (yields to WPP WppRecipeScan).
/// </summary>
internal static class FastGameLookupCachesOpt
{
    // --- Sub-patch A: GenCelestial.CelestialSunGlow ---
    private sealed class SunGlowSnap
    {
        public readonly PlanetTile Tile;
        public readonly int TicksAbs;
        public readonly float Glow;

        public SunGlowSnap(PlanetTile tile, int ticksAbs, float glow)
        {
            Tile = tile;
            TicksAbs = ticksAbs;
            Glow = glow;
        }
    }

    private sealed class SunGlowHolder
    {
        public SunGlowSnap? Current;
    }

    private struct SunGlowMiss
    {
        public bool Store;
        public Map? Map;
        public PlanetTile Tile;
        public int TicksAbs;
    }

    // --- Sub-patch B: QuestUtility.IsQuestLodger & GetExtraFaction ---
    private sealed class ExtraFactionSnap
    {
        public List<QuestPart_ExtraFaction>? SourceList;
        public int ListVer;
        public int ListCount;
        public int QuestGen;
        public QuestPart_ExtraFaction[] ActiveParts = Array.Empty<QuestPart_ExtraFaction>();
        public List<Pawn>?[] PartPawnLists = Array.Empty<List<Pawn>?>();
        public int[] PartPawnVers = Array.Empty<int>();
        public HashSet<Pawn>? RelevantPawns;
    }

    private sealed class ExtraFactionHolder
    {
        public ExtraFactionSnap? Current;
    }

    // --- Sub-patch C: PawnUtility.IsTeetotaler ---
    private sealed class TeetotalerSnap
    {
        public bool Result;
        public int Tick;
        public Ideo? Ideo;
        public List<Precept>? PreceptsList;
        public int PreceptsVer;
        public int PreceptsCount;
        public List<Trait>? TraitsList;
        public int TraitsVer;
        public int TraitsCount;
        public List<Gene>? XenoList;
        public int XenoVer;
        public List<Gene>? EndoList;
        public int EndoVer;
    }

    private sealed class TeetotalerHolder
    {
        public TeetotalerSnap? Current;
    }

    // --- Sub-patch E: Frame.WorkToBuild ---
    private readonly struct BuildCostKey : IEquatable<BuildCostKey>
    {
        public readonly BuildableDef EntityDef;
        public readonly ThingDef? Stuff;

        public BuildCostKey(BuildableDef entityDef, ThingDef? stuff)
        {
            EntityDef = entityDef;
            Stuff = stuff;
        }

        public bool Equals(BuildCostKey other)
            => ReferenceEquals(EntityDef, other.EntityDef) && ReferenceEquals(Stuff, other.Stuff);

        public override bool Equals(object? obj)
            => obj is BuildCostKey other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(RuntimeHelpers.GetHashCode(EntityDef), Stuff != null ? RuntimeHelpers.GetHashCode(Stuff) : 0);
    }

    private sealed class WorkToBuildEntry
    {
        public readonly float Value;
        public readonly int Tick;

        public WorkToBuildEntry(float value, int tick)
        {
            Value = value;
            Tick = tick;
        }
    }

    private struct WorkToBuildMiss
    {
        public bool Store;
        public BuildableDef? EntityDef;
        public ThingDef? Stuff;
        public int Tick;
    }

    // --- Sub-patch F: StatWorker_MarketValue.CalculableRecipe ---
    private sealed class RecipeSlot
    {
        public readonly RecipeDef? Recipe;

        public RecipeSlot(RecipeDef? recipe)
        {
            Recipe = recipe;
        }
    }

    private static readonly ConditionalWeakTable<Map, SunGlowHolder> SunGlowCaches = new();
    private static readonly ConditionalWeakTable<QuestManager, ExtraFactionHolder> ExtraFactionCaches = new();
    private static readonly ConditionalWeakTable<Pawn, TeetotalerHolder> TeetotalerCaches = new();
    private static readonly ConcurrentDictionary<BuildCostKey, WorkToBuildEntry> WorkToBuildCache = new();
    private static readonly ConcurrentDictionary<BuildableDef, RecipeSlot> MarketRecipeCache = new();

    private static readonly object ImmunityLock = new();
    private static byte[] immunityByDefIndex = Array.Empty<byte>();

    private static AccessTools.FieldRef<List<QuestPart_ExtraFaction>, int>? extraPartVerRef;
    private static AccessTools.FieldRef<List<Pawn>, int>? pawnListVerRef;
    private static AccessTools.FieldRef<List<Precept>, int>? preceptVerRef;
    private static AccessTools.FieldRef<List<Trait>, int>? traitVerRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoGenesRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoGenesRef;
    private static AccessTools.FieldRef<List<Gene>, int>? geneVerRef;

    private static int questStateGen = 1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastGameLookupCaches).SubId;

        // Sub-patch A: GenCelestial.CelestialSunGlow(Map, int)
        MethodInfo? mSunGlow = AccessTools.DeclaredMethod(
            typeof(GenCelestial),
            nameof(GenCelestial.CelestialSunGlow),
            new[] { typeof(Map), typeof(int) });
        if (mSunGlow != null)
        {
            var hSun = new Harmony(baseId + ".sunglow");
            hSun.Patch(
                mSunGlow,
                prefix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(SunGlowPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(SunGlowPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastGameLookupCaches,
                mSunGlow,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hSun);
        }

        // Sub-patch B: QuestUtility.IsQuestLodger & GetExtraFaction
        extraPartVerRef = ReflectionUtil.TryListVersionRef<QuestPart_ExtraFaction>();
        pawnListVerRef = ReflectionUtil.TryListVersionRef<Pawn>();
        MethodInfo? mIsLodger = AccessTools.DeclaredMethod(typeof(QuestUtility), nameof(QuestUtility.IsQuestLodger), new[] { typeof(Pawn) });
        MethodInfo? mGetExtra = AccessTools.DeclaredMethod(
            typeof(QuestUtility),
            nameof(QuestUtility.GetExtraFaction),
            new[] { typeof(Pawn), typeof(ExtraFactionType), typeof(Quest) });
        MethodInfo? mGetExtraParts = AccessTools.DeclaredMethod(
            typeof(QuestUtility),
            nameof(QuestUtility.GetExtraFactionsFromQuestParts),
            new[] { typeof(Pawn), typeof(List<ExtraFaction>), typeof(Quest) });

        if (extraPartVerRef != null && pawnListVerRef != null && (mIsLodger != null || mGetExtra != null))
        {
            var hQuest = new Harmony(baseId + ".questlodger");
            if (mIsLodger != null)
            {
                hQuest.Patch(mIsLodger, prefix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(IsQuestLodgerPrefix)) { priority = Priority.Low });
                CompatManager.RegisterGuard(
                    FeatureId.FastGameLookupCaches,
                    mIsLodger,
                    GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hQuest);
            }
            if (mGetExtra != null)
            {
                hQuest.Patch(mGetExtra, prefix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(GetExtraFactionPrefix)) { priority = Priority.Low });
                CompatManager.RegisterGuard(
                    FeatureId.FastGameLookupCaches,
                    mGetExtra,
                    GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hQuest);
            }
            CompatManager.RegisterGuard(FeatureId.FastGameLookupCaches, mGetExtraParts, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hQuest);

            PatchQuestEventPostfix(harmony, AccessTools.DeclaredMethod(typeof(QuestManager), nameof(QuestManager.Add), new[] { typeof(Quest) }));
            PatchQuestEventPostfix(harmony, AccessTools.DeclaredMethod(typeof(Quest), nameof(Quest.Accept), new[] { typeof(Pawn) }));
            PatchQuestEventPostfix(harmony, AccessTools.DeclaredMethod(typeof(Quest), nameof(Quest.End)));
            PatchQuestEventPostfix(harmony, AccessTools.DeclaredMethod(typeof(Quest), nameof(Quest.CleanupQuestParts)));
        }

        // Sub-patch C: PawnUtility.IsTeetotaler
        preceptVerRef = ReflectionUtil.TryListVersionRef<Precept>();
        traitVerRef = ReflectionUtil.TryListVersionRef<Trait>();
        xenoGenesRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes");
        endoGenesRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes");
        geneVerRef = ReflectionUtil.TryListVersionRef<Gene>();
        MethodInfo? mTeetotaler = AccessTools.DeclaredMethod(typeof(PawnUtility), nameof(PawnUtility.IsTeetotaler), new[] { typeof(Pawn) });
        if (mTeetotaler != null)
        {
            var hTeetotaler = new Harmony(baseId + ".teetotaler");
            hTeetotaler.Patch(
                mTeetotaler,
                prefix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(IsTeetotalerPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(IsTeetotalerPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastGameLookupCaches,
                mTeetotaler,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hTeetotaler);
        }

        // Sub-patch D: HediffDef.PossibleToDevelopImmunityNaturally
        // Yield before patching when WPP's WppPawnTrackerSkip17 is loaded so WPP's engine-field-injected
        // ImmunityHandlerTickInterval skip (PreImm) stays active instead of stepping aside on ImmBlockers().
        MethodInfo? mImmunity = AccessTools.DeclaredMethod(typeof(HediffDef), nameof(HediffDef.PossibleToDevelopImmunityNaturally));
        if (mImmunity != null)
        {
            if (ReflectionUtil.IsWppImmunitySkipPresent())
            {
                if (CompatManager.DebugLogging)
                {
                    Log.Message("[UnleashedOptimizer][Debug][Init] FastGameLookupCaches: yielding HediffDef.PossibleToDevelopImmunityNaturally to WPP.WppPawnTrackerSkip17.");
                }
            }
            else
            {
                var hImm = new Harmony(baseId + ".immunitydef");
                hImm.Patch(
                    mImmunity,
                    prefix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(PossibleImmunityPrefix)) { priority = Priority.Low },
                    postfix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(PossibleImmunityPostfix)) { priority = Priority.Last });
                CompatManager.RegisterGuard(
                    FeatureId.FastGameLookupCaches,
                    mImmunity,
                    GuardMode.StepAsideOnConflict,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hImm);
            }
        }

        // Sub-patch E: Frame.WorkToBuild
        MethodInfo? mFrameWork = AccessTools.DeclaredPropertyGetter(typeof(Frame), nameof(Frame.WorkToBuild));
        if (mFrameWork != null)
        {
            var hFrame = new Harmony(baseId + ".framework");
            hFrame.Patch(
                mFrameWork,
                prefix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(WorkToBuildPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(WorkToBuildPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastGameLookupCaches,
                mFrameWork,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hFrame);
        }

        // Sub-patch F: StatWorker_MarketValue.CalculableRecipe (steps aside cleanly for WPP WppRecipeScan)
        MethodInfo? mRecipe = AccessTools.DeclaredMethod(typeof(StatWorker_MarketValue), nameof(StatWorker_MarketValue.CalculableRecipe), new[] { typeof(BuildableDef) });
        if (mRecipe != null)
        {
            var hRecipe = new Harmony(baseId + ".marketrecipe");
            hRecipe.Patch(
                mRecipe,
                prefix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(CalculableRecipePrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(CalculableRecipePostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastGameLookupCaches,
                mRecipe,
                GuardMode.StepAsideOnConflict,
                subHarmony: hRecipe);
        }

        CompatManager.OnAuditCompleted += ResetAllCaches;
        GameLifecycleHooks.OnSessionReset += ResetAllCaches;
    }

    private static void PatchQuestEventPostfix(Harmony harmony, MethodInfo? target)
    {
        if (target != null)
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(FastGameLookupCachesOpt), nameof(OnQuestStateChanged)));
        }
    }

    private static void OnQuestStateChanged()
    {
        Interlocked.Increment(ref questStateGen);
    }

    private static void ResetAllCaches()
    {
        Interlocked.Increment(ref questStateGen);
        SunGlowCaches.Clear();
        ExtraFactionCaches.Clear();
        TeetotalerCaches.Clear();
        WorkToBuildCache.Clear();
        MarketRecipeCache.Clear();
        lock (ImmunityLock)
        {
            immunityByDefIndex = Array.Empty<byte>();
        }
    }

    // --- Sub-patch A: GenCelestial.CelestialSunGlow ---

    private static bool SunGlowPrefix(Map? map, int ticksAbs, ref float __result, out SunGlowMiss __state)
    {
        __state = default;
        if (!CompatManager.IsActive(FeatureId.FastGameLookupCaches) || map == null || Current.ProgramState != ProgramState.Playing)
        {
            return true;
        }

        try
        {
            SunGlowHolder holder = SunGlowCaches.GetOrCreateValue(map);
            SunGlowSnap? snap = Volatile.Read(ref holder.Current);
            PlanetTile tile = map.Tile;
            if (snap != null && snap.Tile == tile && snap.TicksAbs == ticksAbs)
            {
                __result = snap.Glow;
                CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
                return false;
            }

            __state = new SunGlowMiss
            {
                Store = true,
                Map = map,
                Tile = tile,
                TicksAbs = ticksAbs
            };
            return true;
        }
        catch (Exception ex)
        {
            __state = default;
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
            return true;
        }
    }

    private static void SunGlowPostfix(float __result, SunGlowMiss __state)
    {
        if (!__state.Store || __state.Map == null)
        {
            return;
        }

        try
        {
            SunGlowHolder holder = SunGlowCaches.GetOrCreateValue(__state.Map);
            Volatile.Write(ref holder.Current, new SunGlowSnap(__state.Tile, __state.TicksAbs, __result));
            CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
        }
    }

    // --- Sub-patch B: QuestUtility.IsQuestLodger & GetExtraFaction ---

    private static bool IsExtraFactionSnapValid(ExtraFactionSnap snap, List<QuestPart_ExtraFaction> list, int ver, int count, int qGen)
    {
        if (!ReferenceEquals(snap.SourceList, list) || snap.ListVer != ver || snap.ListCount != count || snap.QuestGen != qGen)
        {
            return false;
        }

        QuestPart_ExtraFaction[] parts = snap.ActiveParts;
        for (int i = 0; i < parts.Length; i++)
        {
            List<Pawn>? ap = parts[i].affectedPawns;
            if (!ReferenceEquals(ap, snap.PartPawnLists[i]))
            {
                return false;
            }
            if (ap != null && pawnListVerRef!(ap) != snap.PartPawnVers[i])
            {
                return false;
            }
        }
        return true;
    }

    private static ExtraFactionSnap GetExtraFactionSnap(QuestManager qm)
    {
        List<QuestPart_ExtraFaction> list = qm.ExtraFactionQuestParts;
        int ver = extraPartVerRef!(list);
        int count = list.Count;
        int qGen = Volatile.Read(ref questStateGen);

        ExtraFactionHolder holder = ExtraFactionCaches.GetOrCreateValue(qm);
        ExtraFactionSnap? snap = Volatile.Read(ref holder.Current);
        if (snap != null && IsExtraFactionSnapValid(snap, list, ver, count, qGen))
        {
            return snap;
        }

        List<QuestPart_ExtraFaction>? active = null;
        HashSet<Pawn>? relevant = null;
        for (int i = 0; i < count; i++)
        {
            QuestPart_ExtraFaction? part = list[i];
            if (part?.extraFaction?.faction == null || part.quest == null)
            {
                continue;
            }
            Quest q = part.quest;
            if (q.State != QuestState.Ongoing && q.root != QuestScriptDefOf.Hospitality_Refugee)
            {
                continue;
            }

            (active ??= new List<QuestPart_ExtraFaction>(8)).Add(part);
            List<Pawn>? ap = part.affectedPawns;
            if (ap != null && ap.Count > 0)
            {
                relevant ??= new HashSet<Pawn>(ap.Count);
                for (int j = 0; j < ap.Count; j++)
                {
                    Pawn? p = ap[j];
                    if (p != null)
                    {
                        relevant.Add(p);
                    }
                }
            }
        }

        QuestPart_ExtraFaction[] activeArr = active != null ? active.ToArray() : Array.Empty<QuestPart_ExtraFaction>();
        var pawnLists = new List<Pawn>?[activeArr.Length];
        var pawnVers = new int[activeArr.Length];
        for (int i = 0; i < activeArr.Length; i++)
        {
            List<Pawn>? ap = activeArr[i].affectedPawns;
            pawnLists[i] = ap;
            pawnVers[i] = ap != null ? pawnListVerRef!(ap) : 0;
        }

        var rebuilt = new ExtraFactionSnap
        {
            SourceList = list,
            ListVer = ver,
            ListCount = count,
            QuestGen = qGen,
            ActiveParts = activeArr,
            PartPawnLists = pawnLists,
            PartPawnVers = pawnVers,
            RelevantPawns = relevant
        };
        Volatile.Write(ref holder.Current, rebuilt);
        return rebuilt;
    }

    private static bool IsQuestLodgerPrefix(Pawn? p, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastGameLookupCaches) || p == null)
        {
            return true;
        }

        QuestManager? qm = Find.QuestManager;
        if (qm == null)
        {
            return true;
        }

        try
        {
            ExtraFactionSnap snap = GetExtraFactionSnap(qm);
            if (snap.RelevantPawns == null || !snap.RelevantPawns.Contains(p))
            {
                __result = false;
                CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
                return false;
            }

            QuestPart_ExtraFaction[] parts = snap.ActiveParts;
            for (int i = 0; i < parts.Length; i++)
            {
                QuestPart_ExtraFaction part = parts[i];
                ExtraFaction ef = part.extraFaction;
                if (ef.factionType != ExtraFactionType.HomeFaction && ef.factionType != ExtraFactionType.MiniFaction)
                {
                    continue;
                }
                Quest q = part.quest;
                if (q.State != QuestState.Ongoing && (q.root != QuestScriptDefOf.Hospitality_Refugee || p.IsColonist))
                {
                    continue;
                }
                List<Pawn>? ap = part.affectedPawns;
                if (ap != null && ap.Contains(p))
                {
                    __result = true;
                    CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
                    return false;
                }
            }

            __result = false;
            CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
            return true;
        }
    }

    private static bool GetExtraFactionPrefix(Pawn? p, ExtraFactionType extraFactionType, Quest? forQuest, ref Faction? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastGameLookupCaches) || p == null || forQuest != null)
        {
            return true;
        }

        QuestManager? qm = Find.QuestManager;
        if (qm == null)
        {
            return true;
        }

        try
        {
            ExtraFactionSnap snap = GetExtraFactionSnap(qm);
            if (snap.RelevantPawns == null || !snap.RelevantPawns.Contains(p))
            {
                __result = null;
                CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
                return false;
            }

            QuestPart_ExtraFaction[] parts = snap.ActiveParts;
            for (int i = 0; i < parts.Length; i++)
            {
                QuestPart_ExtraFaction part = parts[i];
                ExtraFaction ef = part.extraFaction;
                if (ef.factionType != extraFactionType)
                {
                    continue;
                }
                Quest q = part.quest;
                if (q.State != QuestState.Ongoing && (q.root != QuestScriptDefOf.Hospitality_Refugee || p.IsColonist))
                {
                    continue;
                }
                List<Pawn>? ap = part.affectedPawns;
                if (ap != null && ap.Contains(p))
                {
                    __result = ef.faction;
                    CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
                    return false;
                }
            }

            __result = null;
            CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
            return true;
        }
    }

    // --- Sub-patch C: PawnUtility.IsTeetotaler ---

    private static bool MatchesTeetotalerSnap(Pawn pawn, TeetotalerSnap s, int nowTick)
    {
        if ((uint)(nowTick - s.Tick) >= 250u)
        {
            return false;
        }

        Ideo? ideo = ModsConfig.IdeologyActive ? pawn.Ideo : null;
        if (!ReferenceEquals(ideo, s.Ideo))
        {
            return false;
        }
        if (ideo != null)
        {
            List<Precept> precepts = ideo.PreceptsListForReading;
            if (!ReferenceEquals(precepts, s.PreceptsList) || precepts.Count != s.PreceptsCount)
            {
                return false;
            }
            if (preceptVerRef != null && preceptVerRef(precepts) != s.PreceptsVer)
            {
                return false;
            }
        }

        List<Trait>? traits = pawn.story?.traits?.allTraits;
        if (!ReferenceEquals(traits, s.TraitsList) || (traits?.Count ?? 0) != s.TraitsCount)
        {
            return false;
        }
        if (traits != null && traitVerRef != null && traitVerRef(traits) != s.TraitsVer)
        {
            return false;
        }

        Pawn_GeneTracker? genes = ModsConfig.BiotechActive ? pawn.genes : null;
        List<Gene>? xeno = genes != null && xenoGenesRef != null ? xenoGenesRef(genes) : null;
        List<Gene>? endo = genes != null && endoGenesRef != null ? endoGenesRef(genes) : null;
        if (!ReferenceEquals(xeno, s.XenoList) || !ReferenceEquals(endo, s.EndoList))
        {
            return false;
        }
        if (geneVerRef != null)
        {
            if (xeno != null && geneVerRef(xeno) != s.XenoVer)
            {
                return false;
            }
            if (endo != null && geneVerRef(endo) != s.EndoVer)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTeetotalerPrefix(Pawn? pawn, ref bool __result, out bool __state)
    {
        __state = false;
        if (!CompatManager.IsActive(FeatureId.FastGameLookupCaches) || pawn == null || Current.ProgramState != ProgramState.Playing)
        {
            return true;
        }

        try
        {
            Ideo? ideo = ModsConfig.IdeologyActive ? pawn.Ideo : null;
            if (ideo == null && pawn.story == null)
            {
                __result = false;
                CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
                return false;
            }

            TeetotalerHolder holder = TeetotalerCaches.GetOrCreateValue(pawn);
            TeetotalerSnap? snap = Volatile.Read(ref holder.Current);
            int nowTick = GenTicks.TicksGame;
            if (snap != null && MatchesTeetotalerSnap(pawn, snap, nowTick))
            {
                __result = snap.Result;
                CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
                return false;
            }

            __state = true;
            return true;
        }
        catch (Exception ex)
        {
            __state = false;
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
            return true;
        }
    }

    private static void IsTeetotalerPostfix(Pawn? pawn, bool __result, bool __state)
    {
        if (!__state || pawn == null)
        {
            return;
        }

        try
        {
            Ideo? ideo = ModsConfig.IdeologyActive ? pawn.Ideo : null;
            List<Precept>? precepts = ideo?.PreceptsListForReading;
            List<Trait>? traits = pawn.story?.traits?.allTraits;
            Pawn_GeneTracker? genes = ModsConfig.BiotechActive ? pawn.genes : null;
            List<Gene>? xeno = genes != null && xenoGenesRef != null ? xenoGenesRef(genes) : null;
            List<Gene>? endo = genes != null && endoGenesRef != null ? endoGenesRef(genes) : null;

            var snap = new TeetotalerSnap
            {
                Result = __result,
                Tick = GenTicks.TicksGame,
                Ideo = ideo,
                PreceptsList = precepts,
                PreceptsVer = precepts != null && preceptVerRef != null ? preceptVerRef(precepts) : 0,
                PreceptsCount = precepts?.Count ?? 0,
                TraitsList = traits,
                TraitsVer = traits != null && traitVerRef != null ? traitVerRef(traits) : 0,
                TraitsCount = traits?.Count ?? 0,
                XenoList = xeno,
                XenoVer = xeno != null && geneVerRef != null ? geneVerRef(xeno) : 0,
                EndoList = endo,
                EndoVer = endo != null && geneVerRef != null ? geneVerRef(endo) : 0
            };
            Volatile.Write(ref TeetotalerCaches.GetOrCreateValue(pawn).Current, snap);
            CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
        }
    }

    // --- Sub-patch D: HediffDef.PossibleToDevelopImmunityNaturally ---

    private static bool PossibleImmunityPrefix(HediffDef __instance, ref bool __result, out bool __state)
    {
        __state = false;
        if (!CompatManager.IsActive(FeatureId.FastGameLookupCaches) || __instance == null)
        {
            return true;
        }

        ushort idx = __instance.index;
        if (idx == ushort.MaxValue)
        {
            return true;
        }

        byte[] arr = Volatile.Read(ref immunityByDefIndex);
        if (idx < arr.Length)
        {
            byte val = arr[idx];
            if (val != 0)
            {
                __result = val == 2;
                CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
                return false;
            }
        }

        __state = true;
        return true;
    }

    private static void PossibleImmunityPostfix(HediffDef __instance, bool __result, bool __state)
    {
        if (!__state || __instance == null)
        {
            return;
        }

        ushort idx = __instance.index;
        if (idx == ushort.MaxValue)
        {
            return;
        }

        byte encoded = __result ? (byte)2 : (byte)1;
        lock (ImmunityLock)
        {
            byte[] arr = immunityByDefIndex;
            if (idx >= arr.Length)
            {
                int newLen = Math.Max(idx + 1, Math.Max(256, arr.Length * 2));
                var resized = new byte[newLen];
                Array.Copy(arr, resized, arr.Length);
                resized[idx] = encoded;
                Volatile.Write(ref immunityByDefIndex, resized);
            }
            else
            {
                Volatile.Write(ref arr[idx], encoded);
            }
        }
        CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
    }

    // --- Sub-patch E: Frame.WorkToBuild ---

    private static bool WorkToBuildPrefix(Frame __instance, ref float __result, out WorkToBuildMiss __state)
    {
        __state = default;
        if (!CompatManager.IsActive(FeatureId.FastGameLookupCaches) || Current.ProgramState != ProgramState.Playing)
        {
            return true;
        }

        BuildableDef? entityDef = __instance?.def?.entityDefToBuild;
        if (entityDef == null)
        {
            return true;
        }

        try
        {
            ThingDef? stuff = __instance!.Stuff;
            var key = new BuildCostKey(entityDef, stuff);
            int now = GenTicks.TicksGame;
            if (WorkToBuildCache.TryGetValue(key, out WorkToBuildEntry? entry) && (uint)(now - entry.Tick) < 250u)
            {
                __result = entry.Value;
                CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
                return false;
            }

            __state = new WorkToBuildMiss
            {
                Store = true,
                EntityDef = entityDef,
                Stuff = stuff,
                Tick = now
            };
            return true;
        }
        catch (Exception ex)
        {
            __state = default;
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
            return true;
        }
    }

    private static void WorkToBuildPostfix(float __result, WorkToBuildMiss __state)
    {
        if (!__state.Store || __state.EntityDef == null)
        {
            return;
        }

        try
        {
            if (WorkToBuildCache.Count > 2048)
            {
                WorkToBuildCache.Clear();
            }
            WorkToBuildCache[new BuildCostKey(__state.EntityDef, __state.Stuff)] = new WorkToBuildEntry(__result, __state.Tick);
            CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGameLookupCaches, ex);
        }
    }

    // --- Sub-patch F: StatWorker_MarketValue.CalculableRecipe ---

    private static bool CalculableRecipePrefix(BuildableDef? def, ref RecipeDef? __result, out BuildableDef? __state)
    {
        __state = null;
        if (!CompatManager.IsActive(FeatureId.FastGameLookupCaches) || def == null)
        {
            return true;
        }

        if (MarketRecipeCache.TryGetValue(def, out RecipeSlot? slot))
        {
            __result = slot.Recipe;
            CompatManager.RecordSkip(FeatureId.FastGameLookupCaches);
            return false;
        }

        __state = def;
        return true;
    }

    private static void CalculableRecipePostfix(RecipeDef? __result, BuildableDef? __state)
    {
        if (__state == null)
        {
            return;
        }

        MarketRecipeCache.TryAdd(__state, new RecipeSlot(__result));
        CompatManager.RecordHit(FeatureId.FastGameLookupCaches);
    }
}
