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

    private static TerrainBeautyEntry[]? terrainTable;
    private static ThingBeautyEntry[]? thingTable;
    private static readonly object InitLock = new();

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
            CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, mCellBeauty, GuardMode.StepAsideOnConflict, subHarmony: hCell);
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
                CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, mCellBeauty, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hAvg);
            }
            if (mFillCells != null)
            {
                CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, mFillCells, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hAvg);
            }
        }

        mGetBeauty = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.GetBeauty), new[] { typeof(bool) });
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
    }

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
        float openSum = 0f;
        float fullSum = 0f;
        bool hasFullFill = false;

        int cellIdx = map.cellIndices.CellToIndex(c);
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
            if (countedThings != null && !countedThings.Add(thing))
            {
                continue;
            }

            // Check EverHaulable BEFORE GetSlotGroup() to skip expensive SlotGroupAt lookups on buildings, plants, and filth.
            if (def.EverHaulable)
            {
                SlotGroup? sg = thing.GetSlotGroup();
                if (sg != null && sg.parent != thing && sg.parent.IgnoreStoredThingsBeauty)
                {
                    continue;
                }
            }

            float b = GetThingBeautyFast(thing, def, outdoors);
            if (def.filth != null && roofed)
            {
                b *= 0.3f;
            }

            if (def.Fillage == FillCategory.Full)
            {
                hasFullFill = true;
                fullSum += b;
            }
            else
            {
                openSum += b;
            }
        }

        if (hasFullFill)
        {
            return fullSum;
        }

        TerrainDef terrain = map.terrainGrid.TerrainAt(cellIdx);
        if (ModsConfig.BiotechActive && !terrain.BuildableByPlayer && c.IsPolluted(map))
        {
            openSum -= 1f;
        }

        return openSum + GetTerrainBeauty(terrain, outdoors);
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
