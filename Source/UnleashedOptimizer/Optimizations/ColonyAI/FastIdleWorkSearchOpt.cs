using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

/// <summary>
/// Reduces CPU cost of idle pawns repeatedly scanning WorkGivers and idle wait-auto-attack loops:
/// 1. Event-invalidated cooldown after JobGiver_Work.TryIssueJobPackage returns NoJob (emergency=false only),
///    with 0-tick instant wakeups on new designations, blueprints, bills, unforbidden/spawned haulables,
///    or changes to work priorities, timetable, area restriction, or draft status.
///    Preserves fall-through to Do Something For Idle (DSFI) / wandering and steps aside on skipping prefixes.
/// 2. O(1) skip for JobDriver_Wait.CheckForAutoAttack when map has zero fires and no hostile threats.
/// </summary>
internal static class FastIdleWorkSearchOpt
{
    private sealed class MapWorkGen
    {
        public int Gen = 1;
    }

    private sealed class PawnIdleState
    {
        public int LocalPawnWorkGen = 1;
        public int CooldownUntilTick;
        public int ConsecutiveEmpty;
        public Map? LastMap;
        public int LastMapGen;
        public int LastGlobalGen;
        public int LastPawnGen;
        public TimeAssignmentDef? LastTimeAssignment;
        public Area? LastArea;
    }

    private struct WorkScanState
    {
        public bool CheckStore;
        public Pawn? Pawn;
        public Map? Map;
        public int CapturedMapGen;
        public int CapturedGlobalGen;
        public int CapturedPawnGen;
        public TimeAssignmentDef? CapturedTimeAssignment;
        public Area? CapturedArea;
    }

    private static readonly ConditionalWeakTable<Map, MapWorkGen> MapWorkGens = new();
    private static readonly ConditionalWeakTable<Pawn, PawnIdleState> PawnStates = new();

    private static int globalWorkGen = 1;

    private static AccessTools.FieldRef<ListerHaulables, Map>? listerHaulablesMapRef;
    private static AccessTools.FieldRef<Pawn_WorkSettings, Pawn>? workPawnRef;
    private static AccessTools.FieldRef<Pawn_TimetableTracker, Pawn>? timetablePawnRef;
    private static AccessTools.FieldRef<Pawn_PlayerSettings, Pawn>? playerSettingsPawnRef;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastIdleWorkSearch).SubId;

        listerHaulablesMapRef = ReflectionUtil.TryFieldRef<ListerHaulables, Map>("map");
        workPawnRef = ReflectionUtil.TryFieldRef<Pawn_WorkSettings, Pawn>("pawn");
        timetablePawnRef = ReflectionUtil.TryFieldRef<Pawn_TimetableTracker, Pawn>("pawn");
        playerSettingsPawnRef = ReflectionUtil.TryFieldRef<Pawn_PlayerSettings, Pawn>("pawn");

        // Sub-patch A: JobGiver_Work.TryIssueJobPackage cooldown on empty normal work scans
        MethodInfo? mWorkIssue = AccessTools.DeclaredMethod(
            typeof(JobGiver_Work),
            nameof(JobGiver_Work.TryIssueJobPackage),
            new[] { typeof(Pawn), typeof(JobIssueParams) });
        if (mWorkIssue != null)
        {
            var hWork = new Harmony(baseId + ".workcooldown");
            hWork.Patch(
                mWorkIssue,
                prefix: new HarmonyMethod(typeof(FastIdleWorkSearchOpt), nameof(TryIssueJobPackagePrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastIdleWorkSearchOpt), nameof(TryIssueJobPackagePostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastIdleWorkSearch,
                mWorkIssue,
                GuardMode.StepAsideOnLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hWork);
        }

        // Instant wakeup event hooks (lightweight postfixes on work creation & pawn work/schedule mutations)
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(DesignationManager), nameof(DesignationManager.AddDesignation), new[] { typeof(Designation) }), nameof(OnDesignationAdded));

        if (listerHaulablesMapRef != null)
        {
            PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(ListerHaulables), nameof(ListerHaulables.Notify_Spawned), new[] { typeof(Thing) }), nameof(OnListerHaulablesEvent));
            PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(ListerHaulables), nameof(ListerHaulables.Notify_Unforbidden), new[] { typeof(Thing) }), nameof(OnListerHaulablesEvent));
            PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(ListerHaulables), nameof(ListerHaulables.Notify_AddedThing), new[] { typeof(Thing) }), nameof(OnListerHaulablesEvent));
            PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(ListerHaulables), nameof(ListerHaulables.HaulDesignationAdded), new[] { typeof(Thing) }), nameof(OnListerHaulablesEvent));
        }

        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Verse.ListerBuildings), nameof(Verse.ListerBuildings.Add), new[] { typeof(Building) }), nameof(OnBuildingAdded));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(GenConstruct), nameof(GenConstruct.PlaceBlueprintForBuild)), nameof(OnBlueprintPlaced));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(GenConstruct), nameof(GenConstruct.PlaceBlueprintForInstall)), nameof(OnBlueprintPlaced));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(GenConstruct), nameof(GenConstruct.PlaceBlueprintForReinstall)), nameof(OnBlueprintPlaced));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(BillStack), nameof(BillStack.AddBill), new[] { typeof(Bill) }), nameof(OnGlobalWorkEvent));
        PatchPostfix(harmony, AccessTools.PropertySetter(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden)), nameof(OnForbiddenSet));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Zone_Growing), nameof(Zone_Growing.AddCell), new[] { typeof(IntVec3) }), nameof(OnGrowingZoneAddCell));

        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_WorkSettings), nameof(Pawn_WorkSettings.SetPriority), new[] { typeof(WorkTypeDef), typeof(int) }), nameof(OnWorkSettingsChanged));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_WorkSettings), nameof(Pawn_WorkSettings.Notify_UseWorkPrioritiesChanged)), nameof(OnWorkSettingsChanged));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_TimetableTracker), nameof(Pawn_TimetableTracker.SetAssignment), new[] { typeof(int), typeof(TimeAssignmentDef) }), nameof(OnTimetableChanged));
        PatchPostfix(harmony, AccessTools.PropertySetter(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.AreaRestrictionInPawnCurrentMap)), nameof(OnAreaRestrictionChanged));
        PatchPostfix(harmony, AccessTools.PropertySetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted)), nameof(OnDraftedChanged));

        // Sub-patch B: JobDriver_Wait.CheckForAutoAttack skip on peaceful fire-free maps
        MethodInfo? mWaitAuto = AccessTools.DeclaredMethod(typeof(JobDriver_Wait), "CheckForAutoAttack");
        if (mWaitAuto != null)
        {
            var hWait = new Harmony(baseId + ".waitautoattack");
            hWait.Patch(mWaitAuto, prefix: new HarmonyMethod(typeof(FastIdleWorkSearchOpt), nameof(WaitCheckForAutoAttackPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastIdleWorkSearch,
                mWaitAuto,
                GuardMode.StepAsideOnLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hWait);
        }

        GameLifecycleHooks.OnSessionReset += OnGlobalWorkEvent;
    }

    private static void PatchPostfix(Harmony harmony, MethodInfo? target, string handler)
    {
        if (target != null)
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(FastIdleWorkSearchOpt), handler));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BumpGlobal()
    {
        Interlocked.Increment(ref globalWorkGen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BumpMap(Map? map)
    {
        if (map != null && MapWorkGens.TryGetValue(map, out MapWorkGen? wg))
        {
            Interlocked.Increment(ref wg.Gen);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetMapGen(Map map)
    {
        return Volatile.Read(ref MapWorkGens.GetOrCreateValue(map).Gen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BumpPawn(Pawn? pawn)
    {
        if (pawn != null && PawnStates.TryGetValue(pawn, out PawnIdleState? st))
        {
            Interlocked.Increment(ref st.LocalPawnWorkGen);
            Volatile.Write(ref st.CooldownUntilTick, 0);
            Volatile.Write(ref st.ConsecutiveEmpty, 0);
        }
    }

    private static void OnGlobalWorkEvent() => BumpGlobal();

    private static void OnDesignationAdded(DesignationManager __instance) => BumpMap(__instance?.map);

    private static void OnListerHaulablesEvent(ListerHaulables __instance)
    {
        if (__instance != null && listerHaulablesMapRef != null)
        {
            BumpMap(listerHaulablesMapRef(__instance));
        }
    }

    private static void OnBuildingAdded(Building? b)
    {
        Map? m = b?.Map;
        if (m != null)
        {
            BumpMap(m);
        }
    }

    private static void OnBlueprintPlaced(Map? map) => BumpMap(map);

    private static void OnForbiddenSet(CompForbiddable __instance, bool value)
    {
        if (value)
        {
            return;
        }
        Map? m = __instance?.parent?.MapHeld;
        if (m != null)
        {
            BumpMap(m);
        }
        else
        {
            BumpGlobal();
        }
    }

    private static void OnGrowingZoneAddCell(Zone_Growing __instance) => BumpMap(__instance?.Map);

    private static void OnWorkSettingsChanged(Pawn_WorkSettings __instance)
    {
        Pawn? p = __instance != null && workPawnRef != null ? workPawnRef(__instance) : null;
        if (p != null)
        {
            BumpPawn(p);
        }
        else
        {
            BumpGlobal();
        }
    }

    private static void OnTimetableChanged(Pawn_TimetableTracker __instance)
    {
        Pawn? p = __instance != null && timetablePawnRef != null ? timetablePawnRef(__instance) : null;
        if (p != null)
        {
            BumpPawn(p);
        }
        else
        {
            BumpGlobal();
        }
    }

    private static void OnAreaRestrictionChanged(Pawn_PlayerSettings __instance)
    {
        Pawn? p = __instance != null && playerSettingsPawnRef != null ? playerSettingsPawnRef(__instance) : null;
        if (p != null)
        {
            BumpPawn(p);
        }
        else
        {
            BumpGlobal();
        }
    }

    private static void OnDraftedChanged(Pawn_DraftController __instance) => BumpPawn(__instance?.pawn);

    private static bool TryIssueJobPackagePrefix(
        JobGiver_Work __instance,
        Pawn? pawn,
        JobIssueParams jobParams,
        ref ThinkResult __result,
        out WorkScanState __state)
    {
        __state = default;
        if (!CompatManager.IsActive(FeatureId.FastIdleWorkSearch))
        {
            return true;
        }

        try
        {
            int maxCd = UnleashedOptimizerMod.Settings?.IdleWorkSearchCooldownTicks ?? 180;
            if (maxCd <= 0
                || __instance.emergency
                || pawn == null
                || !pawn.Spawned
                || pawn.Drafted
                || (pawn.mindState?.priorityWork?.IsPrioritized ?? false)
                || pawn.carryTracker?.CarriedThing != null)
            {
                return true;
            }

            Map? map = pawn.Map;
            if (map == null || Current.ProgramState != ProgramState.Playing)
            {
                return true;
            }

            if (!jobParams.ignoreQueue && pawn.jobs?.jobQueue != null && pawn.jobs.jobQueue.Count > 0)
            {
                return true;
            }

            PawnIdleState st = PawnStates.GetOrCreateValue(pawn);
            int now = GenTicks.TicksGame;
            int mapGen = GetMapGen(map);
            int globGen = Volatile.Read(ref globalWorkGen);
            int pawnGen = Volatile.Read(ref st.LocalPawnWorkGen);
            TimeAssignmentDef? timeAssign = pawn.timetable?.CurrentAssignment;
            Area? area = pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap;

            if (now < Volatile.Read(ref st.CooldownUntilTick)
                && ReferenceEquals(st.LastMap, map)
                && st.LastMapGen == mapGen
                && st.LastGlobalGen == globGen
                && st.LastPawnGen == pawnGen
                && ReferenceEquals(st.LastTimeAssignment, timeAssign)
                && ReferenceEquals(st.LastArea, area))
            {
                CompatManager.RecordSkip(FeatureId.FastIdleWorkSearch);
                __result = ThinkResult.NoJob;
                return false;
            }

            __state = new WorkScanState
            {
                CheckStore = true,
                Pawn = pawn,
                Map = map,
                CapturedMapGen = mapGen,
                CapturedGlobalGen = globGen,
                CapturedPawnGen = pawnGen,
                CapturedTimeAssignment = timeAssign,
                CapturedArea = area
            };
            return true;
        }
        catch (Exception ex)
        {
            __state = default;
            CompatManager.ReportRuntimeError(FeatureId.FastIdleWorkSearch, ex);
            return true;
        }
    }

    private static void TryIssueJobPackagePostfix(ref ThinkResult __result, WorkScanState __state)
    {
        if (!__state.CheckStore || __state.Pawn == null)
        {
            return;
        }

        try
        {
            PawnIdleState st = PawnStates.GetOrCreateValue(__state.Pawn);
            if (__result.IsValid)
            {
                Volatile.Write(ref st.ConsecutiveEmpty, 0);
                Volatile.Write(ref st.CooldownUntilTick, 0);
                CompatManager.RecordHit(FeatureId.FastIdleWorkSearch);
                return;
            }

            int empty = Math.Min(Volatile.Read(ref st.ConsecutiveEmpty) + 1, 3);
            int baseCd = Math.Clamp(UnleashedOptimizerMod.Settings?.IdleWorkSearchCooldownTicks ?? 180, 30, 600);
            int cd = empty <= 1 ? Math.Max(30, baseCd / 2) : baseCd;

            st.LastMap = __state.Map;
            st.LastMapGen = __state.CapturedMapGen;
            st.LastGlobalGen = __state.CapturedGlobalGen;
            st.LastPawnGen = __state.CapturedPawnGen;
            st.LastTimeAssignment = __state.CapturedTimeAssignment;
            st.LastArea = __state.CapturedArea;
            Volatile.Write(ref st.ConsecutiveEmpty, empty);
            Volatile.Write(ref st.CooldownUntilTick, GenTicks.TicksGame + cd);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdleWorkSearch, ex);
        }
    }

    private static bool WaitCheckForAutoAttackPrefix(JobDriver_Wait __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdleWorkSearch))
        {
            return true;
        }

        try
        {
            Pawn? pawn = __instance.pawn;
            if (pawn == null || !pawn.Spawned || pawn.Drafted || pawn.InMentalState || pawn.IsBurning() || pawn.Faction != Faction.OfPlayer)
            {
                return true;
            }

            Map? map = pawn.Map;
            if (map == null || map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count > 0)
            {
                return true;
            }

            if (PeacefulHostilityRejectOpt.TryIsMapPeacefulFor(map, pawn, out bool peaceful) && peaceful)
            {
                __instance.collideWithPawns = false;
                CompatManager.RecordSkip(FeatureId.FastIdleWorkSearch);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdleWorkSearch, ex);
            return true;
        }
    }
}
