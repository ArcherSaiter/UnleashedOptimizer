using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class FastHaulStorageIndexOpt
{
    private sealed class ManagerSnapshot
    {
        public int DestVer;
        public int GroupVer;
        public int PrioGen;
        public StoragePriority MaxAnyPriority;
        public IHaulDestination[] NonSlotGroupDests = Array.Empty<IHaulDestination>();
    }

    private sealed class Holder
    {
        public ManagerSnapshot? Current;
    }

    private static readonly ConditionalWeakTable<HaulDestinationManager, Holder> Snapshots = new();

    private static AccessTools.FieldRef<HaulDestinationManager, List<IHaulDestination>>? destListRef;
    private static AccessTools.FieldRef<HaulDestinationManager, List<SlotGroup>>? groupListRef;
    private static AccessTools.FieldRef<List<IHaulDestination>, int>? destListVerRef;
    private static AccessTools.FieldRef<List<SlotGroup>, int>? groupListVerRef;
    private static AccessTools.FieldRef<ListerHaulables, Map>? listerMapRef;

    private static int priorityGen = 1;

    public static void Install(Harmony harmony)
    {
        destListRef = ReflectionUtil.TryFieldRef<HaulDestinationManager, List<IHaulDestination>>("allHaulDestinationsInOrder")
            ?? throw new InvalidOperationException("HaulDestinationManager.allHaulDestinationsInOrder not found.");
        groupListRef = ReflectionUtil.TryFieldRef<HaulDestinationManager, List<SlotGroup>>("allGroupsInOrder")
            ?? throw new InvalidOperationException("HaulDestinationManager.allGroupsInOrder not found.");
        destListVerRef = ReflectionUtil.TryListVersionRef<IHaulDestination>()
            ?? throw new InvalidOperationException("List<IHaulDestination>._version not found.");
        groupListVerRef = ReflectionUtil.TryListVersionRef<SlotGroup>()
            ?? throw new InvalidOperationException("List<SlotGroup>._version not found.");
        listerMapRef = ReflectionUtil.TryFieldRef<ListerHaulables, Map>("map")
            ?? throw new InvalidOperationException("ListerHaulables.map not found.");

        string baseId = FeatureRegistry.Get(FeatureId.FastHaulStorageIndex).SubId;

        MethodInfo? prioNotify = AccessTools.DeclaredMethod(typeof(HaulDestinationManager), nameof(HaulDestinationManager.Notify_HaulDestinationChangedPriority));
        if (prioNotify != null)
        {
            harmony.Patch(prioNotify, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnPriorityChanged)));
        }

        // Sub-patch A: Pre-indexed non-slot-group storage list
        MethodInfo? nonSlot = AccessTools.DeclaredMethod(
            typeof(StoreUtility),
            nameof(StoreUtility.TryFindBestBetterNonSlotGroupStorageFor),
            new[]
            {
                typeof(Thing),
                typeof(Pawn),
                typeof(Map),
                typeof(StoragePriority),
                typeof(Faction),
                typeof(IHaulDestination).MakeByRefType(),
                typeof(bool),
                typeof(bool)
            });
        if (nonSlot != null)
        {
            var hNonSlot = new Harmony(baseId + ".nonslotdest");
            hNonSlot.Patch(nonSlot, prefix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(NonSlotStoragePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastHaulStorageIndex, nonSlot, GuardMode.StepAsideOnConflict, subHarmony: hNonSlot);
        }

        // Sub-patch B: O(1) max-priority check in IsInValidBestStorage
        MethodInfo? bestStorage = AccessTools.DeclaredMethod(typeof(StoreUtility), nameof(StoreUtility.IsInValidBestStorage), new[] { typeof(Thing) });
        if (bestStorage != null)
        {
            var hBest = new Harmony(baseId + ".beststorage");
            hBest.Patch(bestStorage, prefix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(IsInValidBestStoragePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastHaulStorageIndex, bestStorage, GuardMode.StepAsideOnConflict, subHarmony: hBest);
        }

        // Sub-patch C: Cheap def.EverHaulable pre-check in ListerHaulables.ShouldBeHaulable
        MethodInfo? shouldHaul = AccessTools.DeclaredMethod(typeof(ListerHaulables), "ShouldBeHaulable", new[] { typeof(Thing) });
        if (shouldHaul != null)
        {
            var hHaul = new Harmony(baseId + ".shouldhaul");
            hHaul.Patch(shouldHaul, prefix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(ShouldBeHaulablePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastHaulStorageIndex, shouldHaul, GuardMode.StepAsideOnConflict, subHarmony: hHaul);
        }

        GameLifecycleHooks.OnSessionReset += () => Interlocked.Increment(ref priorityGen);
    }

    private static void OnPriorityChanged()
    {
        Interlocked.Increment(ref priorityGen);
    }

    private static ManagerSnapshot GetSnapshot(HaulDestinationManager hdm)
    {
        List<IHaulDestination> dests = destListRef!(hdm);
        List<SlotGroup> groups = groupListRef!(hdm);
        int dv = destListVerRef!(dests);
        int gv = groupListVerRef!(groups);
        int pg = Volatile.Read(ref priorityGen);

        Holder holder = Snapshots.GetOrCreateValue(hdm);
        ManagerSnapshot? snap = Volatile.Read(ref holder.Current);
        if (snap != null && snap.DestVer == dv && snap.GroupVer == gv && snap.PrioGen == pg)
        {
            return snap;
        }

        List<IHaulDestination>? nonSlots = null;
        StoragePriority maxPrio = StoragePriority.Unstored;

        for (int i = 0; i < dests.Count; i++)
        {
            IHaulDestination d = dests[i];
            if (d == null)
            {
                continue;
            }
            StoragePriority p = d.GetStoreSettings().Priority;
            if ((int)p > (int)maxPrio)
            {
                maxPrio = p;
            }
            if (!(d is ISlotGroupParent))
            {
                (nonSlots ??= new List<IHaulDestination>(8)).Add(d);
            }
        }

        var built = new ManagerSnapshot
        {
            DestVer = dv,
            GroupVer = gv,
            PrioGen = pg,
            MaxAnyPriority = maxPrio,
            NonSlotGroupDests = nonSlots != null ? nonSlots.ToArray() : Array.Empty<IHaulDestination>()
        };
        Volatile.Write(ref holder.Current, built);
        return built;
    }

    private static bool NonSlotStoragePrefix(
        Thing t,
        Pawn? carrier,
        Map map,
        StoragePriority currentPriority,
        Faction? faction,
        out IHaulDestination? haulDestination,
        bool acceptSamePriority,
        bool requiresDestReservation,
        ref bool __result)
    {
        haulDestination = null;
        if (!CompatManager.IsActive(FeatureId.FastHaulStorageIndex))
        {
            return true;
        }

        try
        {
            if (map?.haulDestinationManager == null)
            {
                return true;
            }

            IHaulDestination[] list = GetSnapshot(map.haulDestinationManager).NonSlotGroupDests;
            if (list.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                __result = false;
                return false;
            }

            IntVec3 start = t.SpawnedOrAnyParentSpawned ? t.PositionHeld : carrier!.PositionHeld;
            float bestDistSq = float.MaxValue;
            StoragePriority bestPrio = StoragePriority.Unstored;

            for (int i = 0; i < list.Length; i++)
            {
                IHaulDestination dest = list[i];
                if ((dest is Building_Grave && !t.CanBeBuried()) || !dest.HaulDestinationEnabled)
                {
                    continue;
                }
                StoragePriority p = dest.GetStoreSettings().Priority;
                if ((int)p < (int)bestPrio
                    || (acceptSamePriority && (int)p < (int)currentPriority)
                    || (!acceptSamePriority && (int)p <= (int)currentPriority))
                {
                    continue;
                }

                float dSq = start.DistanceToSquared(dest.Position);
                if (dSq > bestDistSq || !dest.Accepts(t))
                {
                    continue;
                }

                Thing? thing = dest as Thing;
                if (thing != null && thing.Faction != faction)
                {
                    continue;
                }
                if (thing != null)
                {
                    if (carrier != null)
                    {
                        if (thing.IsForbidden(carrier))
                        {
                            continue;
                        }
                    }
                    else if (faction != null && thing.IsForbidden(faction))
                    {
                        continue;
                    }
                }

                if (thing != null && requiresDestReservation)
                {
                    if (thing is IHaulEnroute enroute)
                    {
                        if (!map.reservationManager.OnlyReservationsForJobDef(thing, JobDefOf.HaulToContainer) || enroute.GetSpaceRemainingWithEnroute(t.def) <= 0)
                        {
                            continue;
                        }
                    }
                    else if (carrier != null)
                    {
                        if (!carrier.CanReserveNew(thing))
                        {
                            continue;
                        }
                    }
                    else if (faction != null && map.reservationManager.IsReservedByAnyoneOf(thing, faction))
                    {
                        continue;
                    }
                }

                if (carrier != null)
                {
                    IntVec3 destCell = thing != null ? thing.Position : dest.Position;
                    LocalTargetInfo destTarget = thing != null ? new LocalTargetInfo(thing) : new LocalTargetInfo(destCell);
                    if (!carrier.Map.reachability.CanReach(start, destTarget, PathEndMode.ClosestTouch, TraverseParms.For(carrier)))
                    {
                        continue;
                    }
                }

                bestDistSq = dSq;
                bestPrio = p;
                haulDestination = dest;
            }

            CompatManager.RecordHit(FeatureId.FastHaulStorageIndex);
            __result = haulDestination != null;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastHaulStorageIndex, ex);
            return true;
        }
    }

    private static bool IsInValidBestStoragePrefix(Thing t, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastHaulStorageIndex))
        {
            return true;
        }

        try
        {
            IHaulDestination? cur = StoreUtility.CurrentHaulDestinationOf(t);
            if (cur == null || !cur.Accepts(t) || (cur is Building b && b.Faction != Faction.OfPlayer))
            {
                CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                __result = false;
                return false;
            }

            Map? mapHeld = t.MapHeld;
            if (mapHeld?.haulDestinationManager == null)
            {
                return true;
            }

            StoragePriority curPrio = cur.GetStoreSettings().Priority;
            StoragePriority maxPrio = GetSnapshot(mapHeld.haulDestinationManager).MaxAnyPriority;
            if ((int)curPrio >= (int)maxPrio)
            {
                CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                __result = true;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastHaulStorageIndex, ex);
            return true;
        }
    }

    private static bool ShouldBeHaulablePrefix(ListerHaulables __instance, Thing t, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastHaulStorageIndex))
        {
            return true;
        }

        try
        {
            ThingDef def = t.def;
            if (!def.alwaysHaulable)
            {
                if (!def.EverHaulable)
                {
                    CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                    __result = false;
                    return false;
                }
            }

            if (t.IsForbidden(Faction.OfPlayer))
            {
                __result = false;
                return false;
            }

            if (!def.alwaysHaulable)
            {
                Map map = listerMapRef!(__instance);
                if (map.designationManager.DesignationOn(t, DesignationDefOf.Haul) == null && !t.IsInAnyStorage())
                {
                    __result = false;
                    return false;
                }
            }

            if (t.IsInValidBestStorage())
            {
                __result = false;
                return false;
            }

            if (t.ParentHolder is IHaulSource { HaulSourceEnabled: false })
            {
                __result = false;
                return false;
            }

            CompatManager.RecordHit(FeatureId.FastHaulStorageIndex);
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastHaulStorageIndex, ex);
            return true;
        }
    }
}
