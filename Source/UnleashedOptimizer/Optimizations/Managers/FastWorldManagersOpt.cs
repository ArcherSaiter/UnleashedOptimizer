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
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

/// <summary>
/// Eliminates redundant per-tick work inside World.WorldTick():
/// A. Ideo.IdeoTick: version-validated active-only Precept.Tick() dispatch.
/// B. WorldComponent_LocationGenerator.WorldComponentTick: next-due-tick fast skip &amp; O(worldObjects) count instead of LINQ over all planet tiles.
/// C. FactionManager.FactionManagerTick: off-cadence guard for GoodwillSituationManager, proximity check, and idle factions.
/// D. WorldPathGrid.WorldPathGridTick: skips until TicksAbs crosses into a new day or layer count changes.
/// E. TileTemperaturesComp.WorldComponentTick: tracks earliest tickCachesNeedReset instead of scanning usedSlots every tick.
/// F. TilePollutionComp.WorldComponentTick: 60-tick batching of background pollution sweep while preserving exact 60,000-tick reduction.
/// G. WorldDebugDrawer.WorldDebugDrawerTick: O(1) skip when debugTiles and debugLines are empty.
/// </summary>
internal static class FastWorldManagersOpt
{
    private sealed class IdeoTickPlan
    {
        public List<Precept>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public int Epoch = -1;
        public Precept[] Active = Array.Empty<Precept>();
    }

    private sealed class LocGenState
    {
        public PlanetLayer[]? Layers;
        public int[] HashOffsets = Array.Empty<int>();
        public int[] NextDueTicks = Array.Empty<int>();
        public int MinNextDueTick = int.MinValue;
        public int LastLayerCount = -1;
    }

    private sealed class PathGridState
    {
        public bool Dirty = true;
        public int LastAbsTick;
        public int NextDayAbsTick;
        public int LastLayerCount = -1;
    }

    private sealed class TileTempState
    {
        public bool Dirty = true;
        public int MinNextResetTick = int.MinValue;
    }

    // --- Sub-patch A: Ideo.IdeoTick ---
    private static readonly ConditionalWeakTable<Ideo, IdeoTickPlan> IdeoPlans = new();
    private static readonly ConcurrentDictionary<Type, bool> PreceptOverridesTick = new();
    private static AccessTools.FieldRef<Ideo, List<Precept>>? ideoPreceptsRef;
    private static AccessTools.FieldRef<List<Precept>, int>? preceptListVerRef;
    private static AccessTools.FieldRef<Ideo, int>? ideoBelieverCountRef;
    private static int classEpoch = 1;

    // --- Sub-patch B: WorldComponent_LocationGenerator ---
    private static readonly ConditionalWeakTable<WorldComponent_LocationGenerator, LocGenState> LocGenStates = new();
    private static readonly HashSet<int> TmpLocationTileIds = new(64);
    private static AccessTools.FieldRef<WorldComponent_LocationGenerator, int>? locGenTargetRef;
    private static Action<WorldComponent_LocationGenerator, PlanetLayer>? locGenGenerateFn;
    private static MethodInfo? mAnyGenLocAt;
    private static volatile bool foreignAnyGenLoc;

    // --- Sub-patch C: FactionManager.FactionManagerTick ---
    private static AccessTools.FieldRef<FactionManager, List<Faction>>? fmAllFactionsRef;
    private static AccessTools.FieldRef<FactionManager, List<Faction>>? fmToRemoveRef;
    private static AccessTools.FieldRef<Faction, List<PredatorThreat>>? factionPredatorsRef;
    private static AccessTools.FieldRef<KidnappedPawnsTracker, List<Pawn>>? kidnappedPawnsRef;
    private static Func<Faction, bool>? factionShouldHaveLeaderFn;
    private static Action<FactionManager, Faction>? fmRemoveFn;

    // --- Sub-patch D: WorldPathGrid.WorldPathGridTick ---
    private static readonly ConditionalWeakTable<WorldPathGrid, PathGridState> PathGridStates = new();
    private static AccessTools.FieldRef<WorldPathGrid, Dictionary<PlanetLayer, int>>? pathGridRecalcDayRef;

    // --- Sub-patch E: TileTemperaturesComp.WorldComponentTick ---
    private static readonly ConditionalWeakTable<TileTemperaturesComp, TileTempState> TileTempStates = new();
    private static AccessTools.FieldRef<TileTemperaturesComp, Dictionary<PlanetLayerDef, List<int>>>? tileTempUsedSlotsRef;
    private static Func<TileTemperaturesComp, IDictionary?>? getTileTempCacheFn;
    private static Func<object, int>? getTileDataResetTickFn;

    // --- Sub-patch F: TilePollutionComp.WorldComponentTick ---
    private static AccessTools.FieldRef<TilePollutionComp, int>? pollCycleIdxRef;
    private static AccessTools.FieldRef<TilePollutionComp, float>? pollTotalRef;
    private static AccessTools.FieldRef<TilePollutionComp, float>? pollCurrentRef;
    private static Action<TilePollutionComp>? pollDoReduceFn;

    // --- Sub-patch G: WorldDebugDrawer.WorldDebugDrawerTick ---
    private static Func<WorldDebugDrawer, int>? getDebugTilesCountFn;
    private static Func<WorldDebugDrawer, int>? getDebugLinesCountFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastWorldManagers).SubId;

        // Sub-patch A: Ideo.IdeoTick
        ideoPreceptsRef = ReflectionUtil.TryFieldRef<Ideo, List<Precept>>("precepts")
            ?? throw new InvalidOperationException("Ideo.precepts not found.");
        preceptListVerRef = ReflectionUtil.TryListVersionRef<Precept>()
            ?? throw new InvalidOperationException("List<Precept>._version not found.");
        ideoBelieverCountRef = ReflectionUtil.TryFieldRef<Ideo, int>("colonistBelieverCountCached")
            ?? throw new InvalidOperationException("Ideo.colonistBelieverCountCached not found.");

        MethodInfo? mIdeoTick = AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.IdeoTick));
        if (mIdeoTick != null)
        {
            var hIdeo = new Harmony(baseId + ".ideotick");
            hIdeo.Patch(mIdeoTick, prefix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(IdeoTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mIdeoTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hIdeo);
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                AccessTools.DeclaredMethod(typeof(Precept), nameof(Precept.Tick)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hIdeo);
        }

        // Sub-patch B: WorldComponent_LocationGenerator.WorldComponentTick
        locGenTargetRef = ReflectionUtil.TryFieldRef<WorldComponent_LocationGenerator, int>("worldLocationsTarget");
        MethodInfo? mGenUntil = AccessTools.DeclaredMethod(typeof(WorldComponent_LocationGenerator), "GenerateUntilTarget", new[] { typeof(PlanetLayer) });
        MethodInfo? mLocGenTick = AccessTools.DeclaredMethod(typeof(WorldComponent_LocationGenerator), nameof(WorldComponent_LocationGenerator.WorldComponentTick));
        mAnyGenLocAt = AccessTools.DeclaredMethod(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.AnyGeneratedWorldLocationAt), new[] { typeof(PlanetTile) });

        if (locGenTargetRef != null && mGenUntil != null && mLocGenTick != null)
        {
            locGenGenerateFn = (Action<WorldComponent_LocationGenerator, PlanetLayer>)mGenUntil.CreateDelegate(typeof(Action<WorldComponent_LocationGenerator, PlanetLayer>));
            var hLocGen = new Harmony(baseId + ".locgen");
            hLocGen.Patch(mLocGenTick, prefix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(LocationGeneratorTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mLocGenTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hLocGen);
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mAnyGenLocAt,
                GuardMode.ObserveCoexist,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hLocGen);
        }

        // Sub-patch C: FactionManager.FactionManagerTick
        fmAllFactionsRef = ReflectionUtil.TryFieldRef<FactionManager, List<Faction>>("allFactions");
        fmToRemoveRef = ReflectionUtil.TryFieldRef<FactionManager, List<Faction>>("toRemove");
        factionPredatorsRef = ReflectionUtil.TryFieldRef<Faction, List<PredatorThreat>>("predatorThreats");
        kidnappedPawnsRef = ReflectionUtil.TryFieldRef<KidnappedPawnsTracker, List<Pawn>>("kidnappedPawns");
        MethodInfo? mShouldLeader = AccessTools.PropertyGetter(typeof(Faction), "ShouldHaveLeader");
        MethodInfo? mFmRemove = AccessTools.DeclaredMethod(typeof(FactionManager), "Remove", new[] { typeof(Faction) });
        MethodInfo? mFmTick = AccessTools.DeclaredMethod(typeof(FactionManager), nameof(FactionManager.FactionManagerTick));

        if (fmAllFactionsRef != null && fmToRemoveRef != null && factionPredatorsRef != null && kidnappedPawnsRef != null && mShouldLeader != null && mFmRemove != null && mFmTick != null)
        {
            factionShouldHaveLeaderFn = (Func<Faction, bool>)mShouldLeader.CreateDelegate(typeof(Func<Faction, bool>));
            fmRemoveFn = (Action<FactionManager, Faction>)mFmRemove.CreateDelegate(typeof(Action<FactionManager, Faction>));
            var hFm = new Harmony(baseId + ".factionmgr");
            hFm.Patch(mFmTick, prefix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(FactionManagerTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mFmTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hFm);
            CompatManager.RegisterGuard(FeatureId.FastWorldManagers, AccessTools.DeclaredMethod(typeof(Faction), nameof(Faction.FactionTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hFm);
            CompatManager.RegisterGuard(FeatureId.FastWorldManagers, AccessTools.DeclaredMethod(typeof(GoodwillSituationManager), nameof(GoodwillSituationManager.GoodwillManagerTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hFm);
            CompatManager.RegisterGuard(FeatureId.FastWorldManagers, AccessTools.DeclaredMethod(typeof(SettlementProximityGoodwillUtility), nameof(SettlementProximityGoodwillUtility.CheckSettlementProximityGoodwillChange)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hFm);
            CompatManager.RegisterGuard(FeatureId.FastWorldManagers, AccessTools.DeclaredMethod(typeof(KidnappedPawnsTracker), nameof(KidnappedPawnsTracker.KidnappedPawnsTrackerTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hFm);
            CompatManager.RegisterGuard(FeatureId.FastWorldManagers, AccessTools.DeclaredMethod(typeof(Faction), "CheckReachNaturalGoodwill"), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hFm);
        }

        // Sub-patch D: WorldPathGrid.WorldPathGridTick
        pathGridRecalcDayRef = ReflectionUtil.TryFieldRef<WorldPathGrid, Dictionary<PlanetLayer, int>>("layerAllPathCostsRecalculatedDayOfYear");
        MethodInfo? mWpgTick = AccessTools.DeclaredMethod(typeof(WorldPathGrid), nameof(WorldPathGrid.WorldPathGridTick));
        if (pathGridRecalcDayRef != null && mWpgTick != null)
        {
            var hWpg = new Harmony(baseId + ".worldpathgrid");
            hWpg.Patch(mWpgTick,
                prefix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(WorldPathGridTickPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(WorldPathGridTickPostfix)));
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mWpgTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hWpg);

            MethodInfo? mLayerAdded = AccessTools.DeclaredMethod(typeof(WorldPathGrid), "OnPlanetLayerAdded", new[] { typeof(PlanetLayer) });
            MethodInfo? mLayerRemoved = AccessTools.DeclaredMethod(typeof(WorldPathGrid), "OnPlanetLayerRemoved", new[] { typeof(PlanetLayer) });
            MethodInfo? mRecalcLayer = AccessTools.DeclaredMethod(typeof(WorldPathGrid), nameof(WorldPathGrid.RecalculateLayerPerceivedPathCosts), new[] { typeof(PlanetLayer), typeof(int?) });
            if (mLayerAdded != null)
            {
                hWpg.Patch(mLayerAdded, postfix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(MarkPathGridDirtyPostfix)));
                CompatManager.RegisterGuard(FeatureId.FastWorldManagers, mLayerAdded, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWpg);
            }
            if (mLayerRemoved != null)
            {
                hWpg.Patch(mLayerRemoved, postfix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(MarkPathGridDirtyPostfix)));
                CompatManager.RegisterGuard(FeatureId.FastWorldManagers, mLayerRemoved, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWpg);
            }
            if (mRecalcLayer != null)
            {
                hWpg.Patch(mRecalcLayer, postfix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(MarkPathGridDirtyPostfix)));
                CompatManager.RegisterGuard(FeatureId.FastWorldManagers, mRecalcLayer, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWpg);
            }
        }

        // Sub-patch E: TileTemperaturesComp.WorldComponentTick
        tileTempUsedSlotsRef = ReflectionUtil.TryFieldRef<TileTemperaturesComp, Dictionary<PlanetLayerDef, List<int>>>("usedSlots");
        FieldInfo? fTileTempCache = AccessTools.Field(typeof(TileTemperaturesComp), "cache");
        Type? cachedTileDataType = typeof(TileTemperaturesComp).GetNestedType("CachedTileTemperatureData", BindingFlags.NonPublic);
        FieldInfo? fTileResetTick = cachedTileDataType != null ? AccessTools.Field(cachedTileDataType, "tickCachesNeedReset") : null;
        MethodInfo? mTileTempTick = AccessTools.DeclaredMethod(typeof(TileTemperaturesComp), nameof(TileTemperaturesComp.WorldComponentTick));
        MethodInfo? mTileClear = AccessTools.DeclaredMethod(typeof(TileTemperaturesComp), nameof(TileTemperaturesComp.ClearCaches));
        MethodInfo? mTileRetrieve = AccessTools.DeclaredMethod(typeof(TileTemperaturesComp), "RetrieveCachedData", new[] { typeof(PlanetTile) });

        if (tileTempUsedSlotsRef != null && fTileTempCache != null && cachedTileDataType != null && fTileResetTick != null && mTileTempTick != null)
        {
            ParameterExpression pComp = Expression.Parameter(typeof(TileTemperaturesComp), "c");
            getTileTempCacheFn = Expression.Lambda<Func<TileTemperaturesComp, IDictionary?>>(
                Expression.Convert(Expression.Field(pComp, fTileTempCache), typeof(IDictionary)), pComp).Compile();

            ParameterExpression pData = Expression.Parameter(typeof(object), "d");
            getTileDataResetTickFn = Expression.Lambda<Func<object, int>>(
                Expression.Field(Expression.Convert(pData, cachedTileDataType), fTileResetTick), pData).Compile();

            var hTileTemp = new Harmony(baseId + ".tiletemp");
            hTileTemp.Patch(mTileTempTick,
                prefix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(TileTemperaturesTickPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(TileTemperaturesTickPostfix)));
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mTileTempTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hTileTemp);

            if (mTileClear != null)
            {
                hTileTemp.Patch(mTileClear, postfix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(TileTempClearCachesPostfix)));
                CompatManager.RegisterGuard(FeatureId.FastWorldManagers, mTileClear, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hTileTemp);
            }
            if (mTileRetrieve != null)
            {
                hTileTemp.Patch(mTileRetrieve, postfix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(TileTempRetrievePostfix)));
                CompatManager.RegisterGuard(FeatureId.FastWorldManagers, mTileRetrieve, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hTileTemp);
            }
        }

        // Sub-patch F: TilePollutionComp.WorldComponentTick
        pollCycleIdxRef = ReflectionUtil.TryFieldRef<TilePollutionComp, int>("cycleIndex");
        pollTotalRef = ReflectionUtil.TryFieldRef<TilePollutionComp, float>("totalWorldPollution");
        pollCurrentRef = ReflectionUtil.TryFieldRef<TilePollutionComp, float>("currentWorldPollution");
        MethodInfo? mDoPollReduce = AccessTools.DeclaredMethod(typeof(TilePollutionComp), "DoPollutionReduction");
        MethodInfo? mPollTick = AccessTools.DeclaredMethod(typeof(TilePollutionComp), nameof(TilePollutionComp.WorldComponentTick));

        if (pollCycleIdxRef != null && pollTotalRef != null && pollCurrentRef != null && mDoPollReduce != null && mPollTick != null)
        {
            pollDoReduceFn = (Action<TilePollutionComp>)mDoPollReduce.CreateDelegate(typeof(Action<TilePollutionComp>));
            var hPoll = new Harmony(baseId + ".tilepollution");
            hPoll.Patch(mPollTick, prefix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(TilePollutionTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mPollTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hPoll);
            CompatManager.RegisterGuard(
                FeatureId.FastWorldManagers,
                mDoPollReduce,
                GuardMode.ObserveCoexist,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hPoll);
        }

        // Sub-patch G: WorldDebugDrawer.WorldDebugDrawerTick
        FieldInfo? fDebugTiles = AccessTools.Field(typeof(WorldDebugDrawer), "debugTiles");
        FieldInfo? fDebugLines = AccessTools.Field(typeof(WorldDebugDrawer), "debugLines");
        MethodInfo? mWddTick = AccessTools.DeclaredMethod(typeof(WorldDebugDrawer), nameof(WorldDebugDrawer.WorldDebugDrawerTick));

        if (fDebugTiles != null && fDebugLines != null && mWddTick != null)
        {
            PropertyInfo? pTilesCount = fDebugTiles.FieldType.GetProperty("Count");
            PropertyInfo? pLinesCount = fDebugLines.FieldType.GetProperty("Count");
            if (pTilesCount != null && pLinesCount != null)
            {
                ParameterExpression pw = Expression.Parameter(typeof(WorldDebugDrawer), "d");
                getDebugTilesCountFn = Expression.Lambda<Func<WorldDebugDrawer, int>>(
                    Expression.Property(Expression.Field(pw, fDebugTiles), pTilesCount), pw).Compile();
                getDebugLinesCountFn = Expression.Lambda<Func<WorldDebugDrawer, int>>(
                    Expression.Property(Expression.Field(pw, fDebugLines), pLinesCount), pw).Compile();

                var hWdd = new Harmony(baseId + ".debugdrawer");
                hWdd.Patch(mWddTick, prefix: new HarmonyMethod(typeof(FastWorldManagersOpt), nameof(WorldDebugDrawerTickPrefix)) { priority = Priority.Low });
                CompatManager.RegisterGuard(
                    FeatureId.FastWorldManagers,
                    mWddTick,
                    GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hWdd);
            }
        }

        RefreshPolicies();
        CompatManager.OnAuditCompleted += RefreshPolicies;
        GameLifecycleHooks.OnSessionReset += ResetSessionCaches;
    }

    private static void RefreshPolicies()
    {
        foreignAnyGenLoc = ReflectionUtil.HasForeignPatch(mAnyGenLocAt, ReflectionUtil.WppOwnerPrefix);
        PreceptOverridesTick.Clear();
        Interlocked.Increment(ref classEpoch);
        ResetSessionCaches();
    }

    private static void ResetSessionCaches()
    {
        IdeoPlans.Clear();
        LocGenStates.Clear();
        PathGridStates.Clear();
        TileTempStates.Clear();
        TmpLocationTileIds.Clear();
    }

    // --- Sub-patch A: Ideo.IdeoTick ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DoesPreceptTick(Type t)
    {
        return PreceptOverridesTick.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Precept.Tick));
            return m != null && (m.DeclaringType != typeof(Precept) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool IdeoTickPrefix(Ideo __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return true;
        }

        try
        {
            List<Precept> precepts = ideoPreceptsRef!(__instance);
            int count = precepts.Count;
            int ver = preceptListVerRef!(precepts);
            int ep = Volatile.Read(ref classEpoch);

            IdeoTickPlan plan = IdeoPlans.GetOrCreateValue(__instance);
            if (!ReferenceEquals(plan.SourceList, precepts) || plan.Version != ver || plan.Count != count || plan.Epoch != ep)
            {
                List<Precept>? activeList = null;
                for (int i = 0; i < count; i++)
                {
                    Precept p = precepts[i];
                    if (p != null && DoesPreceptTick(p.GetType()))
                    {
                        (activeList ??= new List<Precept>(2)).Add(p);
                    }
                }
                plan.Active = activeList != null ? activeList.ToArray() : Array.Empty<Precept>();
                plan.SourceList = precepts;
                plan.Version = ver;
                plan.Count = count;
                plan.Epoch = ep;
            }

            Precept[] active = plan.Active;
            for (int i = 0; i < active.Length; i++)
            {
                active[i].Tick();
            }

            if (ideoBelieverCountRef!(__instance) == -1)
            {
                __instance.RecacheColonistBelieverCount();
            }

            if (active.Length < count)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
            }
            else
            {
                CompatManager.RecordHit(FeatureId.FastWorldManagers);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
            return true;
        }
    }

    // --- Sub-patch B: WorldComponent_LocationGenerator ---

    private static bool LocationGeneratorTickPrefix(WorldComponent_LocationGenerator __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return true;
        }

        try
        {
            int now = Find.TickManager.TicksGame;
            IReadOnlyDictionary<int, PlanetLayer> layers = Find.WorldGrid.PlanetLayers;
            int layerCount = layers.Count;
            if (layerCount == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
                return false;
            }

            LocGenState state = LocGenStates.GetOrCreateValue(__instance);
            bool layersValid = state.Layers != null && state.LastLayerCount == layerCount;
            if (layersValid && now < state.MinNextDueTick && !foreignAnyGenLoc)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
                return false;
            }

            if (!layersValid)
            {
                var arr = new PlanetLayer[layerCount];
                var offs = new int[layerCount];
                var dues = new int[layerCount];
                int minDue = int.MaxValue;
                int idx = 0;
                foreach (KeyValuePair<int, PlanetLayer> kv in layers)
                {
                    PlanetLayer layer = kv.Value;
                    int hOff = layer.GetHashCode().HashOffset();
                    int due = DormantStaticThingTickOpt.NextHashIntervalTick(hOff, 90000, now);
                    arr[idx] = layer;
                    offs[idx] = hOff;
                    dues[idx] = due;
                    if (due < minDue)
                    {
                        minDue = due;
                    }
                    idx++;
                }
                state.Layers = arr;
                state.HashOffsets = offs;
                state.NextDueTicks = dues;
                state.MinNextDueTick = minDue;
                state.LastLayerCount = layerCount;
            }

            if (now < state.MinNextDueTick)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
                return false;
            }

            if (foreignAnyGenLoc)
            {
                return true;
            }

            int targetBase = locGenTargetRef!(__instance);
            List<WorldObject> allWorldObjects = __instance.world.worldObjects.AllWorldObjects;
            PlanetLayer[] cachedLayers = state.Layers!;
            int[] nextDues = state.NextDueTicks;
            int[] hashOffs = state.HashOffsets;
            int newMinDue = int.MaxValue;

            for (int i = 0; i < cachedLayers.Length; i++)
            {
                if (nextDues[i] <= now)
                {
                    PlanetLayer layer = cachedLayers[i];
                    int target = Mathf.RoundToInt(layer.Def.generatedLocationFactor * (float)targetBase);

                    TmpLocationTileIds.Clear();
                    for (int j = 0; j < allWorldObjects.Count; j++)
                    {
                        WorldObject wo = allWorldObjects[j];
                        if (wo.isGeneratedLocation && ReferenceEquals(wo.Tile.Layer, layer))
                        {
                            TmpLocationTileIds.Add(wo.Tile.tileId);
                        }
                    }

                    int existingCount = TmpLocationTileIds.Count;
                    TmpLocationTileIds.Clear();

                    if (existingCount < target)
                    {
                        locGenGenerateFn!(__instance, layer);
                    }

                    nextDues[i] = DormantStaticThingTickOpt.NextHashIntervalTick(hashOffs[i], 90000, now + 1);
                }

                if (nextDues[i] < newMinDue)
                {
                    newMinDue = nextDues[i];
                }
            }

            state.MinNextDueTick = newMinDue;
            CompatManager.RecordHit(FeatureId.FastWorldManagers);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
            return true;
        }
    }

    // --- Sub-patch C: FactionManager.FactionManagerTick ---

    private static bool FactionManagerTickPrefix(FactionManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return true;
        }

        try
        {
            int ticksGame = Find.TickManager.TicksGame;
            if (ticksGame % 1000 == 0)
            {
                __instance.goodwillSituationManager.GoodwillManagerTick();
            }
            if (ticksGame != 0 && ticksGame % 900000 == 0)
            {
                SettlementProximityGoodwillUtility.CheckSettlementProximityGoodwillChange();
            }

            bool fastGoodwill = CompatManager.IsActive(FeatureId.FastWorldTick);
            List<Faction> allFactions = fmAllFactionsRef!(__instance);
            int factionCount = allFactions.Count;
            bool anyFactionTicked = false;

            for (int i = 0; i < factionCount; i++)
            {
                Faction f = allFactions[i];
                bool goodwillDue = !f.IsPlayer
                    && f.HasGoodwill
                    && !f.def.permanentEnemy
                    && (!fastGoodwill || ((ticksGame + f.loadID) & 63) == 0);

                if (goodwillDue
                    || (f.kidnapped != null && kidnappedPawnsRef!(f.kidnapped).Count > 0)
                    || factionPredatorsRef!(f).Count > 0
                    || (f.IsPlayer && ticksGame % 1000 == 200)
                    || (f.leader == null && factionShouldHaveLeaderFn!(f)))
                {
                    f.FactionTick();
                    anyFactionTicked = true;
                }
            }

            List<Faction> toRemove = fmToRemoveRef!(__instance);
            for (int num = toRemove.Count - 1; num >= 0; num--)
            {
                Faction faction = toRemove[num];
                toRemove.Remove(faction);
                fmRemoveFn!(__instance, faction);
            }

            if (anyFactionTicked)
            {
                CompatManager.RecordHit(FeatureId.FastWorldManagers);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
            return true;
        }
    }

    // --- Sub-patch D: WorldPathGrid.WorldPathGridTick ---

    private static void MarkPathGridDirtyPostfix(WorldPathGrid __instance)
    {
        if (__instance != null && PathGridStates.TryGetValue(__instance, out PathGridState? state))
        {
            state.Dirty = true;
        }
    }

    private static bool WorldPathGridTickPrefix(WorldPathGrid __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return true;
        }

        try
        {
            int ticksAbs = GenTicks.TicksAbs;
            int layerCount = Find.WorldGrid.PlanetLayers.Count;
            PathGridState state = PathGridStates.GetOrCreateValue(__instance);

            if (!state.Dirty
                && ticksAbs >= state.LastAbsTick
                && ticksAbs < state.NextDayAbsTick
                && layerCount == state.LastLayerCount)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
            return true;
        }
    }

    private static void WorldPathGridTickPostfix(WorldPathGrid __instance, bool __runOriginal)
    {
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return;
        }

        try
        {
            int ticksAbs = GenTicks.TicksAbs;
            int day = GenDate.DayOfYear(ticksAbs, 0f);
            IReadOnlyDictionary<int, PlanetLayer> layers = Find.WorldGrid.PlanetLayers;
            Dictionary<PlanetLayer, int> recalcDays = pathGridRecalcDayRef!(__instance);

            bool allMatch = true;
            foreach (KeyValuePair<int, PlanetLayer> kv in layers)
            {
                if (!recalcDays.TryGetValue(kv.Value, out int d) || d != day)
                {
                    allMatch = false;
                    break;
                }
            }

            PathGridState state = PathGridStates.GetOrCreateValue(__instance);
            if (allMatch)
            {
                int rem = ticksAbs % 60000;
                if (rem < 0)
                {
                    rem += 60000;
                }
                state.LastAbsTick = ticksAbs;
                state.NextDayAbsTick = ticksAbs + (60000 - rem);
                state.LastLayerCount = layers.Count;
                state.Dirty = false;
            }
            else
            {
                state.Dirty = true;
            }

            CompatManager.RecordHit(FeatureId.FastWorldManagers);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
        }
    }

    // --- Sub-patch E: TileTemperaturesComp.WorldComponentTick ---

    private static void TileTempClearCachesPostfix(TileTemperaturesComp __instance)
    {
        if (__instance != null)
        {
            TileTempState state = TileTempStates.GetOrCreateValue(__instance);
            state.MinNextResetTick = int.MaxValue;
            state.Dirty = false;
        }
    }

    private static void TileTempRetrievePostfix(TileTemperaturesComp __instance)
    {
        if (__instance != null && Find.TickManager is { } tm)
        {
            TileTempState state = TileTempStates.GetOrCreateValue(__instance);
            int candidate = tm.TicksGame + 60;
            if (candidate < state.MinNextResetTick)
            {
                state.MinNextResetTick = candidate;
            }
        }
    }

    private static bool TileTemperaturesTickPrefix(TileTemperaturesComp __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return true;
        }

        try
        {
            int now = Find.TickManager.TicksGame;
            TileTempState state = TileTempStates.GetOrCreateValue(__instance);
            if (!state.Dirty && now < state.MinNextResetTick && now % 300 != 84)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
            return true;
        }
    }

    private static void TileTemperaturesTickPostfix(TileTemperaturesComp __instance, bool __runOriginal)
    {
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return;
        }

        try
        {
            IDictionary? cacheDict = getTileTempCacheFn!(__instance);
            Dictionary<PlanetLayerDef, List<int>> usedSlots = tileTempUsedSlotsRef!(__instance);
            int minReset = int.MaxValue;

            if (cacheDict != null)
            {
                foreach (KeyValuePair<PlanetLayerDef, List<int>> kv in usedSlots)
                {
                    if (cacheDict[kv.Key] is not object?[] layerArr)
                    {
                        continue;
                    }
                    List<int> slots = kv.Value;
                    for (int i = 0; i < slots.Count; i++)
                    {
                        int slot = slots[i];
                        if ((uint)slot < (uint)layerArr.Length)
                        {
                            object? data = layerArr[slot];
                            if (data != null)
                            {
                                int resetTick = getTileDataResetTickFn!(data);
                                if (resetTick < minReset)
                                {
                                    minReset = resetTick;
                                }
                            }
                        }
                    }
                }
            }

            TileTempState state = TileTempStates.GetOrCreateValue(__instance);
            state.MinNextResetTick = minReset;
            state.Dirty = false;
            CompatManager.RecordHit(FeatureId.FastWorldManagers);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
        }
    }

    // --- Sub-patch F: TilePollutionComp.WorldComponentTick ---

    private static bool TilePollutionTickPrefix(TilePollutionComp __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return true;
        }

        try
        {
            int now = Find.TickManager.TicksGame;
            bool doReduce = now % 60000 == 0;
            if (!doReduce && now % 60 != 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
                return false;
            }

            WorldGrid grid = __instance.world.grid;
            int tilesCount = grid.TilesCount;
            if (tilesCount > 0)
            {
                int perTick = Mathf.CeilToInt(1.6666667E-05f * (float)tilesCount);
                int steps = perTick * 60;
                ref int cycleIndex = ref pollCycleIdxRef!(__instance);
                ref float totalPoll = ref pollTotalRef!(__instance);
                ref float curPoll = ref pollCurrentRef!(__instance);

                for (int i = 0; i < steps; i++)
                {
                    PlanetTile tile = new PlanetTile(cycleIndex);
                    if (!grid.InBounds(tile))
                    {
                        totalPoll = curPoll;
                        cycleIndex = 0;
                        curPoll = 0f;
                        break;
                    }
                    curPoll += grid[tile].pollution;
                    cycleIndex++;
                }
            }

            if (doReduce)
            {
                pollDoReduceFn!(__instance);
                CompatManager.RecordHit(FeatureId.FastWorldManagers);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.FastWorldManagers);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldManagers, ex);
            return true;
        }
    }

    // --- Sub-patch G: WorldDebugDrawer.WorldDebugDrawerTick ---

    private static bool WorldDebugDrawerTickPrefix(WorldDebugDrawer __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldManagers))
        {
            return true;
        }

        if (getDebugTilesCountFn!(__instance) == 0 && getDebugLinesCountFn!(__instance) == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastWorldManagers);
            return false;
        }

        CompatManager.RecordHit(FeatureId.FastWorldManagers);
        return true;
    }
}
