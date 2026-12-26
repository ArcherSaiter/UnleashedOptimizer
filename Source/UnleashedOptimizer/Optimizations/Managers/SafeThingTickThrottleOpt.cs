using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

/// <summary>
/// Safely throttles low-volatility periodic ticks while preserving accuracy on state changes:
/// 1. CompRottable: throttles frozen/zero-rot items per FrozenRottableThrottleFactor and wakes instantly on move.
/// 2. Building_Heater / Building_Cooler / Building_Vent: throttles already-satisfied/equalized climate buildings per ClimateBuildingThrottleFactor.
/// 3. TemporaryThingDrawer: O(1) skips on Tick and Draw when drawables is empty.
/// 4. FireWatcher: fast exit off 426-tick cadence and skips observation scan when zero fires and danger is 0.
/// </summary>
internal static class SafeThingTickThrottleOpt
{
    private sealed class RotThrottleState
    {
        public int CallsToSkip;
        public Map? LastMap;
        public IntVec3 LastPos = IntVec3.Invalid;
    }

    private sealed class ClimateThrottleState
    {
        public int CallsToSkip;
        public float LastTargetTemp;
    }

    // --- CompRottable ---
    private static readonly ConditionalWeakTable<CompRottable, RotThrottleState> RotStates = new();

    // --- Climate buildings ---
    private static readonly ConditionalWeakTable<Building, ClimateThrottleState> ClimateStates = new();
    private static AccessTools.FieldRef<Building_Vent, CompFlickable?>? ventFlickableRef;

    // --- TemporaryThingDrawer ---
    private static AccessTools.FieldRef<TemporaryThingDrawer, List<TemporaryThingDrawable>>? drawablesRef;

    // --- FireWatcher ---
    private static AccessTools.FieldRef<FireWatcher, Map>? fireWatcherMapRef;
    private static AccessTools.FieldRef<FireWatcher, float>? fireDangerRef;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.SafeThingTickThrottle).SubId;

        // Sub-patch A: CompRottable frozen throttling
        var hRot = new Harmony(baseId + ".rottable");
        MethodInfo? mRotRare = AccessTools.DeclaredMethod(typeof(CompRottable), nameof(CompRottable.CompTickRare));
        if (mRotRare != null)
        {
            hRot.Patch(mRotRare,
                prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(RotTickRarePrefix)),
                postfix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(RotTickRarePostfix)));
            CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mRotRare, GuardMode.StepAsideOnConflict, subHarmony: hRot);
        }

        MethodInfo? mRotInt = AccessTools.DeclaredMethod(typeof(CompRottable), nameof(CompRottable.CompTickInterval), new[] { typeof(int) });
        if (mRotInt != null)
        {
            hRot.Patch(mRotInt,
                prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(RotTickIntervalPrefix)),
                postfix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(RotTickIntervalPostfix)));
            CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mRotInt, GuardMode.StepAsideOnConflict, subHarmony: hRot);
        }

        // Sub-patch B: Climate buildings (Heater, Cooler, Vent)
        var hClimate = new Harmony(baseId + ".climate");
        MethodInfo? mHeater = AccessTools.DeclaredMethod(typeof(Building_Heater), nameof(Building_Heater.TickRare));
        if (mHeater != null)
        {
            hClimate.Patch(mHeater,
                prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(HeaterTickRarePrefix)),
                postfix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(HeaterTickRarePostfix)));
            CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mHeater, GuardMode.StepAsideOnConflict, subHarmony: hClimate);
        }

        MethodInfo? mCooler = AccessTools.DeclaredMethod(typeof(Building_Cooler), nameof(Building_Cooler.TickRare));
        if (mCooler != null)
        {
            hClimate.Patch(mCooler,
                prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(CoolerTickRarePrefix)),
                postfix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(CoolerTickRarePostfix)));
            CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mCooler, GuardMode.StepAsideOnConflict, subHarmony: hClimate);
        }

        ventFlickableRef = ReflectionUtil.TryFieldRef<Building_Vent, CompFlickable?>("flickableComp");
        MethodInfo? mVent = AccessTools.DeclaredMethod(typeof(Building_Vent), nameof(Building_Vent.TickRare));
        if (mVent != null)
        {
            hClimate.Patch(mVent,
                prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(VentTickRarePrefix)),
                postfix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(VentTickRarePostfix)));
            CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mVent, GuardMode.StepAsideOnConflict, subHarmony: hClimate);
        }

        // Sub-patch C: TemporaryThingDrawer empty fast skip
        drawablesRef = ReflectionUtil.TryFieldRef<TemporaryThingDrawer, List<TemporaryThingDrawable>>("drawables");
        if (drawablesRef != null)
        {
            var hTempDraw = new Harmony(baseId + ".tempdrawer");
            MethodInfo? mTdTick = AccessTools.DeclaredMethod(typeof(TemporaryThingDrawer), nameof(TemporaryThingDrawer.Tick));
            MethodInfo? mTdDraw = AccessTools.DeclaredMethod(typeof(TemporaryThingDrawer), nameof(TemporaryThingDrawer.Draw));
            if (mTdTick != null)
            {
                hTempDraw.Patch(mTdTick, prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(TempDrawerSkipIfEmptyPrefix)));
                CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mTdTick, GuardMode.StepAsideOnConflict, subHarmony: hTempDraw);
            }
            if (mTdDraw != null)
            {
                hTempDraw.Patch(mTdDraw, prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(TempDrawerSkipIfEmptyPrefix)));
                CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mTdDraw, GuardMode.StepAsideOnConflict, subHarmony: hTempDraw);
            }
        }

        // Sub-patch D: FireWatcher fast exit
        fireWatcherMapRef = ReflectionUtil.TryFieldRef<FireWatcher, Map>("map");
        fireDangerRef = ReflectionUtil.TryFieldRef<FireWatcher, float>("fireDanger");
        if (fireWatcherMapRef != null && fireDangerRef != null)
        {
            var hFire = new Harmony(baseId + ".firewatcher");
            MethodInfo? mFireTick = AccessTools.DeclaredMethod(typeof(FireWatcher), nameof(FireWatcher.FireWatcherTick));
            if (mFireTick != null)
            {
                hFire.Patch(mFireTick, prefix: new HarmonyMethod(typeof(SafeThingTickThrottleOpt), nameof(FireWatcherTickPrefix)));
                CompatManager.RegisterGuard(FeatureId.SafeThingTickThrottle, mFireTick, GuardMode.StepAsideOnConflict, subHarmony: hFire);
            }
        }

        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static void ResetCaches()
    {
        RotStates.Clear();
        ClimateStates.Clear();
    }

    // --- Sub-patch A: CompRottable ---

    private static bool TrySkipFrozenRot(CompRottable instance)
    {
        int factor = UnleashedOptimizerMod.Settings?.FrozenRottableThrottleFactor ?? 4;
        if (factor <= 1) return false;

        ThingWithComps parent = instance.parent;
        if (parent == null || !parent.Spawned || !instance.Active) return false;

        RotThrottleState state = RotStates.GetOrCreateValue(instance);
        Map map = parent.Map;
        IntVec3 pos = parent.Position;

        if (!ReferenceEquals(state.LastMap, map) || state.LastPos != pos)
        {
            state.CallsToSkip = 0;
            return false;
        }

        if (state.CallsToSkip > 0)
        {
            state.CallsToSkip--;
            return true;
        }

        return false;
    }

    private static void ArmFrozenRot(CompRottable instance)
    {
        int factor = UnleashedOptimizerMod.Settings?.FrozenRottableThrottleFactor ?? 4;
        if (factor <= 1) return;

        ThingWithComps parent = instance.parent;
        if (parent == null || !parent.Spawned || !instance.Active) return;

        if (instance.Stage == RotStage.Rotting && instance.PropsRot.rotDestroys) return;

        RotThrottleState state = RotStates.GetOrCreateValue(instance);
        state.LastMap = parent.Map;
        state.LastPos = parent.Position;

        if (GenTemperature.RotRateAtTemperature(parent.AmbientTemperature) <= 0f)
        {
            state.CallsToSkip = factor - 1;
        }
        else
        {
            state.CallsToSkip = 0;
        }
    }

    private static bool RotTickRarePrefix(CompRottable __instance)
    {
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return true;

        if (__instance.disabled || TrySkipFrozenRot(__instance))
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }
        return true;
    }

    private static void RotTickRarePostfix(CompRottable __instance, bool __runOriginal)
    {
        if (!__runOriginal) return;
        if (CompatManager.IsActive(FeatureId.SafeThingTickThrottle))
        {
            ArmFrozenRot(__instance);
            CompatManager.RecordHit(FeatureId.SafeThingTickThrottle);
        }
    }

    private static bool RotTickIntervalPrefix(CompRottable __instance)
    {
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return true;

        if (__instance.disabled || TrySkipFrozenRot(__instance))
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }
        return true;
    }

    private static void RotTickIntervalPostfix(CompRottable __instance, bool __runOriginal)
    {
        if (!__runOriginal) return;
        if (CompatManager.IsActive(FeatureId.SafeThingTickThrottle))
        {
            ArmFrozenRot(__instance);
            CompatManager.RecordHit(FeatureId.SafeThingTickThrottle);
        }
    }

    // --- Sub-patch B: Climate buildings ---

    private static bool HeaterTickRarePrefix(Building_Heater __instance)
    {
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return true;

        if (!__instance.Spawned || __instance.compPowerTrader == null || !__instance.compPowerTrader.PowerOn)
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        int factor = UnleashedOptimizerMod.Settings?.ClimateBuildingThrottleFactor ?? 2;
        if (factor <= 1 || __instance.compTempControl == null) return true;

        ClimateThrottleState state = ClimateStates.GetOrCreateValue(__instance);
        if (state.CallsToSkip > 0
            && !__instance.compTempControl.operatingAtHighPower
            && Mathf.Approximately(state.LastTargetTemp, __instance.compTempControl.TargetTemperature))
        {
            state.CallsToSkip--;
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        state.CallsToSkip = 0;
        return true;
    }

    private static void HeaterTickRarePostfix(Building_Heater __instance, bool __runOriginal)
    {
        if (!__runOriginal) return;
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return;
        int factor = UnleashedOptimizerMod.Settings?.ClimateBuildingThrottleFactor ?? 2;
        if (factor <= 1 || !__instance.Spawned || __instance.compTempControl == null || __instance.compPowerTrader == null || !__instance.compPowerTrader.PowerOn)
        {
            return;
        }

        ClimateThrottleState state = ClimateStates.GetOrCreateValue(__instance);
        if (!__instance.compTempControl.operatingAtHighPower)
        {
            Room? room = __instance.GetRoom();
            float target = __instance.compTempControl.TargetTemperature;
            if (room != null && !room.UsesOutdoorTemperature && room.Temperature >= target + 1.0f)
            {
                state.LastTargetTemp = target;
                state.CallsToSkip = factor - 1;
                CompatManager.RecordHit(FeatureId.SafeThingTickThrottle);
                return;
            }
        }
        state.CallsToSkip = 0;
    }

    private static bool CoolerTickRarePrefix(Building_Cooler __instance)
    {
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return true;

        if (!__instance.Spawned || __instance.compPowerTrader == null || !__instance.compPowerTrader.PowerOn)
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        int factor = UnleashedOptimizerMod.Settings?.ClimateBuildingThrottleFactor ?? 2;
        if (factor <= 1 || __instance.compTempControl == null) return true;

        ClimateThrottleState state = ClimateStates.GetOrCreateValue(__instance);
        if (state.CallsToSkip > 0
            && !__instance.compTempControl.operatingAtHighPower
            && Mathf.Approximately(state.LastTargetTemp, __instance.compTempControl.TargetTemperature))
        {
            state.CallsToSkip--;
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        state.CallsToSkip = 0;
        return true;
    }

    private static void CoolerTickRarePostfix(Building_Cooler __instance, bool __runOriginal)
    {
        if (!__runOriginal) return;
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return;
        int factor = UnleashedOptimizerMod.Settings?.ClimateBuildingThrottleFactor ?? 2;
        if (factor <= 1 || !__instance.Spawned || __instance.compTempControl == null || __instance.compPowerTrader == null || !__instance.compPowerTrader.PowerOn)
        {
            return;
        }

        ClimateThrottleState state = ClimateStates.GetOrCreateValue(__instance);
        if (!__instance.compTempControl.operatingAtHighPower)
        {
            IntVec3 coldCell = __instance.Position + IntVec3.South.RotatedBy(__instance.Rotation);
            Map map = __instance.Map;
            if (coldCell.InBounds(map) && !coldCell.Impassable(map))
            {
                Room? coldRoom = coldCell.GetRoom(map);
                float target = __instance.compTempControl.TargetTemperature;
                if (coldRoom != null && !coldRoom.UsesOutdoorTemperature && coldRoom.Temperature <= target - 1.0f)
                {
                    state.LastTargetTemp = target;
                    state.CallsToSkip = factor - 1;
                    CompatManager.RecordHit(FeatureId.SafeThingTickThrottle);
                    return;
                }
            }
        }
        state.CallsToSkip = 0;
    }

    private static bool VentTickRarePrefix(Building_Vent __instance)
    {
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return true;

        if (!__instance.Spawned)
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        CompFlickable? flick = ventFlickableRef!(__instance);
        bool wantsOn = flick == null || flick.SwitchIsOn;
        if (!wantsOn)
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        int factor = UnleashedOptimizerMod.Settings?.ClimateBuildingThrottleFactor ?? 2;
        if (factor <= 1 || __instance.def.size != IntVec2.One || (__instance.Map.Biome != null && __instance.Map.Biome.inVacuum))
        {
            return true;
        }

        ClimateThrottleState state = ClimateStates.GetOrCreateValue(__instance);
        if (state.CallsToSkip > 0)
        {
            state.CallsToSkip--;
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        return true;
    }

    private static void VentTickRarePostfix(Building_Vent __instance, bool __runOriginal)
    {
        if (!__runOriginal) return;
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return;
        int factor = UnleashedOptimizerMod.Settings?.ClimateBuildingThrottleFactor ?? 2;
        if (factor <= 1 || !__instance.Spawned || __instance.def.size != IntVec2.One) return;

        Map map = __instance.Map;
        if (map.Biome != null && map.Biome.inVacuum) return;

        CompFlickable? flick = ventFlickableRef!(__instance);
        if (flick != null && !flick.SwitchIsOn) return;

        IntVec3 pos = __instance.Position;
        IntVec3 cA = pos + IntVec3.North.RotatedBy(__instance.Rotation);
        IntVec3 cB = pos + IntVec3.South.RotatedBy(__instance.Rotation);
        ClimateThrottleState state = ClimateStates.GetOrCreateValue(__instance);

        if (cA.InBounds(map) && cB.InBounds(map) && !map.gasGrid.AnyGasAt(cA) && !map.gasGrid.AnyGasAt(cB))
        {
            Room? rA = cA.GetRoom(map);
            Room? rB = cB.GetRoom(map);
            if (rA != null && rB != null && Mathf.Abs(rA.Temperature - rB.Temperature) < 0.25f)
            {
                state.CallsToSkip = factor - 1;
                CompatManager.RecordHit(FeatureId.SafeThingTickThrottle);
                return;
            }
        }
        state.CallsToSkip = 0;
    }

    // --- Sub-patch C: TemporaryThingDrawer ---

    private static bool TempDrawerSkipIfEmptyPrefix(TemporaryThingDrawer __instance)
    {
        if (CompatManager.IsActive(FeatureId.SafeThingTickThrottle) && drawablesRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }
        return true;
    }

    // --- Sub-patch D: FireWatcher ---

    private static bool FireWatcherTickPrefix(FireWatcher __instance)
    {
        if (!CompatManager.IsActive(FeatureId.SafeThingTickThrottle)) return true;

        if (Find.TickManager.TicksGame % 426 != 0)
        {
            CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
            return false;
        }

        if (fireDangerRef!(__instance) == 0f)
        {
            Map map = fireWatcherMapRef!(__instance);
            if (map != null && map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.SafeThingTickThrottle);
                return false;
            }
        }

        CompatManager.RecordHit(FeatureId.SafeThingTickThrottle);
        return true;
    }
}
