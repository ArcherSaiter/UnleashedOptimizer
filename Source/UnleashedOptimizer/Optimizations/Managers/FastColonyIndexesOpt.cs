using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class FastColonyIndexesOpt
{
    private sealed class MergeablesIndex
    {
        public int ExpectedVersion = -1;
        public readonly Dictionary<Thing, int> IndexByThing = new();
    }

    private sealed class GrowerIndex
    {
        public int AllBuildingsVersion = -1;
        public readonly List<Building_PlantGrower> Growers = new();
    }

    private static readonly ConditionalWeakTable<ListerMergeables, MergeablesIndex> MergeIndexTable = new();
    private static readonly ConditionalWeakTable<ListerBuildings, GrowerIndex> GrowerIndexTable = new();
    private static readonly ConditionalWeakTable<PollutionGrid, StrongBox<int>> PollutableCountTable = new();

    private static AccessTools.FieldRef<ListerMergeables, List<Thing>>? mergeablesRef;
    private static AccessTools.FieldRef<List<Thing>, int>? thingListVerRef;
    private static Func<ListerMergeables, Thing, bool>? shouldBeMergeable;

    private static AccessTools.FieldRef<List<Building>, int>? buildingListVerRef;
    private static AccessTools.FieldRef<ThingDef>? wantedPlantDefRef;
    private static Func<WorkGiver_Grower, IPlantToGrowSettable, Pawn, bool>? extraRequirements;

    private static AccessTools.FieldRef<PollutionGrid, Map>? pollutionMapRef;
    private static AccessTools.FieldRef<TerrainGrid, Map>? terrainMapRef;
    private static AccessTools.FieldRef<EdificeGrid, Map>? edificeMapRef;

    private static readonly MethodInfo? ListThingRemove = typeof(List<Thing>).GetMethod(nameof(List<Thing>.Remove), new[] { typeof(Thing) });
    private static readonly MethodInfo? RemoveFromBackMethod = AccessTools.DeclaredMethod(typeof(FastColonyIndexesOpt), nameof(RemoveFromBack));

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastColonyIndexes).SubId;

        InstallMergeables(new Harmony(baseId + ".mergeables"));
        InstallGrowers(new Harmony(baseId + ".grower"));
        InstallPollution(new Harmony(baseId + ".pollution"));
        InstallTickList(new Harmony(baseId + ".ticklist"));
    }

    private static void InstallMergeables(Harmony sub)
    {
        mergeablesRef = ReflectionUtil.TryFieldRef<ListerMergeables, List<Thing>>("mergeables")
            ?? throw new InvalidOperationException("ListerMergeables.mergeables not found.");
        thingListVerRef = ReflectionUtil.TryListVersionRef<Thing>()
            ?? throw new InvalidOperationException("List<Thing>._version not found.");
        MethodInfo shouldMerge = AccessTools.DeclaredMethod(typeof(ListerMergeables), "ShouldBeMergeable", new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("ListerMergeables.ShouldBeMergeable not found.");
        shouldBeMergeable = AccessTools.MethodDelegate<Func<ListerMergeables, Thing, bool>>(shouldMerge);

        MethodInfo check = AccessTools.DeclaredMethod(typeof(ListerMergeables), "Check", new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("ListerMergeables.Check not found.");
        MethodInfo checkAdd = AccessTools.DeclaredMethod(typeof(ListerMergeables), "CheckAdd", new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("ListerMergeables.CheckAdd not found.");
        MethodInfo tryRemove = AccessTools.DeclaredMethod(typeof(ListerMergeables), "TryRemove", new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("ListerMergeables.TryRemove not found.");

        try
        {
            sub.Patch(check, prefix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(MergeCheckPrefix)));
            sub.Patch(checkAdd, prefix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(MergeCheckAddPrefix)));
            sub.Patch(tryRemove, prefix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(MergeTryRemovePrefix)));

            CompatManager.RegisterGuard(FeatureId.FastColonyIndexes, check, GuardMode.StepAsideOnConflict, subHarmony: sub);
            CompatManager.RegisterGuard(FeatureId.FastColonyIndexes, checkAdd, GuardMode.StepAsideOnConflict, subHarmony: sub);
            CompatManager.RegisterGuard(FeatureId.FastColonyIndexes, tryRemove, GuardMode.StepAsideOnConflict, subHarmony: sub);
        }
        catch (Exception ex)
        {
            sub.UnpatchAll(sub.Id);
            Log.Warning($"[UnleashedOptimizer] FastColonyIndexes.Mergeables disabled: {ex.Message}");
        }
    }

    private static MergeablesIndex EnsureMergeIndex(ListerMergeables lm, List<Thing> list)
    {
        MergeablesIndex idx = MergeIndexTable.GetOrCreateValue(lm);
        int ver = thingListVerRef!(list);
        if (idx.ExpectedVersion != ver)
        {
            idx.IndexByThing.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                Thing item = list[i];
                if (item != null && !idx.IndexByThing.ContainsKey(item))
                {
                    idx.IndexByThing.Add(item, i);
                }
            }
            idx.ExpectedVersion = ver;
        }
        return idx;
    }

    private static void AddIndexed(ListerMergeables lm, List<Thing> list, MergeablesIndex idx, Thing t)
    {
        if (!idx.IndexByThing.ContainsKey(t))
        {
            idx.IndexByThing.Add(t, list.Count);
            list.Add(t);
            idx.ExpectedVersion = thingListVerRef!(list);
        }
    }

    private static void SwapRemoveIndexed(List<Thing> list, MergeablesIndex idx, Thing t)
    {
        if (!idx.IndexByThing.TryGetValue(t, out int pos))
        {
            return;
        }

        int lastIdx = list.Count - 1;
        if (pos != lastIdx)
        {
            Thing last = list[lastIdx];
            list[pos] = last;
            idx.IndexByThing[last] = pos;
        }
        list.RemoveAt(lastIdx);
        idx.IndexByThing.Remove(t);
        idx.ExpectedVersion = thingListVerRef!(list);
    }

    private static bool MergeCheckPrefix(ListerMergeables __instance, Thing t)
    {
        if (!CompatManager.IsActive(FeatureId.FastColonyIndexes))
        {
            return true;
        }

        try
        {
            List<Thing> list = mergeablesRef!(__instance);
            MergeablesIndex idx = EnsureMergeIndex(__instance, list);
            if (shouldBeMergeable!(__instance, t))
            {
                AddIndexed(__instance, list, idx, t);
            }
            else
            {
                SwapRemoveIndexed(list, idx, t);
            }
            CompatManager.RecordHit(FeatureId.FastColonyIndexes);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastColonyIndexes, ex);
            return true;
        }
    }

    private static bool MergeCheckAddPrefix(ListerMergeables __instance, Thing t)
    {
        if (!CompatManager.IsActive(FeatureId.FastColonyIndexes))
        {
            return true;
        }

        try
        {
            if (shouldBeMergeable!(__instance, t))
            {
                List<Thing> list = mergeablesRef!(__instance);
                MergeablesIndex idx = EnsureMergeIndex(__instance, list);
                AddIndexed(__instance, list, idx, t);
            }
            CompatManager.RecordHit(FeatureId.FastColonyIndexes);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastColonyIndexes, ex);
            return true;
        }
    }

    private static bool MergeTryRemovePrefix(ListerMergeables __instance, Thing t)
    {
        if (!CompatManager.IsActive(FeatureId.FastColonyIndexes))
        {
            return true;
        }

        try
        {
            if (t.def.category == ThingCategory.Item)
            {
                List<Thing> list = mergeablesRef!(__instance);
                MergeablesIndex idx = EnsureMergeIndex(__instance, list);
                SwapRemoveIndexed(list, idx, t);
            }
            CompatManager.RecordHit(FeatureId.FastColonyIndexes);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastColonyIndexes, ex);
            return true;
        }
    }

    private static void InstallGrowers(Harmony sub)
    {
        buildingListVerRef = ReflectionUtil.TryListVersionRef<Building>()
            ?? throw new InvalidOperationException("List<Building>._version not found.");
        FieldInfo wantedField = AccessTools.Field(typeof(WorkGiver_Grower), "wantedPlantDef")
            ?? throw new InvalidOperationException("WorkGiver_Grower.wantedPlantDef not found.");
        wantedPlantDefRef = AccessTools.StaticFieldRefAccess<ThingDef>(wantedField);

        MethodInfo extraReqMethod = AccessTools.DeclaredMethod(typeof(WorkGiver_Grower), "ExtraRequirements", new[] { typeof(IPlantToGrowSettable), typeof(Pawn) })
            ?? throw new InvalidOperationException("WorkGiver_Grower.ExtraRequirements not found.");
        var dm = new DynamicMethod(
            "UO_GrowerExtraReq",
            typeof(bool),
            new[] { typeof(WorkGiver_Grower), typeof(IPlantToGrowSettable), typeof(Pawn) },
            typeof(WorkGiver_Grower),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, extraReqMethod);
        il.Emit(OpCodes.Ret);
        extraRequirements = (Func<WorkGiver_Grower, IPlantToGrowSettable, Pawn, bool>)dm.CreateDelegate(
            typeof(Func<WorkGiver_Grower, IPlantToGrowSettable, Pawn, bool>));

        MethodInfo potentialCells = AccessTools.DeclaredMethod(typeof(WorkGiver_Grower), nameof(WorkGiver_Grower.PotentialWorkCellsGlobal), new[] { typeof(Pawn) })
            ?? throw new InvalidOperationException("WorkGiver_Grower.PotentialWorkCellsGlobal not found.");
        MethodInfo addBuilding = AccessTools.DeclaredMethod(typeof(ListerBuildings), nameof(ListerBuildings.Add), new[] { typeof(Building) })
            ?? throw new InvalidOperationException("ListerBuildings.Add not found.");
        MethodInfo removeBuilding = AccessTools.DeclaredMethod(typeof(ListerBuildings), nameof(ListerBuildings.Remove), new[] { typeof(Building) })
            ?? throw new InvalidOperationException("ListerBuildings.Remove not found.");

        try
        {
            sub.Patch(potentialCells, prefix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(PotentialWorkCellsPrefix)));
            sub.Patch(addBuilding, postfix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(OnBuildingAdded)));
            sub.Patch(removeBuilding, postfix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(OnBuildingRemoved)));

            CompatManager.RegisterGuard(FeatureId.FastColonyIndexes, potentialCells, GuardMode.StepAsideOnConflict, subHarmony: sub);
        }
        catch (Exception ex)
        {
            sub.UnpatchAll(sub.Id);
            Log.Warning($"[UnleashedOptimizer] FastColonyIndexes.Grower disabled: {ex.Message}");
        }
    }

    private static GrowerIndex GetGrowers(ListerBuildings lb)
    {
        GrowerIndex gi = GrowerIndexTable.GetOrCreateValue(lb);
        List<Building> all = lb.allBuildingsColonist;
        int ver = buildingListVerRef!(all);
        if (gi.AllBuildingsVersion != ver)
        {
            gi.Growers.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] is Building_PlantGrower pg)
                {
                    gi.Growers.Add(pg);
                }
            }
            gi.AllBuildingsVersion = ver;
        }
        return gi;
    }

    private static void OnBuildingAdded(ListerBuildings __instance, Building b)
    {
        if (b is Building_PlantGrower pg && GrowerIndexTable.TryGetValue(__instance, out GrowerIndex? gi))
        {
            if (b.Faction == Faction.OfPlayer && !gi.Growers.Contains(pg))
            {
                gi.Growers.Add(pg);
            }
            gi.AllBuildingsVersion = buildingListVerRef!(__instance.allBuildingsColonist);
        }
    }

    private static void OnBuildingRemoved(ListerBuildings __instance, Building b)
    {
        if (b is Building_PlantGrower pg && GrowerIndexTable.TryGetValue(__instance, out GrowerIndex? gi))
        {
            gi.Growers.Remove(pg);
            gi.AllBuildingsVersion = buildingListVerRef!(__instance.allBuildingsColonist);
        }
    }

    private static bool PotentialWorkCellsPrefix(WorkGiver_Grower __instance, Pawn pawn, ref IEnumerable<IntVec3> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastColonyIndexes))
        {
            return true;
        }

        try
        {
            __result = IterateGrowerCells(__instance, pawn);
            CompatManager.RecordSkip(FeatureId.FastColonyIndexes);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastColonyIndexes, ex);
            return true;
        }
    }

    private static IEnumerable<IntVec3> IterateGrowerCells(WorkGiver_Grower wg, Pawn pawn)
    {
        Danger maxDanger = pawn.NormalMaxDanger();
        GrowerIndex gi = GetGrowers(pawn.Map.listerBuildings);
        List<Building_PlantGrower> growers = gi.Growers;

        for (int i = 0; i < growers.Count; i++)
        {
            Building_PlantGrower grower = growers[i];
            if (!grower.Spawned
                || !extraRequirements!(wg, grower, pawn)
                || grower.IsForbidden(pawn)
                || !pawn.CanReach(grower, PathEndMode.OnCell, maxDanger)
                || grower.IsBurning())
            {
                continue;
            }
            foreach (IntVec3 c in grower.OccupiedRect())
            {
                yield return c;
            }
            wantedPlantDefRef!() = null!;
        }

        wantedPlantDefRef!() = null!;
        List<Zone> zonesList = pawn.Map.zoneManager.AllZones;
        for (int i = 0; i < zonesList.Count; i++)
        {
            if (zonesList[i] is not Zone_Growing growZone)
            {
                continue;
            }
            if (growZone.cells.Count == 0)
            {
                Log.ErrorOnce("Grow zone has 0 cells: " + growZone, -563487);
                continue;
            }
            if (extraRequirements!(wg, growZone, pawn)
                && !growZone.ContainsStaticFire
                && pawn.CanReach(growZone.Cells[0], PathEndMode.OnCell, maxDanger))
            {
                for (int j = 0; j < growZone.cells.Count; j++)
                {
                    yield return growZone.cells[j];
                }
                wantedPlantDefRef!() = null!;
            }
        }
        wantedPlantDefRef!() = null!;
    }

    private static void InstallPollution(Harmony sub)
    {
        pollutionMapRef = ReflectionUtil.TryFieldRef<PollutionGrid, Map>("map")
            ?? throw new InvalidOperationException("PollutionGrid.map not found.");
        terrainMapRef = ReflectionUtil.TryFieldRef<TerrainGrid, Map>("map")
            ?? throw new InvalidOperationException("TerrainGrid.map not found.");
        edificeMapRef = ReflectionUtil.TryFieldRef<EdificeGrid, Map>("map")
            ?? throw new InvalidOperationException("EdificeGrid.map not found.");

        MethodInfo totalPercent = AccessTools.PropertyGetter(typeof(PollutionGrid), nameof(PollutionGrid.TotalPollutionPercent))
            ?? throw new InvalidOperationException("PollutionGrid.get_TotalPollutionPercent not found.");

        try
        {
            sub.Patch(totalPercent, prefix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(TotalPollutionPercentPrefix)));

            MethodInfo? terrainChanged = AccessTools.DeclaredMethod(typeof(TerrainGrid), "DoTerrainChangedEffects");
            if (terrainChanged != null)
            {
                sub.Patch(terrainChanged, postfix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(OnTerrainChanged)));
            }

            MethodInfo? edReg = AccessTools.DeclaredMethod(typeof(EdificeGrid), nameof(EdificeGrid.Register));
            if (edReg != null)
            {
                sub.Patch(edReg, postfix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(OnEdificeChanged)));
            }

            MethodInfo? edDereg = AccessTools.DeclaredMethod(typeof(EdificeGrid), nameof(EdificeGrid.DeRegister));
            if (edDereg != null)
            {
                sub.Patch(edDereg, postfix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(OnEdificeChanged)));
            }

            MethodInfo? pollExpose = AccessTools.DeclaredMethod(typeof(PollutionGrid), nameof(PollutionGrid.ExposeData));
            if (pollExpose != null)
            {
                sub.Patch(pollExpose, postfix: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(OnPollutionExposed)));
            }

            CompatManager.RegisterGuard(FeatureId.FastColonyIndexes, totalPercent, GuardMode.StepAsideOnConflict, subHarmony: sub);
        }
        catch (Exception ex)
        {
            sub.UnpatchAll(sub.Id);
            Log.Warning($"[UnleashedOptimizer] FastColonyIndexes.Pollution disabled: {ex.Message}");
        }
    }

    private static void InvalidatePollutionMap(Map? m)
    {
        if (m?.pollutionGrid != null && PollutableCountTable.TryGetValue(m.pollutionGrid, out StrongBox<int>? box))
        {
            Volatile.Write(ref box.Value, -1);
        }
    }

    private static void OnTerrainChanged(TerrainGrid __instance) => InvalidatePollutionMap(terrainMapRef!(__instance));
    private static void OnEdificeChanged(EdificeGrid __instance) => InvalidatePollutionMap(edificeMapRef!(__instance));

    private static void OnPollutionExposed(PollutionGrid __instance)
    {
        if (Scribe.mode == LoadSaveMode.LoadingVars && PollutableCountTable.TryGetValue(__instance, out StrongBox<int>? box))
        {
            Volatile.Write(ref box.Value, -1);
        }
    }

    private static bool TotalPollutionPercentPrefix(PollutionGrid __instance, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastColonyIndexes))
        {
            return true;
        }

        try
        {
            StrongBox<int> box = PollutableCountTable.GetValue(__instance, static _ => new StrongBox<int>(-1));
            int count = Volatile.Read(ref box.Value);
            if (count < 0)
            {
                Map map = pollutionMapRef!(__instance);
                int c = 0;
                foreach (IntVec3 cell in map.AllCells)
                {
                    if (__instance.EverPollutable(cell))
                    {
                        c++;
                    }
                }
                count = c;
                Volatile.Write(ref box.Value, count);
            }

            CompatManager.RecordHit(FeatureId.FastColonyIndexes);
            __result = count <= 0 ? 0f : (float)__instance.TotalPollution / (float)count;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastColonyIndexes, ex);
            return true;
        }
    }

    private static void InstallTickList(Harmony sub)
    {
        MethodInfo? tickMethod = AccessTools.DeclaredMethod(typeof(TickList), nameof(TickList.Tick));
        if (tickMethod == null || ListThingRemove == null || RemoveFromBackMethod == null)
        {
            return;
        }

        try
        {
            sub.Patch(tickMethod, transpiler: new HarmonyMethod(typeof(FastColonyIndexesOpt), nameof(TickListRemoveTranspiler)));
            CompatManager.RegisterGuard(FeatureId.FastColonyIndexes, tickMethod, GuardMode.StepAsideOnConflict, subHarmony: sub);
        }
        catch (Exception ex)
        {
            sub.UnpatchAll(sub.Id);
            Log.Warning($"[UnleashedOptimizer] FastColonyIndexes.TickList transpiler skipped safely: {ex.Message}");
        }
    }

    private static IEnumerable<CodeInstruction> TickListRemoveTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        int replaced = 0;

        for (int i = 0; i < list.Count; i++)
        {
            if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call) && list[i].Calls(ListThingRemove!))
            {
                list[i] = new CodeInstruction(OpCodes.Call, RemoveFromBackMethod!)
                    .MoveLabelsFrom(list[i])
                    .MoveBlocksFrom(list[i]);
                replaced++;
            }
        }

        if (replaced != 1)
        {
            throw new InvalidOperationException($"Expected 1 List<Thing>.Remove call in TickList.Tick, found {replaced}.");
        }

        return list;
    }

    private static bool RemoveFromBack(List<Thing> list, Thing item)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i], item))
            {
                list.RemoveAt(i);
                return true;
            }
        }
        return false;
    }
}
