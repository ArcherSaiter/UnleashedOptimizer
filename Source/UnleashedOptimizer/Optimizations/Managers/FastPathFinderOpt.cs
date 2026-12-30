using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using UnleashedOptimizer.Core;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.Managers;

/// <summary>
/// Eliminates five RimWorld 1.7 PathFinder engine bottlenecks in independent, 100%-lossless sub-patches:
/// 1. (.areasource) Clears AreaSource.areaToDeltas after UpdateIncrementally consumes them (fixes the
///    1.7 bug that caused PathFinderMapData.GatherData() to return true and wipe gridJobLookup every tick).
/// 2. (.resfilter) Filters PathFinderMapData reservation/haul-enroute callbacks to Blueprint and Frame
///    (the only things FactionSource inspects), preventing thousands of pointless cellDeltas per tick.
/// 3. (.calcgrid) Replaces the 1.25-3.2 MB calcGrid.Clear() memset per pathfind in PathFinderJob.Execute()
///    with O(1) generation-stamped CalcNode reuse and single-read node access.
/// 4. (.doorsblocked) Replaces the 187-480 KB providerCost/blocked Clear() memsets per pathfind in
///    PathGridDoorsBlockedJob.Execute() with sparse dirty-index clearing and hoisted pawn loop checks.
/// 5. (.complete) Replaces PathFinder.ForceCompleteScheduledJobs()'s per-tick Persistent NativeArray
///    allocation with a zero-allocation direct JobHandle.Complete() loop.
/// </summary>
internal static class FastPathFinderOpt
{
    private const int CostBlocked = 175;
    private const int MinDistToCheckBlocked = 32;

    private sealed class CalcGridStamp
    {
        public readonly ushort[] Stamps;
        public ushort CurGen;

        public CalcGridStamp(int length)
        {
            Stamps = new ushort[length];
        }
    }

    private static AccessTools.FieldRef<AreaSource, Dictionary<Area, List<IntVec3>>>? areaToDeltasRef;

    private static readonly ConcurrentDictionary<NativeArray<PathFinderJob.CalcNode>, CalcGridStamp> CalcGridStamps = new();
    private static readonly ConcurrentDictionary<NativeArray<ushort>, List<int>> DirtyProviderIndices = new();
    private static readonly ConcurrentDictionary<NativeArray<bool>, List<int>> DirtyBlockedIndices = new();

    private static Action<PathFinder>? completeScheduledJobsFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPathFinder).SubId;

        // Sub-patch A: AreaSource.UpdateIncrementally delta-clear bugfix
        areaToDeltasRef = ReflectionUtil.TryFieldRef<AreaSource, Dictionary<Area, List<IntVec3>>>("areaToDeltas");
        MethodInfo? mAreaUpdate = AccessTools.DeclaredMethod(
            typeof(AreaSource),
            nameof(AreaSource.UpdateIncrementally),
            new[] { typeof(IEnumerable<PathRequest>), typeof(List<IntVec3>) });
        if (areaToDeltasRef != null && mAreaUpdate != null)
        {
            var hArea = new Harmony(baseId + ".areasource");
            hArea.Patch(mAreaUpdate, postfix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(AreaSourceUpdatePostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(FeatureId.FastPathFinder, mAreaUpdate, GuardMode.ObserveCoexist, subHarmony: hArea);
        }

        // Sub-patch B: PathFinderMapData reservation / haul-enroute Blueprint/Frame filter
        MethodInfo? mNotifRes = AccessTools.DeclaredMethod(typeof(PathFinderMapData), "Notify_Reservation", new[] { typeof(ReservationManager.Reservation) });
        MethodInfo? mNotifEnr = AccessTools.DeclaredMethod(typeof(PathFinderMapData), "Notify_HaulEnroute", new[] { typeof(Thing), typeof(Pawn), typeof(ThingDef), typeof(int) });
        MethodInfo? mNotifRel = AccessTools.DeclaredMethod(typeof(PathFinderMapData), "Notify_HaulReleased", new[] { typeof(Thing), typeof(Pawn) });
        if (mNotifRes != null || mNotifEnr != null || mNotifRel != null)
        {
            var hRes = new Harmony(baseId + ".resfilter");
            if (mNotifRes != null)
            {
                hRes.Patch(mNotifRes, prefix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(NotifyReservationPrefix)));
                CompatManager.RegisterGuard(FeatureId.FastPathFinder, mNotifRes, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hRes);
            }
            if (mNotifEnr != null)
            {
                hRes.Patch(mNotifEnr, prefix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(NotifyHaulEnroutePrefix)));
                CompatManager.RegisterGuard(FeatureId.FastPathFinder, mNotifEnr, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hRes);
            }
            if (mNotifRel != null)
            {
                hRes.Patch(mNotifRel, prefix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(NotifyHaulReleasedPrefix)));
                CompatManager.RegisterGuard(FeatureId.FastPathFinder, mNotifRel, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hRes);
            }
        }

        // Sub-patch C: PathFinderJob.Execute() O(1) generation-stamped calcGrid
        MethodInfo? mPathJobExec = AccessTools.DeclaredMethod(typeof(PathFinderJob), nameof(PathFinderJob.Execute), Type.EmptyTypes);
        if (mPathJobExec != null)
        {
            var hCalc = new Harmony(baseId + ".calcgrid");
            hCalc.Patch(mPathJobExec, prefix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(PathFinderJobExecutePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastPathFinder, mPathJobExec, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hCalc);
        }

        // Sub-patch D: PathGridDoorsBlockedJob.Execute() sparse dirty-index clearing + loop hoisting
        MethodInfo? mDoorsExec = AccessTools.DeclaredMethod(typeof(PathGridDoorsBlockedJob), nameof(PathGridDoorsBlockedJob.Execute), Type.EmptyTypes);
        if (mDoorsExec != null)
        {
            var hDoors = new Harmony(baseId + ".doorsblocked");
            hDoors.Patch(mDoorsExec, prefix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(DoorsBlockedExecutePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastPathFinder, mDoorsExec, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hDoors);
        }

        // Sub-patch E: PathFinder.ForceCompleteScheduledJobs() zero-alloc loop
        MethodInfo? mForceComplete = AccessTools.DeclaredMethod(typeof(PathFinder), "ForceCompleteScheduledJobs", Type.EmptyTypes);
        completeScheduledJobsFn = BuildCompleteScheduledJobsDelegate();
        if (mForceComplete != null && completeScheduledJobsFn != null)
        {
            var hComp = new Harmony(baseId + ".complete");
            hComp.Patch(mForceComplete, prefix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(ForceCompleteScheduledJobsPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastPathFinder, mForceComplete, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hComp);
        }

        // Clear buffer tracking tables when any PathFinder disposes (prevents native pointer reuse aliasing)
        MethodInfo? mPfDispose = AccessTools.DeclaredMethod(typeof(PathFinder), nameof(PathFinder.Dispose), Type.EmptyTypes);
        if (mPfDispose != null)
        {
            harmony.Patch(mPfDispose, postfix: new HarmonyMethod(typeof(FastPathFinderOpt), nameof(ClearBufferTrackers)));
        }

        GameLifecycleHooks.OnSessionReset += ClearBufferTrackers;
    }

    private static void ClearBufferTrackers()
    {
        CalcGridStamps.Clear();
        DirtyProviderIndices.Clear();
        DirtyBlockedIndices.Clear();
    }

    private static Action<PathFinder>? BuildCompleteScheduledJobsDelegate()
    {
        try
        {
            FieldInfo? fPathJobs = AccessTools.Field(typeof(PathFinder), "scheduledPathJobs");
            FieldInfo? fGridJobs = AccessTools.Field(typeof(PathFinder), "scheduledGridJobs");
            if (fPathJobs == null || fGridJobs == null)
            {
                return null;
            }

            MethodInfo? mHandleComplete = AccessTools.DeclaredMethod(typeof(JobHandle), nameof(JobHandle.Complete), Type.EmptyTypes);
            if (mHandleComplete == null)
            {
                return null;
            }

            ParameterExpression pfParam = Expression.Parameter(typeof(PathFinder), "pf");
            Expression loopPath = BuildHandleCompleteLoop(Expression.Field(pfParam, fPathJobs), mHandleComplete);
            Expression loopGrid = BuildHandleCompleteLoop(Expression.Field(pfParam, fGridJobs), mHandleComplete);

            BlockExpression body = Expression.Block(loopPath, loopGrid);
            return Expression.Lambda<Action<PathFinder>>(body, pfParam).Compile();
        }
        catch
        {
            return null;
        }
    }

    private static Expression BuildHandleCompleteLoop(Expression listExpr, MethodInfo mHandleComplete)
    {
        Type listType = listExpr.Type;
        Type elemType = listType.GetGenericArguments()[0];
        PropertyInfo pCount = listType.GetProperty("Count")!;
        PropertyInfo pItem = listType.GetProperty("Item")!;
        FieldInfo fHandle = elemType.GetField("handle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        ParameterExpression vList = Expression.Variable(listType, "list");
        ParameterExpression vCount = Expression.Variable(typeof(int), "count");
        ParameterExpression vIdx = Expression.Variable(typeof(int), "i");
        ParameterExpression vHandle = Expression.Variable(typeof(JobHandle), "h");
        LabelTarget breakLabel = Expression.Label("breakLoop");

        return Expression.Block(
            new[] { vList, vCount, vIdx, vHandle },
            Expression.Assign(vList, listExpr),
            Expression.Assign(vCount, Expression.Property(vList, pCount)),
            Expression.Assign(vIdx, Expression.Constant(0)),
            Expression.Loop(
                Expression.IfThenElse(
                    Expression.LessThan(vIdx, vCount),
                    Expression.Block(
                        Expression.Assign(vHandle, Expression.Field(Expression.Property(vList, pItem, vIdx), fHandle)),
                        Expression.Call(vHandle, mHandleComplete),
                        Expression.PostIncrementAssign(vIdx)),
                    Expression.Break(breakLabel)),
                breakLabel));
    }

    // --- Sub-patch A: AreaSource delta-clear bugfix ---

    private static void AreaSourceUpdatePostfix(AreaSource __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPathFinder) || __instance == null)
        {
            return;
        }

        try
        {
            Dictionary<Area, List<IntVec3>> deltas = areaToDeltasRef!(__instance);
            if (deltas.Count == 0)
            {
                return;
            }

            bool clearedAny = false;
            foreach (List<IntVec3> list in deltas.Values)
            {
                if (list.Count > 0)
                {
                    list.Clear();
                    clearedAny = true;
                }
            }

            if (clearedAny)
            {
                CompatManager.RecordHit(FeatureId.FastPathFinder);
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPathFinder, ex);
        }
    }

    // --- Sub-patch B: PathFinderMapData Blueprint/Frame reservation filter ---

    private static bool NotifyReservationPrefix(ReservationManager.Reservation reservation)
    {
        if (!CompatManager.IsActive(FeatureId.FastPathFinder))
        {
            return true;
        }

        if (!reservation.Target.HasThing)
        {
            CompatManager.RecordSkip(FeatureId.FastPathFinder);
            return false;
        }

        Thing t = reservation.Target.Thing;
        if (t is Blueprint || t is Frame)
        {
            return true;
        }

        CompatManager.RecordSkip(FeatureId.FastPathFinder);
        return false;
    }

    private static bool NotifyHaulEnroutePrefix(Thing enroute)
    {
        if (!CompatManager.IsActive(FeatureId.FastPathFinder))
        {
            return true;
        }

        if (enroute is Blueprint || enroute is Frame)
        {
            return true;
        }

        CompatManager.RecordSkip(FeatureId.FastPathFinder);
        return false;
    }

    private static bool NotifyHaulReleasedPrefix(Thing enroute)
    {
        if (!CompatManager.IsActive(FeatureId.FastPathFinder))
        {
            return true;
        }

        if (enroute is Blueprint || enroute is Frame)
        {
            return true;
        }

        CompatManager.RecordSkip(FeatureId.FastPathFinder);
        return false;
    }

    // --- Sub-patch C: PathFinderJob.Execute() with O(1) generation stamps ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IndexCostFast(
        int index,
        NativeArray<int>.ReadOnly grid,
        NativeArray<ushort>.ReadOnly providerCost,
        NativeArray<bool>.ReadOnly blocked)
    {
        ushort pCost = providerCost[index];
        if (pCost == ushort.MaxValue)
        {
            return 10000;
        }
        int gCost = grid[index];
        int baseCost = gCost > pCost ? gCost : pCost;
        return blocked[index] ? baseCost + CostBlocked : baseCost;
    }

    private static bool PathFinderJobExecutePrefix(ref PathFinderJob __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPathFinder))
        {
            return true;
        }

        try
        {
            NativeArray<PathFinderJob.CalcNode> calcGrid = __instance.calcGrid;
            int gridLen = calcGrid.Length;
            if (!calcGrid.IsCreated || gridLen <= 0)
            {
                return true;
            }

            CalcGridStamp stamp = CalcGridStamps.GetOrAdd(calcGrid, static arr => new CalcGridStamp(arr.Length));
            ushort[] stamps = stamp.Stamps;
            if (stamps.Length != gridLen)
            {
                stamp = new CalcGridStamp(gridLen);
                CalcGridStamps[calcGrid] = stamp;
                stamps = stamp.Stamps;
            }

            ushort gen = (ushort)(stamp.CurGen + 1);
            if (gen == 0)
            {
                Array.Clear(stamps, 0, stamps.Length);
                gen = 1;
            }
            stamp.CurGen = gen;

            var frontier = __instance.frontier;
            var path = __instance.path;
            frontier.Clear();
            path.Clear();
            __instance.result.Value = default;

            CellIndices indices = __instance.indices;
            int numGridCells = indices.NumGridCells;
            IntVec3 destCell = __instance.destCell;
            int destIdx = indices.CellToIndex(destCell);
            CellRect destRect = __instance.destRect;
            bool singleCellDest = destRect.Area == 1;

            int moveCard = __instance.moveTicksCardinal;
            int moveDiag = __instance.moveTicksDiagonal;
            int closedBonus = Mathf.CeilToInt(moveCard * 0.8f);
            float heurScale = 13f * __instance.heuristicStrength;
            bool canBashFences = __instance.traverseParams.canBashFences;

            var grid = __instance.grid;
            var providerCost = __instance.providerCost;
            var blocked = __instance.blocked;
            var excluded = __instance.excludedRectIndices;
            int excludedLen = excluded.IsCreated ? excluded.Length : 0;
            var connectivity = __instance.connectivity;
            var fences = __instance.fences;
            var buildings = __instance.buildings;

            // InitializeSearch
            int startIdx = indices.CellToIndex(__instance.start);
            stamps[startIdx] = gen;
            calcGrid[startIdx] = new PathFinderJob.CalcNode
            {
                gCost = 0,
                hCost = 0f,
                fCost = 0f,
                parentIndex = startIdx,
                status = PathFinderJob.CalcNode.Status.Open
            };
            frontier.Enqueue(startIdx, 0f);

            int closedCount = 0;
            while (frontier.Count > 0)
            {
                frontier.Dequeue(out int element, out float priority);
                PathFinderJob.CalcNode curNode = calcGrid[element];
                if (!Mathf.Approximately(priority, curNode.fCost) || curNode.status == PathFinderJob.CalcNode.Status.Closed)
                {
                    continue;
                }

                IntVec3 curCell = indices.IndexToCell(element);
                if (singleCellDest)
                {
                    if (element == destIdx)
                    {
                        FinalizePathFast(element, indices, calcGrid, path, __instance.result);
                        break;
                    }
                }
                else if (destRect.Contains(curCell))
                {
                    bool isExcluded = false;
                    for (int e = 0; e < excludedLen; e++)
                    {
                        if (excluded[e] == element)
                        {
                            isExcluded = true;
                            break;
                        }
                    }
                    if (!isExcluded)
                    {
                        FinalizePathFast(element, indices, calcGrid, path, __instance.result);
                        break;
                    }
                }

                if (closedCount >= numGridCells)
                {
                    break;
                }

                CellConnection connections = connectivity[element];
                int loopEnd = connections.BitLoopEndIndex();
                int curG = curNode.gCost;

                for (int i = 0; i < loopEnd; i++)
                {
                    CellConnection conn = CellConnectionExtensions.FlagFromBitIndex[i];
                    if (!connections.HasBit(conn))
                    {
                        continue;
                    }

                    IntVec3 nextCell = curCell + CellConnectionExtensions.OffsetFromBitIndex[i];
                    int nextIdx = indices.CellToIndex(nextCell);

                    bool stamped = stamps[nextIdx] == gen;
                    PathFinderJob.CalcNode nextNode = stamped ? calcGrid[nextIdx] : default;
                    PathFinderJob.CalcNode.Status status = stamped ? nextNode.status : PathFinderJob.CalcNode.Status.None;
                    if (status == PathFinderJob.CalcNode.Status.Closed)
                    {
                        continue;
                    }

                    int stepCost = IndexCostFast(nextIdx, grid, providerCost, blocked);
                    if (stepCost >= 10000)
                    {
                        continue;
                    }

                    bool isDiag = conn.Diagonal();
                    if (isDiag)
                    {
                        int c1 = indices.CellToIndex(new IntVec3(nextCell.x, 0, curCell.z));
                        int c2 = indices.CellToIndex(new IntVec3(curCell.x, 0, nextCell.z));
                        if (IndexCostFast(c1, grid, providerCost, blocked) >= 10000
                            || IndexCostFast(c2, grid, providerCost, blocked) >= 10000
                            || buildings.IsSet(c1)
                            || (!canBashFences && fences.IsSet(c1))
                            || buildings.IsSet(c2)
                            || (!canBashFences && fences.IsSet(c2)))
                        {
                            continue;
                        }
                    }

                    int newG = curG + stepCost + (isDiag ? moveDiag : moveCard);
                    float hCost;
                    if (status != PathFinderJob.CalcNode.Status.None)
                    {
                        int threshold = status == PathFinderJob.CalcNode.Status.Closed ? closedBonus : 0;
                        if (nextNode.gCost <= newG + threshold)
                        {
                            continue;
                        }
                        hCost = nextNode.hCost;
                    }
                    else
                    {
                        int dx = destCell.x - nextCell.x;
                        int dz = destCell.z - nextCell.z;
                        if (dx != 0 || dz != 0)
                        {
                            int adx = math.abs(dx);
                            int adz = math.abs(dz);
                            float oct = (adx + adz) + -0.58579004f * math.min(adx, adz);
                            hCost = oct * heurScale;
                        }
                        else
                        {
                            hCost = 0f;
                        }
                    }

                    float newF = newG + hCost;
                    if (newF < 0f)
                    {
                        newF = 0f;
                    }

                    stamps[nextIdx] = gen;
                    calcGrid[nextIdx] = new PathFinderJob.CalcNode
                    {
                        gCost = newG,
                        hCost = hCost,
                        fCost = newF,
                        parentIndex = element,
                        status = PathFinderJob.CalcNode.Status.Open
                    };
                    frontier.Enqueue(nextIdx, newF);
                }

                closedCount++;
                curNode.status = PathFinderJob.CalcNode.Status.Closed;
                calcGrid[element] = curNode;
            }

            CompatManager.RecordHit(FeatureId.FastPathFinder);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPathFinder, ex);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinalizePathFast(
        int finalIndex,
        CellIndices indices,
        NativeArray<PathFinderJob.CalcNode> calcGrid,
        NativeList<IntVec3> path,
        NativeReference<PathFinderJob.ResultData> result)
    {
        int cur = finalIndex;
        while (true)
        {
            path.Add(indices.IndexToCell(cur));
            int parent = calcGrid[cur].parentIndex;
            if (cur == parent)
            {
                break;
            }
            cur = parent;
        }
        result.Value = new PathFinderJob.ResultData
        {
            pathCost = calcGrid[finalIndex].gCost
        };
    }

    // --- Sub-patch D: PathGridDoorsBlockedJob.Execute() sparse dirty clearing ---

    private static bool DoorsBlockedExecutePrefix(PathGridDoorsBlockedJob __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPathFinder))
        {
            return true;
        }

        try
        {
            NativeArray<ushort> providerCost = __instance.providerCost;
            NativeArray<bool> blocked = __instance.blocked;
            if (!providerCost.IsCreated || !blocked.IsCreated)
            {
                return true;
            }

            if (!DirtyProviderIndices.TryGetValue(providerCost, out List<int>? dirtyCost))
            {
                providerCost.Clear();
                dirtyCost = new List<int>(64);
                DirtyProviderIndices[providerCost] = dirtyCost;
            }
            else if (dirtyCost.Count > 0)
            {
                for (int i = 0; i < dirtyCost.Count; i++)
                {
                    providerCost[dirtyCost[i]] = 0;
                }
                dirtyCost.Clear();
            }

            if (!DirtyBlockedIndices.TryGetValue(blocked, out List<int>? dirtyBlocked))
            {
                blocked.Clear();
                dirtyBlocked = new List<int>(16);
                DirtyBlockedIndices[blocked] = dirtyBlocked;
            }
            else if (dirtyBlocked.Count > 0)
            {
                for (int i = 0; i < dirtyBlocked.Count; i++)
                {
                    blocked[dirtyBlocked[i]] = false;
                }
                dirtyBlocked.Clear();
            }

            Map map = __instance.map;
            CellIndices indices = map.cellIndices;
            Pawn? self = __instance.pawn;
            TraverseParms tp = __instance.traverseParams;
            PathFinderCostTuning tuning = __instance.tuning;

            IReadOnlyList<Thing> doors = __instance.doors;
            int doorCount = doors.Count;
            for (int i = 0; i < doorCount; i++)
            {
                if (doors[i] is not Building_Door door)
                {
                    continue;
                }

                ushort cost = PathUtility.GetDoorCost(door, tp, self, tuning);
                if (cost == 0)
                {
                    continue;
                }

                IntVec2 sz = door.def.size;
                if (sz.x == 1 && sz.z == 1)
                {
                    int idx = indices.CellToIndex(door.Position);
                    if (providerCost[idx] == 0)
                    {
                        dirtyCost.Add(idx);
                    }
                    providerCost[idx] = cost;
                }
                else
                {
                    CellRect rect = door.OccupiedRect();
                    for (int z = rect.minZ; z <= rect.maxZ; z++)
                    {
                        for (int x = rect.minX; x <= rect.maxX; x++)
                        {
                            int idx = indices.CellToIndex(x, z);
                            if (providerCost[idx] == 0)
                            {
                                dirtyCost.Add(idx);
                            }
                            providerCost[idx] = cost;
                        }
                    }
                }
            }

            if (self != null)
            {
                IReadOnlyList<IPathFindCostProvider> providers = __instance.providers;
                int provCount = providers.Count;
                for (int i = 0; i < provCount; i++)
                {
                    IPathFindCostProvider prov = providers[i];
                    ushort addCost = prov.PathFindCostFor(self);
                    if (addCost == 0)
                    {
                        continue;
                    }

                    CellRect rect = prov.GetOccupiedRect();
                    for (int z = rect.minZ; z <= rect.maxZ; z++)
                    {
                        for (int x = rect.minX; x <= rect.maxX; x++)
                        {
                            int idx = indices.CellToIndex(x, z);
                            ushort prev = providerCost[idx];
                            if (prev == 0)
                            {
                                dirtyCost.Add(idx);
                            }
                            providerCost[idx] = (ushort)(prev + addCost);
                        }
                    }
                }
            }

            if (self == null || !PawnUtility.ShouldCollideWithPawns(self))
            {
                CompatManager.RecordSkip(FeatureId.FastPathFinder);
                return false;
            }

            IReadOnlyList<Pawn> pawns = __instance.pawns;
            int pawnCount = pawns.Count;
            if (pawnCount <= 1)
            {
                CompatManager.RecordSkip(FeatureId.FastPathFinder);
                return false;
            }

            bool hadPawnsRecently = self.pather.BestPathHadPawnsInTheWayRecently();
            IntVec3 start = __instance.start;
            IntVec3 dest = __instance.dest;
            Job? curJob = self.CurJob;
            bool collideWithNonHostile = curJob != null
                && (curJob.collideWithPawns
                    || curJob.def.collideWithPawns
                    || (self.jobs?.curDriver?.collideWithPawns ?? false));

            for (int i = 0; i < pawnCount; i++)
            {
                Pawn other = pawns[i];
                if (other == self || other.Destroyed || other.Discarded || !other.Spawned)
                {
                    continue;
                }

                IntVec3 oPos = other.Position;
                int oIdx = indices.CellToIndex(oPos);
                if (blocked[oIdx])
                {
                    continue;
                }

                if (!hadPawnsRecently)
                {
                    int dStart = Math.Abs(oPos.x - start.x) + Math.Abs(oPos.z - start.z);
                    int dDest = Math.Abs(oPos.x - dest.x) + Math.Abs(oPos.z - dest.z);
                    if ((dStart < dDest ? dStart : dDest) > MinDistToCheckBlocked)
                    {
                        continue;
                    }
                }

                if (PawnUtility.ShouldCollideWithPawns(other)
                    && PawnUtility.PawnBlockedBy(self, other, collideOnlyWithStandingPawns: false, collideWithNonHostile, forPathFinder: true))
                {
                    blocked[oIdx] = true;
                    dirtyBlocked.Add(oIdx);
                }
            }

            CompatManager.RecordHit(FeatureId.FastPathFinder);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPathFinder, ex);
            return true;
        }
    }

    // --- Sub-patch E: PathFinder.ForceCompleteScheduledJobs() ---

    private static bool ForceCompleteScheduledJobsPrefix(PathFinder __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPathFinder))
        {
            return true;
        }

        try
        {
            completeScheduledJobsFn!(__instance);
            CompatManager.RecordHit(FeatureId.FastPathFinder);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPathFinder, ex);
            return true;
        }
    }
}
