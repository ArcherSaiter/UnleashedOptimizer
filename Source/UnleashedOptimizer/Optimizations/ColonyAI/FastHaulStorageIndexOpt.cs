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
    private delegate void StoreCellWorkerDelegate(
        Thing t,
        Pawn? carrier,
        Map map,
        Faction? faction,
        ISlotGroup slotGroup,
        bool needAccurateResult,
        ref IntVec3 closestSlot,
        ref float closestDistSquared,
        ref StoragePriority foundPriority);

    private sealed class DefStoragePlan
    {
        public StoragePriority MaxSlotPriority;
        public SlotGroup[] MatchingSlotGroups = Array.Empty<SlotGroup>();
    }

    private sealed class ManagerSnapshot
    {
        public List<IHaulDestination>? DestsList;
        public List<SlotGroup>? GroupsList;
        public int DestVer;
        public int GroupVer;
        public int PrioGen;
        public int SettingsGen;
        public bool ForeignAllowedToAccept;
        public StoragePriority MaxNonSlotPriority;
        public StoragePriority MaxNonGraveNonSlotPriority;
        public IHaulDestination[] NonSlotGroupDests = Array.Empty<IHaulDestination>();
        public SlotGroup[] AllGroups = Array.Empty<SlotGroup>();
        public readonly object DefPlanLock = new();
        public DefStoragePlan?[] DefPlans = Array.Empty<DefStoragePlan?>();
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
    private static AccessTools.FieldRef<ThingFilter, HashSet<ThingDef>>? allowedDefsRef;
    private static AccessTools.FieldRef<ThingFilter, bool>? onlySpecialRef;
    private static StoreCellWorkerDelegate? storeCellWorkerFn;

    private static MethodInfo? mAllowedToAcceptThing;
    private static volatile bool foreignAllowedToAccept;
    private static int priorityGen = 1;
    private static int settingsGen = 1;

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
        allowedDefsRef = ReflectionUtil.TryFieldRef<ThingFilter, HashSet<ThingDef>>("allowedDefs")
            ?? throw new InvalidOperationException("ThingFilter.allowedDefs not found.");
        onlySpecialRef = ReflectionUtil.TryFieldRef<ThingFilter, bool>("onlySpecialFilters")
            ?? throw new InvalidOperationException("ThingFilter.onlySpecialFilters not found.");

        MethodInfo? mWorker = AccessTools.DeclaredMethod(
            typeof(StoreUtility),
            "TryFindBestBetterStoreCellForWorker",
            new[]
            {
                typeof(Thing),
                typeof(Pawn),
                typeof(Map),
                typeof(Faction),
                typeof(ISlotGroup),
                typeof(bool),
                typeof(IntVec3).MakeByRefType(),
                typeof(float).MakeByRefType(),
                typeof(StoragePriority).MakeByRefType()
            });
        if (mWorker != null)
        {
            storeCellWorkerFn = (StoreCellWorkerDelegate)mWorker.CreateDelegate(typeof(StoreCellWorkerDelegate));
        }

        mAllowedToAcceptThing = AccessTools.DeclaredMethod(typeof(StorageSettings), nameof(StorageSettings.AllowedToAccept), new[] { typeof(Thing) });
        RefreshCompat();

        string baseId = FeatureRegistry.Get(FeatureId.FastHaulStorageIndex).SubId;

        MethodInfo? prioNotify = AccessTools.DeclaredMethod(typeof(HaulDestinationManager), nameof(HaulDestinationManager.Notify_HaulDestinationChangedPriority));
        if (prioNotify != null)
        {
            harmony.Patch(prioNotify, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnPriorityChanged)));
        }

        MethodInfo? setPriority = AccessTools.PropertySetter(typeof(StorageSettings), nameof(StorageSettings.Priority));
        if (setPriority != null)
        {
            harmony.Patch(setPriority, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnPriorityChanged)));
        }

        PatchSettingsPostfix(harmony, AccessTools.DeclaredMethod(typeof(StorageSettings), "TryNotifyChanged"));
        PatchSettingsPostfix(harmony, AccessTools.DeclaredMethod(typeof(StorageSettings), nameof(StorageSettings.SetFromPreset), new[] { typeof(StorageSettingsPreset) }));
        PatchSettingsPostfix(harmony, AccessTools.DeclaredMethod(typeof(StorageSettings), nameof(StorageSettings.CopyFrom), new[] { typeof(StorageSettings) }));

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

        // Sub-patch B: Def-indexed max-priority check in IsInValidBestStorage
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

        // Sub-patch D: Def-filtered SlotGroup iteration in TryFindBestBetterStoreCellFor
        MethodInfo? bestCell = AccessTools.DeclaredMethod(
            typeof(StoreUtility),
            nameof(StoreUtility.TryFindBestBetterStoreCellFor),
            new[]
            {
                typeof(Thing),
                typeof(Pawn),
                typeof(Map),
                typeof(StoragePriority),
                typeof(Faction),
                typeof(IntVec3).MakeByRefType(),
                typeof(bool)
            });
        if (bestCell != null && storeCellWorkerFn != null)
        {
            var hCell = new Harmony(baseId + ".storecell");
            hCell.Patch(bestCell, prefix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(TryFindBestBetterStoreCellForPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastHaulStorageIndex, bestCell, GuardMode.StepAsideOnConflict, subHarmony: hCell);
        }

        CompatManager.OnAuditCompleted += OnSessionOrAuditReset;
        GameLifecycleHooks.OnSessionReset += OnSessionOrAuditReset;
    }

    private static void PatchSettingsPostfix(Harmony h, MethodInfo? m)
    {
        if (m != null)
        {
            h.Patch(m, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnSettingsChanged)));
        }
    }

    private static void RefreshCompat()
    {
        foreignAllowedToAccept = ReflectionUtil.HasForeignPatch(mAllowedToAcceptThing);
    }

    private static void OnSessionOrAuditReset()
    {
        RefreshCompat();
        Interlocked.Increment(ref priorityGen);
        Interlocked.Increment(ref settingsGen);
    }

    private static void OnPriorityChanged()
    {
        Interlocked.Increment(ref priorityGen);
    }

    private static void OnSettingsChanged()
    {
        Interlocked.Increment(ref settingsGen);
    }

    private static ManagerSnapshot GetSnapshot(HaulDestinationManager hdm)
    {
        List<IHaulDestination> dests = destListRef!(hdm);
        List<SlotGroup> groups = groupListRef!(hdm);
        int dv = destListVerRef!(dests);
        int gv = groupListVerRef!(groups);
        int pg = Volatile.Read(ref priorityGen);
        int sg = Volatile.Read(ref settingsGen);
        bool foreignAcc = foreignAllowedToAccept;

        Holder holder = Snapshots.GetOrCreateValue(hdm);
        ManagerSnapshot? snap = Volatile.Read(ref holder.Current);
        if (snap != null
            && ReferenceEquals(snap.DestsList, dests)
            && ReferenceEquals(snap.GroupsList, groups)
            && snap.DestVer == dv
            && snap.GroupVer == gv
            && snap.PrioGen == pg
            && snap.SettingsGen == sg
            && snap.ForeignAllowedToAccept == foreignAcc)
        {
            return snap;
        }

        List<IHaulDestination>? nonSlots = null;
        StoragePriority maxNonSlotPrio = StoragePriority.Unstored;
        StoragePriority maxNonGravePrio = StoragePriority.Unstored;

        for (int i = 0; i < dests.Count; i++)
        {
            IHaulDestination d = dests[i];
            if (d == null || d is ISlotGroupParent)
            {
                continue;
            }
            StoragePriority p = d.GetStoreSettings().Priority;
            if ((int)p > (int)maxNonSlotPrio)
            {
                maxNonSlotPrio = p;
            }
            if (!(d is Building_Grave) && (int)p > (int)maxNonGravePrio)
            {
                maxNonGravePrio = p;
            }
            (nonSlots ??= new List<IHaulDestination>(8)).Add(d);
        }

        int planCap = Math.Max(DefDatabase<ThingDef>.DefCount + 64, 512);
        var built = new ManagerSnapshot
        {
            DestsList = dests,
            GroupsList = groups,
            DestVer = dv,
            GroupVer = gv,
            PrioGen = pg,
            SettingsGen = sg,
            ForeignAllowedToAccept = foreignAcc,
            MaxNonSlotPriority = maxNonSlotPrio,
            MaxNonGraveNonSlotPriority = maxNonGravePrio,
            NonSlotGroupDests = nonSlots != null ? nonSlots.ToArray() : Array.Empty<IHaulDestination>(),
            AllGroups = groups.Count > 0 ? groups.ToArray() : Array.Empty<SlotGroup>(),
            DefPlans = new DefStoragePlan?[planCap]
        };
        Volatile.Write(ref holder.Current, built);
        return built;
    }

    private static bool CanSettingsAcceptDef(StorageSettings? settings, ThingDef def, bool foreignAcc)
    {
        if (foreignAcc)
        {
            return true;
        }

        StorageSettings? cur = settings;
        for (int depth = 0; cur != null && depth < 8; depth++)
        {
            ThingFilter? filter = cur.filter;
            if (filter == null)
            {
                return false;
            }
            if (filter.GetType() == typeof(ThingFilter)
                && !onlySpecialRef!(filter)
                && !allowedDefsRef!(filter).Contains(def))
            {
                return false;
            }
            IStoreSettingsParent? owner = cur.owner;
            cur = owner?.GetParentStoreSettings();
        }
        return true;
    }

    private static DefStoragePlan GetDefPlan(ManagerSnapshot snap, ThingDef def)
    {
        ushort idx = def.index;
        DefStoragePlan?[] arr = Volatile.Read(ref snap.DefPlans);
        if (idx < arr.Length)
        {
            DefStoragePlan? cached = Volatile.Read(ref arr[idx]);
            if (cached != null)
            {
                return cached;
            }
        }

        lock (snap.DefPlanLock)
        {
            arr = snap.DefPlans;
            if (idx >= arr.Length)
            {
                int newSize = Math.Max(idx + 64, arr.Length * 2);
                var resized = new DefStoragePlan?[newSize];
                Array.Copy(arr, resized, arr.Length);
                Volatile.Write(ref snap.DefPlans, resized);
                arr = resized;
            }

            DefStoragePlan? existing = arr[idx];
            if (existing != null)
            {
                return existing;
            }

            SlotGroup[] groups = snap.AllGroups;
            StoragePriority maxSlotPrio = StoragePriority.Unstored;
            List<SlotGroup>? matching = null;
            bool foreignAcc = snap.ForeignAllowedToAccept;

            for (int i = 0; i < groups.Length; i++)
            {
                SlotGroup sg = groups[i];
                if (sg == null)
                {
                    continue;
                }
                StorageSettings settings = sg.Settings;
                if (!CanSettingsAcceptDef(settings, def, foreignAcc))
                {
                    continue;
                }
                StoragePriority p = settings.Priority;
                if ((int)p > (int)maxSlotPrio)
                {
                    maxSlotPrio = p;
                }
                (matching ??= new List<SlotGroup>(8)).Add(sg);
            }

            var created = new DefStoragePlan
            {
                MaxSlotPriority = maxSlotPrio,
                MatchingSlotGroups = matching != null ? matching.ToArray() : Array.Empty<SlotGroup>()
            };
            Volatile.Write(ref arr[idx], created);
            return created;
        }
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

            ManagerSnapshot snap = GetSnapshot(map.haulDestinationManager);
            IHaulDestination[] list = snap.NonSlotGroupDests;
            if (list.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                __result = false;
                return false;
            }

            StoragePriority maxNs = t.CanBeBuried() ? snap.MaxNonSlotPriority : snap.MaxNonGraveNonSlotPriority;
            if ((acceptSamePriority && (int)maxNs < (int)currentPriority)
                || (!acceptSamePriority && (int)maxNs <= (int)currentPriority))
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
                StoragePriority p = dest.GetStoreSettings().Priority;
                if ((int)p < (int)bestPrio
                    || (acceptSamePriority && (int)p < (int)currentPriority)
                    || (!acceptSamePriority && (int)p <= (int)currentPriority))
                {
                    break;
                }
                if ((dest is Building_Grave && !t.CanBeBuried()) || !dest.HaulDestinationEnabled)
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
            ManagerSnapshot snap = GetSnapshot(mapHeld.haulDestinationManager);
            Thing inner = t is MinifiedThing mt ? mt.InnerThing : t;
            DefStoragePlan defPlan = GetDefPlan(snap, inner.def);
            StoragePriority maxNs = t.CanBeBuried() ? snap.MaxNonSlotPriority : snap.MaxNonGraveNonSlotPriority;

            if ((int)curPrio >= (int)defPlan.MaxSlotPriority && (int)curPrio >= (int)maxNs)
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

    private static bool TryFindBestBetterStoreCellForPrefix(
        Thing t,
        Pawn? carrier,
        Map map,
        StoragePriority currentPriority,
        Faction? faction,
        out IntVec3 foundCell,
        bool needAccurateResult,
        ref bool __result)
    {
        foundCell = IntVec3.Invalid;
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

            ManagerSnapshot snap = GetSnapshot(map.haulDestinationManager);
            Thing inner = t is MinifiedThing mt ? mt.InnerThing : t;
            DefStoragePlan defPlan = GetDefPlan(snap, inner.def);
            SlotGroup[] matching = defPlan.MatchingSlotGroups;
            if (matching.Length == 0 || (int)defPlan.MaxSlotPriority <= (int)currentPriority)
            {
                CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                __result = false;
                return false;
            }

            StoragePriority foundPriority = currentPriority;
            float closestDistSquared = 2.1474836E+09f;
            IntVec3 closestSlot = IntVec3.Invalid;

            for (int i = 0; i < matching.Length; i++)
            {
                SlotGroup sg = matching[i];
                StoragePriority priority = sg.Settings.Priority;
                if ((int)priority < (int)foundPriority || (int)priority <= (int)currentPriority)
                {
                    break;
                }
                if ((!(sg.parent is Thing thing) || thing.Faction == faction) && sg.parent.HaulDestinationEnabled)
                {
                    storeCellWorkerFn!(t, carrier, map, faction, sg, needAccurateResult, ref closestSlot, ref closestDistSquared, ref foundPriority);
                }
            }

            foundCell = closestSlot;
            __result = closestSlot.IsValid;
            CompatManager.RecordHit(FeatureId.FastHaulStorageIndex);
            return false;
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
