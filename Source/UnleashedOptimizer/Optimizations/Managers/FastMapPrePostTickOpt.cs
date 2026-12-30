using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace UnleashedOptimizer.Optimizations.Managers;

/// <summary>
/// Eliminates empty-collection, off-cadence, and settled work across MapPreTick, MapPostTick,
/// idle PowerNets (when WpppPower is not active), and peaceful idle Building_TurretGuns.
/// </summary>
internal static class FastMapPrePostTickOpt
{
    private sealed class TempUpdateState
    {
        public bool SkippedDirtyWhileHidden;
    }

    private sealed class PowerNetCache
    {
        public int PowerCompCount = -1;
        public CompPowerTrader? LastComp;
        public CompBreakdownable?[] BreakdownComps = Array.Empty<CompBreakdownable?>();
        public int NextWantCheckTick = -1;
        public bool AnyWantPowerOn = true;
    }

    // MapPostTick refs
    private static Func<TempTerrainManager, int>? tempQueueCountFn;
    private static AccessTools.FieldRef<PollutionGrid, bool>? pollDirtyRef;
    private static AccessTools.FieldRef<PollutionGrid, Map>? pollMapRef;
    private static AccessTools.FieldRef<PollutionGrid, List<IntVec3>>? pollCellsThisTickRef;
    private static Func<EffecterMaintainer, int>? effMaintCountFn;
    private static AccessTools.FieldRef<VoluntarilyJoinableLordsStarter, Map>? volLordsMapRef;
    private static AccessTools.FieldRef<WaterBodyTracker, Map>? waterMapRef;
    private static AccessTools.FieldRef<WaterBodyTracker, List<WaterBody>?>? waterBodiesRef;

    // MapPreTick refs
    private static AccessTools.FieldRef<AutoBuildRoofAreaSetter, List<Room>>? autoRoofQueueRef;
    private static AccessTools.FieldRef<MapTemperature, Map>? mapTempMapRef;
    private static readonly ConditionalWeakTable<MapTemperature, TempUpdateState> TempStates = new();

    // PowerNet refs
    private static readonly ConditionalWeakTable<PowerNet, PowerNetCache> PowerCaches = new();
    private static int powerMutationGen = 1;
    private static int cachedPowerMutationGen = 1;

    // Turret refs
    private static Action<Building_Turret>? callBaseTurretTick;
    private static AccessTools.FieldRef<Building_Turret, LocalTargetInfo>? turretForcedTargetRef;
    private static AccessTools.FieldRef<Building_TurretGun, LocalTargetInfo>? turretCurTargetRef;
    private static AccessTools.FieldRef<Building_TurretGun, int>? turretWarmupRef;
    private static AccessTools.FieldRef<Building_TurretGun, int>? turretCooldownRef;
    private static AccessTools.FieldRef<Building_TurretGun, Effecter?>? turretEffRef;
    private static AccessTools.FieldRef<Building_TurretGun, CompMannable?>? turretMannableRef;
    private static AccessTools.FieldRef<Building_TurretGun, bool>? turretHoldFireRef;
    private static AccessTools.FieldRef<Building_TurretGun, bool>? turretBurstActivatedRef;
    private static AccessTools.FieldRef<Building_TurretGun, CompInteractable?>? turretInteractableRef;
    private static Func<Building_TurretGun, bool>? turretCanExtractFn;
    private static Func<Building_TurretGun, bool>? turretIsStunnedFn;
    private static AccessTools.FieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? verbEffectersRef;
    private static AccessTools.FieldRef<VerbTracker, List<Verb>?>? trackerVerbsRef;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastMapPrePostTick).SubId;

        // 1. TempTerrainManager.Tick
        FieldInfo? fTerrainQueue = AccessTools.Field(typeof(TempTerrainManager), "terrainToRemove");
        MethodInfo? mTempTerrainTick = AccessTools.DeclaredMethod(typeof(TempTerrainManager), nameof(TempTerrainManager.Tick));
        if (fTerrainQueue != null && mTempTerrainTick != null)
        {
            PropertyInfo? pCount = fTerrainQueue.FieldType.GetProperty("Count");
            if (pCount != null)
            {
                ParameterExpression pMgr = Expression.Parameter(typeof(TempTerrainManager), "m");
                tempQueueCountFn = Expression.Lambda<Func<TempTerrainManager, int>>(
                    Expression.Property(Expression.Field(pMgr, fTerrainQueue), pCount), pMgr).Compile();

                var hTt = new Harmony(baseId + ".tempterrain");
                hTt.Patch(mTempTerrainTick, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(TempTerrainTickPrefix)) { priority = Priority.Low });
                CompatManager.RegisterGuard(
                    FeatureId.FastMapPrePostTick,
                    mTempTerrainTick,
                    GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hTt);
            }
        }

        // 2. PollutionGrid.PollutionTick
        pollDirtyRef = ReflectionUtil.TryFieldRef<PollutionGrid, bool>("dirty");
        pollMapRef = ReflectionUtil.TryFieldRef<PollutionGrid, Map>("map");
        pollCellsThisTickRef = ReflectionUtil.TryFieldRef<PollutionGrid, List<IntVec3>>("pollutedCellsThisTick");
        MethodInfo? mPollTick = AccessTools.DeclaredMethod(typeof(PollutionGrid), nameof(PollutionGrid.PollutionTick));
        if (pollDirtyRef != null && pollMapRef != null && pollCellsThisTickRef != null && mPollTick != null)
        {
            var hPoll = new Harmony(baseId + ".pollution");
            hPoll.Patch(mPollTick, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(PollutionTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastMapPrePostTick,
                mPollTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hPoll);
        }

        // 3. LordManager.LordManagerTick
        MethodInfo? mLordMgr = AccessTools.DeclaredMethod(typeof(LordManager), nameof(LordManager.LordManagerTick));
        if (mLordMgr != null)
        {
            var hLm = new Harmony(baseId + ".lordmgr");
            hLm.Patch(mLordMgr, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(LordManagerTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastMapPrePostTick,
                mLordMgr,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hLm);
        }

        // 4. EffecterMaintainer.EffecterMaintainerTick
        FieldInfo? fEffList = AccessTools.Field(typeof(EffecterMaintainer), "maintainedEffecters");
        MethodInfo? mEffMaint = AccessTools.DeclaredMethod(typeof(EffecterMaintainer), nameof(EffecterMaintainer.EffecterMaintainerTick));
        if (fEffList != null && mEffMaint != null)
        {
            PropertyInfo? pCount = fEffList.FieldType.GetProperty("Count");
            if (pCount != null)
            {
                ParameterExpression pEm = Expression.Parameter(typeof(EffecterMaintainer), "e");
                effMaintCountFn = Expression.Lambda<Func<EffecterMaintainer, int>>(
                    Expression.Property(Expression.Field(pEm, fEffList), pCount), pEm).Compile();
                var hEm = new Harmony(baseId + ".effmaint");
                hEm.Patch(mEffMaint, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(EffecterMaintainerTickPrefix)) { priority = Priority.VeryLow });
                CompatManager.RegisterGuard(
                    FeatureId.FastMapPrePostTick,
                    mEffMaint,
                    GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hEm);
            }
        }

        // 7. VoluntarilyJoinableLordsStarter.VoluntarilyJoinableLordsStarterTick
        volLordsMapRef = ReflectionUtil.TryFieldRef<VoluntarilyJoinableLordsStarter, Map>("map");
        MethodInfo? mVolTick = AccessTools.DeclaredMethod(typeof(VoluntarilyJoinableLordsStarter), nameof(VoluntarilyJoinableLordsStarter.VoluntarilyJoinableLordsStarterTick));
        if (volLordsMapRef != null && mVolTick != null)
        {
            var hVol = new Harmony(baseId + ".vollord");
            hVol.Patch(mVolTick, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(VoluntarilyJoinableLordsPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastMapPrePostTick, mVolTick, GuardMode.StepAsideOnConflict, subHarmony: hVol);
        }

        // 8. WaterBodyTracker.Tick
        waterMapRef = ReflectionUtil.TryFieldRef<WaterBodyTracker, Map>("map");
        waterBodiesRef = ReflectionUtil.TryFieldRef<WaterBodyTracker, List<WaterBody>?>("bodies");
        MethodInfo? mWaterTick = AccessTools.DeclaredMethod(typeof(WaterBodyTracker), nameof(WaterBodyTracker.Tick));
        if (waterMapRef != null && waterBodiesRef != null && mWaterTick != null)
        {
            var hWat = new Harmony(baseId + ".waterbody");
            hWat.Patch(mWaterTick, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(WaterBodyTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastMapPrePostTick, mWaterTick, GuardMode.StepAsideOnConflict, subHarmony: hWat);
        }

        // 7. MapPreTick sub-managers
        autoRoofQueueRef = ReflectionUtil.TryFieldRef<AutoBuildRoofAreaSetter, List<Room>>("queuedGenerateRooms");
        mapTempMapRef = ReflectionUtil.TryFieldRef<MapTemperature, Map>("map");

        var hPre = new Harmony(baseId + ".mappretick");
        MethodInfo? mAutoRoof = AccessTools.DeclaredMethod(typeof(AutoBuildRoofAreaSetter), nameof(AutoBuildRoofAreaSetter.AutoBuildRoofAreaSetterTick_First));
        if (autoRoofQueueRef != null && mAutoRoof != null)
        {
            hPre.Patch(mAutoRoof, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(AutoBuildRoofTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastMapPrePostTick, mAutoRoof, GuardMode.StepAsideOnConflict, subHarmony: hPre);
        }

        MethodInfo? mMapTempTick = AccessTools.DeclaredMethod(typeof(MapTemperature), nameof(MapTemperature.MapTemperatureTick));
        MethodInfo? mMapTempUpdate = AccessTools.DeclaredMethod(typeof(MapTemperature), nameof(MapTemperature.TemperatureUpdate));
        if (mapTempMapRef != null && mMapTempTick != null && mMapTempUpdate != null)
        {
            var hTemp = new Harmony(baseId + ".maptemp");
            hTemp.Patch(mMapTempTick, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(MapTemperatureTickPrefix)));
            hTemp.Patch(mMapTempUpdate, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(MapTemperatureUpdatePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastMapPrePostTick, mMapTempTick, GuardMode.StepAsideOnConflict, subHarmony: hTemp);
            CompatManager.RegisterGuard(FeatureId.FastMapPrePostTick, mMapTempUpdate, GuardMode.StepAsideOnConflict, subHarmony: hTemp);
        }

        // 8. PowerNet.PowerNetTick (intentionally steps aside if WpppPower or another mod patches PowerNetTick;
        //    invalidation postfixes are bound to hPower so they also unpatch cleanly on step-aside)
        MethodInfo? mPowerTick = AccessTools.DeclaredMethod(typeof(PowerNet), nameof(PowerNet.PowerNetTick));
        if (mPowerTick != null)
        {
            var hPower = new Harmony(baseId + ".powernet");
            hPower.Patch(mPowerTick, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(PowerNetTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastMapPrePostTick, mPowerTick, GuardMode.StepAsideOnConflict, subHarmony: hPower);

            MethodInfo? mSetPowerOn = AccessTools.PropertySetter(typeof(CompPowerTrader), nameof(CompPowerTrader.PowerOn));
            MethodInfo? mDoFlick = AccessTools.DeclaredMethod(typeof(CompFlickable), "DoFlick");
            MethodInfo? mDoBreak = AccessTools.DeclaredMethod(typeof(CompBreakdownable), nameof(CompBreakdownable.DoBreakdown));
            if (mSetPowerOn != null) hPower.Patch(mSetPowerOn, postfix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(OnPowerMutated)));
            if (mDoFlick != null) hPower.Patch(mDoFlick, postfix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(OnPowerMutated)));
            if (mDoBreak != null) hPower.Patch(mDoBreak, postfix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(OnPowerMutated)));
        }

        // 9. Building_TurretGun.Tick peaceful idle fast-path
        MethodInfo? mBaseTurretTick = AccessTools.DeclaredMethod(typeof(Building_Turret), "Tick", Type.EmptyTypes);
        MethodInfo? mTurretGunTick = AccessTools.DeclaredMethod(typeof(Building_TurretGun), "Tick", Type.EmptyTypes);
        turretForcedTargetRef = ReflectionUtil.TryFieldRef<Building_Turret, LocalTargetInfo>("forcedTarget");
        turretCurTargetRef = ReflectionUtil.TryFieldRef<Building_TurretGun, LocalTargetInfo>("currentTargetInt");
        turretWarmupRef = ReflectionUtil.TryFieldRef<Building_TurretGun, int>("burstWarmupTicksLeft");
        turretCooldownRef = ReflectionUtil.TryFieldRef<Building_TurretGun, int>("burstCooldownTicksLeft");
        turretEffRef = ReflectionUtil.TryFieldRef<Building_TurretGun, Effecter?>("progressBarEffecter");
        turretMannableRef = ReflectionUtil.TryFieldRef<Building_TurretGun, CompMannable?>("mannableComp");
        turretHoldFireRef = ReflectionUtil.TryFieldRef<Building_TurretGun, bool>("holdFire");
        turretBurstActivatedRef = ReflectionUtil.TryFieldRef<Building_TurretGun, bool>("burstActivated");
        turretInteractableRef = ReflectionUtil.TryFieldRef<Building_TurretGun, CompInteractable?>("interactableComp");
        MethodInfo? mCanExtract = AccessTools.PropertyGetter(typeof(Building_TurretGun), "CanExtractShell");
        MethodInfo? mIsStunned = AccessTools.PropertyGetter(typeof(Building_Turret), "IsStunned");
        verbEffectersRef = ReflectionUtil.TryFieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters");
        trackerVerbsRef = ReflectionUtil.TryFieldRef<VerbTracker, List<Verb>?>("verbs");

        if (mBaseTurretTick != null
            && mTurretGunTick != null
            && turretForcedTargetRef != null
            && turretCurTargetRef != null
            && turretWarmupRef != null
            && turretCooldownRef != null
            && turretEffRef != null
            && turretMannableRef != null
            && turretHoldFireRef != null
            && turretBurstActivatedRef != null
            && mCanExtract != null
            && mIsStunned != null
            && verbEffectersRef != null
            && trackerVerbsRef != null)
        {
            var dmTurret = new DynamicMethod("UO_BaseTurretTick", typeof(void), new[] { typeof(Building_Turret) }, typeof(Building_Turret), skipVisibility: true);
            ILGenerator ilTur = dmTurret.GetILGenerator();
            ilTur.Emit(OpCodes.Ldarg_0);
            ilTur.Emit(OpCodes.Call, mBaseTurretTick);
            ilTur.Emit(OpCodes.Ret);
            callBaseTurretTick = (Action<Building_Turret>)dmTurret.CreateDelegate(typeof(Action<Building_Turret>));

            turretCanExtractFn = (Func<Building_TurretGun, bool>)mCanExtract.CreateDelegate(typeof(Func<Building_TurretGun, bool>));
            turretIsStunnedFn = (Func<Building_TurretGun, bool>)mIsStunned.CreateDelegate(typeof(Func<Building_TurretGun, bool>));

            var hTurret = new Harmony(baseId + ".turret");
            hTurret.Patch(mTurretGunTick, prefix: new HarmonyMethod(typeof(FastMapPrePostTickOpt), nameof(TurretGunTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastMapPrePostTick,
                mTurretGunTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hTurret);
            CompatManager.RegisterGuard(FeatureId.FastMapPrePostTick, mBaseTurretTick, GuardMode.ObserveCoexist, subHarmony: hTurret);
        }

        GameLifecycleHooks.OnSessionReset += () =>
        {
            TempStates.Clear();
            PowerCaches.Clear();
            System.Threading.Interlocked.Increment(ref powerMutationGen);
        };
    }

    private static bool TempTerrainTickPrefix(TempTerrainManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        if (!ModsConfig.OdysseyActive && tempQueueCountFn!(__instance) == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static bool PollutionTickPrefix(PollutionGrid __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        if (!pollDirtyRef!(__instance)
            && pollCellsThisTickRef!(__instance).Count == 0
            && (__instance.TotalPollution == 0 || !pollMapRef!(__instance).IsHashIntervalTick(200)))
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static bool LordManagerTickPrefix(LordManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        if (__instance.lords.Count == 0 && __instance.stencilDrawers.Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static bool EffecterMaintainerTickPrefix(EffecterMaintainer __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        if (effMaintCountFn!(__instance) == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static bool VoluntarilyJoinableLordsPrefix(VoluntarilyJoinableLordsStarter __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        if (GenTicks.TicksGame % 5000 != 0 || !volLordsMapRef!(__instance).IsPlayerHome)
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static bool WaterBodyTickPrefix(WaterBodyTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        List<WaterBody>? bodies = waterBodiesRef!(__instance);
        if (!ModsConfig.OdysseyActive || bodies == null || bodies.Count == 0 || !waterMapRef!(__instance).IsHashIntervalTick(2500))
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static bool AutoBuildRoofTickPrefix(AutoBuildRoofAreaSetter __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        if (autoRoofQueueRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static bool MapTemperatureTickPrefix(MapTemperature __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return true;
        int ticks = Find.TickManager.TicksGame;
        bool eqTick = ticks % 120 == 7 || DebugSettings.fastEcology;
        bool dirtyTick = ticks % 60 == 0;
        if (!eqTick && !dirtyTick)
        {
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        if (!eqTick && dirtyTick && !Find.PlaySettings.showTemperatureOverlay)
        {
            TempStates.GetOrCreateValue(__instance).SkippedDirtyWhileHidden = true;
            CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
            return false;
        }
        return true;
    }

    private static void MapTemperatureUpdatePrefix(MapTemperature __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick)) return;
        if (Find.PlaySettings.showTemperatureOverlay
            && TempStates.TryGetValue(__instance, out TempUpdateState? st)
            && st.SkippedDirtyWhileHidden)
        {
            st.SkippedDirtyWhileHidden = false;
            __instance.Drawer.SetDirty();
        }
    }

    private static void OnPowerMutated()
    {
        System.Threading.Interlocked.Increment(ref powerMutationGen);
    }

    private static bool PowerNetTickPrefix(PowerNet __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick) || DebugSettings.unlimitedPower)
        {
            return true;
        }

        try
        {
            Map? map = __instance.Map;
            if (map == null || map.gameConditionManager.ElectricityDisabled(map))
            {
                return true;
            }

            List<CompPowerTrader> powerComps = __instance.powerComps;
            int pCount = powerComps.Count;
            List<CompPowerBattery> batComps = __instance.batteryComps;
            int bCount = batComps.Count;

            float gain = 0f;
            for (int i = 0; i < pCount; i++)
            {
                CompPowerTrader c = powerComps[i];
                if (c.PowerOn)
                {
                    gain += c.EnergyOutputPerTick;
                }
            }

            if (gain < -1E-07f)
            {
                return true;
            }

            int mGen = System.Threading.Volatile.Read(ref powerMutationGen);
            if (mGen != cachedPowerMutationGen)
            {
                cachedPowerMutationGen = mGen;
                PowerCaches.Clear();
            }

            PowerNetCache cache = PowerCaches.GetOrCreateValue(__instance);
            CompPowerTrader? last = pCount > 0 ? powerComps[pCount - 1] : null;
            int now = GenTicks.TicksGame;

            if (cache.PowerCompCount == pCount && ReferenceEquals(cache.LastComp, last) && now < cache.NextWantCheckTick)
            {
                if (!cache.AnyWantPowerOn)
                {
                    if (bCount == 0)
                    {
                        CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
                        return false;
                    }

                    bool allFull = true;
                    for (int i = 0; i < bCount; i++)
                    {
                        if (batComps[i].AmountCanAccept > 0f)
                        {
                            allFull = false;
                            break;
                        }
                    }
                    if (allFull)
                    {
                        CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
                        return false;
                    }
                }
                return true;
            }

            // Refresh PowerNetCache want-power state cleanly
            bool anyWant = false;
            for (int i = 0; i < pCount; i++)
            {
                CompPowerTrader c = powerComps[i];
                if (!c.PowerOn && FlickUtility.WantsToBeOn(c.parent) && !c.parent.IsBrokenDown())
                {
                    anyWant = true;
                    break;
                }
            }
            cache.PowerCompCount = pCount;
            cache.LastComp = last;
            cache.AnyWantPowerOn = anyWant;
            cache.NextWantCheckTick = now + 30;

            if (!anyWant)
            {
                if (bCount == 0)
                {
                    CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
                    return false;
                }

                bool allFull = true;
                for (int i = 0; i < bCount; i++)
                {
                    if (batComps[i].AmountCanAccept > 0f)
                    {
                        allFull = false;
                        break;
                    }
                }
                if (allFull)
                {
                    CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastMapPrePostTick, ex);
            return true;
        }
    }

    private static bool TurretGunTickPrefix(Building_TurretGun __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMapPrePostTick))
        {
            return true;
        }

        if (__instance.GetType() != typeof(Building_TurretGun))
        {
            return true;
        }

        try
        {
            if (turretWarmupRef!(__instance) > 0
                || turretCooldownRef!(__instance) > 0
                || turretForcedTargetRef!(__instance).IsValid
                || turretCurTargetRef!(__instance).IsValid
                || turretEffRef!(__instance) != null
                || turretHoldFireRef!(__instance)
                || turretBurstActivatedRef!(__instance)
                || turretMannableRef!(__instance) != null
                || (turretInteractableRef != null && turretInteractableRef(__instance) != null)
                || turretCanExtractFn!(__instance)
                || __instance.Faction != Faction.OfPlayer)
            {
                return true;
            }

            if (!__instance.Spawned)
            {
                return true;
            }

            bool activeReady = __instance.Active && !turretIsStunnedFn!(__instance);
            if (!activeReady)
            {
                callBaseTurretTick!(__instance);
                CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
                return false;
            }

            Map map = __instance.Map;
            if (map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer).Count == 0)
            {
                // Peaceful map: skip idle verbTracker scan (unless bursting/effecting) and skip 15-tick TryStartShootSomething!
                CompEquippable? gunEq = __instance.GunCompEq;
                if (gunEq?.verbTracker is { } vt)
                {
                    List<Verb>? verbs = trackerVerbsRef!(vt);
                    if (verbs != null)
                    {
                        for (int i = 0; i < verbs.Count; i++)
                        {
                            Verb v = verbs[i];
                            if (v.state == VerbState.Bursting || verbEffectersRef!(v).Count > 0)
                            {
                                return true;
                            }
                        }
                    }
                }

                callBaseTurretTick!(__instance);
                __instance.Top.TurretTopTick();
                CompatManager.RecordSkip(FeatureId.FastMapPrePostTick);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastMapPrePostTick, ex);
            return true;
        }
    }
}
