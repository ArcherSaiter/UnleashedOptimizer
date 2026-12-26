using System;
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
}
