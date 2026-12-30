using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class FastRoomSizeAndNeedsOpt
{
    private sealed class MapSpaceCache
    {
        public int Version = 1;
        public readonly long[] Packed;

        public MapSpaceCache(int numCells)
        {
            Packed = new long[numCells];
        }
    }

    private sealed class NeedArraySnapshot
    {
        public List<Need>? SourceList;
        public int Ver;
        public int Count;
        public Need?[] ByDefIndex = Array.Empty<Need?>();
    }

    private sealed class NeedHolder
    {
        public NeedArraySnapshot? Current;
    }

    private static readonly ConditionalWeakTable<Map, MapSpaceCache> MapSpaceCaches = new();
    private static readonly ConditionalWeakTable<Pawn_NeedsTracker, NeedHolder> NeedsCaches = new();

    private static AccessTools.FieldRef<Need, Pawn>? needPawnRef;
    private static AccessTools.FieldRef<RegionGrid, Region[]>? regionGridArrRef;
    private static AccessTools.FieldRef<RegionAndRoomUpdater, Map>? updaterMapRef;
    private static AccessTools.FieldRef<RoofGrid, Map>? roofMapRef;
    private static AccessTools.FieldRef<SimpleCurve>? spaceCurveRef;
    private static float curveMaxX = 100f;
    private static float curveMaxY = 1f;
    private static bool hasCurveMaxCap;

    private static AccessTools.FieldRef<Pawn_NeedsTracker, List<Need>>? needsListRef;
    private static AccessTools.FieldRef<List<Need>, int>? needListVerRef;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastRoomSizeAndNeeds).SubId;

        // Sub-patch A: Need_RoomSize.SpacePerceptibleNow
        needPawnRef = ReflectionUtil.TryFieldRef<Need, Pawn>("pawn")
            ?? throw new InvalidOperationException("Need.pawn not found.");
        regionGridArrRef = ReflectionUtil.TryFieldRef<RegionGrid, Region[]>("regionGrid")
            ?? throw new InvalidOperationException("RegionGrid.regionGrid not found.");
        updaterMapRef = ReflectionUtil.TryFieldRef<RegionAndRoomUpdater, Map>("map")
            ?? throw new InvalidOperationException("RegionAndRoomUpdater.map not found.");
        roofMapRef = ReflectionUtil.TryFieldRef<RoofGrid, Map>("map")
            ?? throw new InvalidOperationException("RoofGrid.map not found.");

        FieldInfo fCurve = AccessTools.Field(typeof(Need_RoomSize), "RoomCellCountSpaceCurve")
            ?? throw new InvalidOperationException("Need_RoomSize.RoomCellCountSpaceCurve not found.");
        spaceCurveRef = AccessTools.StaticFieldRefAccess<SimpleCurve>(fCurve);

        SimpleCurve curve = spaceCurveRef();
        if (curve != null && curve.PointsCount > 0)
        {
            CurvePoint last = curve[curve.PointsCount - 1];
            curveMaxX = last.x;
            curveMaxY = last.y;
            hasCurveMaxCap = true;
        }

        MethodInfo? mSpace = AccessTools.DeclaredMethod(typeof(Need_RoomSize), nameof(Need_RoomSize.SpacePerceptibleNow));
        if (mSpace != null)
        {
            var hRoom = new Harmony(baseId + ".roomsize");
            hRoom.Patch(mSpace, prefix: new HarmonyMethod(typeof(FastRoomSizeAndNeedsOpt), nameof(SpacePerceptibleNowPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastRoomSizeAndNeeds, mSpace, GuardMode.StepAsideOnConflict, subHarmony: hRoom);
        }

        MethodInfo? mRebuild = AccessTools.DeclaredMethod(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.RebuildAllRegionsAndRooms));
        if (mRebuild != null)
        {
            harmony.Patch(mRebuild, postfix: new HarmonyMethod(typeof(FastRoomSizeAndNeedsOpt), nameof(OnUpdaterRebuild)));
        }

        MethodInfo? mRebuildDirty = AccessTools.DeclaredMethod(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms));
        if (mRebuildDirty != null)
        {
            harmony.Patch(
                mRebuildDirty,
                prefix: new HarmonyMethod(typeof(FastRoomSizeAndNeedsOpt), nameof(OnUpdaterDirtyPrefix)),
                postfix: new HarmonyMethod(typeof(FastRoomSizeAndNeedsOpt), nameof(OnUpdaterDirtyPostfix)));
        }

        MethodInfo? mSetRoof = AccessTools.DeclaredMethod(typeof(RoofGrid), nameof(RoofGrid.SetRoof), new[] { typeof(IntVec3), typeof(RoofDef) });
        if (mSetRoof != null)
        {
            harmony.Patch(mSetRoof, postfix: new HarmonyMethod(typeof(FastRoomSizeAndNeedsOpt), nameof(OnRoofSet)));
        }

        MethodInfo? mRoomRoof = AccessTools.DeclaredMethod(typeof(Room), nameof(Room.Notify_RoofChanged));
        if (mRoomRoof != null)
        {
            harmony.Patch(mRoomRoof, postfix: new HarmonyMethod(typeof(FastRoomSizeAndNeedsOpt), nameof(OnRoomRoofChanged)));
        }

        // Sub-patch B: Pawn_NeedsTracker.TryGetNeed(NeedDef, out Need)
        needsListRef = ReflectionUtil.TryFieldRef<Pawn_NeedsTracker, List<Need>>("needs")
            ?? throw new InvalidOperationException("Pawn_NeedsTracker.needs not found.");
        needListVerRef = ReflectionUtil.TryListVersionRef<Need>()
            ?? throw new InvalidOperationException("List<Need>._version not found.");

        MethodInfo? mTryNeed = AccessTools.DeclaredMethod(
            typeof(Pawn_NeedsTracker),
            nameof(Pawn_NeedsTracker.TryGetNeed),
            new[] { typeof(NeedDef), typeof(Need).MakeByRefType() });
        if (mTryNeed != null)
        {
            var hNeeds = new Harmony(baseId + ".needs");
            hNeeds.Patch(mTryNeed, prefix: new HarmonyMethod(typeof(FastRoomSizeAndNeedsOpt), nameof(TryGetNeedPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastRoomSizeAndNeeds, mTryNeed, GuardMode.StepAsideOnConflict, subHarmony: hNeeds);
        }
    }

    private static void InvalidateMap(Map? map)
    {
        if (map != null && MapSpaceCaches.TryGetValue(map, out MapSpaceCache? cache))
        {
            Interlocked.Increment(ref cache.Version);
        }
    }

    private static void OnUpdaterRebuild(RegionAndRoomUpdater __instance) => InvalidateMap(updaterMapRef!(__instance));

    private static void OnUpdaterDirtyPrefix(RegionAndRoomUpdater __instance, out bool __state)
    {
        __state = __instance != null && __instance.Enabled && __instance.AnythingToRebuild;
    }

    private static void OnUpdaterDirtyPostfix(RegionAndRoomUpdater __instance, bool __state)
    {
        if (__state && __instance != null)
        {
            InvalidateMap(updaterMapRef!(__instance));
        }
    }

    private static void OnRoofSet(RoofGrid __instance) => InvalidateMap(roofMapRef!(__instance));

    private static void OnRoomRoofChanged(Room __instance) => InvalidateMap(__instance.Map);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Room? GetRoomAtFast(Region[] grid, int sizeX, int sizeZ, int x, int z)
    {
        if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ)
        {
            return null;
        }
        Region? reg = grid[z * sizeX + x];
        return reg != null && reg.valid ? reg.Room : null;
    }

    private static bool SpacePerceptibleNowPrefix(Need_RoomSize __instance, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastRoomSizeAndNeeds))
        {
            return true;
        }

        try
        {
            Pawn pawn = needPawnRef!(__instance);
            if (!pawn.Spawned)
            {
                CompatManager.RecordSkip(FeatureId.FastRoomSizeAndNeeds);
                __result = 1f;
                return false;
            }

            Map? map = pawn.Map;
            if (map == null || map.Disposed || (map.regionAndRoomUpdater.Enabled && map.regionAndRoomUpdater.AnythingToRebuild))
            {
                return true;
            }

            IntVec3 pos = pawn.Position;
            int sizeX = map.Size.x;
            int sizeZ = map.Size.z;
            if ((uint)pos.x >= (uint)sizeX || (uint)pos.z >= (uint)sizeZ)
            {
                return true;
            }

            int numCells = sizeX * sizeZ;
            MapSpaceCache cache = MapSpaceCaches.GetValue(map, _ => new MapSpaceCache(numCells));
            if (cache.Packed.Length != numCells)
            {
                return true;
            }

            int cellIdx = pos.z * sizeX + pos.x;
            int ver = Volatile.Read(ref cache.Version);
            long packed = Volatile.Read(ref cache.Packed[cellIdx]);
            if ((int)(packed >> 32) == ver)
            {
                __result = BitConverter.Int32BitsToSingle((int)packed);
                CompatManager.RecordSkip(FeatureId.FastRoomSizeAndNeeds);
                return false;
            }

            Region[] grid = regionGridArrRef!(map.regionGrid);
            Room? r0 = null;
            Room? r1 = null;
            Room? r2 = null;
            Room? r3 = null;
            Room? r4 = null;
            int rc = 0;

            for (int i = 0; i < 5; i++)
            {
                IntVec3 offset = GenRadial.RadialPattern[i];
                Room? room = GetRoomAtFast(grid, sizeX, sizeZ, pos.x + offset.x, pos.z + offset.z);
                if (room == null)
                {
                    continue;
                }

                if (i == 0 && room.PsychologicallyOutdoors)
                {
                    long val = ((long)ver << 32) | (uint)BitConverter.SingleToInt32Bits(1f);
                    Volatile.Write(ref cache.Packed[cellIdx], val);
                    __result = 1f;
                    CompatManager.RecordHit(FeatureId.FastRoomSizeAndNeeds);
                    return false;
                }

                if (i == 0 || (!room.IsDoorway && !room.PsychologicallyOutdoors))
                {
                    if (!ReferenceEquals(room, r0)
                        && !ReferenceEquals(room, r1)
                        && !ReferenceEquals(room, r2)
                        && !ReferenceEquals(room, r3)
                        && !ReferenceEquals(room, r4))
                    {
                        switch (rc)
                        {
                            case 0: r0 = room; break;
                            case 1: r1 = room; break;
                            case 2: r2 = room; break;
                            case 3: r3 = room; break;
                            case 4: r4 = room; break;
                        }
                        rc++;
                    }
                }
            }

            float score;
            if (rc == 0)
            {
                score = spaceCurveRef!().Evaluate(0f);
            }
            else
            {
                int count = 0;
                int sampleCells = Need_RoomSize.SampleNumCells;
                if (rc == 1)
                {
                    for (int j = 0; j < sampleCells; j++)
                    {
                        IntVec3 off = GenRadial.RadialPattern[j];
                        if (ReferenceEquals(GetRoomAtFast(grid, sizeX, sizeZ, pos.x + off.x, pos.z + off.z), r0))
                        {
                            count++;
                            if (hasCurveMaxCap && count >= curveMaxX)
                            {
                                __result = curveMaxY;
                                long val = ((long)ver << 32) | (uint)BitConverter.SingleToInt32Bits(curveMaxY);
                                Volatile.Write(ref cache.Packed[cellIdx], val);
                                CompatManager.RecordHit(FeatureId.FastRoomSizeAndNeeds);
                                return false;
                            }
                        }
                    }
                }
                else
                {
                    for (int j = 0; j < sampleCells; j++)
                    {
                        IntVec3 off = GenRadial.RadialPattern[j];
                        Room? rm = GetRoomAtFast(grid, sizeX, sizeZ, pos.x + off.x, pos.z + off.z);
                        if (rm != null && (ReferenceEquals(rm, r0)
                            || ReferenceEquals(rm, r1)
                            || ReferenceEquals(rm, r2)
                            || ReferenceEquals(rm, r3)
                            || ReferenceEquals(rm, r4)))
                        {
                            count++;
                            if (hasCurveMaxCap && count >= curveMaxX)
                            {
                                __result = curveMaxY;
                                long val = ((long)ver << 32) | (uint)BitConverter.SingleToInt32Bits(curveMaxY);
                                Volatile.Write(ref cache.Packed[cellIdx], val);
                                CompatManager.RecordHit(FeatureId.FastRoomSizeAndNeeds);
                                return false;
                            }
                        }
                    }
                }

                score = spaceCurveRef!().Evaluate(count);
            }

            long packedScore = ((long)ver << 32) | (uint)BitConverter.SingleToInt32Bits(score);
            Volatile.Write(ref cache.Packed[cellIdx], packedScore);
            __result = score;
            CompatManager.RecordHit(FeatureId.FastRoomSizeAndNeeds);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastRoomSizeAndNeeds, ex);
            return true;
        }
    }

    private static NeedArraySnapshot GetOrBuildNeedSnapshot(Pawn_NeedsTracker tracker, List<Need> list, int ver, int count)
    {
        NeedHolder holder = NeedsCaches.GetOrCreateValue(tracker);
        NeedArraySnapshot? existing = Volatile.Read(ref holder.Current);
        if (existing != null
            && ReferenceEquals(existing.SourceList, list)
            && existing.Ver == ver
            && existing.Count == count)
        {
            return existing;
        }

        int maxIdx = 0;
        for (int i = 0; i < count; i++)
        {
            Need n = list[i];
            if (n.def != null && n.def.index > maxIdx)
            {
                maxIdx = n.def.index;
            }
        }

        Need?[] arr = new Need?[maxIdx + 1];
        for (int i = 0; i < count; i++)
        {
            Need n = list[i];
            if (n.def != null)
            {
                arr[n.def.index] ??= n;
            }
        }

        var rebuilt = new NeedArraySnapshot
        {
            SourceList = list,
            Ver = ver,
            Count = count,
            ByDefIndex = arr
        };

        Volatile.Write(ref holder.Current, rebuilt);
        return rebuilt;
    }

    private static bool TryGetNeedPrefix(Pawn_NeedsTracker __instance, NeedDef? def, out Need? need, ref bool __result)
    {
        need = null;
        if (!CompatManager.IsActive(FeatureId.FastRoomSizeAndNeeds))
        {
            return true;
        }

        try
        {
            List<Need> list = needsListRef!(__instance);
            int count = list.Count;
            if (def == null || count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastRoomSizeAndNeeds);
                __result = false;
                return false;
            }

            if (count <= 4)
            {
                for (int i = 0; i < count; i++)
                {
                    Need n = list[i];
                    if (n.def == def)
                    {
                        need = n;
                        __result = true;
                        CompatManager.RecordHit(FeatureId.FastRoomSizeAndNeeds);
                        return false;
                    }
                }
                __result = false;
                CompatManager.RecordSkip(FeatureId.FastRoomSizeAndNeeds);
                return false;
            }

            int ver = needListVerRef!(list);
            NeedArraySnapshot snap = GetOrBuildNeedSnapshot(__instance, list, ver, count);
            ushort idx = def.index;
            Need?[] arr = snap.ByDefIndex;
            if (idx < (uint)arr.Length)
            {
                Need? found = arr[idx];
                if (found != null)
                {
                    need = found;
                    __result = true;
                    CompatManager.RecordHit(FeatureId.FastRoomSizeAndNeeds);
                    return false;
                }
            }

            __result = false;
            CompatManager.RecordSkip(FeatureId.FastRoomSizeAndNeeds);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastRoomSizeAndNeeds, ex);
            return true;
        }
    }
}
