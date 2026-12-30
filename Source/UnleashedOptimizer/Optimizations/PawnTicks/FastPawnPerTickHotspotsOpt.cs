using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using UnleashedOptimizer.Core;
using UnleashedOptimizer.Optimizations.Lookups;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class FastPawnPerTickHotspotsOpt
{
    private sealed class GeneTickPlan
    {
        public List<Gene>? XenoList;
        public List<Gene>? EndoList;
        public int XenoVer;
        public int XenoCount;
        public int EndoVer;
        public int EndoCount;
        public int Epoch;
        public Gene[] ActiveTickGenes = Array.Empty<Gene>();
    }

    private sealed class GeneTickHolder
    {
        public GeneTickPlan? Current;
    }

    private static readonly ConditionalWeakTable<Pawn_GeneTracker, GeneTickHolder> GeneTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> OverridesGeneTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> OverridesAbilityTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> OverridesAbilityCompTickCache = new();

    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoRef;
    private static AccessTools.FieldRef<List<Gene>, int>? geneListVerRef;

    private static AccessTools.FieldRef<Ability, VerbTracker?>? abilVerbTrackerRef;
    private static AccessTools.FieldRef<Ability, bool>? abilInCooldownRef;
    private static AccessTools.FieldRef<Ability, int>? abilCooldownEndRef;
    private static AccessTools.FieldRef<Ability, bool>? abilWasCastingRef;
    private static AccessTools.FieldRef<Ability, Effecter?>? abilWarmupEffecterRef;
    private static AccessTools.FieldRef<Ability, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? abilEffectersRef;
    private static AccessTools.FieldRef<VerbTracker, List<Verb>?>? trackerVerbsRef;
    private static AccessTools.FieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? verbEffectersRef;

    private static AccessTools.FieldRef<PawnRenderer, Pawn>? rendererPawnRef;
    private static Func<PawnRenderer, IList?>? getEffecterPairsFn;

    private static AccessTools.FieldRef<Pawn_PathFollower, Pawn>? patherPawnRef;
    private static AccessTools.FieldRef<Pawn_PathFollower, bool>? patherMovingRef;
    private static AccessTools.FieldRef<Pawn_PathFollower, bool>? patherCachedCollideRef;
    private static AccessTools.FieldRef<Pawn_PathFollower, Pawn?>? patherLastBlockerRef;

    private static MethodInfo? mVerbsTick;
    private static MethodInfo? mVerbTick;
    private static MethodInfo? mShouldCollideWithPawns;
    private static MethodInfo? mWorldPawnsGetSituation;
    private static volatile bool foreignVerbTick;
    private static volatile bool foreignShouldCollide;
    private static volatile bool foreignGetSituation;
    private static int classEpoch = 1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPawnPerTickHotspots).SubId;

        // Sub-patch A: Pawn.Suspended + WorldPawnsUtility.IsWorldPawn (split sub-harmonies so WPP/external patches don't collaterally disable both)
        MethodInfo? mSuspended = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.Suspended));
        MethodInfo? mIsWorldPawn = AccessTools.DeclaredMethod(typeof(WorldPawnsUtility), nameof(WorldPawnsUtility.IsWorldPawn), new[] { typeof(Pawn) });
        mWorldPawnsGetSituation = AccessTools.DeclaredMethod(typeof(WorldPawns), nameof(WorldPawns.GetSituation), new[] { typeof(Pawn) });
        if (mSuspended != null)
        {
            var hSusp = new Harmony(baseId + ".suspended");
            hSusp.Patch(mSuspended, prefix: new HarmonyMethod(typeof(FastPawnPerTickHotspotsOpt), nameof(PawnSuspendedPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnPerTickHotspots,
                mSuspended,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hSusp);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnPerTickHotspots,
                mWorldPawnsGetSituation,
                GuardMode.ObserveCoexist,
                subHarmony: hSusp);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnPerTickHotspots,
                AccessTools.DeclaredMethod(typeof(QuestUtility), nameof(QuestUtility.IsReservedByQuestOrQuestBeingGenerated), new[] { typeof(Pawn) }),
                GuardMode.StepAsideOnAnyForeignPatch,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hSusp);
        }
        if (mIsWorldPawn != null)
        {
            var hWp = new Harmony(baseId + ".isworldpawn");
            hWp.Patch(mIsWorldPawn, prefix: new HarmonyMethod(typeof(FastPawnPerTickHotspotsOpt), nameof(IsWorldPawnPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnPerTickHotspots,
                mIsWorldPawn,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hWp);
        }

        // Sub-patch B: Pawn_GeneTracker.GeneTrackerTick active-only dispatch
        xenoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.xenogenes not found.");
        endoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.endogenes not found.");
        geneListVerRef = ReflectionUtil.TryListVersionRef<Gene>()
            ?? throw new InvalidOperationException("List<Gene>._version not found.");

        MethodInfo? mGeneTick = AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GeneTrackerTick));
        if (mGeneTick != null)
        {
            var hGene = new Harmony(baseId + ".genetick");
            hGene.Patch(mGeneTick, prefix: new HarmonyMethod(typeof(FastPawnPerTickHotspotsOpt), nameof(GeneTrackerTickPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, mGeneTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hGene);
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, AccessTools.DeclaredMethod(typeof(Gene), nameof(Gene.Tick), Type.EmptyTypes), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hGene);
        }

        // Sub-patch C: Pawn_AbilityTracker.AbilitiesTick idle-ability skip
        abilVerbTrackerRef = ReflectionUtil.TryFieldRef<Ability, VerbTracker?>("verbTracker")
            ?? throw new InvalidOperationException("Ability.verbTracker not found.");
        abilInCooldownRef = ReflectionUtil.TryFieldRef<Ability, bool>("inCooldown")
            ?? throw new InvalidOperationException("Ability.inCooldown not found.");
        abilCooldownEndRef = ReflectionUtil.TryFieldRef<Ability, int>("cooldownEndTick")
            ?? throw new InvalidOperationException("Ability.cooldownEndTick not found.");
        abilWasCastingRef = ReflectionUtil.TryFieldRef<Ability, bool>("wasCastingOnPrevTick")
            ?? throw new InvalidOperationException("Ability.wasCastingOnPrevTick not found.");
        abilWarmupEffecterRef = ReflectionUtil.TryFieldRef<Ability, Effecter?>("warmupEffecter")
            ?? throw new InvalidOperationException("Ability.warmupEffecter not found.");
        abilEffectersRef = ReflectionUtil.TryFieldRef<Ability, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters")
            ?? throw new InvalidOperationException("Ability.maintainedEffecters not found.");
        trackerVerbsRef = ReflectionUtil.TryFieldRef<VerbTracker, List<Verb>?>("verbs")
            ?? throw new InvalidOperationException("VerbTracker.verbs not found.");
        verbEffectersRef = ReflectionUtil.TryFieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters")
            ?? throw new InvalidOperationException("Verb.maintainedEffecters not found.");

        mVerbsTick = AccessTools.DeclaredMethod(typeof(VerbTracker), nameof(VerbTracker.VerbsTick));
        mVerbTick = AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.VerbTick));

        MethodInfo? mAbilTick = AccessTools.DeclaredMethod(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.AbilitiesTick));
        if (mAbilTick != null)
        {
            var hAbil = new Harmony(baseId + ".abilitytick");
            hAbil.Patch(mAbilTick, prefix: new HarmonyMethod(typeof(FastPawnPerTickHotspotsOpt), nameof(AbilitiesTickPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, mAbilTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hAbil);
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.AbilityTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hAbil);
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, AccessTools.DeclaredMethod(typeof(AbilityComp), nameof(AbilityComp.CompTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hAbil);
        }

        // Sub-patch D: PawnRenderer.EffectersTick empty/no-effecter fast exit
        HediffSetSnapshotCache.EnsureInitialized();
        rendererPawnRef = ReflectionUtil.TryFieldRef<PawnRenderer, Pawn>("pawn")
            ?? throw new InvalidOperationException("PawnRenderer.pawn not found.");

        FieldInfo? fEffecters = AccessTools.Field(typeof(PawnRenderer), "effecters");
        Type? statusEffType = AccessTools.TypeByName("Verse.PawnStatusEffecters");
        FieldInfo? fPairs = statusEffType != null ? AccessTools.Field(statusEffType, "pairs") : null;
        MethodInfo? mRenEff = AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.EffectersTick), new[] { typeof(bool) });

        if (fEffecters != null && statusEffType != null && fPairs != null && mRenEff != null)
        {
            ParameterExpression pr = Expression.Parameter(typeof(PawnRenderer), "r");
            MemberExpression effExpr = Expression.Field(pr, fEffecters);
            MemberExpression pairsExpr = Expression.Field(effExpr, fPairs);
            UnaryExpression castExpr = Expression.Convert(pairsExpr, typeof(IList));
            getEffecterPairsFn = Expression.Lambda<Func<PawnRenderer, IList?>>(castExpr, pr).Compile();

            var hEff = new Harmony(baseId + ".statuseffecters");
            hEff.Patch(mRenEff, prefix: new HarmonyMethod(typeof(FastPawnPerTickHotspotsOpt), nameof(EffectersTickPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, mRenEff, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hEff);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnPerTickHotspots,
                AccessTools.DeclaredMethod(statusEffType, "EffectersTick", new[] { typeof(bool) }),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hEff);
        }

        // Sub-patch E: Pawn_PathFollower.PatherTick standing idle fast-exit
        patherPawnRef = ReflectionUtil.TryFieldRef<Pawn_PathFollower, Pawn>("pawn");
        patherMovingRef = ReflectionUtil.TryFieldRef<Pawn_PathFollower, bool>("moving");
        patherCachedCollideRef = ReflectionUtil.TryFieldRef<Pawn_PathFollower, bool>("cachedWillCollideNextCell");
        patherLastBlockerRef = ReflectionUtil.TryFieldRef<Pawn_PathFollower, Pawn?>("lastBlocker");
        mShouldCollideWithPawns = AccessTools.DeclaredMethod(typeof(PawnUtility), nameof(PawnUtility.ShouldCollideWithPawns), new[] { typeof(Pawn) });
        MethodInfo? mPatherTick = AccessTools.DeclaredMethod(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick));
        MethodInfo? mAnyBlocking = AccessTools.DeclaredMethod(
            typeof(PawnUtility),
            nameof(PawnUtility.AnyPawnBlockingPathAt),
            new[] { typeof(IntVec3), typeof(Pawn), typeof(bool), typeof(bool), typeof(bool), typeof(bool) });

        if (mPatherTick != null
            && patherPawnRef != null
            && patherMovingRef != null
            && patherCachedCollideRef != null
            && patherLastBlockerRef != null)
        {
            var hPather = new Harmony(baseId + ".idlepather");
            hPather.Patch(mPatherTick, prefix: new HarmonyMethod(typeof(FastPawnPerTickHotspotsOpt), nameof(IdlePatherTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnPerTickHotspots,
                mPatherTick,
                GuardMode.StepAsideOnLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hPather);
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, mShouldCollideWithPawns, GuardMode.ObserveCoexist, subHarmony: hPather);
            CompatManager.RegisterGuard(FeatureId.FastPawnPerTickHotspots, mAnyBlocking, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hPather);
        }

        RefreshState();
        CompatManager.OnAuditCompleted += RefreshState;
        GameLifecycleHooks.OnSessionReset += ResetClassification;
    }

    private static void RefreshState()
    {
        foreignVerbTick = ReflectionUtil.HasForeignPatch(mVerbsTick) || ReflectionUtil.HasForeignPatch(mVerbTick);
        foreignShouldCollide = ReflectionUtil.HasForeignPatch(mShouldCollideWithPawns);
        foreignGetSituation = ReflectionUtil.HasForeignPatch(mWorldPawnsGetSituation);
        ResetClassification();
    }

    private static void ResetClassification()
    {
        OverridesGeneTickCache.Clear();
        OverridesAbilityTickCache.Clear();
        OverridesAbilityCompTickCache.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static bool IsWorldPawnPrefix(Pawn p, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnPerTickHotspots))
        {
            return true;
        }

        // Fast exact check: spawned pawns with becameWorldPawnTickAbs < 0 cannot be in WorldPawns.
        if (p != null && p.Spawned && p.becameWorldPawnTickAbs < 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
            __result = false;
            return false;
        }
        return true;
    }

    private static bool PawnSuspendedPrefix(Pawn __instance, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnPerTickHotspots))
        {
            return true;
        }

        try
        {
            // Spawned pawns are never Thing.Suspended (Map isn't suspended) and never in WorldPawns if becameWorldPawnTickAbs < 0.
            if (__instance.Spawned && __instance.becameWorldPawnTickAbs < 0)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                __result = false;
                return false;
            }

            IThingHolder? holder = __instance.ParentHolder;
            if (holder != null && ThingOwnerUtility.ContentsSuspended(holder))
            {
                CompatManager.RecordHit(FeatureId.FastPawnPerTickHotspots);
                __result = true;
                return false;
            }

            if (foreignGetSituation)
            {
                return true;
            }

            if (__instance.Dead || __instance.Destroyed || __instance.wasLeftBehindStartingPawn)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                __result = false;
                return false;
            }

            if (QuestGen.quest != null)
            {
                return true;
            }

            QuestManager? qm = Find.QuestManager;
            if (qm == null)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                __result = false;
                return false;
            }

            List<Quest> activeQuests = qm.ActiveQuestsListForReading;
            if (activeQuests.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                __result = false;
                return false;
            }

            if (!qm.IsReservedByAnyQuest(__instance))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                __result = false;
                return false;
            }

            // Rare quest-reserved pawn: fall back to exact WorldPawns.GetSituation check.
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnPerTickHotspots, ex);
            return true;
        }
    }

    private static bool GeneNeedsPerTick(Gene g)
    {
        return OverridesGeneTickCache.GetOrAdd(g.GetType(), static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Gene.Tick), Type.EmptyTypes);
            return m != null && (m.DeclaringType != typeof(Gene) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static GeneTickPlan BuildGeneTickPlan(List<Gene> xeno, List<Gene> endo, int xv, int xc, int ev, int ec, int ep)
    {
        List<Gene>? active = null;
        for (int i = xc - 1; i >= 0; i--)
        {
            Gene g = xeno[i];
            if (g != null && GeneNeedsPerTick(g))
            {
                (active ??= new List<Gene>(2)).Add(g);
            }
        }
        for (int i = ec - 1; i >= 0; i--)
        {
            Gene g = endo[i];
            if (g != null && GeneNeedsPerTick(g))
            {
                (active ??= new List<Gene>(2)).Add(g);
            }
        }

        return new GeneTickPlan
        {
            XenoList = xeno,
            EndoList = endo,
            XenoVer = xv,
            XenoCount = xc,
            EndoVer = ev,
            EndoCount = ec,
            Epoch = ep,
            ActiveTickGenes = active != null ? active.ToArray() : Array.Empty<Gene>()
        };
    }

    private static bool GeneTrackerTickPrefix(Pawn_GeneTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnPerTickHotspots))
        {
            return true;
        }

        try
        {
            if (!ModLister.BiotechInstalled)
            {
                return false;
            }

            List<Gene> xeno = xenoRef!(__instance);
            List<Gene> endo = endoRef!(__instance);
            int xv = geneListVerRef!(xeno);
            int xc = xeno.Count;
            int ev = geneListVerRef!(endo);
            int ec = endo.Count;
            int ep = Volatile.Read(ref classEpoch);

            GeneTickHolder holder = GeneTickCache.GetOrCreateValue(__instance);
            GeneTickPlan? plan = Volatile.Read(ref holder.Current);
            if (plan == null
                || !ReferenceEquals(plan.XenoList, xeno) || !ReferenceEquals(plan.EndoList, endo)
                || plan.XenoVer != xv || plan.XenoCount != xc
                || plan.EndoVer != ev || plan.EndoCount != ec
                || plan.Epoch != ep)
            {
                plan = BuildGeneTickPlan(xeno, endo, xv, xc, ev, ec, ep);
                Volatile.Write(ref holder.Current, plan);
            }

            Gene[] activeGenes = plan.ActiveTickGenes;
            if (activeGenes.Length > 0)
            {
                for (int i = 0; i < activeGenes.Length; i++)
                {
                    Gene g = activeGenes[i];
                    if (g.Active)
                    {
                        g.Tick();
                    }
                }
                CompatManager.RecordHit(FeatureId.FastPawnPerTickHotspots);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnPerTickHotspots, ex);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool OverridesAbilityTick(Type t)
    {
        return OverridesAbilityTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Ability.AbilityTick));
            return m != null && (m.DeclaringType != typeof(Ability) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool OverridesAbilityCompTick(Type t)
    {
        return OverridesAbilityCompTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(AbilityComp.CompTick));
            return m != null && (m.DeclaringType != typeof(AbilityComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasTickingComp(Ability a)
    {
        List<AbilityComp>? comps = a.comps;
        if (comps == null || comps.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < comps.Count; i++)
        {
            AbilityComp? c = comps[i];
            if (c != null && OverridesAbilityCompTick(c.GetType()))
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasActiveVerb(VerbTracker? vt)
    {
        if (vt == null)
        {
            return false;
        }
        List<Verb>? verbs = trackerVerbsRef!(vt);
        if (verbs == null || verbs.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < verbs.Count; i++)
        {
            Verb v = verbs[i];
            if (v.state == VerbState.Bursting || verbEffectersRef!(v).Count > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static bool AbilitiesTickPrefix(Pawn_AbilityTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnPerTickHotspots))
        {
            return true;
        }

        try
        {
            List<Ability> all = __instance.AllAbilitiesForReading;
            int count = all.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                return false;
            }

            Pawn pawn = __instance.pawn;
            int now = GenTicks.TicksGame;
            bool pawnCasting = (pawn.stances?.curStance is Stance_Warmup)
                || (pawn.CurJobDef != null && pawn.CurJobDef.abilityCasting)
                || (pawn.jobs?.curDriver is JobDriver_CastAbilityWorld);

            bool extVerbs = foreignVerbTick;
            bool anyActive = false;

            for (int i = 0; i < count; i++)
            {
                Ability a = all[i];
                VerbTracker? vt = abilVerbTrackerRef!(a);

                bool needsFullTick = pawnCasting
                    || abilWasCastingRef!(a)
                    || (abilInCooldownRef!(a) && now >= abilCooldownEndRef!(a))
                    || abilWarmupEffecterRef!(a) != null
                    || abilEffectersRef!(a).Count > 0
                    || OverridesAbilityTick(a.GetType())
                    || HasTickingComp(a)
                    || (!extVerbs && HasActiveVerb(vt));

                if (needsFullTick)
                {
                    a.AbilityTick();
                    anyActive = true;
                }
                else if (extVerbs && vt != null)
                {
                    vt.VerbsTick();
                    anyActive = true;
                }
            }

            if (anyActive)
            {
                CompatManager.RecordHit(FeatureId.FastPawnPerTickHotspots);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnPerTickHotspots, ex);
            return true;
        }
    }

    private static bool EffectersTickPrefix(PawnRenderer __instance, bool suspended)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnPerTickHotspots))
        {
            return true;
        }

        try
        {
            IList? pairs = getEffecterPairsFn!(__instance);
            if (pairs != null && pairs.Count > 0)
            {
                CompatManager.RecordHit(FeatureId.FastPawnPerTickHotspots);
                return true;
            }

            if (suspended)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                return false;
            }

            Pawn? pawn = rendererPawnRef!(__instance);
            if (pawn == null)
            {
                return true;
            }

            HediffSet? hs = pawn.health?.hediffSet;
            if (hs != null && hs.hediffs.Count > 0)
            {
                HediffSetSnapshot snap = HediffSetSnapshotCache.Get(hs, hs.hediffs, hs.hediffs.Count);
                HediffComp_Effecter[] effComps = snap.EffecterComps;
                for (int i = 0; i < effComps.Length; i++)
                {
                    if (effComps[i].CurrentStateEffecter() != null)
                    {
                        CompatManager.RecordHit(FeatureId.FastPawnPerTickHotspots);
                        return true;
                    }
                }
            }

            MentalState? curState = pawn.mindState?.mentalStateHandler?.CurState;
            if (curState != null && curState.CurrentStateEffecter() != null)
            {
                CompatManager.RecordHit(FeatureId.FastPawnPerTickHotspots);
                return true;
            }

            CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnPerTickHotspots, ex);
            return true;
        }
    }

    private static bool IdlePatherTickPrefix(Pawn_PathFollower __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnPerTickHotspots))
        {
            return true;
        }

        try
        {
            Pawn? pawn = patherPawnRef!(__instance);
            if (pawn == null)
            {
                return true;
            }

            if (pawn.RaceProps.doesntMove || __instance.debugDisabled)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
                return false;
            }

            if (patherMovingRef!(__instance) || __instance.curPath != null || __instance.curPathRequest != null)
            {
                return true;
            }

            bool noCollision = false;
            if (!foreignShouldCollide
                && !pawn.IsMutant
                && (pawn.Downed || pawn.Dead || (pawn.mindState != null && !pawn.mindState.anyCloseHostilesRecently)))
            {
                noCollision = true;
            }
            else if (pawn.Spawned && __instance.nextCell == pawn.Position && pawn.Map is { } map && pawn.Position.InBounds(map))
            {
                List<Thing> things = map.thingGrid.ThingsListAtFast(pawn.Position);
                bool hasOtherPawn = false;
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i] is Pawn other && other != pawn)
                    {
                        hasOtherPawn = true;
                        break;
                    }
                }
                if (!hasOtherPawn)
                {
                    noCollision = true;
                }
            }

            if (!noCollision)
            {
                return true;
            }

            ref bool cachedCollide = ref patherCachedCollideRef!(__instance);
            ref Pawn? lastBlocker = ref patherLastBlockerRef!(__instance);
            if (cachedCollide || lastBlocker != null)
            {
                if (pawn.stances == null || !pawn.stances.FullBodyBusy)
                {
                    cachedCollide = false;
                    lastBlocker = null;
                }
            }

            CompatManager.RecordSkip(FeatureId.FastPawnPerTickHotspots);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnPerTickHotspots, ex);
            return true;
        }
    }
}
