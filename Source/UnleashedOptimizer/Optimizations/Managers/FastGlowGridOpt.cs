using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;
using Verse;
using Verse.Glow;

namespace UnleashedOptimizer.Optimizations.Managers;

/// <summary>
/// Eliminates the un-Bursted O(NumGridCells * Lights.Length) scan inside RimWorld 1.7 GlowGrid.GlowGridUpdate_First():
/// 1. Tracks sparse dirty cell indices on DirtyCell so normal lighting changes touch only the ~50-300 dirty cells
///    instead of iterating all 62,500-160,000 map cells.
/// 2. Maintains cached 16x16 spatial light buckets so each dirty cell sums only the 0-8 overlapping lights
///    instead of scanning all lights on the map.
/// 3. Dispatches ComputeGlowGridsJob only for dirty lights (inline on main thread when <= 4 dirty lights,
///    parallel via IJobParallelFor when > 4), skipping clean lights completely.
/// 4. Parallelizes full-map lighting combines on initial map load across rows.
/// 100% lossless: exact same flood-fill and ColorInt/Color32 accumulation math as vanilla.
/// </summary>
internal static class FastGlowGridOpt
{
    private sealed class GridState
    {
        public readonly List<int> DirtyCellIndices = new(256);
        public readonly List<int> DirtyLightIndices = new(32);
        public bool ForceFullCombine = true;
        public int LightsMutationGen = 1;
        public int CachedLightsGen = -1;
        public int CachedLightsLen = -1;
        public int BucketW;
        public int BucketH;
        public int[][] Buckets = Array.Empty<int[]>();
    }

    private struct DirtyGlowComputeJob : IJobParallelFor
    {
#pragma warning disable CS0649
        [NativeSetThreadIndex]
        public int threadIndex;
#pragma warning restore CS0649

        public ComputeGlowGridsJob inner;

        [ReadOnly]
        public NativeArray<int> dirtyIndices;

        public void Execute(int k)
        {
            computeJobThreadIdxRef!(ref inner) = threadIndex;
            inner.Execute(dirtyIndices[k]);
        }
    }

    private static readonly ConditionalWeakTable<GlowGrid, GridState> States = new();

    private static AccessTools.FieldRef<GlowGrid, Map>? mapRef;
    private static AccessTools.FieldRef<GlowGrid, CellIndices>? indicesRef;
    private static AccessTools.FieldRef<GlowGrid, NativeList<GlowLight>>? lightsRef;
    private static AccessTools.FieldRef<GlowGrid, NativeBitArray>? blockersRef;
    private static AccessTools.FieldRef<GlowGrid, UnsafeBitArray>? dirtyCellsRef;
    private static AccessTools.FieldRef<GlowGrid, NativeArray<Color32>>? accGlowRef;
    private static AccessTools.FieldRef<GlowGrid, NativeArray<Color32>>? accGlowNoCaveRef;
    private static AccessTools.FieldRef<GlowGrid, bool>? anyDirtyCellRef;
    private static AccessTools.FieldRef<GlowGrid, bool>? anyDirtyLightRef;
    private static AccessTools.FieldRef<GlowGrid, bool>? hasRunRef;
    private static FieldInfo? glowPoolField;
    private static FieldInfo? glowPoolInnerPoolField;
    private static AccessTools.FieldRef<NativeArray<GlowUniqueState>>? floodPoolRef;
    private static AccessTools.StructFieldRef<ComputeGlowGridsJob, int>? computeJobThreadIdxRef;

    public static void Install(Harmony harmony)
    {
        mapRef = ReflectionUtil.TryFieldRef<GlowGrid, Map>("map");
        indicesRef = ReflectionUtil.TryFieldRef<GlowGrid, CellIndices>("indices");
        lightsRef = ReflectionUtil.TryFieldRef<GlowGrid, NativeList<GlowLight>>("lights");
        blockersRef = ReflectionUtil.TryFieldRef<GlowGrid, NativeBitArray>("lightBlockers");
        dirtyCellsRef = ReflectionUtil.TryFieldRef<GlowGrid, UnsafeBitArray>("dirtyCells");
        accGlowRef = ReflectionUtil.TryFieldRef<GlowGrid, NativeArray<Color32>>("accumulatedGlow");
        accGlowNoCaveRef = ReflectionUtil.TryFieldRef<GlowGrid, NativeArray<Color32>>("accumulatedGlowNoCavePlants");
        anyDirtyCellRef = ReflectionUtil.TryFieldRef<GlowGrid, bool>("anyDirtyCell");
        anyDirtyLightRef = ReflectionUtil.TryFieldRef<GlowGrid, bool>("anyDirtyLight");
        hasRunRef = ReflectionUtil.TryFieldRef<GlowGrid, bool>("hasRunInitially");

        glowPoolField = AccessTools.Field(typeof(GlowGrid), "glowPool");
        glowPoolInnerPoolField = glowPoolField != null ? AccessTools.Field(glowPoolField.FieldType, "pool") : null;

        Type? floodPoolType = AccessTools.Inner(typeof(GlowGrid), "FloodFillerPool");
        FieldInfo? fFloodPool = floodPoolType != null ? AccessTools.Field(floodPoolType, "pool") : null;
        if (fFloodPool != null)
        {
            floodPoolRef = AccessTools.StaticFieldRefAccess<NativeArray<GlowUniqueState>>(fFloodPool);
        }

        FieldInfo? fThreadIdx = AccessTools.Field(typeof(ComputeGlowGridsJob), "threadIndex");
        if (fThreadIdx != null)
        {
            computeJobThreadIdxRef = AccessTools.StructFieldRefAccess<ComputeGlowGridsJob, int>(fThreadIdx);
        }

        MethodInfo? mUpdate = AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First), Type.EmptyTypes);
        MethodInfo? mDirtyCell = AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.DirtyCell), new[] { typeof(IntVec3) });

        if (mapRef == null
            || indicesRef == null
            || lightsRef == null
            || blockersRef == null
            || dirtyCellsRef == null
            || accGlowRef == null
            || accGlowNoCaveRef == null
            || anyDirtyCellRef == null
            || anyDirtyLightRef == null
            || hasRunRef == null
            || glowPoolField == null
            || glowPoolInnerPoolField == null
            || floodPoolRef == null
            || computeJobThreadIdxRef == null
            || mUpdate == null
            || mDirtyCell == null)
        {
            return;
        }

        harmony.Patch(mUpdate, prefix: new HarmonyMethod(typeof(FastGlowGridOpt), nameof(GlowGridUpdatePrefix)));
        harmony.Patch(mDirtyCell, prefix: new HarmonyMethod(typeof(FastGlowGridOpt), nameof(DirtyCellPrefix)));

        PatchLightMutationPostfix(harmony, AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.RegisterGlower), new[] { typeof(CompGlower) }));
        PatchLightMutationPostfix(harmony, AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.DeRegisterGlower), new[] { typeof(CompGlower) }));
        PatchLightMutationPostfix(harmony, AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.RegisterTerrain), new[] { typeof(IntVec3) }));
        PatchLightMutationPostfix(harmony, AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.DeregisterTerrain), new[] { typeof(IntVec3) }));
        PatchLightMutationPostfix(harmony, AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.RegisterCustomGlower), new[] { typeof(IntVec3), typeof(float), typeof(ColorInt), typeof(float), typeof(bool) }));
        PatchLightMutationPostfix(harmony, AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.DeregisterCustomGlower), new[] { typeof(int) }));

        MethodInfo? mDevDirty = AccessTools.DeclaredMethod(typeof(GlowGrid), nameof(GlowGrid.DevDirtyRect), new[] { typeof(CellRect) });
        if (mDevDirty != null)
        {
            harmony.Patch(mDevDirty, postfix: new HarmonyMethod(typeof(FastGlowGridOpt), nameof(OnDevDirtyRect)));
        }

        CompatManager.RegisterGuard(
            FeatureId.FastGlowGrid,
            mUpdate,
            GuardMode.StepAsideOnConflict,
            allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        GameLifecycleHooks.OnSessionReset += States.Clear;
    }

    private static void PatchLightMutationPostfix(Harmony h, MethodInfo? m)
    {
        if (m != null)
        {
            h.Patch(m, postfix: new HarmonyMethod(typeof(FastGlowGridOpt), nameof(OnLightsMutated)));
        }
    }

    private static void OnLightsMutated(GlowGrid __instance)
    {
        if (__instance != null)
        {
            States.GetOrCreateValue(__instance).LightsMutationGen++;
        }
    }

    private static void OnDevDirtyRect(GlowGrid __instance)
    {
        if (__instance != null)
        {
            States.GetOrCreateValue(__instance).ForceFullCombine = true;
        }
    }

    private static void DirtyCellPrefix(GlowGrid __instance, IntVec3 cell)
    {
        if (__instance == null)
        {
            return;
        }

        GridState st = States.GetOrCreateValue(__instance);
        if (!CompatManager.IsActive(FeatureId.FastGlowGrid))
        {
            st.ForceFullCombine = true;
            return;
        }

        if (!hasRunRef!(__instance))
        {
            return;
        }

        UnsafeBitArray dirty = dirtyCellsRef!(__instance);
        if (!dirty.IsCreated)
        {
            return;
        }

        int idx = indicesRef!(__instance).CellToIndex(cell);
        if ((uint)idx < (uint)dirty.Length && !dirty.IsSet(idx))
        {
            st.DirtyCellIndices.Add(idx);
        }
    }

    private static void EnsureSpatialBuckets(GridState st, NativeList<GlowLight> lights, IntVec3 mapSize)
    {
        int lightLen = lights.Length;
        if (st.CachedLightsGen == st.LightsMutationGen && st.CachedLightsLen == lightLen)
        {
            return;
        }

        int bw = (mapSize.x + 15) >> 4;
        int bh = (mapSize.z + 15) >> 4;
        int totalBuckets = bw * bh;

        List<int>?[] temp = new List<int>?[totalBuckets];
        for (int i = 0; i < lightLen; i++)
        {
            CellRect rect = lights[i].AffectedRect;
            int minBx = rect.minX >> 4;
            int maxBx = rect.maxX >> 4;
            int minBz = rect.minZ >> 4;
            int maxBz = rect.maxZ >> 4;

            if (minBx < 0) minBx = 0;
            if (minBz < 0) minBz = 0;
            if (maxBx >= bw) maxBx = bw - 1;
            if (maxBz >= bh) maxBz = bh - 1;

            for (int bz = minBz; bz <= maxBz; bz++)
            {
                int rowOff = bz * bw;
                for (int bx = minBx; bx <= maxBx; bx++)
                {
                    int bIdx = rowOff + bx;
                    List<int>? list = temp[bIdx];
                    if (list == null)
                    {
                        list = new List<int>(4);
                        temp[bIdx] = list;
                    }
                    list.Add(i);
                }
            }
        }

        var built = new int[totalBuckets][];
        for (int i = 0; i < totalBuckets; i++)
        {
            List<int>? list = temp[i];
            built[i] = list != null ? list.ToArray() : Array.Empty<int>();
        }

        st.BucketW = bw;
        st.BucketH = bh;
        st.Buckets = built;
        st.CachedLightsGen = st.LightsMutationGen;
        st.CachedLightsLen = lightLen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddColorsFast(ref Color32 existingSum, in Color32 toAdd, float overlightRadius)
    {
        if (toAdd.r == 0 && toAdd.g == 0 && toAdd.b == 0)
        {
            return;
        }

        float dist = toAdd.a;
        ColorInt colorInt = toAdd.AsColorInt();
        colorInt.ClampToNonNegative();
        colorInt.a = 0;
        if (colorInt.r > 0 || colorInt.g > 0 || colorInt.b > 0)
        {
            ColorInt sum = existingSum.AsColorInt();
            sum += colorInt;
            if (dist < overlightRadius)
            {
                sum.a = 1;
            }
            sum.ProjectToColor32Fast(out Color32 outColor);
            existingSum = outColor;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CombineSingleCell(
        int cellIdx,
        int x,
        int z,
        int[] bucket,
        NativeList<GlowLight> lights,
        NativeList<LocalGlowArea> glowPoolList,
        NativeArray<Color32> accGlow,
        NativeArray<Color32> accGlowNoCave)
    {
        if (bucket.Length == 0)
        {
            accGlow[cellIdx] = default;
            accGlowNoCave[cellIdx] = default;
            return;
        }

        var world = new IntVec3(x, 0, z);
        Color32 sumAll = default;
        Color32 sumNoCave = default;

        for (int j = 0; j < bucket.Length; j++)
        {
            GlowLight gl = lights[bucket[j]];
            if (gl.AffectedRect.Contains(world))
            {
                int localIdx = gl.WorldToLocalIndex(in world);
                Color32 toAdd = glowPoolList[gl.localGlowPoolIndex].colors[localIdx];
                AddColorsFast(ref sumAll, in toAdd, gl.overlightRadius);
                if (!gl.isCavePlant)
                {
                    AddColorsFast(ref sumNoCave, in toAdd, gl.overlightRadius);
                }
            }
        }

        accGlow[cellIdx] = sumAll;
        accGlowNoCave[cellIdx] = sumNoCave;
    }

    private static bool GlowGridUpdatePrefix(GlowGrid __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastGlowGrid))
        {
            return true;
        }

        try
        {
            NativeArray<Color32> accGlow = accGlowRef!(__instance);
            NativeArray<Color32> accGlowNoCave = accGlowNoCaveRef!(__instance);
            if (!accGlow.IsCreated || !accGlowNoCave.IsCreated)
            {
                return false;
            }

            ref bool anyDirtyLight = ref anyDirtyLightRef!(__instance);
            ref bool anyDirtyCell = ref anyDirtyCellRef!(__instance);
            ref bool hasRun = ref hasRunRef!(__instance);

            if (!anyDirtyLight && !anyDirtyCell)
            {
                if (!hasRun)
                {
                    mapRef!(__instance).mapDrawer.WholeMapChanged(MapMeshFlagDefOf.GroundGlow);
                    hasRun = true;
                }
                CompatManager.RecordSkip(FeatureId.FastGlowGrid);
                return false;
            }

            Map map = mapRef!(__instance);
            CellIndices indices = indicesRef!(__instance);
            NativeList<GlowLight> lights = lightsRef!(__instance);
            object? glowPoolObj = glowPoolField!.GetValue(__instance);
            if (glowPoolObj == null)
            {
                return true;
            }
            var glowPoolList = (NativeList<LocalGlowArea>)glowPoolInnerPoolField!.GetValue(glowPoolObj)!;
            GridState st = States.GetOrCreateValue(__instance);

            // 1. Dirty-only ComputeGlowGridsJob
            if (anyDirtyLight)
            {
                List<int> dirtyLights = st.DirtyLightIndices;
                dirtyLights.Clear();
                int lCount = lights.Length;
                for (int i = 0; i < lCount; i++)
                {
                    if (lights[i].dirty)
                    {
                        dirtyLights.Add(i);
                    }
                }

                int dCount = dirtyLights.Count;
                if (dCount > 0)
                {
                    var computeJob = new ComputeGlowGridsJob
                    {
                        lights = lights,
                        indices = indices,
                        lightBlockers = blockersRef!(__instance),
                        statePool = floodPoolRef!(),
                        glowPool = glowPoolList,
                        mapSize = map.Size
                    };

                    if (dCount <= 4 || UnityData.MaxJobWorkerThreadCount <= 1)
                    {
                        computeJobThreadIdxRef!(ref computeJob) = 0;
                        for (int k = 0; k < dCount; k++)
                        {
                            computeJob.Execute(dirtyLights[k]);
                        }
                    }
                    else
                    {
                        var nativeDirty = new NativeArray<int>(dCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                        try
                        {
                            for (int k = 0; k < dCount; k++)
                            {
                                nativeDirty[k] = dirtyLights[k];
                            }

                            var wrapper = new DirtyGlowComputeJob
                            {
                                inner = computeJob,
                                dirtyIndices = nativeDirty
                            };
                            int batch = Math.Max(1, dCount / Math.Max(1, UnityData.MaxJobWorkerThreadCount));
                            wrapper.Schedule(dCount, batch).Complete();
                        }
                        finally
                        {
                            nativeDirty.Dispose();
                        }
                    }

                    dirtyLights.Clear();
                }

                anyDirtyLight = false;
            }

            // 2. Sparse / bucketed CombineColors
            if (anyDirtyCell)
            {
                UnsafeBitArray dirtyCells = dirtyCellsRef!(__instance);
                IntVec3 mapSize = map.Size;
                int sizeX = mapSize.x;
                int sizeZ = mapSize.z;
                int numCells = indices.NumGridCells;

                EnsureSpatialBuckets(st, lights, mapSize);
                int bw = st.BucketW;
                int[][] buckets = st.Buckets;

                bool allDirty = !hasRun;
                List<int> sparseList = st.DirtyCellIndices;

                if (allDirty || st.ForceFullCombine || sparseList.Count > (numCells >> 2))
                {
                    if (lights.Length == 0)
                    {
                        if (allDirty)
                        {
                            for (int i = 0; i < numCells; i++)
                            {
                                accGlow[i] = default;
                                accGlowNoCave[i] = default;
                            }
                        }
                        else
                        {
                            for (int i = 0; i < numCells; i++)
                            {
                                if (dirtyCells.IsSet(i))
                                {
                                    accGlow[i] = default;
                                    accGlowNoCave[i] = default;
                                }
                            }
                        }
                    }
                    else if (allDirty)
                    {
                        Parallel.For(0, sizeZ, z =>
                        {
                            int rowBase = z * sizeX;
                            int bucketRow = (z >> 4) * bw;
                            for (int x = 0; x < sizeX; x++)
                            {
                                CombineSingleCell(
                                    rowBase + x,
                                    x,
                                    z,
                                    buckets[bucketRow + (x >> 4)],
                                    lights,
                                    glowPoolList,
                                    accGlow,
                                    accGlowNoCave);
                            }
                        });
                    }
                    else
                    {
                        for (int z = 0; z < sizeZ; z++)
                        {
                            int rowBase = z * sizeX;
                            int bucketRow = (z >> 4) * bw;
                            for (int x = 0; x < sizeX; x++)
                            {
                                int idx = rowBase + x;
                                if (dirtyCells.IsSet(idx))
                                {
                                    CombineSingleCell(
                                        idx,
                                        x,
                                        z,
                                        buckets[bucketRow + (x >> 4)],
                                        lights,
                                        glowPoolList,
                                        accGlow,
                                        accGlowNoCave);
                                }
                            }
                        }
                    }

                    dirtyCells.Clear();
                    sparseList.Clear();
                    st.ForceFullCombine = false;
                }
                else
                {
                    int sCount = sparseList.Count;
                    for (int k = 0; k < sCount; k++)
                    {
                        int idx = sparseList[k];
                        if ((uint)idx >= (uint)numCells || !dirtyCells.IsSet(idx))
                        {
                            continue;
                        }

                        dirtyCells.Set(idx, false);
                        int z = idx / sizeX;
                        int x = idx - z * sizeX;
                        CombineSingleCell(
                            idx,
                            x,
                            z,
                            buckets[(z >> 4) * bw + (x >> 4)],
                            lights,
                            glowPoolList,
                            accGlow,
                            accGlowNoCave);
                    }
                    sparseList.Clear();
                }

                anyDirtyCell = false;
            }

            if (!hasRun)
            {
                map.mapDrawer.WholeMapChanged(MapMeshFlagDefOf.GroundGlow);
                hasRun = true;
            }

            CompatManager.RecordHit(FeatureId.FastGlowGrid);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGlowGrid, ex);
            return true;
        }
    }
}
