using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class FastBeautyCellCalcOpt
{
    private struct TerrainBeautyEntry
    {
        public int Init;
        public bool HasOutdoors;
        public float Beauty;
        public float BeautyOutdoors;
    }

    private struct ThingBeautyEntry
    {
        public int Init;
        public bool HasOutdoors;
    }

    private sealed class MapBeautyCache
    {
        public readonly int NumCells;
        public readonly int[] CellGen;
        public readonly int[] Seq;
        public readonly int[] CachedGen;
        public readonly int[] CachedGlobalGen;
        public readonly float[] IndoorBeauty;
        public readonly float[] OutdoorBeauty;
        public readonly byte[] Flags; // 0=empty, 1=simple cached, 2=uncacheable (multi-cell/holder/minified)

        public MapBeautyCache(int numCells)
        {
            NumCells = numCells;
            CellGen = new int[numCells];
            Seq = new int[numCells];
            CachedGen = new int[numCells];
            CachedGlobalGen = new int[numCells];
            IndoorBeauty = new float[numCells];
            OutdoorBeauty = new float[numCells];
            Flags = new byte[numCells];
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, MapBeautyCache> MapBeautyCaches = new();
    private static AccessTools.FieldRef<ThingGrid, Map>? thingGridMapRef;
    private static AccessTools.FieldRef<TerrainGrid, Map>? terrainGridMapRef;
    private static AccessTools.FieldRef<RoofGrid, Map>? roofGridMapRef;
    private static AccessTools.FieldRef<PollutionGrid, Map>? pollutionGridMapRef;

    private static TerrainBeautyEntry[]? terrainTable;
    private static ThingBeautyEntry[]? thingTable;
    private static readonly object InitLock = new();
    private static int globalBeautyGen = 1;
    private static int sessionGen = 1;

    [ThreadStatic]
    private static Map? tlLastMap;

    [ThreadStatic]
    private static MapBeautyCache? tlLastMapCache;

    [ThreadStatic]
    private static int tlLastSessionGen;

    private static MethodInfo? mCellBeauty;
    private static MethodInfo? mFillCells;
    private static MethodInfo? mGetBeauty;
    private static volatile bool hasForeignGetBeauty;

    [ThreadStatic]
    private static List<(IntVec3 Cell, bool Outdoors)>? tlAvgCells;

    [ThreadStatic]
    private static HashSet<Thing>? tlCountedThings;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastBeautyCellCalc).SubId;

        mCellBeauty = AccessTools.DeclaredMethod(
            typeof(BeautyUtility),
            nameof(BeautyUtility.CellBeauty),
            new[] { typeof(IntVec3), typeof(Map), typeof(HashSet<Thing>) });
        if (mCellBeauty != null)
        {
            var hCell = new Harmony(baseId + ".cellbeauty");
            hCell.Patch(mCellBeauty, prefix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(CellBeautyPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastBeautyCellCalc,
                mCellBeauty,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hCell);
        }

        mFillCells = AccessTools.DeclaredMethod(
            typeof(BeautyUtility),
            nameof(BeautyUtility.FillBeautyRelevantCells),
            new[] { typeof(IntVec3), typeof(Map) });
        if (mFillCells != null)
        {
            var hFill = new Harmony(baseId + ".fillcells");
            hFill.Patch(mFillCells, prefix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(FillCellsPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, mFillCells, GuardMode.StepAsideOnConflict, subHarmony: hFill);
        }

        MethodInfo? avgBeauty = AccessTools.DeclaredMethod(
            typeof(BeautyUtility),
            nameof(BeautyUtility.AverageBeautyPerceptible),
            new[] { typeof(IntVec3), typeof(Map) });
        if (avgBeauty != null)
        {
            var hAvg = new Harmony(baseId + ".avgbeauty");
            hAvg.Patch(avgBeauty, prefix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(AverageBeautyPerceptiblePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, avgBeauty, GuardMode.StepAsideOnConflict, subHarmony: hAvg);
            if (mCellBeauty != null)
            {
                CompatManager.RegisterGuard(
                    FeatureId.FastBeautyCellCalc,
                    mCellBeauty,
                    GuardMode.StepAsideOnAnyForeignPatch,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hAvg);
            }
            if (mFillCells != null)
            {
                CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, mFillCells, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hAvg);
            }
        }

        mGetBeauty = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.GetBeauty), new[] { typeof(bool) });

        // Cell-local invalidation hooks (pure postfixes) for per-Map CellBeauty cache.
        thingGridMapRef = ReflectionUtil.TryFieldRef<ThingGrid, Map>("map");
        terrainGridMapRef = ReflectionUtil.TryFieldRef<TerrainGrid, Map>("map");
        roofGridMapRef = ReflectionUtil.TryFieldRef<RoofGrid, Map>("map");
        pollutionGridMapRef = ReflectionUtil.TryFieldRef<PollutionGrid, Map>("map");

        if (thingGridMapRef != null)
        {
            MethodInfo? mReg = AccessTools.DeclaredMethod(typeof(ThingGrid), nameof(ThingGrid.Register), new[] { typeof(Thing) });
            MethodInfo? mDereg = AccessTools.DeclaredMethod(typeof(ThingGrid), nameof(ThingGrid.Deregister), new[] { typeof(Thing), typeof(bool) });
            if (mReg != null) harmony.Patch(mReg, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnThingGridChange)));
            if (mDereg != null) harmony.Patch(mDereg, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnThingGridDeregister)));
        }
        if (terrainGridMapRef != null)
        {
            var pTerrC = new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnTerrainSet));
            MethodInfo? mSetTerr = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain), new[] { typeof(IntVec3), typeof(TerrainDef) });
            MethodInfo? mRemTop = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveTopLayer), new[] { typeof(IntVec3), typeof(bool) });
            MethodInfo? mSetFound = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetFoundation), new[] { typeof(IntVec3), typeof(TerrainDef) });
            MethodInfo? mRemFound = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveFoundation), new[] { typeof(IntVec3), typeof(bool) });
            MethodInfo? mSetTemp = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetTempTerrain), new[] { typeof(IntVec3), typeof(TerrainDef) });
            MethodInfo? mRemTemp = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveTempTerrain), new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
            MethodInfo? mRemGrav = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveGravshipTerrainUnsafe), new[] { typeof(IntVec3), typeof(int) });
            if (mSetTerr != null) harmony.Patch(mSetTerr, postfix: pTerrC);
            if (mRemTop != null) harmony.Patch(mRemTop, postfix: pTerrC);
            if (mSetFound != null) harmony.Patch(mSetFound, postfix: pTerrC);
            if (mRemFound != null) harmony.Patch(mRemFound, postfix: pTerrC);
            if (mSetTemp != null) harmony.Patch(mSetTemp, postfix: pTerrC);
            if (mRemTemp != null) harmony.Patch(mRemTemp, postfix: pTerrC);
            if (mRemGrav != null) harmony.Patch(mRemGrav, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnTerrainCellSet)));
        }
        if (roofGridMapRef != null)
        {
            MethodInfo? mSetRoof = AccessTools.DeclaredMethod(typeof(RoofGrid), nameof(RoofGrid.SetRoof), new[] { typeof(IntVec3), typeof(RoofDef) });
            if (mSetRoof != null) harmony.Patch(mSetRoof, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnRoofSet)));
        }
        if (pollutionGridMapRef != null)
        {
            MethodInfo? mSetPoll = AccessTools.DeclaredMethod(typeof(PollutionGrid), nameof(PollutionGrid.SetPolluted), new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
            if (mSetPoll != null) harmony.Patch(mSetPoll, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnPollutionSet)));
        }
        MethodInfo? mSlotAdd = AccessTools.DeclaredMethod(typeof(SlotGroup), nameof(SlotGroup.Notify_AddedCell), new[] { typeof(IntVec3) });
        MethodInfo? mSlotLost = AccessTools.DeclaredMethod(typeof(SlotGroup), nameof(SlotGroup.Notify_LostCell), new[] { typeof(IntVec3) });
        if (mSlotAdd != null) harmony.Patch(mSlotAdd, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnSlotGroupCellChange)));
        if (mSlotLost != null) harmony.Patch(mSlotLost, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnSlotGroupCellChange)));

        MethodInfo? mSetQuality = AccessTools.DeclaredMethod(typeof(CompQuality), nameof(CompQuality.SetQuality), new[] { typeof(QualityCategory), typeof(ArtGenerationContext?) });
        if (mSetQuality != null) harmony.Patch(mSetQuality, postfix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(OnGlobalBeautyMutation)));

        RefreshCompat();

        CompatManager.OnAuditCompleted += ResetTable;
        GameLifecycleHooks.OnSessionReset += ResetTable;
    }

    private static void RefreshCompat()
    {
        hasForeignGetBeauty = ReflectionUtil.HasForeignPatch(mGetBeauty);
    }

    private static void ResetTable()
    {
        RefreshCompat();
        Volatile.Write(ref terrainTable, null);
        Volatile.Write(ref thingTable, null);
        MapBeautyCaches.Clear();
        Interlocked.Increment(ref sessionGen);
        Interlocked.Increment(ref globalBeautyGen);
    }

    private static MapBeautyCache GetOrCreateMapBeautyCache(Map map)
    {
        int curSess = Volatile.Read(ref sessionGen);
        if (tlLastSessionGen == curSess && ReferenceEquals(tlLastMap, map) && tlLastMapCache != null)
        {
            return tlLastMapCache;
        }
        if (!MapBeautyCaches.TryGetValue(map, out MapBeautyCache? cache))
        {
            cache = MapBeautyCaches.GetValue(map, static m => new MapBeautyCache(m.cellIndices.NumGridCells));
        }
        tlLastSessionGen = curSess;
        tlLastMap = map;
        tlLastMapCache = cache;
        return cache;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void InvalidateBeautyCell(Map? map, IntVec3 c)
    {
        if (map == null || !c.InBounds(map)) return;
        if (!MapBeautyCaches.TryGetValue(map, out MapBeautyCache? cache)) return;
        int idx = map.cellIndices.CellToIndex(c);
        if ((uint)idx < (uint)cache.NumCells)
        {
            Interlocked.Increment(ref cache.CellGen[idx]);
        }
    }

    private static void OnThingGridChange(ThingGrid __instance, Thing t)
    {
        if (t == null) return;
        ThingCategory cat = t.def.category;
        if (cat != ThingCategory.Building && cat != ThingCategory.Item && cat != ThingCategory.Plant && cat != ThingCategory.Filth) return;
        Map? map = thingGridMapRef!(__instance);
        if (map == null || !MapBeautyCaches.TryGetValue(map, out MapBeautyCache? cache)) return;

        if (t.def.size.x == 1 && t.def.size.z == 1)
        {
            IntVec3 c = t.Position;
            if (c.InBounds(map))
            {
                int idx = map.cellIndices.CellToIndex(c);
                if ((uint)idx < (uint)cache.NumCells)
                {
                    Interlocked.Increment(ref cache.CellGen[idx]);
                }
            }
            return;
        }

        CellRect rect = t.OccupiedRect();
        int maxX = Math.Min(rect.maxX, map.Size.x - 1);
        int maxZ = Math.Min(rect.maxZ, map.Size.z - 1);
        int minX = Math.Max(rect.minX, 0);
        int minZ = Math.Max(rect.minZ, 0);
        for (int z = minZ; z <= maxZ; z++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                int idx = map.cellIndices.CellToIndex(x, z);
                if ((uint)idx < (uint)cache.NumCells)
                {
                    Interlocked.Increment(ref cache.CellGen[idx]);
                }
            }
        }
    }

    private static void OnThingGridDeregister(ThingGrid __instance, Thing t, bool doEvenIfDespawned)
    {
        if (t == null || (!t.Spawned && !doEvenIfDespawned)) return;
        OnThingGridChange(__instance, t);
    }

    private static void OnTerrainSet(TerrainGrid __instance, IntVec3 c) => InvalidateBeautyCell(terrainGridMapRef!(__instance), c);
    private static void OnTerrainCellSet(TerrainGrid __instance, IntVec3 cell) => InvalidateBeautyCell(terrainGridMapRef!(__instance), cell);
    private static void OnRoofSet(RoofGrid __instance, IntVec3 c) => InvalidateBeautyCell(roofGridMapRef!(__instance), c);
    private static void OnPollutionSet(PollutionGrid __instance, IntVec3 cell) => InvalidateBeautyCell(pollutionGridMapRef!(__instance), cell);
    private static void OnSlotGroupCellChange(SlotGroup __instance, IntVec3 c) => InvalidateBeautyCell(__instance?.parent?.Map, c);
    private static void OnGlobalBeautyMutation() => Interlocked.Increment(ref globalBeautyGen);

    private static ThingBeautyEntry[] EnsureThingTable(ushort indexNeeded)
    {
        ThingBeautyEntry[]? tbl = Volatile.Read(ref thingTable);
        if (tbl != null && indexNeeded < tbl.Length)
        {
            return tbl;
        }

        lock (InitLock)
        {
            tbl = thingTable;
            if (tbl != null && indexNeeded < tbl.Length)
            {
                return tbl;
            }
            int size = Math.Max(DefDatabase<ThingDef>.DefCount + 64, indexNeeded + 64);
            var next = new ThingBeautyEntry[size];
            if (tbl != null)
            {
                Array.Copy(tbl, next, tbl.Length);
            }
            Volatile.Write(ref thingTable, next);
            return next;
        }
    }

    private static float GetThingBeautyFast(Thing thing, ThingDef def, bool outdoors)
    {
        if (hasForeignGetBeauty || thing.GetType() == typeof(MinifiedThing))
        {
            return thing.GetBeauty(outdoors);
        }

        ushort idx = def.index;
        ThingBeautyEntry[] tbl = EnsureThingTable(idx);
        ref ThingBeautyEntry e = ref tbl[idx];
        if (Volatile.Read(ref e.Init) == 0)
        {
            e.HasOutdoors = def.StatBaseDefined(StatDefOf.BeautyOutdoors);
            Volatile.Write(ref e.Init, 1);
        }

        StatDef stat = (outdoors && e.HasOutdoors) ? StatDefOf.BeautyOutdoors : StatDefOf.Beauty;
        return thing.GetStatValue(stat);
    }

    private static TerrainBeautyEntry[] EnsureTerrainTable(ushort indexNeeded)
    {
        TerrainBeautyEntry[]? tbl = Volatile.Read(ref terrainTable);
        if (tbl != null && indexNeeded < tbl.Length)
        {
            return tbl;
        }

        lock (InitLock)
        {
            tbl = terrainTable;
            if (tbl != null && indexNeeded < tbl.Length)
            {
                return tbl;
            }
            int size = Math.Max(DefDatabase<TerrainDef>.DefCount + 32, indexNeeded + 32);
            var next = new TerrainBeautyEntry[size];
            if (tbl != null)
            {
                Array.Copy(tbl, next, tbl.Length);
            }
            Volatile.Write(ref terrainTable, next);
            return next;
        }
    }

    private static float GetTerrainBeauty(TerrainDef terrainDef, bool outdoors)
    {
        ushort idx = terrainDef.index;
        TerrainBeautyEntry[] tbl = EnsureTerrainTable(idx);
        ref TerrainBeautyEntry e = ref tbl[idx];
        if (Volatile.Read(ref e.Init) == 0)
        {
            bool hasOut = terrainDef.StatBaseDefined(StatDefOf.BeautyOutdoors);
            e.HasOutdoors = hasOut;
            e.Beauty = terrainDef.GetStatValueAbstract(StatDefOf.Beauty);
            e.BeautyOutdoors = hasOut ? terrainDef.GetStatValueAbstract(StatDefOf.BeautyOutdoors) : e.Beauty;
            Volatile.Write(ref e.Init, 1);
        }

        return (outdoors && e.HasOutdoors) ? e.BeautyOutdoors : e.Beauty;
    }

    private static float ComputeCellBeauty(IntVec3 c, Map map, HashSet<Thing>? countedThings, bool outdoors)
    {
        int cellIdx = map.cellIndices.CellToIndex(c);
        MapBeautyCache? cache = null;
        int curCellGen = 0;
        int curGlobalGen = Volatile.Read(ref globalBeautyGen);

        if (!hasForeignGetBeauty)
        {
            cache = GetOrCreateMapBeautyCache(map);
            if ((uint)cellIdx < (uint)cache.NumCells)
            {
                curCellGen = Volatile.Read(ref cache.CellGen[cellIdx]);
                int s1 = Volatile.Read(ref cache.Seq[cellIdx]);
                if ((s1 & 1) == 0 && s1 != 0)
                {
                    int cGen = cache.CachedGen[cellIdx];
                    int cGlob = cache.CachedGlobalGen[cellIdx];
                    byte cFlag = cache.Flags[cellIdx];
                    float inB = cache.IndoorBeauty[cellIdx];
                    float outB = cache.OutdoorBeauty[cellIdx];
                    Thread.MemoryBarrier();
                    if (Volatile.Read(ref cache.Seq[cellIdx]) == s1
                        && cGen == curCellGen
                        && cGlob == curGlobalGen
                        && cFlag == 1)
                    {
                        return outdoors ? outB : inB;
                    }
                }
            }
            else
            {
                cache = null;
            }
        }

        float openIn = 0f;
        float openOut = 0f;
        float fullIn = 0f;
        float fullOut = 0f;
        bool hasFullFill = false;
        bool cacheable = cache != null;
        bool roofed = map.roofGrid.Roofed(cellIdx);

        List<Thing> list = map.thingGrid.ThingsListAtFast(c);
        for (int i = 0; i < list.Count; i++)
        {
            Thing thing = list[i];
            ThingDef def = thing.def;
            ThingCategory cat = def.category;
            if (cat != ThingCategory.Building && cat != ThingCategory.Item && cat != ThingCategory.Plant && cat != ThingCategory.Filth)
            {
                continue;
            }

            if (def.size.x > 1 || def.size.z > 1 || thing is IThingHolder || thing is MinifiedThing)
            {
                cacheable = false;
            }

            if (countedThings != null && !countedThings.Add(thing))
            {
                continue;
            }

            if (def.EverHaulable)
            {
                SlotGroup? sg = thing.GetSlotGroup();
                if (sg != null && sg.parent != thing && sg.parent.IgnoreStoredThingsBeauty)
                {
                    continue;
                }
            }

            float bIn;
            float bOut;
            if (!cacheable)
            {
                bIn = GetThingBeautyFast(thing, def, outdoors);
                bOut = bIn;
            }
            else
            {
                ushort tidx = def.index;
                ThingBeautyEntry[] tbl = EnsureThingTable(tidx);
                ref ThingBeautyEntry te = ref tbl[tidx];
                if (Volatile.Read(ref te.Init) == 0)
                {
                    te.HasOutdoors = def.StatBaseDefined(StatDefOf.BeautyOutdoors);
                    Volatile.Write(ref te.Init, 1);
                }

                if (te.HasOutdoors)
                {
                    bIn = thing.GetStatValue(StatDefOf.Beauty);
                    bOut = thing.GetStatValue(StatDefOf.BeautyOutdoors);
                }
                else
                {
                    bIn = thing.GetStatValue(StatDefOf.Beauty);
                    bOut = bIn;
                }
            }

            if (def.filth != null && roofed)
            {
                bIn *= 0.3f;
                bOut *= 0.3f;
            }

            if (def.Fillage == FillCategory.Full)
            {
                hasFullFill = true;
                fullIn += bIn;
                fullOut += bOut;
            }
            else
            {
                openIn += bIn;
                openOut += bOut;
            }
        }

        float resultIn;
        float resultOut;
        if (hasFullFill)
        {
            resultIn = fullIn;
            resultOut = fullOut;
        }
        else
        {
            TerrainDef terrain = map.terrainGrid.TerrainAt(cellIdx);
            if (ModsConfig.BiotechActive && !terrain.BuildableByPlayer && c.IsPolluted(map))
            {
                openIn -= 1f;
                openOut -= 1f;
            }
            resultIn = openIn + GetTerrainBeauty(terrain, false);
            resultOut = openOut + GetTerrainBeauty(terrain, true);
        }

        if (cache != null)
        {
            int s0 = Volatile.Read(ref cache.Seq[cellIdx]);
            if ((s0 & 1) == 0 && Interlocked.CompareExchange(ref cache.Seq[cellIdx], s0 + 1, s0) == s0)
            {
                cache.CachedGen[cellIdx] = curCellGen;
                cache.CachedGlobalGen[cellIdx] = curGlobalGen;
                cache.IndoorBeauty[cellIdx] = resultIn;
                cache.OutdoorBeauty[cellIdx] = resultOut;
                cache.Flags[cellIdx] = (byte)(cacheable ? 1 : 2);
                Thread.MemoryBarrier();
                Volatile.Write(ref cache.Seq[cellIdx], s0 + 2);
            }
        }

        return outdoors ? resultOut : resultIn;
    }

    private static bool CellBeautyPrefix(IntVec3 c, Map map, HashSet<Thing>? countedThings, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBeautyCellCalc))
        {
            return true;
        }

        try
        {
            if (map == null || !c.InBounds(map))
            {
                return true;
            }

            bool outdoors = c.GetRoom(map)?.PsychologicallyOutdoors ?? true;
            __result = ComputeCellBeauty(c, map, countedThings, outdoors);
            CompatManager.RecordHit(FeatureId.FastBeautyCellCalc);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBeautyCellCalc, ex);
            return true;
        }
    }

    private static bool AverageBeautyPerceptiblePrefix(IntVec3 root, Map map, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBeautyCellCalc))
        {
            return true;
        }

        try
        {
            if (map == null || !root.IsValid || !root.InBounds(map))
            {
                CompatManager.RecordSkip(FeatureId.FastBeautyCellCalc);
                __result = 0f;
                return false;
            }

            Room? room = root.GetRoom(map);
            if (room == null)
            {
                CompatManager.RecordSkip(FeatureId.FastBeautyCellCalc);
                __result = 0f;
                return false;
            }

            HashSet<Thing> counted = tlCountedThings ??= new HashSet<Thing>(64);
            counted.Clear();

            float sum = 0f;
            int count = 0;

            if (room.IsDoorway)
            {
                BeautyUtility.FillBeautyRelevantCells(root, map);
                List<IntVec3> cells = BeautyUtility.beautyRelevantCells;
                count = cells.Count;
                for (int i = 0; i < count; i++)
                {
                    IntVec3 c = cells[i];
                    bool outdoors = c.GetRoom(map)?.PsychologicallyOutdoors ?? true;
                    sum += ComputeCellBeauty(c, map, counted, outdoors);
                }
            }
            else
            {
                List<(IntVec3 Cell, bool Outdoors)> cells = tlAvgCells ??= new List<(IntVec3, bool)>(256);
                cells.Clear();

                IntVec3[] pattern = GenRadial.RadialPattern;
                IntVec3[] adj = GenAdj.AdjacentCells;
                CellIndices cellIdxMap = map.cellIndices;
                FogGrid fogGrid = map.fogGrid;
                int sampleCount = BeautyUtility.SampleNumCells_Beauty;
                bool rootOutdoors = room.PsychologicallyOutdoors;

                for (int i = 0; i < sampleCount; i++)
                {
                    IntVec3 c = root + pattern[i];
                    if (!c.InBounds(map) || fogGrid.IsFogged(cellIdxMap.CellToIndex(c)))
                    {
                        continue;
                    }

                    Room? cellRoom = c.GetRoom(map);
                    if (cellRoom != room)
                    {
                        bool adjSame = false;
                        for (int j = 0; j < 8; j++)
                        {
                            if ((c + adj[j]).GetRoom(map) == room)
                            {
                                adjSame = true;
                                break;
                            }
                        }
                        if (!adjSame)
                        {
                            continue;
                        }
                    }

                    bool cellOutdoors = ReferenceEquals(cellRoom, room)
                        ? rootOutdoors
                        : (cellRoom?.PsychologicallyOutdoors ?? true);
                    cells.Add((c, cellOutdoors));
                }

                count = cells.Count;
                for (int i = 0; i < count; i++)
                {
                    var entry = cells[i];
                    sum += ComputeCellBeauty(entry.Cell, map, counted, entry.Outdoors);
                }
                cells.Clear();
            }

            counted.Clear();
            CompatManager.RecordHit(FeatureId.FastBeautyCellCalc);
            __result = count == 0 ? 0f : sum / count;
            return false;
        }
        catch (Exception ex)
        {
            tlAvgCells?.Clear();
            tlCountedThings?.Clear();
            CompatManager.ReportRuntimeError(FeatureId.FastBeautyCellCalc, ex);
            return true;
        }
    }

    private static bool FillCellsPrefix(IntVec3 root, Map map)
    {
        if (!CompatManager.IsActive(FeatureId.FastBeautyCellCalc))
        {
            return true;
        }

        try
        {
            Room? room = root.GetRoom(map);
            if (room != null && room.IsDoorway)
            {
                // Let vanilla handle multi-room doorway visibility.
                return true;
            }

            List<IntVec3> outCells = BeautyUtility.beautyRelevantCells;
            outCells.Clear();
            if (room == null)
            {
                CompatManager.RecordSkip(FeatureId.FastBeautyCellCalc);
                return false;
            }

            IntVec3[] pattern = GenRadial.RadialPattern;
            IntVec3[] adj = GenAdj.AdjacentCells;
            CellIndices cellIdxMap = map.cellIndices;
            FogGrid fogGrid = map.fogGrid;
            int sampleCount = BeautyUtility.SampleNumCells_Beauty;

            for (int i = 0; i < sampleCount; i++)
            {
                IntVec3 c = root + pattern[i];
                if (!c.InBounds(map) || fogGrid.IsFogged(cellIdxMap.CellToIndex(c)))
                {
                    continue;
                }

                if (c.GetRoom(map) != room)
                {
                    bool adjSame = false;
                    for (int j = 0; j < 8; j++)
                    {
                        if ((c + adj[j]).GetRoom(map) == room)
                        {
                            adjSame = true;
                            break;
                        }
                    }
                    if (!adjSame)
                    {
                        continue;
                    }
                }

                outCells.Add(c);
            }

            CompatManager.RecordHit(FeatureId.FastBeautyCellCalc);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBeautyCellCalc, ex);
            return true;
        }
    }
}
