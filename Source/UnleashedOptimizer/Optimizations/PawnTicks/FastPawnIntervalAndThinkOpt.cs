using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class FastPawnIntervalAndThinkOpt
{
    private sealed class IdeoSurrFlags
    {
        public int CacheId = -1;
        public int Epoch = -1;
        public bool CaresTrees;
        public bool CaresSkullspikes;
    }

    private sealed class MapDateSnap
    {
        public int TicksAbs = -1;
        public PlanetTile Tile = PlanetTile.Invalid;
        public int DayTick;
        public float DayPercent;
    }

    private sealed class MapDateHolder
    {
        public MapDateSnap? Current;
    }

    private sealed class VoluntaryLordCache
    {
        public List<Lord>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public bool AnyVoluntary;
    }

    private static readonly ConditionalWeakTable<Ideo, IdeoSurrFlags> IdeoSurrCache = new();
    private static readonly ConditionalWeakTable<Map, MapDateHolder> MapDateCache = new();
    private static readonly ConditionalWeakTable<Map, VoluntaryLordCache> LordCache = new();

    private static AccessTools.FieldRef<Pawn_RopeTracker, LocalTargetInfo>? ropedToRef;
    private static AccessTools.FieldRef<Pawn_RopeTracker, List<Pawn>>? ropeesRef;

    private static AccessTools.FieldRef<AutoUndrafter, Pawn>? undraftPawnRef;

    private static AccessTools.FieldRef<InspirationHandler, Pawn>? inspPawnRef;
    private static AccessTools.FieldRef<InspirationHandler, Inspiration?>? inspCurStateRef;

    private static AccessTools.FieldRef<List<Lord>, int>? lordListVerRef;

    private static int classEpoch = 1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPawnIntervalAndThink).SubId;

        // Sub-patch A: Pawn_RopeTracker.RopingTick (eliminates HasAnyRope -> LINQ Any() every tick on every spawned pawn)
        ropedToRef = ReflectionUtil.TryFieldRef<Pawn_RopeTracker, LocalTargetInfo>("ropedTo")
            ?? throw new InvalidOperationException("Pawn_RopeTracker.ropedTo not found.");
        ropeesRef = ReflectionUtil.TryFieldRef<Pawn_RopeTracker, List<Pawn>>("ropees")
            ?? throw new InvalidOperationException("Pawn_RopeTracker.ropees not found.");

        MethodInfo? mRope = AccessTools.DeclaredMethod(typeof(Pawn_RopeTracker), nameof(Pawn_RopeTracker.RopingTick));
        if (mRope != null)
        {
            var hRope = new Harmony(baseId + ".roping");
            hRope.Patch(mRope, prefix: new HarmonyMethod(typeof(FastPawnIntervalAndThinkOpt), nameof(RopingTickPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnIntervalAndThink, mRope, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hRope);
        }

        // Sub-patch B: AutoUndrafter.AutoUndraftTickInterval
        undraftPawnRef = ReflectionUtil.TryFieldRef<AutoUndrafter, Pawn>("pawn")
            ?? throw new InvalidOperationException("AutoUndrafter.pawn not found.");

        MethodInfo? mUndraft = AccessTools.DeclaredMethod(typeof(AutoUndrafter), nameof(AutoUndrafter.AutoUndraftTickInterval), new[] { typeof(int) });
        if (mUndraft != null)
        {
            var hUndraft = new Harmony(baseId + ".autoundraft");
            hUndraft.Patch(mUndraft, prefix: new HarmonyMethod(typeof(FastPawnIntervalAndThinkOpt), nameof(AutoUndraftPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnIntervalAndThink, mUndraft, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hUndraft);
        }

        // Sub-patch C: Pawn_SurroundingsTracker.SurroundingsTrackerTickInterval
        MethodInfo? mSurr = AccessTools.DeclaredMethod(typeof(Pawn_SurroundingsTracker), nameof(Pawn_SurroundingsTracker.SurroundingsTrackerTickInterval), new[] { typeof(int) });
        if (mSurr != null)
        {
            var hSurr = new Harmony(baseId + ".surroundings");
            hSurr.Patch(mSurr, prefix: new HarmonyMethod(typeof(FastPawnIntervalAndThinkOpt), nameof(SurroundingsPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnIntervalAndThink, mSurr, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hSurr);
        }

        // Sub-patch D: InspirationHandler.InspirationHandlerTickInterval
        inspPawnRef = ReflectionUtil.TryFieldRef<InspirationHandler, Pawn>("pawn")
            ?? throw new InvalidOperationException("InspirationHandler.pawn not found.");
        inspCurStateRef = ReflectionUtil.TryFieldRef<InspirationHandler, Inspiration?>("curState")
            ?? throw new InvalidOperationException("InspirationHandler.curState not found.");

        MethodInfo? mInsp = AccessTools.DeclaredMethod(typeof(InspirationHandler), nameof(InspirationHandler.InspirationHandlerTickInterval), new[] { typeof(int) });
        if (mInsp != null)
        {
            var hInsp = new Harmony(baseId + ".inspiration");
            hInsp.Patch(mInsp, prefix: new HarmonyMethod(typeof(FastPawnIntervalAndThinkOpt), nameof(InspirationPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnIntervalAndThink, mInsp, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hInsp);
        }

        // Sub-patch E: GenLocalDate.DayTick(Thing) & GenLocalDate.DayPercent(Thing) per-Map same-tick cache
        MethodInfo? mDayTick = AccessTools.DeclaredMethod(typeof(GenLocalDate), nameof(GenLocalDate.DayTick), new[] { typeof(Thing) });
        MethodInfo? mDayPct = AccessTools.DeclaredMethod(typeof(GenLocalDate), nameof(GenLocalDate.DayPercent), new[] { typeof(Thing) });
        if (mDayTick != null || mDayPct != null)
        {
            var hDate = new Harmony(baseId + ".localdate");
            if (mDayTick != null)
            {
                hDate.Patch(mDayTick, prefix: new HarmonyMethod(typeof(FastPawnIntervalAndThinkOpt), nameof(DayTickThingPrefix)) { priority = Priority.Normal });
                CompatManager.RegisterGuard(FeatureId.FastPawnIntervalAndThink, mDayTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hDate);
            }
            if (mDayPct != null)
            {
                hDate.Patch(mDayPct, prefix: new HarmonyMethod(typeof(FastPawnIntervalAndThinkOpt), nameof(DayPercentThingPrefix)) { priority = Priority.Normal });
                CompatManager.RegisterGuard(FeatureId.FastPawnIntervalAndThink, mDayPct, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hDate);
            }
        }

        // Sub-patch F: ThinkNode_JoinVoluntarilyJoinableLord.TryIssueJobPackage
        lordListVerRef = ReflectionUtil.TryListVersionRef<Lord>()
            ?? throw new InvalidOperationException("List<Lord>._version not found.");
        MethodInfo? mVolLord = AccessTools.DeclaredMethod(
            typeof(ThinkNode_JoinVoluntarilyJoinableLord),
            nameof(ThinkNode_JoinVoluntarilyJoinableLord.TryIssueJobPackage),
            new[] { typeof(Pawn), typeof(JobIssueParams) });
        if (mVolLord != null)
        {
            var hLord = new Harmony(baseId + ".voluntarylord");
            hLord.Patch(mVolLord, prefix: new HarmonyMethod(typeof(FastPawnIntervalAndThinkOpt), nameof(JoinVoluntaryLordPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastPawnIntervalAndThink, mVolLord, GuardMode.StepAsideOnConflict, subHarmony: hLord);
        }

        CompatManager.OnAuditCompleted += ResetCaches;
        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static void ResetCaches()
    {
        IdeoSurrCache.Clear();
        MapDateCache.Clear();
        LordCache.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static bool RopingTickPrefix(Pawn_RopeTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalAndThink))
        {
            return true;
        }

        if (!ropedToRef!(__instance).IsValid && ropeesRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
            return false;
        }

        CompatManager.RecordHit(FeatureId.FastPawnIntervalAndThink);
        return true;
    }

    private static bool AutoUndraftPrefix(AutoUndrafter __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalAndThink))
        {
            return true;
        }

        if (!undraftPawnRef!(__instance).Drafted)
        {
            CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
            return false;
        }

        CompatManager.RecordHit(FeatureId.FastPawnIntervalAndThink);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IdeoSurrFlags GetIdeoSurrFlags(Ideo ideo)
    {
        int cid = ideo.currentCacheId;
        int ep = Volatile.Read(ref classEpoch);
        IdeoSurrFlags flags = IdeoSurrCache.GetOrCreateValue(ideo);
        if (Volatile.Read(ref flags.CacheId) == cid && Volatile.Read(ref flags.Epoch) == ep)
        {
            return flags;
        }

        HashSet<ThoughtDef>? set = ideo.cachedPossibleSituationalThoughts;
        bool trees = false;
        bool skulls = false;
        if (set != null && set.Count > 0)
        {
            trees = set.Contains(ThoughtDefOf.TreesDesired);
            skulls = set.Contains(ThoughtDefOf.Skullspike_Desired) || set.Contains(ThoughtDefOf.Skullspike_Disapproved);
        }

        flags.CaresTrees = trees;
        flags.CaresSkullspikes = skulls;
        Volatile.Write(ref flags.Epoch, ep);
        Volatile.Write(ref flags.CacheId, cid);
        return flags;
    }

    private static bool SurroundingsPrefix(Pawn_SurroundingsTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalAndThink))
        {
            return true;
        }

        try
        {
            if (!ModsConfig.IdeologyActive)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
                return false;
            }

            Pawn pawn = __instance.pawn;
            Ideo? ideo = pawn.Ideo;
            if (ideo == null)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
                return false;
            }

            IdeoSurrFlags flags = GetIdeoSurrFlags(ideo);
            if (!flags.CaresTrees && !flags.CaresSkullspikes)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
                return false;
            }

            bool dueTree = flags.CaresTrees && pawn.IsHashIntervalTick(2500, delta);
            bool dueSkull = flags.CaresSkullspikes && pawn.IsHashIntervalTick(60, delta);
            if (!dueTree && !dueSkull)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
                return false;
            }

            if (!dueTree && dueSkull)
            {
                if (!pawn.Spawned || !pawn.Awake() || (__instance.skullspikeSightings.Count == 0 && pawn.Map.listerThings.ThingsOfDef(ThingDefOf.Skullspike).Count == 0))
                {
                    CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastPawnIntervalAndThink);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnIntervalAndThink, ex);
            return true;
        }
    }

    private static bool InspirationPrefix(InspirationHandler __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalAndThink))
        {
            return true;
        }

        if (inspCurStateRef!(__instance) == null && !inspPawnRef!(__instance).IsHashIntervalTick(100, delta))
        {
            CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
            return false;
        }

        CompatManager.RecordHit(FeatureId.FastPawnIntervalAndThink);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static MapDateSnap? GetSpawnedMapDateSnap(Thing? thing)
    {
        if (thing == null || !thing.Spawned)
        {
            return null;
        }
        Map? map = thing.Map;
        if (map == null || !map.Tile.Valid)
        {
            return null;
        }

        int ticksAbs = GenTicks.TicksAbs;
        PlanetTile tile = map.Tile;
        MapDateHolder holder = MapDateCache.GetOrCreateValue(map);
        MapDateSnap? snap = Volatile.Read(ref holder.Current);
        if (snap != null && snap.TicksAbs == ticksAbs && snap.Tile == tile)
        {
            return snap;
        }

        float lon = Find.WorldGrid.LongLatOf(tile).x;
        var built = new MapDateSnap
        {
            TicksAbs = ticksAbs,
            Tile = tile,
            DayTick = GenDate.DayTick(ticksAbs, lon),
            DayPercent = GenDate.DayPercent(ticksAbs, lon)
        };
        Volatile.Write(ref holder.Current, built);
        return built;
    }

    private static bool DayTickThingPrefix(Thing thing, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalAndThink))
        {
            return true;
        }

        try
        {
            MapDateSnap? snap = GetSpawnedMapDateSnap(thing);
            if (snap == null)
            {
                return true;
            }
            __result = snap.DayTick;
            CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnIntervalAndThink, ex);
            return true;
        }
    }

    private static bool DayPercentThingPrefix(Thing thing, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalAndThink))
        {
            return true;
        }

        try
        {
            MapDateSnap? snap = GetSpawnedMapDateSnap(thing);
            if (snap == null)
            {
                return true;
            }
            __result = snap.DayPercent;
            CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnIntervalAndThink, ex);
            return true;
        }
    }

    private static bool JoinVoluntaryLordPrefix(Pawn pawn, ref ThinkResult __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalAndThink))
        {
            return true;
        }

        try
        {
            if (pawn == null || !pawn.Spawned || pawn.Map == null || pawn.lord != null)
            {
                return true;
            }

            Map map = pawn.Map;
            List<Lord> lords = map.lordManager.lords;
            int count = lords.Count;
            if (count == 0)
            {
                __result = ThinkResult.NoJob;
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
                return false;
            }

            int ver = lordListVerRef!(lords);
            VoluntaryLordCache cache = LordCache.GetOrCreateValue(map);
            if (!ReferenceEquals(cache.SourceList, lords) || cache.Version != ver || cache.Count != count)
            {
                bool anyVol = false;
                for (int i = 0; i < count; i++)
                {
                    if (lords[i]?.LordJob is LordJob_VoluntarilyJoinable)
                    {
                        anyVol = true;
                        break;
                    }
                }
                cache.AnyVoluntary = anyVol;
                cache.SourceList = lords;
                cache.Version = ver;
                cache.Count = count;
            }

            if (!cache.AnyVoluntary)
            {
                __result = ThinkResult.NoJob;
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalAndThink);
                return false;
            }

            CompatManager.RecordHit(FeatureId.FastPawnIntervalAndThink);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnIntervalAndThink, ex);
            return true;
        }
    }
}
