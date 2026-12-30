using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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
/// Optimizes high-frequency passive ThingComps across buildings and props:
/// 1. CompFireOverlay: skips CompTick once startedGrowingAtTick is armed (torches, campfires, braziers).
/// 2. CompPowerPlantSolar: caches RoofedPowerOutputFactor per map/roof-epoch until RoofGrid.SetRoof mutates the map.
/// 3. CompSchedule: caches Allowed state between daily startTime/endTime transitions with map/tile invalidation.
/// 4. CompHeatPusherPowered: short-circuits unpowered/unfueled/broken/flicked comps before AmbientTemperature queries.
/// 5. CompSpawner: caches CompCanBeDormant and CompPowerTrader refs and skips CheckShouldSpawn until countdown hits 0.
/// 6. CompMaintainable: caches CompCanBeDormant and entity hash offset, preserving live ticksSinceMaintain.
/// </summary>
internal static class FastPassiveThingCompsOpt
{
    private sealed class BoxedEpoch
    {
        public int Value;
    }

    private sealed class SolarRoofCache
    {
        public Map? Map;
        public int Epoch = -1;
        public IntVec3 Pos;
        public Rot4 Rot;
        public float Factor;
    }

    private sealed class ScheduleCache
    {
        public Map? Map;
        public PlanetTile Tile = PlanetTile.Invalid;
        public int LastAbsTick = -1;
        public int NextCheckAbsTick = -1;
        public float StartTime;
        public float EndTime;
        public bool Allowed;
    }

    private sealed class SpawnerCompCache
    {
        public bool Initialized;
        public CompCanBeDormant? Dormant;
        public CompPowerTrader? Power;
    }

    private sealed class MaintainCache
    {
        public bool Initialized;
        public Hive? HiveParent;
        public int HashOffset;
    }

    private sealed class DefCompTickInfo
    {
        public ThingDef Def = null!;
        public int Epoch;
        public int DefCompCount;
        public bool ValidDefFastPath;
        public int[] TickIndices = Array.Empty<int>();
        public int[] IntervalIndices = Array.Empty<int>();
    }

    private sealed class InstanceCompPlan
    {
        public List<ThingComp>? SourceList;
        public int Version;
        public int Count;
        public int Epoch;
        public ThingComp[] ActiveTick = Array.Empty<ThingComp>();
        public ThingComp[] ActiveInterval = Array.Empty<ThingComp>();
    }

    private sealed class InstanceCompHolder
    {
        public InstanceCompPlan? Current;
    }

    // --- CompFireOverlay ---
    private static AccessTools.FieldRef<CompFireOverlayBase, int>? startedGrowingAtTickRef;

    // --- CompPowerPlantSolar + RoofGrid ---
    private static AccessTools.FieldRef<RoofGrid, Map>? roofGridMapRef;
    private static readonly ConditionalWeakTable<Map, BoxedEpoch> MapRoofEpochs = new();
    private static readonly ConditionalWeakTable<CompPowerPlantSolar, SolarRoofCache> SolarCaches = new();

    // --- CompSchedule ---
    private static AccessTools.FieldRef<CompSchedule, bool>? scheduleIntAllowedRef;
    private static readonly ConditionalWeakTable<CompSchedule, ScheduleCache> ScheduleCaches = new();

    // --- CompHeatPusherPowered ---
    private static AccessTools.FieldRef<CompHeatPusherPowered, CompPowerTrader?>? hpPowerRef;
    private static AccessTools.FieldRef<CompHeatPusherPowered, CompRefuelable?>? hpFuelRef;
    private static AccessTools.FieldRef<CompHeatPusherPowered, CompBreakdownable?>? hpBreakdownRef;

    // --- CompSpawner ---
    private static AccessTools.FieldRef<CompSpawner, int>? spawnerTicksRef;
    private static Action<CompSpawner>? spawnerCheckFn;
    private static readonly ConditionalWeakTable<CompSpawner, SpawnerCompCache> SpawnerCaches = new();

    // --- CompMaintainable ---
    private static Action<CompMaintainable>? maintCheckDamageFn;
    private static readonly ConditionalWeakTable<CompMaintainable, MaintainCache> MaintainCaches = new();

    // --- Active-only ThingWithComps.Tick/TickInterval & Idle Building_Door.Tick ---
    private static AccessTools.FieldRef<ThingWithComps, List<ThingComp>?>? twcCompsRef;
    private static AccessTools.FieldRef<List<ThingComp>, int>? compListVerRef;
    private static AccessTools.FieldRef<Building_Door, bool>? doorOpenIntRef;
    private static AccessTools.FieldRef<Building_Door, int>? doorTicksOpenRef;
    private static AccessTools.FieldRef<Building_Door, int>? doorTicksSinceOpenRef;
    private static AccessTools.FieldRef<Building_Door, bool>? doorFreePassageClearedRef;

    private static readonly ConcurrentDictionary<Type, bool> CompOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> CompOverridesIntervalCache = new();
    private static readonly ConditionalWeakTable<ThingWithComps, InstanceCompHolder> InstanceCompCache = new();
    private static readonly object DefInfoLock = new();
    private static DefCompTickInfo?[] defInfoByIndex = Array.Empty<DefCompTickInfo?>();
    private static MethodInfo? mInitComps;
    private static MethodInfo? mTwcTickMethod;
    private static Action<ThingWithComps>? callBaseTwcTick;
    private static volatile bool foreignInitComps;
    private static volatile bool foreignTwcTickNonWpp;
    private static int compClassEpoch = 1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPassiveThingComps).SubId;

        // Sub-patch A: CompFireOverlay
        startedGrowingAtTickRef = ReflectionUtil.TryFieldRef<CompFireOverlayBase, int>("startedGrowingAtTick");
        if (startedGrowingAtTickRef != null)
        {
            var hFire = new Harmony(baseId + ".fireoverlay");
            PatchPrefix(hFire, AccessTools.DeclaredMethod(typeof(CompFireOverlay), nameof(CompFireOverlay.CompTick)), nameof(FireOverlayTickPrefix));
        }

        // Sub-patch B: CompPowerPlantSolar + RoofGrid.SetRoof
        roofGridMapRef = ReflectionUtil.TryFieldRef<RoofGrid, Map>("map");
        MethodInfo? mRoofFactor = AccessTools.DeclaredPropertyGetter(typeof(CompPowerPlantSolar), "RoofedPowerOutputFactor");
        MethodInfo? mSetRoof = AccessTools.DeclaredMethod(typeof(RoofGrid), nameof(RoofGrid.SetRoof), new[] { typeof(IntVec3), typeof(RoofDef) });
        if (roofGridMapRef != null && mRoofFactor != null && mSetRoof != null)
        {
            var hSolar = new Harmony(baseId + ".solar");
            PatchPrefix(hSolar, mRoofFactor, nameof(RoofedPowerOutputFactorPrefix));
            hSolar.Patch(mSetRoof, postfix: new HarmonyMethod(typeof(FastPassiveThingCompsOpt), nameof(SetRoofPostfix)));
            CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, mSetRoof, GuardMode.ObserveCoexist, subHarmony: hSolar);
        }

        // Sub-patch C: CompSchedule
        scheduleIntAllowedRef = ReflectionUtil.TryFieldRef<CompSchedule, bool>("intAllowed");
        if (scheduleIntAllowedRef != null)
        {
            var hSched = new Harmony(baseId + ".schedule");
            PatchPrefix(hSched, AccessTools.DeclaredMethod(typeof(CompSchedule), nameof(CompSchedule.CompTickRare)), nameof(ScheduleTickRarePrefix));
            MethodInfo? mSchedSpawn = AccessTools.DeclaredMethod(typeof(CompSchedule), nameof(CompSchedule.PostSpawnSetup), new[] { typeof(bool) });
            if (mSchedSpawn != null)
            {
                hSched.Patch(mSchedSpawn, postfix: new HarmonyMethod(typeof(FastPassiveThingCompsOpt), nameof(SchedulePostSpawnPostfix)));
            }
        }

        // Sub-patch D: CompHeatPusherPowered
        hpPowerRef = ReflectionUtil.TryFieldRef<CompHeatPusherPowered, CompPowerTrader?>("powerComp");
        hpFuelRef = ReflectionUtil.TryFieldRef<CompHeatPusherPowered, CompRefuelable?>("refuelableComp");
        hpBreakdownRef = ReflectionUtil.TryFieldRef<CompHeatPusherPowered, CompBreakdownable?>("breakdownableComp");
        MethodInfo? mHeatPush = AccessTools.DeclaredPropertyGetter(typeof(CompHeatPusherPowered), nameof(CompHeatPusherPowered.ShouldPushHeatNow));
        if (hpPowerRef != null && hpFuelRef != null && hpBreakdownRef != null && mHeatPush != null)
        {
            var hHeat = new Harmony(baseId + ".heatpusher");
            PatchPrefix(hHeat, mHeatPush, nameof(HeatPusherShouldPushPrefix));
        }

        // Sub-patch E: CompSpawner
        spawnerTicksRef = ReflectionUtil.TryFieldRef<CompSpawner, int>("ticksUntilSpawn");
        MethodInfo? mCheckSpawn = AccessTools.DeclaredMethod(typeof(CompSpawner), "CheckShouldSpawn");
        if (mCheckSpawn != null)
        {
            spawnerCheckFn = (Action<CompSpawner>)Delegate.CreateDelegate(typeof(Action<CompSpawner>), mCheckSpawn);
        }
        if (spawnerTicksRef != null && spawnerCheckFn != null)
        {
            var hSpawner = new Harmony(baseId + ".spawner");
            PatchPrefix(hSpawner, AccessTools.DeclaredMethod(typeof(CompSpawner), nameof(CompSpawner.CompTick)), nameof(SpawnerTickPrefix));
            MethodInfo? mSpSpawn = AccessTools.DeclaredMethod(typeof(CompSpawner), nameof(CompSpawner.PostSpawnSetup), new[] { typeof(bool) });
            if (mSpSpawn != null)
            {
                hSpawner.Patch(mSpSpawn, postfix: new HarmonyMethod(typeof(FastPassiveThingCompsOpt), nameof(SpawnerPostSpawnPostfix)));
            }
        }

        // Sub-patch F: CompMaintainable
        MethodInfo? mTakeDmg = AccessTools.DeclaredMethod(typeof(CompMaintainable), "CheckTakeDamage");
        if (mTakeDmg != null)
        {
            maintCheckDamageFn = (Action<CompMaintainable>)Delegate.CreateDelegate(typeof(Action<CompMaintainable>), mTakeDmg);
            var hMaint = new Harmony(baseId + ".maintainable");
            PatchPrefix(hMaint, AccessTools.DeclaredMethod(typeof(CompMaintainable), nameof(CompMaintainable.CompTick)), nameof(MaintainableTickPrefix));
        }

        // Sub-patches G, H, I: Active-only ThingWithComps.Tick/TickInterval & closed idle Building_Door.Tick
        twcCompsRef = ReflectionUtil.TryFieldRef<ThingWithComps, List<ThingComp>?>("comps");
        compListVerRef = ReflectionUtil.TryListVersionRef<ThingComp>();
        mInitComps = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps));
        MethodInfo? mTwcTick = AccessTools.DeclaredMethod(typeof(ThingWithComps), "Tick", Type.EmptyTypes);
        mTwcTickMethod = mTwcTick;
        MethodInfo? mTwcInt = AccessTools.DeclaredMethod(typeof(ThingWithComps), "TickInterval", new[] { typeof(int) });
        MethodInfo? mCompTick = AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.CompTick), Type.EmptyTypes);
        MethodInfo? mCompInt = AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.CompTickInterval), new[] { typeof(int) });

        if (mTwcTick != null)
        {
            var dmTwc = new DynamicMethod("UO_DoorBaseTwcTick", typeof(void), new[] { typeof(ThingWithComps) }, typeof(ThingWithComps), skipVisibility: true);
            ILGenerator ilTwc = dmTwc.GetILGenerator();
            ilTwc.Emit(OpCodes.Ldarg_0);
            ilTwc.Emit(OpCodes.Call, mTwcTick);
            ilTwc.Emit(OpCodes.Ret);
            callBaseTwcTick = (Action<ThingWithComps>)dmTwc.CreateDelegate(typeof(Action<ThingWithComps>));
        }

        bool compsDispatchReady = twcCompsRef != null && compListVerRef != null;
        if (compsDispatchReady && mTwcTick != null)
        {
            var hCompTick = new Harmony(baseId + ".comptick");
            hCompTick.Patch(mTwcTick, prefix: new HarmonyMethod(typeof(FastPassiveThingCompsOpt), nameof(ThingWithCompsTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPassiveThingComps,
                mTwcTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hCompTick);
            CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, mCompTick, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hCompTick);
            CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, mInitComps, GuardMode.ObserveCoexist, subHarmony: hCompTick);
        }

        if (compsDispatchReady && mTwcInt != null)
        {
            var hCompInt = new Harmony(baseId + ".compinterval");
            hCompInt.Patch(mTwcInt, prefix: new HarmonyMethod(typeof(FastPassiveThingCompsOpt), nameof(ThingWithCompsTickIntervalPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPassiveThingComps,
                mTwcInt,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hCompInt);
            CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, mCompInt, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hCompInt);
            CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, mInitComps, GuardMode.ObserveCoexist, subHarmony: hCompInt);
        }

        doorOpenIntRef = ReflectionUtil.TryFieldRef<Building_Door, bool>("openInt");
        doorTicksOpenRef = ReflectionUtil.TryFieldRef<Building_Door, int>("ticksOpen");
        doorTicksSinceOpenRef = ReflectionUtil.TryFieldRef<Building_Door, int>("ticksSinceOpen");
        doorFreePassageClearedRef = ReflectionUtil.TryFieldRef<Building_Door, bool>("freePassageWhenClearedReachabilityCache");
        MethodInfo? mDoorTick = AccessTools.DeclaredMethod(typeof(Building_Door), "Tick", Type.EmptyTypes);
        MethodInfo? mDoorFreePassage = AccessTools.PropertyGetter(typeof(Building_Door), nameof(Building_Door.FreePassage));

        if (compsDispatchReady
            && doorOpenIntRef != null
            && doorTicksOpenRef != null
            && doorTicksSinceOpenRef != null
            && doorFreePassageClearedRef != null
            && mDoorTick != null
            && callBaseTwcTick != null)
        {
            var hDoor = new Harmony(baseId + ".idledoor");
            hDoor.Patch(mDoorTick, prefix: new HarmonyMethod(typeof(FastPassiveThingCompsOpt), nameof(IdleDoorTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPassiveThingComps,
                mDoorTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hDoor);
            CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, mDoorFreePassage, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hDoor);
            CompatManager.RegisterGuard(
                FeatureId.FastPassiveThingComps,
                mTwcTick,
                GuardMode.ObserveCoexist,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hDoor);
            CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, mCompTick, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hDoor);
        }

        ResetCompClassification();
        CompatManager.OnAuditCompleted += ResetCompClassification;
        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static void PatchPrefix(Harmony subHarmony, MethodInfo? target, string prefixName)
    {
        if (target == null) return;
        subHarmony.Patch(target, prefix: new HarmonyMethod(typeof(FastPassiveThingCompsOpt), prefixName));
        CompatManager.RegisterGuard(FeatureId.FastPassiveThingComps, target, GuardMode.StepAsideOnConflict, subHarmony: subHarmony);
    }

    private static void ResetCaches()
    {
        MapRoofEpochs.Clear();
        SolarCaches.Clear();
        ScheduleCaches.Clear();
        SpawnerCaches.Clear();
        MaintainCaches.Clear();
        ResetCompClassification();
    }

    private static void ResetCompClassification()
    {
        foreignInitComps = ReflectionUtil.HasForeignPatch(mInitComps);
        foreignTwcTickNonWpp = ReflectionUtil.HasForeignPatch(mTwcTickMethod, ReflectionUtil.WppOwnerPrefix);
        CompOverridesTickCache.Clear();
        CompOverridesIntervalCache.Clear();
        lock (DefInfoLock)
        {
            defInfoByIndex = Array.Empty<DefCompTickInfo?>();
        }
        Interlocked.Increment(ref compClassEpoch);
    }

    // --- Sub-patch A: CompFireOverlay ---

    private static bool FireOverlayTickPrefix(CompFireOverlay __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps)) return true;

        if (startedGrowingAtTickRef!(__instance) >= 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
        return true;
    }

    // --- Sub-patch B: CompPowerPlantSolar ---

    private static void SetRoofPostfix(RoofGrid __instance)
    {
        Map? map = roofGridMapRef!(__instance);
        if (map != null && MapRoofEpochs.TryGetValue(map, out BoxedEpoch? box))
        {
            Interlocked.Increment(ref box.Value);
        }
    }

    private static bool RoofedPowerOutputFactorPrefix(CompPowerPlantSolar __instance, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps)) return true;

        ThingWithComps parent = __instance.parent;
        if (parent == null || !parent.Spawned || parent.Map == null) return true;

        Map map = parent.Map;
        BoxedEpoch box = MapRoofEpochs.GetOrCreateValue(map);
        int epoch = Volatile.Read(ref box.Value);

        SolarRoofCache cache = SolarCaches.GetOrCreateValue(__instance);
        IntVec3 pos = parent.Position;
        Rot4 rot = parent.Rotation;
        if (ReferenceEquals(cache.Map, map) && cache.Epoch == epoch && cache.Pos == pos && cache.Rot == rot)
        {
            __result = cache.Factor;
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        int total = 0;
        int roofed = 0;
        RoofGrid roofGrid = map.roofGrid;
        CellRect rect = parent.OccupiedRect();
        for (int z = rect.minZ; z <= rect.maxZ; z++)
        {
            for (int x = rect.minX; x <= rect.maxX; x++)
            {
                total++;
                if (roofGrid.Roofed(x, z))
                {
                    roofed++;
                }
            }
        }

        float factor = total > 0 ? (float)(total - roofed) / total : 1f;
        cache.Map = map;
        cache.Epoch = epoch;
        cache.Pos = pos;
        cache.Rot = rot;
        cache.Factor = factor;

        __result = factor;
        CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
        return false;
    }

    // --- Sub-patch C: CompSchedule ---

    private static void SchedulePostSpawnPostfix(CompSchedule __instance)
    {
        if (ScheduleCaches.TryGetValue(__instance, out ScheduleCache? cache))
        {
            cache.NextCheckAbsTick = -1;
        }
    }

    private static bool ScheduleTickRarePrefix(CompSchedule __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps)) return true;

        ThingWithComps parent = __instance.parent;
        if (parent == null || !parent.Spawned || parent.Map == null) return true;

        Map map = parent.Map;
        PlanetTile tile = map.Tile;
        int ticksAbs = GenTicks.TicksAbs;
        CompProperties_Schedule props = __instance.Props;

        ScheduleCache cache = ScheduleCaches.GetOrCreateValue(__instance);
        if (ReferenceEquals(cache.Map, map)
            && cache.Tile == tile
            && cache.StartTime == props.startTime
            && cache.EndTime == props.endTime
            && ticksAbs >= cache.LastAbsTick
            && ticksAbs < cache.NextCheckAbsTick)
        {
            if (scheduleIntAllowedRef!(__instance) != cache.Allowed)
            {
                __instance.Allowed = cache.Allowed;
            }
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        float dayPct = GenLocalDate.DayPercent(parent);
        bool allowed = props.startTime <= props.endTime
            ? dayPct > props.startTime && dayPct < props.endTime
            : dayPct < props.endTime || dayPct > props.startTime;
        __instance.Allowed = allowed;

        float dStart = props.startTime > dayPct ? props.startTime - dayPct : (1f - dayPct) + props.startTime;
        float dEnd = props.endTime > dayPct ? props.endTime - dayPct : (1f - dayPct) + props.endTime;
        float minFrac = dStart < dEnd ? dStart : dEnd;
        int ticksUntilEdge = Mathf.FloorToInt(minFrac * 60000f);

        cache.Map = map;
        cache.Tile = tile;
        cache.StartTime = props.startTime;
        cache.EndTime = props.endTime;
        cache.Allowed = allowed;
        cache.LastAbsTick = ticksAbs;
        cache.NextCheckAbsTick = ticksUntilEdge > 600 ? ticksAbs + (ticksUntilEdge - 500) : ticksAbs + 1;

        CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
        return false;
    }

    // --- Sub-patch D: CompHeatPusherPowered ---

    private static bool HeatPusherShouldPushPrefix(CompHeatPusherPowered __instance, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps)) return true;

        if (!__instance.enabled)
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        ThingWithComps parent = __instance.parent;
        if (parent == null || !parent.SpawnedOrAnyParentSpawned)
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        CompPowerTrader? power = hpPowerRef!(__instance);
        if (power != null && !power.PowerOn)
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        CompRefuelable? fuel = hpFuelRef!(__instance);
        if (fuel != null && !fuel.HasFuel)
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        CompBreakdownable? breakdown = hpBreakdownRef!(__instance);
        if (breakdown != null && breakdown.BrokenDown)
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        if (!FlickUtility.WantsToBeOn(parent))
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        CompProperties_HeatPusher props = __instance.Props;
        float temp = parent.AmbientTemperature;
        __result = temp < props.heatPushMaxTemperature && temp > props.heatPushMinTemperature;
        CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
        return false;
    }

    // --- Sub-patch E: CompSpawner ---

    private static void SpawnerPostSpawnPostfix(CompSpawner __instance)
    {
        if (SpawnerCaches.TryGetValue(__instance, out SpawnerCompCache? cache))
        {
            cache.Initialized = false;
        }
    }

    private static bool SpawnerTickPrefix(CompSpawner __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps)) return true;

        ThingWithComps parent = __instance.parent;
        if (parent == null || !parent.Spawned)
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        SpawnerCompCache cache = SpawnerCaches.GetOrCreateValue(__instance);
        if (!cache.Initialized)
        {
            cache.Dormant = parent.GetComp<CompCanBeDormant>();
            cache.Power = parent.GetComp<CompPowerTrader>();
            cache.Initialized = true;
        }

        if (cache.Dormant != null)
        {
            if (!cache.Dormant.Awake)
            {
                CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
                return false;
            }
        }
        else if (parent.Position.Fogged(parent.Map))
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        if (__instance.PropsSpawner.requiresPower && (cache.Power == null || !cache.Power.PowerOn))
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        ref int ticksUntilSpawn = ref spawnerTicksRef!(__instance);
        ticksUntilSpawn--;
        if (ticksUntilSpawn <= 0)
        {
            spawnerCheckFn!(__instance);
            CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
        }
        else
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
        }
        return false;
    }

    // --- Sub-patch F: CompMaintainable ---

    private static bool MaintainableTickPrefix(CompMaintainable __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps)) return true;

        ThingWithComps parent = __instance.parent;
        if (parent == null) return true;

        MaintainCache cache = MaintainCaches.GetOrCreateValue(__instance);
        if (!cache.Initialized)
        {
            cache.HiveParent = parent as Hive;
            cache.HashOffset = parent.HashOffset();
            cache.Initialized = true;
        }

        if (cache.HiveParent != null && !cache.HiveParent.CompDormant.Awake)
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return false;
        }

        __instance.ticksSinceMaintain++;
        if ((GenTicks.TicksGame + cache.HashOffset) % 250 == 0)
        {
            maintCheckDamageFn!(__instance);
            CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
        }
        else
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
        }
        return false;
    }

    // --- Sub-patches G, H, I: Active-only ThingWithComps & Idle Building_Door ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompOverridesTick(Type t)
    {
        return CompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(ThingComp.CompTick), Type.EmptyTypes);
            return m != null && (m.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompOverridesInterval(Type t)
    {
        return CompOverridesIntervalCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(ThingComp.CompTickInterval), new[] { typeof(int) });
            return m != null && (m.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static DefCompTickInfo? GetOrBuildDefInfo(ThingDef def, int ep)
    {
        int idx = def.index;
        DefCompTickInfo?[] arr = Volatile.Read(ref defInfoByIndex);
        if ((uint)idx < (uint)arr.Length)
        {
            DefCompTickInfo? cached = arr[idx];
            if (cached != null && ReferenceEquals(cached.Def, def) && cached.Epoch == ep)
            {
                return cached;
            }
        }

        lock (DefInfoLock)
        {
            arr = defInfoByIndex;
            if ((uint)idx < (uint)arr.Length)
            {
                DefCompTickInfo? cached = arr[idx];
                if (cached != null && ReferenceEquals(cached.Def, def) && cached.Epoch == ep)
                {
                    return cached;
                }
            }

            List<CompProperties>? compProps = def.comps;
            int defCompCount = compProps?.Count ?? 0;
            bool validFast = true;
            List<int>? tickIdx = null;
            List<int>? intIdx = null;

            if (compProps != null)
            {
                for (int i = 0; i < defCompCount; i++)
                {
                    Type? ct = compProps[i]?.compClass;
                    if (ct == null || !typeof(ThingComp).IsAssignableFrom(ct))
                    {
                        validFast = false;
                        break;
                    }
                    if (CompOverridesTick(ct))
                    {
                        (tickIdx ??= new List<int>(4)).Add(i);
                    }
                    if (CompOverridesInterval(ct))
                    {
                        (intIdx ??= new List<int>(4)).Add(i);
                    }
                }
            }

            var info = new DefCompTickInfo
            {
                Def = def,
                Epoch = ep,
                DefCompCount = defCompCount,
                ValidDefFastPath = validFast,
                TickIndices = tickIdx != null ? tickIdx.ToArray() : Array.Empty<int>(),
                IntervalIndices = intIdx != null ? intIdx.ToArray() : Array.Empty<int>()
            };

            if ((uint)idx >= (uint)arr.Length)
            {
                int newLen = Math.Max(idx + 1, Math.Max(256, arr.Length * 2));
                var resized = new DefCompTickInfo?[newLen];
                Array.Copy(arr, resized, arr.Length);
                resized[idx] = info;
                Volatile.Write(ref defInfoByIndex, resized);
            }
            else
            {
                Volatile.Write(ref arr[idx], info);
            }

            return info;
        }
    }

    private static InstanceCompPlan GetOrBuildInstancePlan(ThingWithComps twc, List<ThingComp> comps, int ver, int count, int ep)
    {
        InstanceCompHolder holder = InstanceCompCache.GetOrCreateValue(twc);
        InstanceCompPlan? existing = Volatile.Read(ref holder.Current);
        if (existing != null
            && ReferenceEquals(existing.SourceList, comps)
            && existing.Version == ver
            && existing.Count == count
            && existing.Epoch == ep)
        {
            return existing;
        }

        List<ThingComp>? activeTick = null;
        List<ThingComp>? activeInt = null;
        for (int i = 0; i < count; i++)
        {
            ThingComp? c = comps[i];
            if (c == null)
            {
                continue;
            }
            Type ct = c.GetType();
            if (CompOverridesTick(ct))
            {
                (activeTick ??= new List<ThingComp>(4)).Add(c);
            }
            if (CompOverridesInterval(ct))
            {
                (activeInt ??= new List<ThingComp>(4)).Add(c);
            }
        }

        var plan = new InstanceCompPlan
        {
            SourceList = comps,
            Version = ver,
            Count = count,
            Epoch = ep,
            ActiveTick = activeTick != null ? activeTick.ToArray() : Array.Empty<ThingComp>(),
            ActiveInterval = activeInt != null ? activeInt.ToArray() : Array.Empty<ThingComp>()
        };
        Volatile.Write(ref holder.Current, plan);
        return plan;
    }

    private static void RunActiveCompsTick(ThingWithComps twc)
    {
        List<ThingComp>? comps = twcCompsRef!(twc);
        if (comps == null || comps.Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return;
        }

        int count = comps.Count;
        int ver = compListVerRef!(comps);
        int ep = Volatile.Read(ref compClassEpoch);

        ThingDef? def = twc.def;
        if (!foreignInitComps && def != null && def.index != ushort.MaxValue)
        {
            DefCompTickInfo? info = GetOrBuildDefInfo(def, ep);
            if (info != null && info.ValidDefFastPath && count == info.DefCompCount && ver == info.DefCompCount)
            {
                int[] idxArr = info.TickIndices;
                if (idxArr.Length == 0)
                {
                    CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
                    return;
                }

                for (int i = 0; i < idxArr.Length; i++)
                {
                    int ci = idxArr[i];
                    if ((uint)ci < (uint)comps.Count)
                    {
                        comps[ci].CompTick();
                    }
                }
                CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
                return;
            }
        }

        InstanceCompPlan plan = GetOrBuildInstancePlan(twc, comps, ver, count, ep);
        ThingComp[] active = plan.ActiveTick;
        if (active.Length == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return;
        }

        for (int i = 0; i < active.Length; i++)
        {
            active[i].CompTick();
        }
        CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
    }

    private static void RunActiveCompsInterval(ThingWithComps twc, int delta)
    {
        List<ThingComp>? comps = twcCompsRef!(twc);
        if (comps == null || comps.Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return;
        }

        int count = comps.Count;
        int ver = compListVerRef!(comps);
        int ep = Volatile.Read(ref compClassEpoch);

        ThingDef? def = twc.def;
        if (!foreignInitComps && def != null && def.index != ushort.MaxValue)
        {
            DefCompTickInfo? info = GetOrBuildDefInfo(def, ep);
            if (info != null && info.ValidDefFastPath && count == info.DefCompCount && ver == info.DefCompCount)
            {
                int[] idxArr = info.IntervalIndices;
                if (idxArr.Length == 0)
                {
                    CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
                    return;
                }

                for (int i = 0; i < idxArr.Length; i++)
                {
                    int ci = idxArr[i];
                    if ((uint)ci < (uint)comps.Count)
                    {
                        comps[ci].CompTickInterval(delta);
                    }
                }
                CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
                return;
            }
        }

        InstanceCompPlan plan = GetOrBuildInstancePlan(twc, comps, ver, count, ep);
        ThingComp[] active = plan.ActiveInterval;
        if (active.Length == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            return;
        }

        for (int i = 0; i < active.Length; i++)
        {
            active[i].CompTickInterval(delta);
        }
        CompatManager.RecordHit(FeatureId.FastPassiveThingComps);
    }

    private static bool ThingWithCompsTickPrefix(ThingWithComps __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps))
        {
            return true;
        }

        try
        {
            if (foreignTwcTickNonWpp)
            {
                return true;
            }

            RunActiveCompsTick(__instance);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPassiveThingComps, ex);
            return true;
        }
    }

    private static bool ThingWithCompsTickIntervalPrefix(ThingWithComps __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps))
        {
            return true;
        }

        try
        {
            RunActiveCompsInterval(__instance, delta);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPassiveThingComps, ex);
            return true;
        }
    }

    private static bool IdleDoorTickPrefix(Building_Door __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPassiveThingComps))
        {
            return true;
        }

        try
        {
            if (__instance.GetType() != typeof(Building_Door)
                || doorOpenIntRef!(__instance)
                || doorTicksSinceOpenRef!(__instance) != 0
                || doorFreePassageClearedRef!(__instance))
            {
                return true;
            }

            int eqInterval = __instance.def?.building?.doorTempEqualizeIntervalClosed ?? 0;
            if (eqInterval <= 0 || __instance.IsHashIntervalTick(eqInterval))
            {
                return true;
            }

            ref int ticksOpen = ref doorTicksOpenRef!(__instance);
            if (ticksOpen != 0)
            {
                ticksOpen = 0;
            }

            if (foreignTwcTickNonWpp)
            {
                callBaseTwcTick!(__instance);
                CompatManager.RecordSkip(FeatureId.FastPassiveThingComps);
            }
            else
            {
                RunActiveCompsTick(__instance);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPassiveThingComps, ex);
            return true;
        }
    }
}
