using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

/// <summary>
/// Eliminates O(R * N log N) sorting and O(N * D) linear DefCountList.IndexOf scans in WorkGiver_DoBill:
/// 1. (.helper) In TryFindBestIngredientsHelper: checks cheap thingValidator before IsForbidden/CanReserve on
///    IHaulSource containers, and tracks incremental per-ingredient presence bits so foundAllIngredientsAndChoose
///    is not called on every region while any required ingredient still has 0 matching items seen (running a
///    final call at traversal end when skipped so missingIngredients reporting stays 100% identical).
/// 2. (.nomix) In TryFindBestIngredientsInSet_NoMixHelper: uses a zero-allocation cached distance comparer and
///    O(1) ThingDef->stacks dictionary instead of DefCountList.defs.IndexOf and repeated full-list scans.
/// </summary>
internal static class FastBillIngredientSearchOpt
{
    private sealed class RootCellDistComparer : IComparer<Thing>
    {
        public IntVec3 RootCell;

        public int Compare(Thing? t1, Thing? t2)
        {
            if (ReferenceEquals(t1, t2)) return 0;
            if (t1 == null) return -1;
            if (t2 == null) return 1;
            IntVec3 p1 = t1.PositionHeld;
            IntVec3 p2 = t2.PositionHeld;
            int dx1 = p1.x - RootCell.x;
            int dz1 = p1.z - RootCell.z;
            int dx2 = p2.x - RootCell.x;
            int dz2 = p2.z - RootCell.z;
            int d1 = dx1 * dx1 + dz1 * dz1;
            int d2 = dx2 * dx2 + dz2 * dz2;
            return d1.CompareTo(d2);
        }
    }

    private sealed class NoMixScratch
    {
        public readonly RootCellDistComparer Comparer = new();
        public readonly Dictionary<ThingDef, int> DefToBucket = new(64);
        public readonly List<ThingDef> Defs = new(64);
        public readonly List<float> Counts = new(64);
        public readonly List<List<Thing>> StacksByBucket = new(64);
    }

    [ThreadStatic]
    private static NoMixScratch? tlScratch;

    private static AccessTools.FieldRef<List<Thing>>? relevantThingsRef;
    private static AccessTools.FieldRef<List<Thing>>? newRelevantThingsRef;
    private static AccessTools.FieldRef<HashSet<Thing>>? processedThingsRef;
    private static Func<Thing, Pawn, IntVec3>? getRootCellFn;
    private static Action<Pawn, Thing, List<Thing>, Predicate<Thing>, Map>? addEveryMedFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastBillIngredientSearch).SubId;

        // Sub-patch A: WorkGiver_DoBill.TryFindBestIngredientsHelper
        FieldInfo? fRel = AccessTools.Field(typeof(WorkGiver_DoBill), "relevantThings");
        FieldInfo? fNewRel = AccessTools.Field(typeof(WorkGiver_DoBill), "newRelevantThings");
        FieldInfo? fProc = AccessTools.Field(typeof(WorkGiver_DoBill), "processedThings");
        MethodInfo? mRootCell = AccessTools.DeclaredMethod(typeof(WorkGiver_DoBill), "GetBillGiverRootCell", new[] { typeof(Thing), typeof(Pawn) });
        MethodInfo? mAddMed = AccessTools.DeclaredMethod(
            typeof(WorkGiver_DoBill),
            "AddEveryMedicineToRelevantThings",
            new[] { typeof(Pawn), typeof(Thing), typeof(List<Thing>), typeof(Predicate<Thing>), typeof(Map) });
        MethodInfo? mHelper = AccessTools.DeclaredMethod(
            typeof(WorkGiver_DoBill),
            "TryFindBestIngredientsHelper",
            new[]
            {
                typeof(Predicate<Thing>),
                typeof(Predicate<List<Thing>>),
                typeof(List<IngredientCount>),
                typeof(Pawn),
                typeof(Thing),
                typeof(List<ThingCount>),
                typeof(float)
            });

        if (fRel != null && fNewRel != null && fProc != null && mRootCell != null && mAddMed != null && mHelper != null)
        {
            relevantThingsRef = AccessTools.StaticFieldRefAccess<List<Thing>>(fRel);
            newRelevantThingsRef = AccessTools.StaticFieldRefAccess<List<Thing>>(fNewRel);
            processedThingsRef = AccessTools.StaticFieldRefAccess<HashSet<Thing>>(fProc);
            getRootCellFn = (Func<Thing, Pawn, IntVec3>)mRootCell.CreateDelegate(typeof(Func<Thing, Pawn, IntVec3>));
            addEveryMedFn = (Action<Pawn, Thing, List<Thing>, Predicate<Thing>, Map>)mAddMed.CreateDelegate(typeof(Action<Pawn, Thing, List<Thing>, Predicate<Thing>, Map>));

            var hHelper = new Harmony(baseId + ".helper");
            hHelper.Patch(mHelper, prefix: new HarmonyMethod(typeof(FastBillIngredientSearchOpt), nameof(TryFindBestIngredientsHelperPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastBillIngredientSearch,
                mHelper,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hHelper);
        }

        // Sub-patch B: WorkGiver_DoBill.TryFindBestIngredientsInSet_NoMixHelper
        MethodInfo? mNoMix = AccessTools.DeclaredMethod(
            typeof(WorkGiver_DoBill),
            "TryFindBestIngredientsInSet_NoMixHelper",
            new[]
            {
                typeof(List<Thing>),
                typeof(List<IngredientCount>),
                typeof(List<ThingCount>),
                typeof(IntVec3),
                typeof(bool),
                typeof(List<IngredientCount>),
                typeof(Bill)
            });
        if (mNoMix != null)
        {
            var hNoMix = new Harmony(baseId + ".nomix");
            hNoMix.Patch(mNoMix, prefix: new HarmonyMethod(typeof(FastBillIngredientSearchOpt), nameof(NoMixHelperPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastBillIngredientSearch,
                mNoMix,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hNoMix);
        }
    }

    // --- Sub-patch A: TryFindBestIngredientsHelper ---

    private static void UpdateSeenMask(List<IngredientCount> ingredients, int ingCount, List<Thing> newlyAdded, ref ulong seenMask, ulong requiredMask)
    {
        if (seenMask == requiredMask)
        {
            return;
        }
        int addedCount = newlyAdded.Count;
        for (int j = 0; j < addedCount; j++)
        {
            Thing t = newlyAdded[j];
            for (int k = 0; k < ingCount; k++)
            {
                ulong bit = 1UL << k;
                if ((requiredMask & bit) != 0 && (seenMask & bit) == 0 && ingredients[k].filter.Allows(t))
                {
                    seenMask |= bit;
                    if (seenMask == requiredMask)
                    {
                        return;
                    }
                }
            }
        }
    }

    private static bool TryFindBestIngredientsHelperPrefix(
        Predicate<Thing> thingValidator,
        Predicate<List<Thing>> foundAllIngredientsAndChoose,
        List<IngredientCount> ingredients,
        Pawn pawn,
        Thing billGiver,
        List<ThingCount> chosen,
        float searchRadius,
        ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBillIngredientSearch))
        {
            return true;
        }

        List<Thing> relevantThings = relevantThingsRef!();
        List<Thing> newRelevantThings = newRelevantThingsRef!();
        HashSet<Thing> processedThings = processedThingsRef!();

        try
        {
            chosen.Clear();
            newRelevantThings.Clear();
            int ingCount = ingredients.Count;
            if (ingCount == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastBillIngredientSearch);
                __result = true;
                return false;
            }

            Map map = pawn.Map;
            IntVec3 billGiverRootCell = getRootCellFn!(billGiver, pawn);
            Region? rootReg = billGiverRootCell.GetRegion(map);
            if (rootReg == null)
            {
                CompatManager.RecordSkip(FeatureId.FastBillIngredientSearch);
                __result = false;
                return false;
            }

            relevantThings.Clear();
            processedThings.Clear();

            bool foundAll = false;
            IntVec3 bgPos = billGiver.Position;
            float radiusSq = searchRadius * searchRadius;
            Predicate<Thing> baseValidator = t =>
                t.Spawned
                && thingValidator(t)
                && (t.Position - bgPos).LengthHorizontalSquared < radiusSq
                && !t.IsForbidden(pawn)
                && pawn.CanReserve(t);

            bool billGiverIsPawn = billGiver is Pawn;
            if (billGiverIsPawn)
            {
                addEveryMedFn!(pawn, billGiver, relevantThings, baseValidator, map);
                if (foundAllIngredientsAndChoose(relevantThings))
                {
                    relevantThings.Clear();
                    CompatManager.RecordHit(FeatureId.FastBillIngredientSearch);
                    __result = true;
                    return false;
                }
            }

            if (billGiver is Building_WorkTableAutonomous autonomous)
            {
                relevantThings.AddRange(autonomous.innerContainer);
                if (foundAllIngredientsAndChoose(relevantThings))
                {
                    relevantThings.Clear();
                    CompatManager.RecordHit(FeatureId.FastBillIngredientSearch);
                    __result = true;
                    return false;
                }
            }

            // Reorder IHaulSource checks: run cheap thingValidator BEFORE IsForbidden and CanReserve.
            List<IHaulSource> haulSources = map.haulDestinationManager.AllHaulSourcesListForReading;
            int hsCount = haulSources.Count;
            for (int i = 0; i < hsCount; i++)
            {
                IHaulSource hs = haulSources[i];
                if (!hs.HaulSourceEnabled || hs is not Thing hsThing || !hsThing.Spawned)
                {
                    continue;
                }
                if (!hsThing.Position.InHorDistOf(bgPos, searchRadius) || hsThing.IsForbidden(pawn))
                {
                    continue;
                }

                ThingOwnerUtility.GetAllThingsRecursively(hs, newRelevantThings);
                int nrCount = newRelevantThings.Count;
                for (int j = 0; j < nrCount; j++)
                {
                    Thing candidate = newRelevantThings[j];
                    if (thingValidator(candidate)
                        && !processedThings.Contains(candidate)
                        && !candidate.IsForbidden(pawn)
                        && pawn.CanReserve(candidate))
                    {
                        relevantThings.Add(candidate);
                        processedThings.Add(candidate);
                    }
                }
            }
            newRelevantThings.Clear();

            TraverseParms traverseParams = TraverseParms.For(pawn);
            bool boundedRadius = Math.Abs(999f - searchRadius) >= 1f;
            RegionEntryPredicate entryCondition = boundedRadius
                ? (from, r) =>
                {
                    if (!r.Allows(traverseParams, isDestination: false))
                    {
                        return false;
                    }
                    CellRect ext = r.extentsClose;
                    int dx = Math.Abs(bgPos.x - Math.Max(ext.minX, Math.Min(bgPos.x, ext.maxX)));
                    if (dx > searchRadius)
                    {
                        return false;
                    }
                    int dz = Math.Abs(bgPos.z - Math.Max(ext.minZ, Math.Min(bgPos.z, ext.maxZ)));
                    return dz <= searchRadius && (dx * dx + dz * dz) <= radiusSq;
                }
                : (from, r) => r.Allows(traverseParams, isDestination: false);

            int adjacentRegionsAvailable = 0;
            foreach (Region neighbor in rootReg.Neighbors)
            {
                if (entryCondition(rootReg, neighbor))
                {
                    adjacentRegionsAvailable++;
                }
            }

            for (int i = 0; i < relevantThings.Count; i++)
            {
                processedThings.Add(relevantThings[i]);
            }

            // Build required ingredient presence bitmask (100% exact lower bound across all IngredientValueGetters).
            bool usePresenceMask = ingCount <= 64;
            ulong requiredMask = 0UL;
            ulong seenMask = 0UL;
            if (usePresenceMask)
            {
                for (int k = 0; k < ingCount; k++)
                {
                    if (ingredients[k].GetBaseCount() > 0f)
                    {
                        requiredMask |= 1UL << k;
                    }
                }
                if (relevantThings.Count > 0)
                {
                    UpdateSeenMask(ingredients, ingCount, relevantThings, ref seenMask, requiredMask);
                }
            }

            bool skippedAnyChoose = false;
            if (!usePresenceMask || seenMask == requiredMask)
            {
                if (foundAllIngredientsAndChoose(relevantThings))
                {
                    relevantThings.Clear();
                    processedThings.Clear();
                    CompatManager.RecordHit(FeatureId.FastBillIngredientSearch);
                    __result = true;
                    return false;
                }
            }
            else
            {
                skippedAnyChoose = true;
            }

            int regionsProcessed = 0;
            ThingRequest haulReq = ThingRequest.ForGroup(ThingRequestGroup.HaulableEver);
            RegionProcessor regionProcessor = r =>
            {
                List<Thing> things = r.ListerThings.ThingsMatching(haulReq);
                int tCount = things.Count;
                for (int i = 0; i < tCount; i++)
                {
                    Thing item2 = things[i];
                    if (processedThings.Contains(item2))
                    {
                        continue;
                    }
                    if (billGiverIsPawn && item2.def.IsMedicine)
                    {
                        continue;
                    }
                    if (ReachabilityWithinRegion.ThingFromRegionListerReachable(item2, r, PathEndMode.ClosestTouch, pawn)
                        && baseValidator(item2))
                    {
                        newRelevantThings.Add(item2);
                        processedThings.Add(item2);
                    }
                }

                regionsProcessed++;
                if (newRelevantThings.Count > 0 && regionsProcessed > adjacentRegionsAvailable)
                {
                    if (usePresenceMask && seenMask != requiredMask)
                    {
                        UpdateSeenMask(ingredients, ingCount, newRelevantThings, ref seenMask, requiredMask);
                    }

                    relevantThings.AddRange(newRelevantThings);
                    newRelevantThings.Clear();

                    if (!usePresenceMask || seenMask == requiredMask)
                    {
                        skippedAnyChoose = false;
                        if (foundAllIngredientsAndChoose(relevantThings))
                        {
                            foundAll = true;
                            return true;
                        }
                    }
                    else
                    {
                        skippedAnyChoose = true;
                    }
                }
                return false;
            };

            RegionTraverser.BreadthFirstTraverse(rootReg, entryCondition, regionProcessor, 99999);

            // Preserve missingIngredients population if traversal ended without finding all and we skipped a choose check.
            if (!foundAll && (skippedAnyChoose || newRelevantThings.Count > 0))
            {
                if (newRelevantThings.Count > 0)
                {
                    relevantThings.AddRange(newRelevantThings);
                    newRelevantThings.Clear();
                }
                if (foundAllIngredientsAndChoose(relevantThings))
                {
                    foundAll = true;
                }
            }

            CompatManager.RecordHit(FeatureId.FastBillIngredientSearch);
            __result = foundAll;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBillIngredientSearch, ex);
            return true;
        }
        finally
        {
            relevantThings.Clear();
            newRelevantThings.Clear();
            processedThings.Clear();
        }
    }

    // --- Sub-patch B: TryFindBestIngredientsInSet_NoMixHelper ---

    private static bool NoMixHelperPrefix(
        List<Thing> availableThings,
        List<IngredientCount> ingredients,
        List<ThingCount> chosen,
        IntVec3 rootCell,
        bool alreadySorted,
        List<IngredientCount>? missingIngredients,
        Bill? bill,
        ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBillIngredientSearch))
        {
            return true;
        }

        try
        {
            chosen.Clear();
            missingIngredients?.Clear();

            int availCount = availableThings.Count;
            int ingCount = ingredients.Count;
            if (availCount == 0)
            {
                if (missingIngredients != null)
                {
                    for (int i = 0; i < ingCount; i++)
                    {
                        missingIngredients.Add(ingredients[i]);
                    }
                    __result = missingIngredients.Count == 0;
                }
                else
                {
                    __result = ingCount == 0;
                }
                CompatManager.RecordSkip(FeatureId.FastBillIngredientSearch);
                return false;
            }

            NoMixScratch scratch = tlScratch ??= new NoMixScratch();
            if (!alreadySorted && availCount > 1)
            {
                scratch.Comparer.RootCell = rootCell;
                availableThings.Sort(scratch.Comparer);
            }

            Dictionary<ThingDef, int> defToBucket = scratch.DefToBucket;
            List<ThingDef> defs = scratch.Defs;
            List<float> counts = scratch.Counts;
            List<List<Thing>> stacksByBucket = scratch.StacksByBucket;

            defToBucket.Clear();
            defs.Clear();
            counts.Clear();

            int bucketCount = 0;
            for (int i = 0; i < availCount; i++)
            {
                Thing t = availableThings[i];
                ThingDef d = t.def;
                if (!defToBucket.TryGetValue(d, out int bIdx))
                {
                    bIdx = bucketCount++;
                    defToBucket.Add(d, bIdx);
                    defs.Add(d);
                    counts.Add(t.stackCount);

                    List<Thing> bucketList;
                    if (bIdx < stacksByBucket.Count)
                    {
                        bucketList = stacksByBucket[bIdx];
                        bucketList.Clear();
                    }
                    else
                    {
                        bucketList = new List<Thing>(4);
                        stacksByBucket.Add(bucketList);
                    }
                    bucketList.Add(t);
                }
                else
                {
                    counts[bIdx] += t.stackCount;
                    stacksByBucket[bIdx].Add(t);
                }
            }

            bool takeEntireStacks = bill != null && bill.recipe.ignoreIngredientCountTakeEntireStacks;
            RecipeDef? recipe = bill?.recipe;
            ThingFilter? billFilter = bill?.ingredientFilter;

            for (int i = 0; i < ingCount; i++)
            {
                IngredientCount ing = ingredients[i];
                bool satisfied = false;

                for (int b = 0; b < bucketCount; b++)
                {
                    ThingDef def = defs[b];
                    float needed = bill != null
                        ? ing.CountRequiredOfFor(def, recipe!, bill)
                        : ing.GetBaseCount();

                    if ((bill != null && !takeEntireStacks && needed > counts[b])
                        || !ing.filter.Allows(def)
                        || (bill != null && !ing.IsFixedIngredient && !billFilter!.Allows(def)))
                    {
                        continue;
                    }

                    List<Thing> bucketStacks = stacksByBucket[b];
                    int stackListCount = bucketStacks.Count;
                    for (int s = 0; s < stackListCount; s++)
                    {
                        Thing stackThing = bucketStacks[s];
                        int remaining = stackThing.stackCount - ThingCountUtility.CountOf(chosen, stackThing);
                        if (remaining <= 0)
                        {
                            continue;
                        }

                        if (takeEntireStacks)
                        {
                            ThingCountUtility.AddToList(chosen, stackThing, remaining);
                            CompatManager.RecordHit(FeatureId.FastBillIngredientSearch);
                            __result = true;
                            return false;
                        }

                        int take = Mathf.Min(Mathf.FloorToInt(needed), remaining);
                        ThingCountUtility.AddToList(chosen, stackThing, take);
                        needed -= take;
                        if (needed < 0.001f)
                        {
                            satisfied = true;
                            counts[b] -= needed;
                            break;
                        }
                    }

                    if (satisfied)
                    {
                        break;
                    }
                }

                if (!satisfied)
                {
                    if (missingIngredients == null)
                    {
                        CompatManager.RecordHit(FeatureId.FastBillIngredientSearch);
                        __result = false;
                        return false;
                    }
                    missingIngredients.Add(ing);
                }
            }

            CompatManager.RecordHit(FeatureId.FastBillIngredientSearch);
            __result = missingIngredients == null || missingIngredients.Count == 0;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBillIngredientSearch, ex);
            return true;
        }
        finally
        {
            if (tlScratch != null)
            {
                tlScratch.DefToBucket.Clear();
                tlScratch.Defs.Clear();
                tlScratch.Counts.Clear();
                for (int i = 0; i < tlScratch.StacksByBucket.Count; i++)
                {
                    tlScratch.StacksByBucket[i].Clear();
                }
            }
        }
    }
}
