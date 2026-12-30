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
        public IHaulDestination[] MatchingNonSlotDests = Array.Empty<IHaulDestination>();
        public StoragePriority MaxNonSlotDefPriority;
        public StoragePriority MaxNonGraveNonSlotDefPriority;
    }

    private sealed class MapStorageState
    {
        public int ContentGen = 1;
    }

    private sealed class BestStorageMemo
    {
        public readonly Map Map;
        public readonly IntVec3 Pos;
        public readonly IThingHolder? ParentHolder;
        public readonly int StackCount;
        public readonly int HitPoints;
        public readonly byte RotStage;
        public readonly int DestVer;
        public readonly int GroupVer;
        public readonly int PrioGen;
        public readonly int SettingsGen;
        public readonly int ContentGen;
        public readonly int Tick;

        public BestStorageMemo(
            Map map,
            IntVec3 pos,
            IThingHolder? parentHolder,
            int stackCount,
            int hitPoints,
            byte rotStage,
            int destVer,
            int groupVer,
            int prioGen,
            int settingsGen,
            int contentGen,
            int tick)
        {
            Map = map;
            Pos = pos;
            ParentHolder = parentHolder;
            StackCount = stackCount;
            HitPoints = hitPoints;
            RotStage = rotStage;
            DestVer = destVer;
            GroupVer = groupVer;
            PrioGen = prioGen;
            SettingsGen = settingsGen;
            ContentGen = contentGen;
            Tick = tick;
        }
    }

    private sealed class BestStorageMemoHolder
    {
        public BestStorageMemo? Current;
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
    private static readonly ConditionalWeakTable<Map, MapStorageState> MapStates = new();
    private static readonly ConditionalWeakTable<Thing, BestStorageMemoHolder> BestStorageMemos = new();
    private static readonly int[] PawnStorageReserveGen = new int[8192];
    private const int PawnResMask = 8191;
    private static sbyte[]? defHasRottable;
    private static readonly object RottableDefLock = new();

    private static AccessTools.FieldRef<HaulDestinationManager, List<IHaulDestination>>? destListRef;
    private static AccessTools.FieldRef<HaulDestinationManager, List<SlotGroup>>? groupListRef;
    private static AccessTools.FieldRef<List<IHaulDestination>, int>? destListVerRef;
    private static AccessTools.FieldRef<List<SlotGroup>, int>? groupListVerRef;
    private static AccessTools.FieldRef<ListerHaulables, Map>? listerMapRef;
    private static AccessTools.FieldRef<ThingGrid, Map>? thingGridMapRef;
    private static AccessTools.FieldRef<ReservationManager, Map>? resMgrMapRef;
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
        thingGridMapRef = ReflectionUtil.TryFieldRef<ThingGrid, Map>("map");
        resMgrMapRef = ReflectionUtil.TryFieldRef<ReservationManager, Map>("map");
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

        // Content/reservation invalidation hooks for full-SlotGroup & BestStorage caches
        if (thingGridMapRef != null)
        {
            MethodInfo? mTgReg = AccessTools.DeclaredMethod(typeof(ThingGrid), nameof(ThingGrid.Register), new[] { typeof(Thing) });
            MethodInfo? mTgDereg = AccessTools.DeclaredMethod(typeof(ThingGrid), nameof(ThingGrid.Deregister), new[] { typeof(Thing), typeof(bool) });
            if (mTgReg != null) harmony.Patch(mTgReg, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnThingGridRegister)));
            if (mTgDereg != null) harmony.Patch(mTgDereg, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnThingGridDeregister)));
        }
        MethodInfo? mSplitOff = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.SplitOff), new[] { typeof(int) });
        if (mSplitOff != null) harmony.Patch(mSplitOff, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnThingSplitOff)));

        MethodInfo? mSgAdd = AccessTools.DeclaredMethod(typeof(SlotGroup), nameof(SlotGroup.Notify_AddedCell), new[] { typeof(IntVec3) });
        MethodInfo? mSgLost = AccessTools.DeclaredMethod(typeof(SlotGroup), nameof(SlotGroup.Notify_LostCell), new[] { typeof(IntVec3) });
        if (mSgAdd != null) harmony.Patch(mSgAdd, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnSlotGroupChanged)));
        if (mSgLost != null) harmony.Patch(mSgLost, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnSlotGroupChanged)));

        if (resMgrMapRef != null)
        {
            MethodInfo? mRes = AccessTools.DeclaredMethod(
                typeof(ReservationManager),
                nameof(ReservationManager.Reserve),
                new[] { typeof(Pawn), typeof(Job), typeof(LocalTargetInfo), typeof(int), typeof(int), typeof(ReservationLayerDef), typeof(bool), typeof(bool), typeof(bool) });
            MethodInfo? mRel1 = AccessTools.DeclaredMethod(typeof(ReservationManager), nameof(ReservationManager.Release), new[] { typeof(LocalTargetInfo), typeof(Pawn), typeof(Job) });
            MethodInfo? mRel2 = AccessTools.DeclaredMethod(typeof(ReservationManager), nameof(ReservationManager.ReleaseAllForTarget), new[] { typeof(Thing) });
            MethodInfo? mRel3 = AccessTools.DeclaredMethod(typeof(ReservationManager), nameof(ReservationManager.ReleaseClaimedBy), new[] { typeof(Pawn), typeof(Job) });
            MethodInfo? mRel4 = AccessTools.DeclaredMethod(typeof(ReservationManager), nameof(ReservationManager.ReleaseAllClaimedBy), new[] { typeof(Pawn) });
            if (mRes != null) harmony.Patch(mRes, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnReservationMutatedBool)));
            if (mRel1 != null) harmony.Patch(mRel1, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnReleaseTarget)));
            if (mRel2 != null) harmony.Patch(mRel2, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnReleaseAllForTarget)));
            if (mRel3 != null) harmony.Patch(mRel3, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnReleaseClaimedBy)));
            if (mRel4 != null) harmony.Patch(mRel4, postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(OnReleaseAllClaimedBy)));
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

        // Sub-patch B: Def-indexed max-priority check in IsInValidBestStorage
        MethodInfo? bestStorage = AccessTools.DeclaredMethod(typeof(StoreUtility), nameof(StoreUtility.IsInValidBestStorage), new[] { typeof(Thing) });
        if (bestStorage != null)
        {
            var hBest = new Harmony(baseId + ".beststorage");
            hBest.Patch(
                bestStorage,
                prefix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(IsInValidBestStoragePrefix)),
                postfix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(IsInValidBestStoragePostfix)) { priority = Priority.Last });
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
            hCell.Patch(bestCell, prefix: new HarmonyMethod(typeof(FastHaulStorageIndexOpt), nameof(TryFindBestBetterStoreCellForPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastHaulStorageIndex,
                bestCell,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hCell);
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
        BestStorageMemos.Clear();
        MapStates.Clear();
        Array.Clear(PawnStorageReserveGen, 0, PawnStorageReserveGen.Length);
        Volatile.Write(ref defHasRottable, null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetMapContentGen(Map map)
    {
        return Volatile.Read(ref MapStates.GetOrCreateValue(map).ContentGen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BumpMapContent(Map? map)
    {
        if (map != null && MapStates.TryGetValue(map, out MapStorageState? st))
        {
            Interlocked.Increment(ref st.ContentGen);
        }
    }

    private static void OnThingGridRegister(ThingGrid __instance, Thing t)
    {
        if (t == null) return;
        Map? map = thingGridMapRef!(__instance);
        if (map == null || !t.Position.InBounds(map)) return;
        if (t.def.EverStorable(willMinifyIfPossible: false) && map.haulDestinationManager?.SlotGroupParentAt(t.Position) != null)
        {
            BumpMapContent(map);
        }
    }

    private static void OnThingGridDeregister(ThingGrid __instance, Thing t, bool doEvenIfDespawned)
    {
        if (t == null || (!t.Spawned && !doEvenIfDespawned)) return;
        OnThingGridRegister(__instance, t);
    }

    private static void OnThingSplitOff(Thing __instance)
    {
        if (__instance != null && __instance.Spawned && __instance.Map is { } map && map.haulDestinationManager?.SlotGroupParentAt(__instance.Position) != null)
        {
            BumpMapContent(map);
        }
    }

    private static void OnSlotGroupChanged(SlotGroup __instance)
    {
        BumpMapContent(__instance?.parent?.Map);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStorageTarget(Map map, LocalTargetInfo target)
    {
        if (!target.IsValid)
        {
            return false;
        }
        if (!target.HasThing)
        {
            return target.Cell.InBounds(map) && map.haulDestinationManager?.SlotGroupParentAt(target.Cell) != null;
        }
        Thing th = target.Thing;
        return th is IHaulDestination
            || (th.Spawned && th.Position.InBounds(map) && map.haulDestinationManager?.SlotGroupParentAt(th.Position) != null);
    }

    private static void OnReservationMutatedBool(ReservationManager __instance, Pawn claimant, LocalTargetInfo target, bool __result)
    {
        if (!__result || __instance == null)
        {
            return;
        }
        Map? map = resMgrMapRef!(__instance);
        if (map == null || !IsStorageTarget(map, target))
        {
            return;
        }
        BumpMapContent(map);
        if (claimant != null)
        {
            Volatile.Write(ref PawnStorageReserveGen[claimant.thingIDNumber & PawnResMask], GetMapContentGen(map));
        }
    }

    private static void OnReleaseTarget(ReservationManager __instance, LocalTargetInfo target)
    {
        if (__instance == null)
        {
            return;
        }
        Map? map = resMgrMapRef!(__instance);
        if (map != null && IsStorageTarget(map, target))
        {
            BumpMapContent(map);
        }
    }

    private static void OnReleaseAllForTarget(ReservationManager __instance, Thing t)
    {
        if (__instance == null || t == null)
        {
            return;
        }
        Map? map = resMgrMapRef!(__instance);
        if (map != null
            && (t is IHaulDestination || (t.Spawned && t.Position.InBounds(map) && map.haulDestinationManager?.SlotGroupParentAt(t.Position) != null)))
        {
            BumpMapContent(map);
        }
    }

    private static void OnReleaseClaimedBy(ReservationManager __instance, Pawn claimant, Job job)
    {
        if (__instance == null || claimant == null)
        {
            return;
        }
        if (Volatile.Read(ref PawnStorageReserveGen[claimant.thingIDNumber & PawnResMask]) == 0)
        {
            return;
        }
        Map? map = resMgrMapRef!(__instance);
        if (map == null)
        {
            return;
        }
        if (job == null
            || IsStorageTarget(map, job.targetA)
            || IsStorageTarget(map, job.targetB)
            || IsStorageTarget(map, job.targetC)
            || (job.targetQueueA != null && job.targetQueueA.Count > 0)
            || (job.targetQueueB != null && job.targetQueueB.Count > 0))
        {
            BumpMapContent(map);
        }
    }

    private static void OnReleaseAllClaimedBy(ReservationManager __instance, Pawn claimant)
    {
        if (__instance == null || claimant == null)
        {
            return;
        }
        int slot = claimant.thingIDNumber & PawnResMask;
        if (Volatile.Read(ref PawnStorageReserveGen[slot]) == 0)
        {
            return;
        }
        Volatile.Write(ref PawnStorageReserveGen[slot], 0);
        BumpMapContent(resMgrMapRef!(__instance));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetRotStageFast(Thing t, ThingDef def)
    {
        ushort idx = def.index;
        sbyte[]? tbl = Volatile.Read(ref defHasRottable);
        if (tbl == null || idx >= tbl.Length)
        {
            tbl = EnsureRottableTable(idx);
        }
        sbyte flag = Volatile.Read(ref tbl[idx]);
        if (flag == 0)
        {
            flag = (sbyte)(def.HasComp(typeof(CompRottable)) ? 1 : -1);
            Volatile.Write(ref tbl[idx], flag);
        }
        if (flag < 0)
        {
            return 0;
        }
        CompRottable? rot = t.TryGetComp<CompRottable>();
        return rot != null ? (byte)rot.Stage : (byte)0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static sbyte[] EnsureRottableTable(ushort idxNeeded)
    {
        lock (RottableDefLock)
        {
            sbyte[]? tbl = defHasRottable;
            if (tbl != null && idxNeeded < tbl.Length)
            {
                return tbl;
            }
            int size = Math.Max(DefDatabase<ThingDef>.DefCount + 64, idxNeeded + 64);
            var next = new sbyte[size];
            if (tbl != null)
            {
                Array.Copy(tbl, next, tbl.Length);
            }
            Volatile.Write(ref defHasRottable, next);
            return next;
        }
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

            SlotGroup[] matchArr = matching != null ? matching.ToArray() : Array.Empty<SlotGroup>();

            IHaulDestination[] allNonSlot = snap.NonSlotGroupDests;
            List<IHaulDestination>? matchNonSlot = null;
            StoragePriority maxNonSlotDef = StoragePriority.Unstored;
            StoragePriority maxNonGraveDef = StoragePriority.Unstored;

            for (int i = 0; i < allNonSlot.Length; i++)
            {
                IHaulDestination d = allNonSlot[i];
                StorageSettings settings = d.GetStoreSettings();
                if (!CanSettingsAcceptDef(settings, def, foreignAcc))
                {
                    continue;
                }
                StoragePriority p = settings.Priority;
                if ((int)p > (int)maxNonSlotDef)
                {
                    maxNonSlotDef = p;
                }
                if (!(d is Building_Grave) && (int)p > (int)maxNonGraveDef)
                {
                    maxNonGraveDef = p;
                }
                (matchNonSlot ??= new List<IHaulDestination>(4)).Add(d);
            }

            var created = new DefStoragePlan
            {
                MaxSlotPriority = maxSlotPrio,
                MatchingSlotGroups = matchArr,
                MatchingNonSlotDests = matchNonSlot != null ? matchNonSlot.ToArray() : Array.Empty<IHaulDestination>(),
                MaxNonSlotDefPriority = maxNonSlotDef,
                MaxNonGraveNonSlotDefPriority = maxNonGraveDef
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
            Thing inner = (t is MinifiedThing mt && mt.InnerThing != null) ? mt.InnerThing : t;
            DefStoragePlan defPlan = GetDefPlan(snap, inner.def);
            IHaulDestination[] list = defPlan.MatchingNonSlotDests;
            if (list.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                __result = false;
                return false;
            }

            StoragePriority maxNs = t.CanBeBuried() ? defPlan.MaxNonSlotDefPriority : defPlan.MaxNonGraveNonSlotDefPriority;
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
            Map? mapHeld = t.MapHeld;
            HaulDestinationManager? hdm = mapHeld?.haulDestinationManager;
            ManagerSnapshot? snap = hdm != null ? GetSnapshot(hdm) : null;
            int contentGen = mapHeld != null ? GetMapContentGen(mapHeld) : 0;
            int now = GenTicks.TicksGame;
            Thing inner = (t is MinifiedThing mt && mt.InnerThing != null) ? mt.InnerThing : t;
            byte rotStage = GetRotStageFast(inner, inner.def);
            IntVec3 pos = t.Position;
            IThingHolder? ph = t.ParentHolder;
            int stack = t.stackCount;
            int hp = t.HitPoints;

            if (snap != null && !foreignAllowedToAccept && t is not Book)
            {
                if (BestStorageMemos.TryGetValue(t, out BestStorageMemoHolder? holder))
                {
                    BestStorageMemo? memo = Volatile.Read(ref holder.Current);
                    if (memo != null
                        && ReferenceEquals(memo.Map, mapHeld)
                        && memo.Pos == pos
                        && ReferenceEquals(memo.ParentHolder, ph)
                        && memo.StackCount == stack
                        && memo.HitPoints == hp
                        && memo.RotStage == rotStage
                        && memo.DestVer == snap.DestVer
                        && memo.GroupVer == snap.GroupVer
                        && memo.PrioGen == snap.PrioGen
                        && memo.SettingsGen == snap.SettingsGen
                        && memo.ContentGen == contentGen
                        && (uint)(now - memo.Tick) < 120u)
                    {
                        CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                        __result = true;
                        return false;
                    }
                }
            }

            IHaulDestination? cur = StoreUtility.CurrentHaulDestinationOf(t);
            if (cur == null || !cur.Accepts(t) || (cur is Building b && b.Faction != Faction.OfPlayer))
            {
                CompatManager.RecordSkip(FeatureId.FastHaulStorageIndex);
                __result = false;
                return false;
            }

            if (snap == null)
            {
                return true;
            }

            StoragePriority curPrio = cur.GetStoreSettings().Priority;
            DefStoragePlan defPlan = GetDefPlan(snap, inner.def);
            StoragePriority maxNs = t.CanBeBuried() ? defPlan.MaxNonSlotDefPriority : defPlan.MaxNonGraveNonSlotDefPriority;

            if ((int)curPrio >= (int)defPlan.MaxSlotPriority && (int)curPrio >= (int)maxNs)
            {
                StampBestStorageMemo(t, mapHeld!, pos, ph, stack, hp, rotStage, snap, contentGen, now);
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

    private static void IsInValidBestStoragePostfix(Thing t, bool __result, bool __runOriginal)
    {
        if (!__runOriginal || !__result || !CompatManager.IsActive(FeatureId.FastHaulStorageIndex))
        {
            return;
        }
        if (t == null || foreignAllowedToAccept || t is Book)
        {
            return;
        }

        Map? mapHeld = t.MapHeld;
        HaulDestinationManager? hdm = mapHeld?.haulDestinationManager;
        if (mapHeld == null || hdm == null)
        {
            return;
        }

        ManagerSnapshot snap = GetSnapshot(hdm);
        Thing inner = (t is MinifiedThing mt && mt.InnerThing != null) ? mt.InnerThing : t;
        StampBestStorageMemo(
            t,
            mapHeld,
            t.Position,
            t.ParentHolder,
            t.stackCount,
            t.HitPoints,
            GetRotStageFast(inner, inner.def),
            snap,
            GetMapContentGen(mapHeld),
            GenTicks.TicksGame);
    }

    private static void StampBestStorageMemo(
        Thing t,
        Map mapHeld,
        IntVec3 pos,
        IThingHolder? ph,
        int stack,
        int hp,
        byte rotStage,
        ManagerSnapshot snap,
        int contentGen,
        int now)
    {
        BestStorageMemoHolder holder = BestStorageMemos.GetOrCreateValue(t);
        var memo = new BestStorageMemo(
            mapHeld,
            pos,
            ph,
            stack,
            hp,
            rotStage,
            snap.DestVer,
            snap.GroupVer,
            snap.PrioGen,
            snap.SettingsGen,
            contentGen,
            now);
        Volatile.Write(ref holder.Current, memo);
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
            Thing inner = (t is MinifiedThing mt && mt.InnerThing != null) ? mt.InnerThing : t;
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
