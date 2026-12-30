using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class RegionHaulSourceAndStoreFusionOpt
{
    private static AccessTools.FieldRef<RegionProcessorClosestThingReachable, TraverseParms>? traverseParamsRef;
    private static AccessTools.FieldRef<RegionProcessorClosestThingReachable, bool>? ignoreForbiddenRef;
    private static AccessTools.FieldRef<RegionProcessorClosestThingReachable, ThingRequest>? reqRef;
    private static AccessTools.FieldRef<RegionProcessorClosestThingReachable, PathEndMode>? peModeRef;
    private static AccessTools.FieldRef<RegionProcessorClosestThingReachable, int>? minRegionsRef;
    private static AccessTools.FieldRef<RegionProcessorClosestThingReachable, bool>? lookInHaulSourcesRef;
    private static AccessTools.FieldRef<ListerThings, List<IHaulSource>>? listerHaulSourcesRef;
    private static Action<RegionProcessorClosestThingReachable, Region, Thing>? processThingFn;
    private static Func<IntVec3, Map, Thing, bool>? noBlockersFn;
    private static MethodInfo? mNoBlockersMethod;
    private static volatile bool foreignNoBlockers;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.RegionHaulSourceAndStoreFusion).SubId;

        // Sub-patch 1: RegionProcessorClosestThingReachable.RegionProcessor haulSources direct lookup
        traverseParamsRef = ReflectionUtil.TryFieldRef<RegionProcessorClosestThingReachable, TraverseParms>("traverseParams")
            ?? throw new InvalidOperationException("RegionProcessorClosestThingReachable.traverseParams not found.");
        ignoreForbiddenRef = ReflectionUtil.TryFieldRef<RegionProcessorClosestThingReachable, bool>("ignoreEntirelyForbiddenRegions")
            ?? throw new InvalidOperationException("RegionProcessorClosestThingReachable.ignoreEntirelyForbiddenRegions not found.");
        reqRef = ReflectionUtil.TryFieldRef<RegionProcessorClosestThingReachable, ThingRequest>("req")
            ?? throw new InvalidOperationException("RegionProcessorClosestThingReachable.req not found.");
        peModeRef = ReflectionUtil.TryFieldRef<RegionProcessorClosestThingReachable, PathEndMode>("peMode")
            ?? throw new InvalidOperationException("RegionProcessorClosestThingReachable.peMode not found.");
        minRegionsRef = ReflectionUtil.TryFieldRef<RegionProcessorClosestThingReachable, int>("minRegions")
            ?? throw new InvalidOperationException("RegionProcessorClosestThingReachable.minRegions not found.");
        lookInHaulSourcesRef = ReflectionUtil.TryFieldRef<RegionProcessorClosestThingReachable, bool>("lookInHaulSources")
            ?? throw new InvalidOperationException("RegionProcessorClosestThingReachable.lookInHaulSources not found.");
        listerHaulSourcesRef = ReflectionUtil.TryFieldRef<ListerThings, List<IHaulSource>>("haulSources")
            ?? throw new InvalidOperationException("ListerThings.haulSources not found.");

        MethodInfo mProcessThing = AccessTools.DeclaredMethod(
            typeof(RegionProcessorClosestThingReachable),
            "ProcessThing",
            new[] { typeof(Region), typeof(Thing) })
            ?? throw new InvalidOperationException("RegionProcessorClosestThingReachable.ProcessThing not found.");
        processThingFn = (Action<RegionProcessorClosestThingReachable, Region, Thing>)mProcessThing.CreateDelegate(
            typeof(Action<RegionProcessorClosestThingReachable, Region, Thing>));

        MethodInfo? regionProc = AccessTools.DeclaredMethod(
            typeof(RegionProcessorClosestThingReachable),
            "RegionProcessor",
            new[] { typeof(Region) });
        if (regionProc != null)
        {
            var hReg = new Harmony(baseId + ".haulsource");
            hReg.Patch(regionProc, prefix: new HarmonyMethod(typeof(RegionHaulSourceAndStoreFusionOpt), nameof(RegionProcessorPrefix)));
            CompatManager.RegisterGuard(FeatureId.RegionHaulSourceAndStoreFusion, regionProc, GuardMode.StepAsideOnConflict, subHarmony: hReg);
        }

        // Sub-patch 2: Single-pass StoreUtility.IsGoodStoreCell & NoStorageBlockersIn (split sub-harmonies)
        MethodInfo? isGoodStore = AccessTools.DeclaredMethod(
            typeof(StoreUtility),
            nameof(StoreUtility.IsGoodStoreCell),
            new[] { typeof(IntVec3), typeof(Map), typeof(Thing), typeof(Pawn), typeof(Faction) });
        MethodInfo? noBlockers = AccessTools.DeclaredMethod(
            typeof(StoreUtility),
            "NoStorageBlockersIn",
            new[] { typeof(IntVec3), typeof(Map), typeof(Thing) });
        mNoBlockersMethod = noBlockers;
        if (noBlockers != null)
        {
            noBlockersFn = (Func<IntVec3, Map, Thing, bool>)noBlockers.CreateDelegate(typeof(Func<IntVec3, Map, Thing, bool>));
        }

        if (isGoodStore != null)
        {
            var hGood = new Harmony(baseId + ".goodstore");
            hGood.Patch(isGoodStore, prefix: new HarmonyMethod(typeof(RegionHaulSourceAndStoreFusionOpt), nameof(IsGoodStoreCellPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.RegionHaulSourceAndStoreFusion,
                isGoodStore,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hGood);
            if (noBlockers != null)
            {
                CompatManager.RegisterGuard(
                    FeatureId.RegionHaulSourceAndStoreFusion,
                    noBlockers,
                    GuardMode.ObserveCoexist,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hGood);
            }
        }
        if (noBlockers != null)
        {
            var hNoBlock = new Harmony(baseId + ".noblockers");
            hNoBlock.Patch(noBlockers, prefix: new HarmonyMethod(typeof(RegionHaulSourceAndStoreFusionOpt), nameof(NoStorageBlockersPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.RegionHaulSourceAndStoreFusion,
                noBlockers,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hNoBlock);
        }

        RefreshCompat();
        CompatManager.OnAuditCompleted += RefreshCompat;
    }

    private static void RefreshCompat()
    {
        foreignNoBlockers = ReflectionUtil.HasForeignPatch(mNoBlockersMethod, ReflectionUtil.WppOwnerPrefix);
    }

    private static bool RegionProcessorPrefix(RegionProcessorClosestThingReachable __instance, Region reg, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.RegionHaulSourceAndStoreFusion))
        {
            return true;
        }

        try
        {
            if (RegionTraverser.ShouldCountRegion(reg))
            {
                __instance.regionsSeenScan++;
            }

            TraverseParms tp = traverseParamsRef!(__instance);
            if (!reg.IsDoorway && !reg.Allows(tp, isDestination: true))
            {
                __result = false;
                return false;
            }

            if (!ignoreForbiddenRef!(__instance) || !reg.IsForbiddenEntirely(tp.pawn))
            {
                ListerThings lister = reg.ListerThings;
                ThingRequest req = reqRef!(__instance);
                List<Thing> things = lister.ThingsMatching(req);
                for (int i = 0; i < things.Count; i++)
                {
                    processThingFn!(__instance, reg, things[i]);
                }

                if (lookInHaulSourcesRef!(__instance))
                {
                    List<IHaulSource> sources = listerHaulSourcesRef!(lister);
                    if (sources.Count == 0)
                    {
                        CompatManager.RecordSkip(FeatureId.RegionHaulSourceAndStoreFusion);
                    }
                    else
                    {
                        bool isColonist = tp.pawn?.IsColonist ?? false;
                        for (int i = 0; i < sources.Count; i++)
                        {
                            IHaulSource hs = sources[i];
                            if (!(hs is Building) || (isColonist && !hs.HaulSourceEnabled))
                            {
                                continue;
                            }
                            ThingOwner held = hs.GetDirectlyHeldThings();
                            for (int j = 0; j < held.Count; j++)
                            {
                                Thing item = held[j];
                                if (req.Accepts(item))
                                {
                                    processThingFn!(__instance, reg, item);
                                }
                            }
                        }
                        CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                    }
                }
            }

            __result = __instance.regionsSeenScan >= minRegionsRef!(__instance) && __instance.closestThing != null;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RegionHaulSourceAndStoreFusion, ex);
            return true;
        }
    }

    private static bool NoStorageBlockersPrefix(IntVec3 c, Map map, Thing thing, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.RegionHaulSourceAndStoreFusion))
        {
            return true;
        }

        try
        {
            if (map == null || !c.InBounds(map))
            {
                return true;
            }

            int maxItems = map.edificeGrid[map.cellIndices.CellToIndex(c)]?.MaxItemsInCell ?? 1;
            List<Thing> list = map.thingGrid.ThingsListAtFast(c);
            bool canStack = false;
            int itemCount = 0;

            for (int i = 0; i < list.Count; i++)
            {
                Thing thing2 = list[i];
                ThingCategory cat = thing2.def.category;
                if (cat == ThingCategory.Item)
                {
                    itemCount++;
                }
                if (!canStack && thing2.def.EverStorable(willMinifyIfPossible: false) && thing2.CanStackWith(thing) && thing2.stackCount < thing2.def.stackLimit)
                {
                    canStack = true;
                }
                if (thing2.def.entityDefToBuild != null && thing2.def.entityDefToBuild.passability != Traversability.Standable)
                {
                    CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                    __result = false;
                    return false;
                }
                if (thing2.def.surfaceType == SurfaceType.None && thing2.def.passability != Traversability.Standable && (maxItems <= 1 || cat != ThingCategory.Item))
                {
                    CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                    __result = false;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
            __result = canStack || itemCount < maxItems;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RegionHaulSourceAndStoreFusion, ex);
            return true;
        }
    }

    private static bool IsGoodStoreCellPrefix(IntVec3 c, Map map, Thing t, Pawn? carrier, Faction? faction, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.RegionHaulSourceAndStoreFusion))
        {
            return true;
        }

        try
        {
            if (map == null || !c.InBounds(map))
            {
                return true;
            }

            if (carrier != null && c.IsForbidden(carrier))
            {
                CompatManager.RecordSkip(FeatureId.RegionHaulSourceAndStoreFusion);
                __result = false;
                return false;
            }

            if (foreignNoBlockers && noBlockersFn != null)
            {
                if (!noBlockersFn(c, map, t))
                {
                    CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                    __result = false;
                    return false;
                }
                List<Thing> listF = map.thingGrid.ThingsListAtFast(c);
                for (int i = 0; i < listF.Count; i++)
                {
                    Thing thing2 = listF[i];
                    if (thing2 is Fire { parent: null })
                    {
                        CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                        __result = false;
                        return false;
                    }
                    if (thing2 is IConstructible && GenConstruct.BlocksConstruction(thing2, t))
                    {
                        CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                        __result = false;
                        return false;
                    }
                }
            }
            else
            {
                // Single-pass cell scan replacing: NoStorageBlockersIn + GetItemCount + GetMaxItemsAllowedInCell + ContainsStaticFire + IConstructible loop.
                int maxItems = map.edificeGrid[map.cellIndices.CellToIndex(c)]?.MaxItemsInCell ?? 1;
                List<Thing> list = map.thingGrid.ThingsListAtFast(c);
                bool canStack = false;
                int itemCount = 0;

                for (int i = 0; i < list.Count; i++)
                {
                    Thing thing2 = list[i];
                    if (thing2 is Fire { parent: null })
                    {
                        CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                        __result = false;
                        return false;
                    }
                    if (thing2 is IConstructible && GenConstruct.BlocksConstruction(thing2, t))
                    {
                        CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                        __result = false;
                        return false;
                    }

                    ThingCategory cat = thing2.def.category;
                    if (cat == ThingCategory.Item)
                    {
                        itemCount++;
                    }
                    if (!canStack && thing2.def.EverStorable(willMinifyIfPossible: false) && thing2.CanStackWith(t) && thing2.stackCount < thing2.def.stackLimit)
                    {
                        canStack = true;
                    }
                    if (thing2.def.entityDefToBuild != null && thing2.def.entityDefToBuild.passability != Traversability.Standable)
                    {
                        CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                        __result = false;
                        return false;
                    }
                    if (thing2.def.surfaceType == SurfaceType.None && thing2.def.passability != Traversability.Standable && (maxItems <= 1 || cat != ThingCategory.Item))
                    {
                        CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                        __result = false;
                        return false;
                    }
                }

                if (!canStack && itemCount >= maxItems)
                {
                    CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                    __result = false;
                    return false;
                }
            }

            if (carrier != null)
            {
                if (!carrier.CanReserveNew(c))
                {
                    CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                    __result = false;
                    return false;
                }
            }
            else if (faction != null && map.reservationManager.IsReservedByAnyoneOf(c, faction))
            {
                CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                __result = false;
                return false;
            }

            if (carrier != null)
            {
                Thing? spawnedParentOrMe = t.SpawnedParentOrMe;
                IntVec3 start = spawnedParentOrMe == null
                    ? carrier.PositionHeld
                    : ((spawnedParentOrMe == t || !spawnedParentOrMe.def.hasInteractionCell)
                        ? spawnedParentOrMe.Position
                        : spawnedParentOrMe.InteractionCell);

                if (!carrier.Map.reachability.CanReach(start, c, PathEndMode.ClosestTouch, TraverseParms.For(carrier)))
                {
                    CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
                    __result = false;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.RegionHaulSourceAndStoreFusion);
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RegionHaulSourceAndStoreFusion, ex);
            return true;
        }
    }
}
