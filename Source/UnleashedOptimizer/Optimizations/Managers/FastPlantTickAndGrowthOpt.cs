using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

/// <summary>
/// Aggressive, compatibility-guarded plant tick and growth optimizer targeting the ~2x TPS gap on lush/forest maps:
/// 1. Plant.TickLong: configurable multi-tick batching (default 6x) for non-sown vanilla plants with no active CompTickLong comps,
///    resting/mature growth bypass, single Room/temperature/glow query per tick, fast Map tick env snapshot,
///    and optional suppression/view-culling of decorative Mote_Leaf spawns.
/// 2. Plant.CheckMakeLeafless: outdoor temperature fast reject before Room/seeded-random threshold checks.
/// 3. Plant.IngestibleNow: fast growth/def checks and snow/sand TotalDepth zero fast-path.
/// 4. MoteMaker.MakeStaticMote: zero-cost early drop of Mote_Leaf when DisableLeafMotes is enabled.
/// </summary>
internal static class FastPlantTickAndGrowthOpt
{
    private const string WowgagPrefix = ReflectionUtil.WppOwnerPrefix;

    private sealed class PlantDefMeta
    {
        public float MinGrowthTemp;
        public float MaxGrowthTemp;
        public float MaxPossibleLeaflessTemp;
        public float InvGrowTicks;
        public float HarvestMinGrowth;
        public float GrowMinGlow;
        public float LeafRadius;
        public float LeafYMin;
        public float LeafYMax;
        public float ShadowOffsetZ;
        public int LifespanTicks;
        public int ExpectedCompCount;
        public bool LimitedLifespan;
        public bool DiesToLight;
        public bool DieIfNoSunlight;
        public bool VacuumResistant;
        public bool RequiresNoPollution;
        public bool RequiresPollution;
        public bool HasWildTerrainTags;
        public bool DropLeaves;
        public bool Blightable;
        public bool Sowable;
        public bool Harvestable;
        public bool IsTree;
        public bool SkipDeteriorationMessage;
        public bool HasActiveTickLongComp;
        public HashSet<string>? WildTerrainTags;
    }

    private sealed class MapPlantTickEnv
    {
        public int TicksGame = -1;
        public float OutdoorTemp;
        public float SkyGlow;
        public bool IsResting;
        public bool HasAnyBlight;
        public bool HasNoxiousHaze;
        public bool HasDrought;
        public bool InVacuumBiome;
        public bool AllowLeafMotes;
        public CellRect LeafViewRect;
    }

    private static AccessTools.FieldRef<Plant, float>? growthIntRef;
    private static AccessTools.FieldRef<Plant, int>? ageIntRef;
    private static AccessTools.FieldRef<Plant, int>? unlitTicksRef;
    private static AccessTools.FieldRef<Plant, int>? madeLeaflessTickRef;
    private static AccessTools.FieldRef<Plant, string?>? cachedLabelMouseoverRef;
    private static AccessTools.FieldRef<float>? leafSpawnRadiusRef;
    private static AccessTools.FieldRef<float>? leafSpawnYMinRef;
    private static AccessTools.FieldRef<float>? leafSpawnYMaxRef;
    private static AccessTools.FieldRef<FloatRange>? dyingLightRangeRef;
    private static AccessTools.FieldRef<FloatRange>? pollutionDamageRangeRef;
    private static AccessTools.FieldRef<ThingWithComps, List<ThingComp>?>? thingCompsRef;

    private static Func<Plant, bool>? currentlyCultivatedFn;
    private static Action<Plant>? checkMakeLeaflessFn;
    private static Func<Plant, float>? leaflessTempThreshFn;
    private static Func<Plant, float>? growthPerTickFn;
    private static Func<Plant, bool>? hasEnoughLightFn;

    private static readonly ConcurrentDictionary<ThingDef, PlantDefMeta> DefMetaCache = new();
    private static readonly ConditionalWeakTable<Map, MapPlantTickEnv> MapEnvs = new();

    private static volatile bool foreignCheckLeafless;
    private static volatile bool foreignGrowth;
    private static volatile bool foreignLight;
    private static volatile bool foreignDying;
    private static volatile bool foreignCompTickLong;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPlantTickAndGrowth).SubId;

        growthIntRef = ReflectionUtil.TryFieldRef<Plant, float>("growthInt");
        ageIntRef = ReflectionUtil.TryFieldRef<Plant, int>("ageInt");
        unlitTicksRef = ReflectionUtil.TryFieldRef<Plant, int>("unlitTicks");
        madeLeaflessTickRef = ReflectionUtil.TryFieldRef<Plant, int>("madeLeaflessTick");
        cachedLabelMouseoverRef = ReflectionUtil.TryFieldRef<Plant, string?>("cachedLabelMouseover");
        thingCompsRef = ReflectionUtil.TryFieldRef<ThingWithComps, List<ThingComp>?>("comps");

        leafSpawnRadiusRef = StaticField<float>(typeof(Plant), "LeafSpawnRadius");
        leafSpawnYMinRef = StaticField<float>(typeof(Plant), "LeafSpawnYMin");
        leafSpawnYMaxRef = StaticField<float>(typeof(Plant), "LeafSpawnYMax");
        dyingLightRangeRef = StaticField<FloatRange>(typeof(Plant), "DyingDamagePerTickBecauseExposedToLight");
        pollutionDamageRangeRef = StaticField<FloatRange>(typeof(Plant), "PollutionDamagePerTickRange");

        currentlyCultivatedFn = BindFn<Func<Plant, bool>>(typeof(Plant), "CurrentlyCultivated");
        checkMakeLeaflessFn = BindFn<Action<Plant>>(typeof(Plant), "CheckMakeLeafless");
        leaflessTempThreshFn = BindFn<Func<Plant, float>>(AccessTools.DeclaredPropertyGetter(typeof(Plant), "LeaflessTemperatureThresh"));
        growthPerTickFn = BindFn<Func<Plant, float>>(AccessTools.DeclaredPropertyGetter(typeof(Plant), "GrowthPerTick"));
        hasEnoughLightFn = BindFn<Func<Plant, bool>>(AccessTools.DeclaredPropertyGetter(typeof(Plant), "HasEnoughLightToGrow"));

        if (growthIntRef != null && ageIntRef != null && unlitTicksRef != null && madeLeaflessTickRef != null
            && cachedLabelMouseoverRef != null && thingCompsRef != null && leafSpawnRadiusRef != null
            && leafSpawnYMinRef != null && leafSpawnYMaxRef != null && dyingLightRangeRef != null
            && pollutionDamageRangeRef != null && currentlyCultivatedFn != null && checkMakeLeaflessFn != null
            && leaflessTempThreshFn != null && growthPerTickFn != null && hasEnoughLightFn != null)
        {
            var hTick = new Harmony(baseId + ".ticklong");
            PatchTarget(hTick, AccessTools.DeclaredMethod(typeof(Plant), nameof(Plant.TickLong)), nameof(PlantTickLongPrefix), WowgagPrefix);
        }

        var hLeafless = new Harmony(baseId + ".leafless");
        PatchTarget(hLeafless, AccessTools.DeclaredMethod(typeof(Plant), "CheckMakeLeafless"), nameof(CheckMakeLeaflessPrefix), WowgagPrefix);

        if (growthIntRef != null)
        {
            var hIngest = new Harmony(baseId + ".ingestible");
            PatchTarget(hIngest, AccessTools.DeclaredPropertyGetter(typeof(Plant), nameof(Plant.IngestibleNow)), nameof(IngestibleNowPrefix), WowgagPrefix);
        }

        var hMote = new Harmony(baseId + ".leafmote");
        MethodInfo? mStaticMote = AccessTools.DeclaredMethod(
            typeof(MoteMaker),
            nameof(MoteMaker.MakeStaticMote),
            new[] { typeof(Vector3), typeof(Map), typeof(ThingDef), typeof(float), typeof(bool), typeof(float) });
        PatchTarget(hMote, mStaticMote, nameof(MakeStaticMotePrefix), WowgagPrefix);

        CompatManager.OnAuditCompleted += RefreshForeignPatchFlags;
        GameLifecycleHooks.OnSessionReset += ResetCaches;
        RefreshForeignPatchFlags();
    }

    private static AccessTools.FieldRef<T>? StaticField<T>(Type owner, string name)
    {
        FieldInfo? f = AccessTools.Field(owner, name);
        return f != null ? AccessTools.StaticFieldRefAccess<T>(f) : null;
    }

    private static T? BindFn<T>(Type owner, string methodName) where T : Delegate
    {
        return BindFn<T>(AccessTools.DeclaredMethod(owner, methodName));
    }

    private static T? BindFn<T>(MethodInfo? m) where T : Delegate
    {
        return m != null ? (T)Delegate.CreateDelegate(typeof(T), m) : null;
    }

    private static void PatchTarget(Harmony subHarmony, MethodInfo? target, string prefixName, string? allowPrefix = null)
    {
        if (target == null) return;
        subHarmony.Patch(target, prefix: new HarmonyMethod(typeof(FastPlantTickAndGrowthOpt), prefixName));
        CompatManager.RegisterGuard(FeatureId.FastPlantTickAndGrowth, target, GuardMode.StepAsideOnConflict, allowOwnerPrefix: allowPrefix, subHarmony: subHarmony);
    }

    private static void ResetCaches()
    {
        DefMetaCache.Clear();
        MapEnvs.Clear();
    }

    private static void RefreshForeignPatchFlags()
    {
        foreignCheckLeafless = ReflectionUtil.HasForeignPatch(AccessTools.DeclaredMethod(typeof(Plant), "CheckMakeLeafless"), WowgagPrefix);
        foreignGrowth = ReflectionUtil.HasForeignPatch(AccessTools.DeclaredPropertyGetter(typeof(Plant), "GrowthRate"), WowgagPrefix)
            || ReflectionUtil.HasForeignPatch(AccessTools.DeclaredPropertyGetter(typeof(Plant), "GrowthPerTick"), WowgagPrefix)
            || ReflectionUtil.HasForeignPatch(AccessTools.DeclaredMethod(typeof(PlantUtility), nameof(PlantUtility.GrowthSeasonNow),
                new[] { typeof(IntVec3), typeof(Map), typeof(ThingDef) }), WowgagPrefix);
        foreignLight = ReflectionUtil.HasForeignPatch(AccessTools.DeclaredPropertyGetter(typeof(Plant), "HasEnoughLightToGrow"), WowgagPrefix);
        foreignDying = ReflectionUtil.HasForeignPatch(AccessTools.DeclaredPropertyGetter(typeof(Plant), "CurrentDyingDamagePerTick"), WowgagPrefix);
        foreignCompTickLong = ReflectionUtil.HasForeignPatch(AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.CompTickLong)), WowgagPrefix);
        DefMetaCache.Clear();
    }

    private static PlantDefMeta GetMeta(ThingDef def)
    {
        if (DefMetaCache.TryGetValue(def, out PlantDefMeta? meta))
        {
            return meta;
        }

        PlantProperties pp = def.plant;
        bool activeComp = foreignCompTickLong;
        int compCount = def.comps != null ? def.comps.Count : 0;
        if (!activeComp && def.comps != null)
        {
            for (int i = 0; i < compCount; i++)
            {
                Type? cc = def.comps[i]?.compClass;
                if (cc == null) continue;
                MethodInfo? m = AccessTools.Method(cc, nameof(ThingComp.CompTickLong));
                if (m != null && m.DeclaringType != typeof(ThingComp))
                {
                    activeComp = true;
                    break;
                }
            }
        }

        HashSet<string>? tags = pp.WildTerrainTags;
        meta = new PlantDefMeta
        {
            MinGrowthTemp = pp.minGrowthTemperature,
            MaxGrowthTemp = pp.maxGrowthTemperature,
            MaxPossibleLeaflessTemp = pp.minGrowthTemperature - 10f,
            InvGrowTicks = pp.growDays > 0f ? 1f / (60000f * pp.growDays) : 0f,
            HarvestMinGrowth = pp.harvestMinGrowth,
            GrowMinGlow = pp.growMinGlow,
            LeafRadius = leafSpawnRadiusRef!(),
            LeafYMin = leafSpawnYMinRef!(),
            LeafYMax = leafSpawnYMaxRef!(),
            ShadowOffsetZ = def.graphicData?.shadowData?.offset.z ?? 0f,
            LifespanTicks = pp.LifespanTicks,
            ExpectedCompCount = compCount,
            LimitedLifespan = pp.LimitedLifespan,
            DiesToLight = pp.diesToLight,
            DieIfNoSunlight = pp.dieIfNoSunlight,
            VacuumResistant = pp.vacuumResistant,
            RequiresNoPollution = pp.RequiresNoPollution,
            RequiresPollution = pp.RequiresPollution,
            HasWildTerrainTags = tags != null && tags.Count > 0,
            WildTerrainTags = tags,
            DropLeaves = pp.dropLeaves,
            Blightable = pp.Blightable,
            Sowable = pp.Sowable,
            Harvestable = pp.Harvestable,
            IsTree = pp.IsTree,
            SkipDeteriorationMessage = pp.skipDeteriorationMessage,
            HasActiveTickLongComp = activeComp
        };

        DefMetaCache.TryAdd(def, meta);
        return meta;
    }

    private static MapPlantTickEnv GetMapEnv(Map map, int ticksGame)
    {
        MapPlantTickEnv env = MapEnvs.GetOrCreateValue(map);
        if (env.TicksGame == ticksGame)
        {
            return env;
        }

        env.TicksGame = ticksGame;
        env.OutdoorTemp = map.mapTemperature.OutdoorTemp;
        env.SkyGlow = map.skyManager.CurSkyGlow;

        float dayPct = GenLocalDate.DayPercent(map);
        env.IsResting = dayPct < 0.25f || dayPct > 0.8f;

        env.HasAnyBlight = map.listerThings.ThingsOfDef(ThingDefOf.Blight).Count > 0;

        bool haze = false;
        if (ModsConfig.BiotechActive)
        {
            GameCondition? cond = map.gameConditionManager.GetActiveCondition(GameConditionDefOf.NoxiousHaze);
            haze = cond != null && !cond.HiddenByOtherCondition(map);
        }
        env.HasNoxiousHaze = haze;

        env.HasDrought = ModsConfig.OdysseyActive && map.gameConditionManager.ConditionIsActive(GameConditionDefOf.Drought);
        env.InVacuumBiome = ModsConfig.OdysseyActive && map.Biome != null && map.Biome.inVacuum;

        bool disableLeaves = UnleashedOptimizerMod.Settings?.DisableLeafMotes ?? true;
        if (!disableLeaves
            && ReferenceEquals(map, Find.CurrentMap)
            && !WorldRendererUtility.WorldSelected
            && map.moteCounter.MoteCount < 250)
        {
            env.AllowLeafMotes = true;
            env.LeafViewRect = Find.CameraDriver.CurrentViewRect.ExpandedBy(2);
        }
        else
        {
            env.AllowLeafMotes = false;
        }

        return env;
    }

    // --- Sub-patch A: Plant.TickLong ---

    private static bool PlantTickLongPrefix(Plant __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPlantTickAndGrowth)) return true;
        if (__instance.GetType() != typeof(Plant) || __instance.Destroyed || !__instance.Spawned) return true;

        Map? map = __instance.Map;
        if (map == null) return true;

        ThingDef def = __instance.def;
        PlantDefMeta meta = GetMeta(def);
        List<ThingComp>? comps = thingCompsRef!(__instance);
        bool hasActiveComp = meta.HasActiveTickLongComp || (comps != null && comps.Count != meta.ExpectedCompCount);

        int mult = (!__instance.sown && !hasActiveComp && !DebugSettings.fastEcology)
            ? (UnleashedOptimizerMod.Settings?.WildPlantTickMultiplier ?? 10)
            : 1;

        int ticksGame = Find.TickManager.TicksGame;
        if (mult > 1 && (uint)(ticksGame / 2000 + ticksGame / 60000 + __instance.thingIDNumber) % (uint)mult != 0)
        {
            CompatManager.RecordSkip(FeatureId.FastPlantTickAndGrowth);
            return false;
        }

        int creditTicks = 2000 * mult;
        float creditTicksF = creditTicks;
        MapPlantTickEnv env = GetMapEnv(map, ticksGame);
        IntVec3 pos = __instance.Position;

        int leaflessTick = madeLeaflessTickRef!(__instance);
        // Fast-path for healthy mature unroofed wild plants (avoids Room/glow/leafless/dying work completely)
        if (!__instance.sown
            && !hasActiveComp
            && !foreignCheckLeafless
            && !foreignDying
            && !meta.LimitedLifespan
            && !meta.DiesToLight
            && !meta.DieIfNoSunlight
            && !meta.RequiresPollution
            && !meta.HasWildTerrainTags
            && growthIntRef!(__instance) >= 1f
            && (leaflessTick < 0 || ticksGame - leaflessTick > 60000)
            && !env.HasAnyBlight
            && !env.HasNoxiousHaze
            && !env.HasDrought
            && !env.InVacuumBiome
            && !env.AllowLeafMotes
            && env.OutdoorTemp > meta.MaxPossibleLeaflessTemp + 5f
            && !map.roofGrid.Roofed(pos)
            && (!meta.RequiresNoPollution || !map.pollutionGrid.IsPolluted(pos)))
        {
            ageIntRef!(__instance) += creditTicks;
            unlitTicksRef!(__instance) = 0;
            if (cachedLabelMouseoverRef!(__instance) != null)
            {
                cachedLabelMouseoverRef!(__instance) = null;
            }
            CompatManager.RecordSkip(FeatureId.FastPlantTickAndGrowth);
            return false;
        }

        // 1. CheckMakeLeafless fast path
        if (foreignCheckLeafless)
        {
            checkMakeLeaflessFn!(__instance);
        }
        else
        {
            CheckMakeLeaflessFast(__instance, meta, env, map, pos);
        }

        if (__instance.Destroyed)
        {
            CompatManager.RecordHit(FeatureId.FastPlantTickAndGrowth);
            return false;
        }

        // 2. Active ThingComps only
        if (hasActiveComp && comps != null && comps.Count > 0)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                comps[i].CompTickLong();
            }
            if (__instance.Destroyed)
            {
                CompatManager.RecordHit(FeatureId.FastPlantTickAndGrowth);
                return false;
            }
        }

        // 3. Growth & light check (single pass; skips mature plants and resting hours)
        bool lightEvaluated = false;
        bool hasEnoughLight = false;
        ref float growth = ref growthIntRef!(__instance);

        if (growth >= 0.0001f && growth <= 0.999f && !env.IsResting)
        {
            if (foreignGrowth)
            {
                if (PlantUtility.GrowthSeasonNow(pos, map, def))
                {
                    float gOld = growth;
                    growth += growthPerTickFn!(__instance) * creditTicksF;
                    if (growth > 1f) growth = 1f;
                    if ((growth > 0.999f || (int)(gOld * 10f) != (int)(growth * 10f))
                        && meta.Sowable && currentlyCultivatedFn!(__instance))
                    {
                        map.mapDrawer.MapMeshDirty(pos, MapMeshFlagDefOf.Things);
                    }
                }
            }
            else
            {
                bool blighted = meta.Blightable && env.HasAnyBlight && pos.GetFirstBlight(map) != null;
                bool vacuumBlocked = !blighted && env.InVacuumBiome && !meta.VacuumResistant && pos.GetVacuum(map) >= 0.5f;
                if (!blighted && !vacuumBlocked)
                {
                    if (TryGetCellTempFast(pos, map, out float cellTemp)
                        && cellTemp > meta.MinGrowthTemp
                        && cellTemp < meta.MaxGrowthTemp)
                    {
                        float glow = map.glowGrid.GroundGlowAt(pos);
                        float lightFactor = PlantUtility.GrowthRateFactorFor_Light(def, glow);
                        lightEvaluated = true;
                        hasEnoughLight = lightFactor > 0.001f;

                        if (lightFactor > 0f && meta.InvGrowTicks > 0f)
                        {
                            float fertFactor = PlantUtility.GrowthRateFactorFor_Fertility(def, map.fertilityGrid.FertilityAt(pos));
                            if (fertFactor > 0f)
                            {
                                float tempFactor = PlantUtility.GrowthRateFactorFor_Temperature(def, cellTemp);
                                if (tempFactor > 0f)
                                {
                                    float rate = fertFactor * tempFactor * lightFactor;
                                    if (env.HasNoxiousHaze && NoxiousHazeUtility.IsExposedToNoxiousHaze(__instance))
                                    {
                                        rate *= 0.5f;
                                    }
                                    if (env.HasDrought && !def.plant.cavePlant)
                                    {
                                        Building? edifice = pos.GetEdifice(map);
                                        if (!(edifice != null && edifice.def.building.SupportsPlants && currentlyCultivatedFn!(__instance)))
                                        {
                                            rate *= 0.3f;
                                        }
                                    }

                                    float gOld = growth;
                                    growth += meta.InvGrowTicks * rate * creditTicksF;
                                    if (growth > 1f) growth = 1f;
                                    if ((growth > 0.999f || (int)(gOld * 10f) != (int)(growth * 10f))
                                        && meta.Sowable && currentlyCultivatedFn!(__instance))
                                    {
                                        map.mapDrawer.MapMeshDirty(pos, MapMeshFlagDefOf.Things);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        // 4. Unlit ticks tracking (only when dieIfNoSunlight && !diesToLight)
        ref int unlit = ref unlitTicksRef!(__instance);
        if (meta.DieIfNoSunlight && !meta.DiesToLight)
        {
            if (!lightEvaluated)
            {
                if (foreignLight)
                {
                    hasEnoughLight = hasEnoughLightFn!(__instance);
                }
                else if (!map.roofGrid.Roofed(pos) && env.SkyGlow > meta.GrowMinGlow && env.SkyGlow > 0.001f)
                {
                    hasEnoughLight = true;
                }
                else
                {
                    float glow = map.glowGrid.GroundGlowAt(pos);
                    hasEnoughLight = PlantUtility.GrowthRateFactorFor_Light(def, glow) > 0.001f;
                }
            }

            if (!hasEnoughLight)
            {
                unlit += creditTicks;
            }
            else
            {
                unlit = 0;
            }
        }

        // 5. Age & Dying damage
        ref int age = ref ageIntRef!(__instance);
        age += creditTicks;

        float dyingPerTick = foreignDying
            ? __instance.CurrentDyingDamagePerTick
            : ComputeDyingDamageFast(meta, env, map, pos, age, unlit);

        if (dyingPerTick > 0f)
        {
            bool isCrop = __instance.IsCrop;
            bool harvestableNow = __instance.HarvestableNow;
            bool exposedLight = meta.DiesToLight && map.glowGrid.GroundGlowAt(pos, ignoreCavePlants: true) > 0f;
            bool exposedVac = env.InVacuumBiome && !meta.VacuumResistant && pos.GetVacuum(map) >= 0.5f;

            int dmg = Mathf.CeilToInt(dyingPerTick * creditTicksF);
            __instance.TakeDamage(new DamageInfo(DamageDefOf.Rotting, dmg));
            if (__instance.Destroyed)
            {
                if (!meta.SkipDeteriorationMessage && isCrop && meta.Harvestable
                    && MessagesRepeatAvoider.MessageShowAllowed("MessagePlantDiedOfRot-" + def.defName, 240f))
                {
                    string key = harvestableNow
                        ? (ModsConfig.BiotechActive && pos.IsPolluted(map)
                            ? "MessagePlantDiedOfRot_PollutedTerrain"
                            : "MessagePlantDiedOfRot_LeftUnharvested")
                        : exposedLight
                            ? "MessagePlantDiedOfRot_ExposedToLight"
                            : exposedVac
                                ? "MessagePlantDiedOfRot_ExposedToVacuum"
                                : "MessagePlantDiedOfRot";
                    Messages.Message(key.Translate(__instance.GetCustomLabelNoCount(includeHp: false)),
                        new TargetInfo(pos, map), MessageTypeDefOf.NegativeEvent);
                }
                CompatManager.RecordHit(FeatureId.FastPlantTickAndGrowth);
                return false;
            }
        }

        if (cachedLabelMouseoverRef!(__instance) != null)
        {
            cachedLabelMouseoverRef!(__instance) = null;
        }

        // 6. Leaf mote spawn (suppressed/view-culled when allowed)
        if (meta.DropLeaves && env.AllowLeafMotes && env.LeafViewRect.Contains(pos) && !pos.Fogged(map))
        {
            if (MoteMaker.MakeStaticMote(Vector3.zero, map, ThingDefOf.Mote_Leaf) is MoteLeaf moteLeaf)
            {
                float vis = def.plant.visualSizeRange.LerpThroughRange(growth);
                float treeHeight = (def.graphicData?.drawSize.x ?? 1f) * vis;
                Vector3 rnd = Rand.InsideUnitCircleVec3 * meta.LeafRadius;
                moteLeaf.Initialize(
                    pos.ToVector3Shifted()
                        + Vector3.up * Rand.Range(meta.LeafYMin, meta.LeafYMax)
                        + rnd
                        + Vector3.forward * meta.ShadowOffsetZ,
                    Rand.Value * creditTicks.TicksToSeconds(),
                    rnd.z > 0f,
                    treeHeight);
            }
        }

        CompatManager.RecordHit(FeatureId.FastPlantTickAndGrowth);
        return false;
    }

    private static bool TryGetCellTempFast(IntVec3 pos, Map map, out float temp)
    {
        Room? room = pos.GetRoom(map);
        if (room != null)
        {
            temp = room.Temperature;
            return true;
        }
        if (pos.GetRoomOrAdjacent(map, RegionType.Set_All) == null)
        {
            temp = 0f;
            return false;
        }
        return GenTemperature.TryGetTemperatureForCell(pos, map, out temp);
    }

    private static void CheckMakeLeaflessFast(Plant plant, PlantDefMeta meta, MapPlantTickEnv env, Map map, IntVec3 pos)
    {
        if (ModsConfig.BiotechActive)
        {
            if (meta.RequiresNoPollution && pos.IsPolluted(map))
            {
                plant.MakeLeafless(Plant.LeaflessCause.Pollution);
                return;
            }
            if (meta.RequiresPollution && !pos.IsPolluted(map))
            {
                plant.MakeLeafless(Plant.LeaflessCause.NoPollution);
                return;
            }
        }

        if (env.OutdoorTemp >= meta.MaxPossibleLeaflessTemp)
        {
            return;
        }

        Room? room = plant.GetRoom();
        if (room != null && room.UsesOutdoorTemperature && env.OutdoorTemp < leaflessTempThreshFn!(plant))
        {
            plant.MakeLeafless(Plant.LeaflessCause.Cold);
        }
    }

    private static float ComputeDyingDamageFast(PlantDefMeta meta, MapPlantTickEnv env, Map map, IntVec3 pos, int age, int unlitTicks)
    {
        float dmg = 0f;
        if (meta.LimitedLifespan && age > meta.LifespanTicks)
        {
            dmg = 0.005f;
        }
        if (!meta.DiesToLight && meta.DieIfNoSunlight && unlitTicks > 450000)
        {
            if (0.005f > dmg) dmg = 0.005f;
        }
        if (meta.DiesToLight)
        {
            float glow = map.glowGrid.GroundGlowAt(pos, ignoreCavePlants: true);
            if (glow > 0f)
            {
                float lightDmg = dyingLightRangeRef!().LerpThroughRange(glow);
                if (lightDmg > dmg) dmg = lightDmg;
            }
        }
        if (env.InVacuumBiome && !meta.VacuumResistant)
        {
            float vac = pos.GetVacuum(map);
            if (vac >= 0.5f && vac > dmg)
            {
                dmg = vac;
            }
        }
        if (ModsConfig.BiotechActive && (meta.RequiresNoPollution || meta.RequiresPollution))
        {
            bool poll = pos.IsPolluted(map);
            if ((meta.RequiresNoPollution && poll) || (meta.RequiresPollution && !poll))
            {
                float pollDmg = pollutionDamageRangeRef!().RandomInRangeSeeded(pos.GetHashCode());
                if (pollDmg > dmg) dmg = pollDmg;
            }
        }
        if (meta.HasWildTerrainTags)
        {
            List<string>? terrainTags = pos.GetTerrain(map).tags;
            if (terrainTags == null || !meta.WildTerrainTags!.Overlaps(terrainTags))
            {
                if (0.005f > dmg) dmg = 0.005f;
            }
        }
        return dmg;
    }

    // --- Sub-patch B: CheckMakeLeafless outdoor temperature fast exit ---

    private static bool CheckMakeLeaflessPrefix(Plant __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPlantTickAndGrowth)) return true;
        if (__instance.GetType() != typeof(Plant) || !__instance.Spawned) return true;

        Map? map = __instance.Map;
        if (map == null) return true;

        PlantDefMeta meta = GetMeta(__instance.def);
        if (ModsConfig.BiotechActive && (meta.RequiresNoPollution || meta.RequiresPollution))
        {
            return true;
        }

        if (map.mapTemperature.OutdoorTemp >= meta.MaxPossibleLeaflessTemp)
        {
            CompatManager.RecordSkip(FeatureId.FastPlantTickAndGrowth);
            return false;
        }

        return true;
    }

    // --- Sub-patch C: Plant.IngestibleNow ---

    private static bool IngestibleNowPrefix(Plant __instance, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPlantTickAndGrowth)) return true;
        if (__instance.GetType() != typeof(Plant)) return true;

        ThingDef def = __instance.def;
        if (!def.IsIngestible || __instance.IsBurning())
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPlantTickAndGrowth);
            return false;
        }

        PlantDefMeta meta = GetMeta(def);
        if (meta.IsTree)
        {
            __result = true;
            CompatManager.RecordHit(FeatureId.FastPlantTickAndGrowth);
            return false;
        }

        float growth = growthIntRef!(__instance);
        if (growth < meta.HarvestMinGrowth || growth < 0.1f || __instance.LeaflessNow)
        {
            __result = false;
            CompatManager.RecordSkip(FeatureId.FastPlantTickAndGrowth);
            return false;
        }

        if (__instance.Spawned && def.hideAtSnowOrSandDepth < 1f)
        {
            Map map = __instance.Map;
            IntVec3 pos = __instance.Position;
            float snow = map.snowGrid.TotalDepth > 0f ? map.snowGrid.GetDepth(pos) : 0f;
            float sand = (ModsConfig.OdysseyActive && map.sandGrid != null && map.sandGrid.TotalDepth > 0f)
                ? map.sandGrid.GetDepth(pos)
                : 0f;
            if (Math.Max(snow, sand) > def.hideAtSnowOrSandDepth)
            {
                __result = false;
                CompatManager.RecordHit(FeatureId.FastPlantTickAndGrowth);
                return false;
            }
        }

        __result = true;
        CompatManager.RecordHit(FeatureId.FastPlantTickAndGrowth);
        return false;
    }

    // --- Sub-patch D: MoteMaker.MakeStaticMote early drop for Mote_Leaf ---

    private static bool MakeStaticMotePrefix(ThingDef moteDef, ref Mote? __result)
    {
        if (moteDef == ThingDefOf.Mote_Leaf
            && CompatManager.IsActive(FeatureId.FastPlantTickAndGrowth)
            && (UnleashedOptimizerMod.Settings?.DisableLeafMotes ?? true))
        {
            __result = null;
            CompatManager.RecordSkip(FeatureId.FastPlantTickAndGrowth);
            return false;
        }
        return true;
    }
}
