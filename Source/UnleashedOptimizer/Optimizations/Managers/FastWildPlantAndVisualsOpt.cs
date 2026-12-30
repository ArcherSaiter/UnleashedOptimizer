using System;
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
/// Optimizes wild plant spawning, plant mesh printing, and fall-color shader updates:
/// 1. WildPlantSpawner: throttles WildPlantSpawnerTickInternal per WildPlantSpawnerThrottleFactor with step-scaled desired
///    accounting and regrow probabilities, fast-rejects occupied cells, and caches Region-level SaturatedAt(true) checks.
/// 2. Plant.Print: hoists snow/Graphic/SnowOverlayGraphic/windColor/HashOffset queries out of the multi-mesh position loop.
/// 3. PlantFallColors.SetFallShaderGlobals: updates shader globals only when map, tile, or dayOfYear changes.
/// </summary>
internal static class FastWildPlantAndVisualsOpt
{
    private const string WowgagPrefix = ReflectionUtil.WppOwnerPrefix;
    private const int SaturatedRegionCacheTicks = 600;

    private sealed class SpawnerState
    {
        public int TickCounter;
    }

    private sealed class RegionSatCache
    {
        public int Tick = -99999;
        public float DensityFactor;
        public int LastArea = -1;
    }

    // --- WildPlantSpawner ---
    private static AccessTools.FieldRef<WildPlantSpawner, Map>? spawnerMapRef;
    private static AccessTools.FieldRef<WildPlantSpawner, int>? cycleIndexRef;
    private static AccessTools.FieldRef<WildPlantSpawner, float>? desiredRef;
    private static AccessTools.FieldRef<WildPlantSpawner, float>? desiredTmpRef;
    private static AccessTools.FieldRef<WildPlantSpawner, int>? nonZeroFertRef;
    private static AccessTools.FieldRef<WildPlantSpawner, int>? nonZeroFertTmpRef;
    private static Action<WildPlantSpawner>? cacheWholeMapDesiredFn;
    private static Func<WildPlantSpawner, bool>? haveAnyIgnoreFertFn;
    private static Func<WildPlantSpawner, IntVec3, bool>? canRegrowAtFn;

    private static readonly ConditionalWeakTable<WildPlantSpawner, SpawnerState> SpawnerStates = new();
    private static readonly ConditionalWeakTable<Region, RegionSatCache> SatTrueCaches = new();

    // --- Plant.Print ---
    private static AccessTools.FieldRef<Color32[]>? workingColorsRef;

    // --- PlantFallColors ---
    private static AccessTools.FieldRef<bool>? fallOverrideRef;
    private static AccessTools.FieldRef<bool>? fallGlobalControlsRef;
    private static readonly int ControlsId = Shader.PropertyToID("_FallGlobalControls");

    private static Map? cachedFallMap;
    private static PlanetTile cachedFallTile = PlanetTile.Invalid;
    private static int cachedFallDay = -1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastWildPlantAndVisuals).SubId;

        // Sub-patch A: WildPlantSpawner
        spawnerMapRef = ReflectionUtil.TryFieldRef<WildPlantSpawner, Map>("map");
        cycleIndexRef = ReflectionUtil.TryFieldRef<WildPlantSpawner, int>("cycleIndex");
        desiredRef = ReflectionUtil.TryFieldRef<WildPlantSpawner, float>("calculatedWholeMapNumDesiredPlants");
        desiredTmpRef = ReflectionUtil.TryFieldRef<WildPlantSpawner, float>("calculatedWholeMapNumDesiredPlantsTmp");
        nonZeroFertRef = ReflectionUtil.TryFieldRef<WildPlantSpawner, int>("calculatedWholeMapNumNonZeroFertilityCells");
        nonZeroFertTmpRef = ReflectionUtil.TryFieldRef<WildPlantSpawner, int>("calculatedWholeMapNumNonZeroFertilityCellsTmp");

        MethodInfo? mCacheDesired = AccessTools.DeclaredMethod(typeof(WildPlantSpawner), "CacheWholeMapNumDesiredPlants");
        MethodInfo? mIgnoreFert = AccessTools.DeclaredPropertyGetter(typeof(WildPlantSpawner), "HaveAnyPlantsWhichIgnoreFertility");
        MethodInfo? mCanRegrow = AccessTools.DeclaredMethod(typeof(WildPlantSpawner), "CanRegrowAt", new[] { typeof(IntVec3) });

        if (mCacheDesired != null) cacheWholeMapDesiredFn = (Action<WildPlantSpawner>)Delegate.CreateDelegate(typeof(Action<WildPlantSpawner>), mCacheDesired);
        if (mIgnoreFert != null) haveAnyIgnoreFertFn = (Func<WildPlantSpawner, bool>)Delegate.CreateDelegate(typeof(Func<WildPlantSpawner, bool>), mIgnoreFert);
        if (mCanRegrow != null) canRegrowAtFn = (Func<WildPlantSpawner, IntVec3, bool>)Delegate.CreateDelegate(typeof(Func<WildPlantSpawner, IntVec3, bool>), mCanRegrow);

        var hSpawner = new Harmony(baseId + ".spawner");
        if (spawnerMapRef != null && cycleIndexRef != null && desiredRef != null && desiredTmpRef != null
            && nonZeroFertRef != null && nonZeroFertTmpRef != null
            && cacheWholeMapDesiredFn != null && haveAnyIgnoreFertFn != null && canRegrowAtFn != null)
        {
            MethodInfo? mTickInt = AccessTools.DeclaredMethod(typeof(WildPlantSpawner), "WildPlantSpawnerTickInternal");
            if (mTickInt != null)
            {
                hSpawner.Patch(mTickInt, prefix: new HarmonyMethod(typeof(FastWildPlantAndVisualsOpt), nameof(WildPlantTickInternalPrefix)));
                CompatManager.RegisterGuard(FeatureId.FastWildPlantAndVisuals, mTickInt, GuardMode.StepAsideOnConflict, WowgagPrefix, hSpawner);
            }
        }

        MethodInfo? mSaturated = AccessTools.DeclaredMethod(
            typeof(WildPlantSpawner),
            "SaturatedAt",
            new[] { typeof(IntVec3), typeof(float), typeof(bool), typeof(float) });
        if (mSaturated != null && spawnerMapRef != null)
        {
            hSpawner.Patch(
                mSaturated,
                prefix: new HarmonyMethod(typeof(FastWildPlantAndVisualsOpt), nameof(SaturatedAtPrefix)),
                postfix: new HarmonyMethod(typeof(FastWildPlantAndVisualsOpt), nameof(SaturatedAtPostfix)));
            CompatManager.RegisterGuard(FeatureId.FastWildPlantAndVisuals, mSaturated, GuardMode.StepAsideOnConflict, WowgagPrefix, hSpawner);
        }

        // Sub-patch B: Plant.Print loop hoisting
        FieldInfo? fWorkingColors = AccessTools.Field(typeof(Plant), "workingColors");
        if (fWorkingColors != null)
        {
            workingColorsRef = AccessTools.StaticFieldRefAccess<Color32[]>(fWorkingColors);
            var hPrint = new Harmony(baseId + ".print");
            MethodInfo? mPrint = AccessTools.DeclaredMethod(typeof(Plant), nameof(Plant.Print), new[] { typeof(SectionLayer) });
            if (mPrint != null)
            {
                hPrint.Patch(mPrint, prefix: new HarmonyMethod(typeof(FastWildPlantAndVisualsOpt), nameof(PlantPrintPrefix)));
                CompatManager.RegisterGuard(FeatureId.FastWildPlantAndVisuals, mPrint, GuardMode.StepAsideOnConflict, WowgagPrefix, hPrint);
            }
        }

        // Sub-patch C: PlantFallColors.SetFallShaderGlobals
        fallOverrideRef = StaticBool("FallIntensityOverride");
        fallGlobalControlsRef = StaticBool("FallGlobalControls");

        if (fallOverrideRef != null && fallGlobalControlsRef != null)
        {
            var hFall = new Harmony(baseId + ".fallcolors");
            MethodInfo? mSetFall = AccessTools.DeclaredMethod(typeof(PlantFallColors), nameof(PlantFallColors.SetFallShaderGlobals), new[] { typeof(Map) });
            if (mSetFall != null)
            {
                hFall.Patch(mSetFall, prefix: new HarmonyMethod(typeof(FastWildPlantAndVisualsOpt), nameof(SetFallShaderGlobalsPrefix)));
                CompatManager.RegisterGuard(FeatureId.FastWildPlantAndVisuals, mSetFall, GuardMode.StepAsideOnConflict, WowgagPrefix, hFall);
            }
        }

        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static AccessTools.FieldRef<bool>? StaticBool(string name)
    {
        FieldInfo? f = AccessTools.Field(typeof(PlantFallColors), name);
        return f != null ? AccessTools.StaticFieldRefAccess<bool>(f) : null;
    }

    private static void ResetCaches()
    {
        SpawnerStates.Clear();
        SatTrueCaches.Clear();
        cachedFallMap = null;
        cachedFallTile = PlanetTile.Invalid;
        cachedFallDay = -1;
    }

    // --- Sub-patch A: WildPlantSpawner ---

    private static bool WildPlantTickInternalPrefix(WildPlantSpawner __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWildPlantAndVisuals)) return true;
        if (DebugSettings.fastEcology || DebugSettings.fastEcologyRegrowRateOnly) return true;

        int factor = UnleashedOptimizerMod.Settings?.WildPlantSpawnerThrottleFactor ?? 5;
        if (factor <= 1) return true;

        SpawnerState state = SpawnerStates.GetOrCreateValue(__instance);
        int cur = state.TickCounter;
        state.TickCounter = (cur + 1) % factor;
        if (cur != 0)
        {
            CompatManager.RecordSkip(FeatureId.FastWildPlantAndVisuals);
            return false;
        }

        Map map = spawnerMapRef!(__instance);
        int area = map.Area;
        if (area <= 0) return false;

        int cellsPerCall = Math.Min(area, Mathf.CeilToInt(area * 0.0001f) * factor);
        float plantDensityFactor = __instance.CurrentPlantDensityFactor;
        cacheWholeMapDesiredFn!(__instance);

        const int regrowPeriod = 10000;
        float chanceFromDensity = __instance.CachedChanceFromDensity;
        bool anyIgnoreFert = haveAnyIgnoreFertFn!(__instance);
        FertilityGrid fertGrid = map.fertilityGrid;
        SimpleCurve densityCurve = __instance.OverrideDensityForFertilityCurve;
        MapCellsInRandomOrder randomCells = map.cellsInRandomOrder;

        ref int cycleIdx = ref cycleIndexRef!(__instance);
        ref float desired = ref desiredRef!(__instance);
        ref float desiredTmp = ref desiredTmpRef!(__instance);
        ref int nonZeroFert = ref nonZeroFertRef!(__instance);
        ref int nonZeroFertTmp = ref nonZeroFertTmpRef!(__instance);

        for (int i = 0; i < cellsPerCall; i++)
        {
            if (cycleIdx >= area)
            {
                desired = desiredTmp;
                desiredTmp = 0f;
                nonZeroFert = nonZeroFertTmp;
                nonZeroFertTmp = 0;
                cycleIdx %= area;
            }

            IntVec3 c = randomCells.Get(cycleIdx);
            float fert = fertGrid.FertilityAt(c);
            BiomeDef biome = map.BiomeAt(c);
            RoofDef? roof = map.roofGrid.RoofAt(c);
            bool goodCave = roof != null && roof.isNatural;

            float effFert = (fert <= 0f && anyIgnoreFert) ? 1f : fert;
            float baseDesired = fert;
            if (goodCave) baseDesired *= 0.5f;
            if (anyIgnoreFert && c.GetTerrain(map).IsWater && baseDesired <= 0f) baseDesired = 0.1f;
            float desiredAtCell = Mathf.Min(baseDesired * (biome.plantDensity * plantDensityFactor * effFert), 1f);

            desiredTmp += desiredAtCell;
            if (fert > 0f)
            {
                nonZeroFertTmp++;
            }

            if (plantDensityFactor > 0f && (roof == null || goodCave))
            {
                float curveChance = densityCurve.Evaluate(fert);
                float spawnChance = curveChance > 0f ? curveChance : chanceFromDensity;
                if (Rand.Chance(spawnChance))
                {
                    float mtb = goodCave ? 130f : biome.wildPlantRegrowDays;
                    if (Rand.MTBEventOccurs(mtb, 60000f, regrowPeriod) && c.GetPlant(map) == null && canRegrowAtFn!(__instance, c))
                    {
                        __instance.CheckSpawnWildPlantAt(c, plantDensityFactor, desired);
                    }
                }
            }

            cycleIdx++;
        }

        CompatManager.RecordHit(FeatureId.FastWildPlantAndVisuals);
        return false;
    }

    private static bool SaturatedAtPrefix(
        WildPlantSpawner __instance,
        IntVec3 c,
        float plantDensityFactor,
        bool cavePlants,
        ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastWildPlantAndVisuals)) return true;
        if ((UnleashedOptimizerMod.Settings?.WildPlantSpawnerThrottleFactor ?? 5) <= 1) return true;
        if (cavePlants || DebugSettings.fastEcology || DebugSettings.fastEcologyRegrowRateOnly) return true;

        Map map = spawnerMapRef!(__instance);
        Region? region = c.GetRegion(map, RegionType.Set_Passable);
        if (region == null) return true;

        int ticks = Find.TickManager.TicksGame;
        if (SatTrueCaches.TryGetValue(region, out RegionSatCache? cache)
            && ticks >= cache.Tick
            && ticks - cache.Tick < SaturatedRegionCacheTicks
            && Mathf.Approximately(cache.DensityFactor, plantDensityFactor)
            && cache.LastArea == map.Area)
        {
            __result = true;
            CompatManager.RecordSkip(FeatureId.FastWildPlantAndVisuals);
            return false;
        }

        return true;
    }

    private static void SaturatedAtPostfix(
        WildPlantSpawner __instance,
        IntVec3 c,
        float plantDensityFactor,
        bool cavePlants,
        bool __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !__result) return;
        if (!CompatManager.IsActive(FeatureId.FastWildPlantAndVisuals)) return;
        if ((UnleashedOptimizerMod.Settings?.WildPlantSpawnerThrottleFactor ?? 5) <= 1) return;
        if (cavePlants || DebugSettings.fastEcology || DebugSettings.fastEcologyRegrowRateOnly) return;

        Map map = spawnerMapRef!(__instance);
        Region? region = c.GetRegion(map, RegionType.Set_Passable);
        if (region == null) return;

        RegionSatCache cache = SatTrueCaches.GetOrCreateValue(region);
        cache.Tick = Find.TickManager.TicksGame;
        cache.DensityFactor = plantDensityFactor;
        cache.LastArea = map.Area;
    }

    // --- Sub-patch B: Plant.Print ---

    private static bool PlantPrintPrefix(Plant __instance, SectionLayer layer)
    {
        if (!CompatManager.IsActive(FeatureId.FastWildPlantAndVisuals)) return true;
        if (__instance.GetType() != typeof(Plant)) return true;

        Map? map = __instance.Map;
        if (map == null) return true;

        ThingDef def = __instance.def;
        PlantProperties pp = def.plant;
        IntVec3 pos = __instance.Position;
        Vector3 trueCenter = __instance.TrueCenter();
        float growth = __instance.Growth;
        bool hasSnow = map.snowGrid.TotalDepth > 0f && map.snowGrid.GetDepth(pos) > 0.8f;

        Graphic baseGraphic = __instance.Graphic;
        Graphic? snowGraphic = hasSnow ? __instance.SnowOverlayGraphic : null;
        Graphic_Random? randGraphic = baseGraphic as Graphic_Random;
        Graphic_Random? randSnow = snowGraphic as Graphic_Random;
        Material? defaultMat = randGraphic == null ? baseGraphic.MatSingleFor(__instance) : null;
        Material? defaultSnowMat = (hasSnow && snowGraphic != null && randSnow == null) ? snowGraphic.MatSingleFor(__instance) : null;

        Color32[] workingColors = workingColorsRef!();
        PlantUtility.SetWindExposureColors(workingColors, __instance);
        int hashMod = __instance.HashOffset() % 1024;
        TextureAtlasGroup atlasGroup = def.category.ToAtlasGroup();

        int maxMesh = pp.maxMeshCount;
        int meshLimit = Mathf.CeilToInt(growth * maxMesh);
        if (meshLimit < 1) meshLimit = 1;

        float visualSize = pp.visualSizeRange.LerpThroughRange(growth);
        float drawSide = def.graphicData.drawSize.x * visualSize;
        Vector2 size = new Vector2(drawSide, drawSide);

        int gridDim = 1;
        if (maxMesh != 1)
        {
            switch (maxMesh)
            {
                case 4: gridDim = 2; break;
                case 9: gridDim = 3; break;
                case 16: gridDim = 4; break;
                case 25: gridDim = 5; break;
                default:
                    Log.Error(def + " must have plant.MaxMeshCount that is a perfect square.");
                    break;
            }
        }

        Rand.PushState();
        Rand.Seed = pos.GetHashCode();

        int count = 0;
        int[] positionIndices = PlantPosIndices.GetPositionIndices(__instance);
        bool clampedZ = false;
        float invGrid = 1f / gridDim;
        float maxJitter = invGrid * 0.3f;
        Vector3 basePos = pos.ToVector3();
        basePos.y = def.Altitude;
        basePos.x += 0.5f * invGrid;
        basePos.z += 0.5f * invGrid;

        for (int i = 0; i < positionIndices.Length; i++)
        {
            int pIdx = positionIndices[i];
            Vector3 drawPos;
            if (maxMesh == 1)
            {
                drawPos = trueCenter + Gen.RandomHorizontalVector(0.05f);
                float cellZ = pos.z;
                if (drawPos.z - visualSize * 0.5f < cellZ)
                {
                    drawPos.z = cellZ + visualSize * 0.5f;
                    clampedZ = true;
                }
            }
            else
            {
                int gx = pIdx / gridDim;
                int gz = pIdx % gridDim;
                drawPos = basePos;
                drawPos.x += gx * invGrid;
                drawPos.z += gz * invGrid;
                drawPos += Gen.RandomHorizontalVector(maxJitter);
            }

            bool flipUv = Rand.Bool;
            Material? mat = defaultMat;
            Material? snowMat = defaultSnowMat;
            if (randGraphic != null)
            {
                int rIdx = Rand.Range(0, randGraphic.SubGraphicsCount);
                mat = randGraphic.SubGraphicAtIndex(rIdx).MatSingle;
                if (randSnow != null)
                {
                    snowMat = randSnow.SubGraphicAtIndex(rIdx).MatSingle;
                }
            }

            Graphic.TryGetTextureAtlasReplacementInfo(mat, atlasGroup, flipUv, vertexColors: false, out mat, out Vector2[] uvs, out _);
            Printer_Plane.PrintPlane(layer, drawPos, size, mat, 0f, flipUv, uvs, workingColors, 0.1f, hashMod);

            if (hasSnow && snowMat != null)
            {
                Graphic.TryGetTextureAtlasReplacementInfo(snowMat, atlasGroup, flipUv, vertexColors: false, out snowMat, out uvs, out _);
                Printer_Plane.PrintPlane(layer, drawPos.WithYOffset(0.0003658537f), size, snowMat, 0f, flipUv, uvs, workingColors, 0.1f, hashMod);
            }

            count++;
            if (count >= meshLimit)
            {
                break;
            }
        }

        if (def.graphicData.shadowData != null)
        {
            Vector3 shadowCenter = trueCenter + def.graphicData.shadowData.offset * visualSize;
            if (clampedZ)
            {
                shadowCenter.z = pos.ToVector3Shifted().z + def.graphicData.shadowData.offset.z;
            }
            shadowCenter.y -= 0.03658537f;
            Printer_Shadow.PrintShadow(layer, shadowCenter, def.graphicData.shadowData.volume * visualSize, Rot4.North);
        }

        Rand.PopState();
        CompatManager.RecordHit(FeatureId.FastWildPlantAndVisuals);
        return false;
    }

    // --- Sub-patch C: PlantFallColors.SetFallShaderGlobals ---

    private static bool SetFallShaderGlobalsPrefix(Map map)
    {
        if (!CompatManager.IsActive(FeatureId.FastWildPlantAndVisuals)) return true;
        if (fallOverrideRef!() || fallGlobalControlsRef!()) return true;

        int day = GenLocalDate.DayOfYear(map);
        PlanetTile tile = map.Tile;
        if (ReferenceEquals(map, cachedFallMap) && tile == cachedFallTile && day == cachedFallDay)
        {
            CompatManager.RecordSkip(FeatureId.FastWildPlantAndVisuals);
            return false;
        }

        Vector2 longLat = Find.WorldGrid.LongLatOf(tile);
        Shader.SetGlobalFloat(ShaderPropertyIDs.FallIntensity, PlantFallColors.GetFallColorFactor(longLat.y, day));
        Shader.SetGlobalInt(ControlsId, 0);

        cachedFallMap = map;
        cachedFallTile = tile;
        cachedFallDay = day;
        CompatManager.RecordHit(FeatureId.FastWildPlantAndVisuals);
        return false;
    }
}
