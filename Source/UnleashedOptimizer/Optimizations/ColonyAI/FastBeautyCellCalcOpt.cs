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

    private static TerrainBeautyEntry[]? terrainTable;
    private static readonly object InitLock = new();

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastBeautyCellCalc).SubId;

        MethodInfo? cellBeauty = AccessTools.DeclaredMethod(
            typeof(BeautyUtility),
            nameof(BeautyUtility.CellBeauty),
            new[] { typeof(IntVec3), typeof(Map), typeof(HashSet<Thing>) });
        if (cellBeauty != null)
        {
            var hCell = new Harmony(baseId + ".cellbeauty");
            hCell.Patch(cellBeauty, prefix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(CellBeautyPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, cellBeauty, GuardMode.StepAsideOnConflict, subHarmony: hCell);
        }

        MethodInfo? fillCells = AccessTools.DeclaredMethod(
            typeof(BeautyUtility),
            nameof(BeautyUtility.FillBeautyRelevantCells),
            new[] { typeof(IntVec3), typeof(Map) });
        if (fillCells != null)
        {
            var hFill = new Harmony(baseId + ".fillcells");
            hFill.Patch(fillCells, prefix: new HarmonyMethod(typeof(FastBeautyCellCalcOpt), nameof(FillCellsPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastBeautyCellCalc, fillCells, GuardMode.StepAsideOnConflict, subHarmony: hFill);
        }

        CompatManager.OnAuditCompleted += ResetTable;
        GameLifecycleHooks.OnSessionReset += ResetTable;
    }

    private static void ResetTable()
    {
        Volatile.Write(ref terrainTable, null);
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

            float openSum = 0f;
            float fullSum = 0f;
            bool hasFullFill = false;

            int cellIdx = map.cellIndices.CellToIndex(c);
            bool outdoors = c.GetRoom(map)?.PsychologicallyOutdoors ?? true;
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

                float b = thing.GetBeauty(outdoors);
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
                CompatManager.RecordHit(FeatureId.FastBeautyCellCalc);
                __result = fullSum;
                return false;
            }

            TerrainDef terrain = map.terrainGrid.TerrainAt(cellIdx);
            if (ModsConfig.BiotechActive && !terrain.BuildableByPlayer && c.IsPolluted(map))
            {
                openSum -= 1f;
            }

            CompatManager.RecordHit(FeatureId.FastBeautyCellCalc);
            __result = openSum + GetTerrainBeauty(terrain, outdoors);
            return false;
        }
        catch (Exception ex)
        {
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
