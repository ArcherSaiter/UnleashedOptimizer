using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal static class DisabledWorkTagsCacheOpt
{
    private sealed class Snapshot
    {
        public WorkTags Tags;
        public int Tick;
        public List<Hediff>? HediffsList;
        public int HediffVer;
        public int HediffCount;
        public List<RoyalTitle>? TitlesList;
        public int TitlesVer;
        public Ideo? Ideo;
        public List<Precept>? PreceptsList;
        public int PreceptsVer;
        public int DisabledGen;
        public int QuestGen;
        public object? MutantDef;
        public bool MutantPassive;
    }

    private sealed class Holder
    {
        public Snapshot? Current;
        public int PawnGen;
    }

    private static readonly ConditionalWeakTable<Pawn, Holder> Cache = new();
    private static readonly List<QuestPart_WorkDisabled> EmptyWorkerList = new();

    private static AccessTools.FieldRef<List<Hediff>, int>? hediffVersionRef;
    private static AccessTools.FieldRef<List<RoyalTitle>, int>? titleVersionRef;
    private static AccessTools.FieldRef<List<Precept>, int>? preceptVersionRef;

    private static int globalDisabledGen = 1;
    private static int questGen = 1;
    private static int questScanGen = -1;
    private static bool anyActiveWorkDisabledQuestPart;

    [ThreadStatic]
    private static bool tlReentering;

    public static void Install(Harmony harmony)
    {
        hediffVersionRef = ReflectionUtil.TryListVersionRef<Hediff>();
        titleVersionRef = ReflectionUtil.TryListVersionRef<RoyalTitle>();
        preceptVersionRef = ReflectionUtil.TryListVersionRef<Precept>();

        MethodInfo combinedGetter = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.CombinedDisabledWorkTags))
            ?? throw new InvalidOperationException("Pawn.get_CombinedDisabledWorkTags not found.");
        MethodInfo getWorkDisabled = AccessTools.DeclaredMethod(typeof(QuestUtility), nameof(QuestUtility.GetWorkDisabledQuestPart), new[] { typeof(Pawn) })
            ?? throw new InvalidOperationException("QuestUtility.GetWorkDisabledQuestPart not found.");

        string baseId = FeatureRegistry.Get(FeatureId.DisabledWorkTagsCache).SubId;
        var hCombined = new Harmony(baseId + ".combined");
        hCombined.Patch(
            combinedGetter,
            prefix: new HarmonyMethod(typeof(DisabledWorkTagsCacheOpt), nameof(CombinedPrefix)) { priority = Priority.Low },
            postfix: new HarmonyMethod(typeof(DisabledWorkTagsCacheOpt), nameof(CombinedPostfix)),
            finalizer: new HarmonyMethod(typeof(DisabledWorkTagsCacheOpt), nameof(CombinedFinalizer)));

        var hQuestPart = new Harmony(baseId + ".questpart");
        hQuestPart.Patch(
            getWorkDisabled,
            prefix: new HarmonyMethod(typeof(DisabledWorkTagsCacheOpt), nameof(QuestPartPrefix)) { priority = Priority.Low });

        // Invalidation observers (pure ObserveCoexist postfixes).
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Notify_DisabledWorkTypesChanged)), nameof(OnPawnDisabledChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.DirtyCache)), nameof(OnGlobalChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_HediffChanged)), nameof(OnGlobalChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Precept_Role), nameof(Precept_Role.Notify_PawnAssigned), new[] { typeof(Pawn) }), nameof(OnGlobalChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Precept_Role), nameof(Precept_Role.Notify_PawnUnassigned), new[] { typeof(Pawn) }), nameof(OnGlobalChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleSingle), nameof(Precept_RoleSingle.Assign), new[] { typeof(Pawn), typeof(bool) }), nameof(OnGlobalChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleSingle), nameof(Precept_RoleSingle.Unassign), new[] { typeof(Pawn), typeof(bool) }), nameof(OnGlobalChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.Assign), new[] { typeof(Pawn), typeof(bool) }), nameof(OnGlobalChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.Unassign), new[] { typeof(Pawn), typeof(bool) }), nameof(OnGlobalChanged));

        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(QuestManager), nameof(QuestManager.Add)), nameof(OnQuestChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Quest), nameof(Quest.End)), nameof(OnQuestChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Quest), nameof(Quest.CleanupQuestParts)), nameof(OnQuestChanged));
        PatchInvalidator(harmony, AccessTools.DeclaredMethod(typeof(Quest), nameof(Quest.Accept)), nameof(OnQuestChanged));

        GameLifecycleHooks.OnSessionReset += ResetSession;

        CompatManager.RegisterGuard(FeatureId.DisabledWorkTagsCache, combinedGetter, GuardMode.StepAsideOnTranspilerOrLowerPrefix, subHarmony: hCombined);
        CompatManager.RegisterGuard(FeatureId.DisabledWorkTagsCache, getWorkDisabled, GuardMode.StepAsideOnTranspilerOrLowerPrefix, subHarmony: hQuestPart);
    }

    private static void PatchInvalidator(Harmony harmony, MethodInfo? target, string handlerName)
    {
        if (target != null && !target.IsAbstract)
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(DisabledWorkTagsCacheOpt), handlerName));
        }
    }

    private static void ResetSession()
    {
        Interlocked.Increment(ref globalDisabledGen);
        Interlocked.Increment(ref questGen);
        Volatile.Write(ref questScanGen, -1);
    }

    private static void OnPawnDisabledChanged(Pawn __instance)
    {
        if (__instance != null && Cache.TryGetValue(__instance, out Holder? h))
        {
            Interlocked.Increment(ref h.PawnGen);
        }
    }

    private static void OnGlobalChanged()
    {
        Interlocked.Increment(ref globalDisabledGen);
    }

    private static void OnQuestChanged()
    {
        Interlocked.Increment(ref questGen);
    }

    private static bool CheckAnyActiveWorkDisabledQuestPart()
    {
        int qg = Volatile.Read(ref questGen);
        if (Volatile.Read(ref questScanGen) == qg)
        {
            return Volatile.Read(ref anyActiveWorkDisabledQuestPart);
        }

        QuestManager? qm = Find.QuestManager;
        bool found = false;
        if (qm != null)
        {
            List<Quest> quests = qm.ActiveQuestsListForReading;
            for (int i = 0; i < quests.Count; i++)
            {
                Quest q = quests[i];
                if (q.State != QuestState.Ongoing)
                {
                    continue;
                }
                List<QuestPart> parts = q.PartsListForReading;
                for (int j = 0; j < parts.Count; j++)
                {
                    if (parts[j] is QuestPart_WorkDisabled)
                    {
                        found = true;
                        break;
                    }
                }
                if (found)
                {
                    break;
                }
            }
        }

        Volatile.Write(ref anyActiveWorkDisabledQuestPart, found);
        Volatile.Write(ref questScanGen, qg);
        return found;
    }

    private static bool QuestPartPrefix(ref List<QuestPart_WorkDisabled> __result)
    {
        if (!CompatManager.IsActive(FeatureId.DisabledWorkTagsCache))
        {
            return true;
        }

        try
        {
            if (Current.ProgramState != ProgramState.Playing || Find.QuestManager == null)
            {
                return true;
            }

            if (!CheckAnyActiveWorkDisabledQuestPart())
            {
                CompatManager.RecordSkip(FeatureId.DisabledWorkTagsCache);
                __result = EmptyWorkerList;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.DisabledWorkTagsCache, ex);
            return true;
        }
    }

    private static bool CombinedPrefix(Pawn __instance, ref WorkTags __result, out bool __state)
    {
        __state = false;
        if (!CompatManager.IsActive(FeatureId.DisabledWorkTagsCache) || tlReentering)
        {
            return true;
        }

        try
        {
            if (Current.ProgramState != ProgramState.Playing || __instance.kindDef == null)
            {
                return true;
            }

            Holder holder = Cache.GetOrCreateValue(__instance);
            Snapshot? snap = Volatile.Read(ref holder.Current);
            int nowTick = GenTicks.TicksGame;
            int gGen = Volatile.Read(ref globalDisabledGen) + Volatile.Read(ref holder.PawnGen);
            int qGen = Volatile.Read(ref questGen);

            if (snap != null
                && snap.DisabledGen == gGen
                && snap.QuestGen == qGen
                && (uint)(nowTick - snap.Tick) < 120u
                && MatchesState(__instance, snap))
            {
                CompatManager.RecordHit(FeatureId.DisabledWorkTagsCache);
                __result = snap.Tags;
                return false;
            }

            __state = true;
            tlReentering = true;
            return true;
        }
        catch (Exception ex)
        {
            tlReentering = false;
            CompatManager.ReportRuntimeError(FeatureId.DisabledWorkTagsCache, ex);
            return true;
        }
    }

    private static void CombinedPostfix(Pawn __instance, WorkTags __result, ref bool __state)
    {
        if (!__state)
        {
            return;
        }

        tlReentering = false;
        __state = false;
        try
        {
            Holder holder = Cache.GetOrCreateValue(__instance);
            List<Hediff>? hediffs = __instance.health?.hediffSet?.hediffs;
            List<RoyalTitle>? titles = __instance.royalty?.AllTitlesForReading;
            Ideo? ideo = ModsConfig.IdeologyActive ? __instance.Ideo : null;
            List<Precept>? precepts = ideo?.PreceptsListForReading;
            bool isMutant = __instance.IsMutant;

            var snap = new Snapshot
            {
                Tags = __result,
                Tick = GenTicks.TicksGame,
                HediffsList = hediffs,
                HediffVer = hediffs != null && hediffVersionRef != null ? hediffVersionRef(hediffs) : 0,
                HediffCount = hediffs?.Count ?? 0,
                TitlesList = titles,
                TitlesVer = titles != null && titleVersionRef != null ? titleVersionRef(titles) : 0,
                Ideo = ideo,
                PreceptsList = precepts,
                PreceptsVer = precepts != null && preceptVersionRef != null ? preceptVersionRef(precepts) : 0,
                DisabledGen = Volatile.Read(ref globalDisabledGen) + Volatile.Read(ref holder.PawnGen),
                QuestGen = Volatile.Read(ref questGen),
                MutantDef = isMutant ? __instance.mutant.Def : null,
                MutantPassive = isMutant && __instance.mutant.IsPassive
            };
            Volatile.Write(ref holder.Current, snap);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.DisabledWorkTagsCache, ex);
        }
    }

    private static Exception? CombinedFinalizer(Exception? __exception, ref bool __state)
    {
        if (__state)
        {
            tlReentering = false;
            __state = false;
        }
        return __exception;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesState(Pawn p, Snapshot s)
    {
        List<Hediff>? hediffs = p.health?.hediffSet?.hediffs;
        if (!ReferenceEquals(hediffs, s.HediffsList))
        {
            return false;
        }
        int hCount = hediffs?.Count ?? 0;
        if (hCount != s.HediffCount)
        {
            return false;
        }
        if (hediffs != null && hediffVersionRef != null && hediffVersionRef(hediffs) != s.HediffVer)
        {
            return false;
        }

        List<RoyalTitle>? titles = p.royalty?.AllTitlesForReading;
        if (!ReferenceEquals(titles, s.TitlesList))
        {
            return false;
        }
        if (titles != null && titleVersionRef != null && titleVersionRef(titles) != s.TitlesVer)
        {
            return false;
        }

        Ideo? ideo = ModsConfig.IdeologyActive ? p.Ideo : null;
        if (ideo != s.Ideo)
        {
            return false;
        }
        if (ideo != null)
        {
            List<Precept> precepts = ideo.PreceptsListForReading;
            if (!ReferenceEquals(precepts, s.PreceptsList))
            {
                return false;
            }
            if (preceptVersionRef != null && preceptVersionRef(precepts) != s.PreceptsVer)
            {
                return false;
            }
        }

        bool isMutant = p.IsMutant;
        if ((isMutant ? p.mutant.Def : null) != s.MutantDef)
        {
            return false;
        }
        if ((isMutant && p.mutant.IsPassive) != s.MutantPassive)
        {
            return false;
        }

        return true;
    }
}
