using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.Sound;

namespace UnleashedOptimizer.Optimizations.Managers;

/// <summary>
/// Eliminates redundant per-tick Thing.DoTick() calls for static buildings and containers by
/// temporarily removing eligible non-pawn things from TickManager.tickListNormal and either
/// sleeping permanently until state mutation, or driving exact-cadence callbacks via a tiny min-heap:
/// 1. Suspended cryptosleep caskets (Building_CryptosleepCasket / Building_AncientCryptosleepCasket): 0 DoTick calls.
/// 2. Empty or non-ticking Building_Casket / Building_Grave / Building_Sarcophagus / Building_Crate: 0 DoTick calls while empty.
/// 3. Zero-active-comp Mineable veins: 0 DoTick calls permanently.
/// 4. Closed, settled Building_Door: direct DoTick only on exact doorTempEqualizeIntervalClosed cadence; 0-tick wake on open.
/// 5. Building_SteamGeyser: 250-tick safety sleep while harvested (instant wake on generator despawn) and exact-tick wake before next spray.
/// 6. Spawned Corpse &amp; Corpse-containing Graves/Sarcophagi: direct DoTick only on exact 250-tick TickRare cadence.
/// </summary>
internal static class DormantStaticThingTickOpt
{
    private enum DormantKind : byte
    {
        PermanentSleep = 1,
        DirectPeriodicTick = 2,
        HarvestedGeyser = 3,
        IdleGeyser = 4
    }

    private enum EntityCategory : byte
    {
        CryptosleepCasket = 1,
        CasketContainer = 2,
        CorpseHolderCasket = 3,
        Mineable = 4,
        Door = 5,
        Geyser = 6,
        SpawnedCorpse = 7,
        StaticZeroCompThing = 8,
        RectTrigger = 9
    }

    private sealed class DormantEntry
    {
        public Thing Thing = null!;
        public DormantKind Kind;
        public EntityCategory Category;
        public int NextDueTick;
        public int Interval;
        public int HashOffset;
        public int HeapIndex = -1;
        public Thing? TrackedContent;
    }

    private static readonly Dictionary<Thing, DormantEntry> DormantByThing = new(ReferenceEqualityComparer.Instance);
    private static readonly List<DormantEntry> ScheduleHeap = new(256);
    private static readonly List<Thing> PendingClassify = new(128);
    private static readonly HashSet<Thing> PendingClassifySet = new(ReferenceEqualityComparer.Instance);
    private static readonly List<DormantEntry> TempWakeBuffer = new(64);
    private static readonly ConcurrentDictionary<Type, bool> CompOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> CompOverridesIntervalCache = new();

    private static AccessTools.FieldRef<TickManager, TickList>? tickListNormalRef;
    private static AccessTools.FieldRef<TickList, List<List<Thing>>>? tickListsRef;
    private static AccessTools.FieldRef<ThingWithComps, List<ThingComp>?>? twcCompsRef;
    private static AccessTools.FieldRef<Building_Door, bool>? doorOpenIntRef;
    private static AccessTools.FieldRef<Building_Door, int>? doorTicksSinceOpenRef;
    private static AccessTools.FieldRef<Building_Door, bool>? doorFreePassageClearedRef;
    private static AccessTools.FieldRef<Building_SteamGeyser, IntermittentSteamSprayer?>? geyserSprayerRef;
    private static AccessTools.FieldRef<Building_SteamGeyser, Sustainer?>? geyserSustainerRef;
    private static AccessTools.FieldRef<IntermittentSteamSprayer, int>? sprayerTicksUntilRef;
    private static AccessTools.FieldRef<IntermittentSteamSprayer, int>? sprayerSprayTicksLeftRef;
    private static AccessTools.FieldRef<CompPowerPlantSteam, Building_SteamGeyser?>? steamCompGeyserRef;

    private static MethodInfo? mContentsSuspended;
    private static MethodInfo? mCorpseShouldTick;
    private static MethodInfo? mTwcTick;
    private static MethodInfo? mTwcInterval;
    private static MethodInfo? mCompTick;
    private static MethodInfo? mCompInterval;
    private static MethodInfo? mDoorTick;
    private static MethodInfo? mDoorFreePassage;
    private static MethodInfo? mGeyserTick;
    private static MethodInfo? mSprayerTick;
    private static MethodInfo? mRectTriggerTick;

    private static volatile bool foreignContentsSuspended;
    private static volatile bool foreignCorpseShouldTick;
    private static volatile bool foreignTwcTick;
    private static volatile bool foreignTwcInterval;
    private static volatile bool foreignBaseCompTick;
    private static volatile bool foreignBaseCompInterval;
    private static volatile bool foreignDoorTick;
    private static volatile bool foreignDoorFreePassage;
    private static volatile bool foreignGeyserTick;
    private static volatile bool foreignSprayerTick;
    private static volatile bool foreignRectTriggerTick;

    private static bool needsRescanOnEnable;
    private static bool inTickListPrefix;

    public static void Install(Harmony harmony)
    {
        tickListNormalRef = ReflectionUtil.TryFieldRef<TickManager, TickList>("tickListNormal")
            ?? throw new InvalidOperationException("TickManager.tickListNormal not found.");
        tickListsRef = ReflectionUtil.TryFieldRef<TickList, List<List<Thing>>>("thingLists")
            ?? throw new InvalidOperationException("TickList.thingLists not found.");
        twcCompsRef = ReflectionUtil.TryFieldRef<ThingWithComps, List<ThingComp>?>("comps")
            ?? throw new InvalidOperationException("ThingWithComps.comps not found.");
        doorOpenIntRef = ReflectionUtil.TryFieldRef<Building_Door, bool>("openInt")
            ?? throw new InvalidOperationException("Building_Door.openInt not found.");
        doorTicksSinceOpenRef = ReflectionUtil.TryFieldRef<Building_Door, int>("ticksSinceOpen")
            ?? throw new InvalidOperationException("Building_Door.ticksSinceOpen not found.");
        doorFreePassageClearedRef = ReflectionUtil.TryFieldRef<Building_Door, bool>("freePassageWhenClearedReachabilityCache")
            ?? throw new InvalidOperationException("Building_Door.freePassageWhenClearedReachabilityCache not found.");
        geyserSprayerRef = ReflectionUtil.TryFieldRef<Building_SteamGeyser, IntermittentSteamSprayer?>("steamSprayer")
            ?? throw new InvalidOperationException("Building_SteamGeyser.steamSprayer not found.");
        geyserSustainerRef = ReflectionUtil.TryFieldRef<Building_SteamGeyser, Sustainer?>("spraySustainer")
            ?? throw new InvalidOperationException("Building_SteamGeyser.spraySustainer not found.");
        sprayerTicksUntilRef = ReflectionUtil.TryFieldRef<IntermittentSteamSprayer, int>("ticksUntilSpray")
            ?? throw new InvalidOperationException("IntermittentSteamSprayer.ticksUntilSpray not found.");
        sprayerSprayTicksLeftRef = ReflectionUtil.TryFieldRef<IntermittentSteamSprayer, int>("sprayTicksLeft")
            ?? throw new InvalidOperationException("IntermittentSteamSprayer.sprayTicksLeft not found.");
        steamCompGeyserRef = ReflectionUtil.TryFieldRef<CompPowerPlantSteam, Building_SteamGeyser?>("geyser")
            ?? throw new InvalidOperationException("CompPowerPlantSteam.geyser not found.");

        MethodInfo mTickListTick = AccessTools.DeclaredMethod(typeof(TickList), nameof(TickList.Tick))
            ?? throw new InvalidOperationException("TickList.Tick not found.");
        MethodInfo mRegister = AccessTools.DeclaredMethod(typeof(TickManager), nameof(TickManager.RegisterAllTickabilityFor), new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("TickManager.RegisterAllTickabilityFor not found.");
        MethodInfo mDeregister = AccessTools.DeclaredMethod(typeof(TickManager), nameof(TickManager.DeRegisterAllTickabilityFor), new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("TickManager.DeRegisterAllTickabilityFor not found.");
        MethodInfo mReset = AccessTools.DeclaredMethod(typeof(TickList), nameof(TickList.Reset))
            ?? throw new InvalidOperationException("TickList.Reset not found.");
        MethodInfo mRemoveWhere = AccessTools.DeclaredMethod(typeof(TickList), nameof(TickList.RemoveWhere), new[] { typeof(Predicate<Thing>) })
            ?? throw new InvalidOperationException("TickList.RemoveWhere not found.");

        MethodInfo? mDoTick = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DoTick));
        CompatManager.RegisterGuard(
            FeatureId.DormantStaticThingTick,
            mDoTick,
            GuardMode.StepAsideOnAnyForeignPatch,
            allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        harmony.Patch(mTickListTick,
            prefix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(TickListTickPrefix)) { priority = Priority.First });
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mTickListTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        harmony.Patch(mRegister,
            postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(RegisterTickabilityPostfix)) { priority = Priority.Last });
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mRegister, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        harmony.Patch(mDeregister,
            prefix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(DeregisterTickabilityPrefix)) { priority = Priority.Low });
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mDeregister, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        harmony.Patch(mReset, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(TickListResetPostfix)));
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mReset, GuardMode.ObserveCoexist);

        harmony.Patch(mRemoveWhere, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(TickListRemoveWherePostfix)));
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mRemoveWhere, GuardMode.ObserveCoexist);

        // Door state hooks
        mDoorTick = AccessTools.DeclaredMethod(typeof(Building_Door), "Tick", Type.EmptyTypes);
        mDoorFreePassage = AccessTools.PropertyGetter(typeof(Building_Door), nameof(Building_Door.FreePassage));
        if (mDoorTick != null)
        {
            harmony.Patch(mDoorTick, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(DoorTickPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mDoorTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        }
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mDoorFreePassage, GuardMode.ObserveCoexist);

        MethodInfo? mDoorOpen = AccessTools.DeclaredMethod(typeof(Building_Door), "DoorOpen", new[] { typeof(int) });
        if (mDoorOpen != null)
        {
            harmony.Patch(mDoorOpen, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(DoorWakePostfix)));
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mDoorOpen, GuardMode.ObserveCoexist);
        }

        MethodInfo? mDoorManualOpen = AccessTools.DeclaredMethod(typeof(Building_Door), nameof(Building_Door.StartManualOpenBy), new[] { typeof(Pawn) });
        if (mDoorManualOpen != null)
        {
            harmony.Patch(mDoorManualOpen, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(DoorWakePostfix)));
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mDoorManualOpen, GuardMode.ObserveCoexist);
        }

        MethodInfo? mDoorSetFaction = AccessTools.DeclaredMethod(typeof(Building_Door), nameof(Building_Door.SetFaction), new[] { typeof(Faction), typeof(Pawn) });
        if (mDoorSetFaction != null)
        {
            harmony.Patch(mDoorSetFaction, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(DoorWakePostfix)));
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mDoorSetFaction, GuardMode.ObserveCoexist);
        }

        // Geyser hooks
        mGeyserTick = AccessTools.DeclaredMethod(typeof(Building_SteamGeyser), "Tick", Type.EmptyTypes);
        mSprayerTick = AccessTools.DeclaredMethod(typeof(IntermittentSteamSprayer), nameof(IntermittentSteamSprayer.SteamSprayerTick));
        if (mGeyserTick != null)
        {
            harmony.Patch(mGeyserTick, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(GeyserTickPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mGeyserTick, GuardMode.ObserveCoexist);
        }
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mSprayerTick, GuardMode.ObserveCoexist);

        MethodInfo? mSteamDespawn = AccessTools.DeclaredMethod(typeof(CompPowerPlantSteam), nameof(CompPowerPlantSteam.PostDeSpawn), new[] { typeof(Map), typeof(DestroyMode) });
        if (mSteamDespawn != null)
        {
            harmony.Patch(mSteamDespawn, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(CompPowerPlantSteamPostDeSpawnPostfix)));
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mSteamDespawn, GuardMode.ObserveCoexist);
        }

        // Container content change hooks
        MethodInfo? mNotifyAdded = AccessTools.DeclaredMethod(typeof(ThingOwner), "NotifyAdded", new[] { typeof(Thing) });
        if (mNotifyAdded != null)
        {
            harmony.Patch(mNotifyAdded, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(ThingOwnerNotifyAddedPostfix)));
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mNotifyAdded, GuardMode.ObserveCoexist);
        }

        MethodInfo? mNotifyRemoved = AccessTools.DeclaredMethod(typeof(ThingOwner), "NotifyRemoved", new[] { typeof(Thing) });
        if (mNotifyRemoved != null)
        {
            harmony.Patch(mNotifyRemoved, postfix: new HarmonyMethod(typeof(DormantStaticThingTickOpt), nameof(ThingOwnerNotifyRemovedPostfix)));
            CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mNotifyRemoved, GuardMode.ObserveCoexist);
        }

        // Safety observe guards for foreign-patch tracking
        mContentsSuspended = AccessTools.DeclaredMethod(typeof(ThingOwnerUtility), nameof(ThingOwnerUtility.ContentsSuspended), new[] { typeof(IThingHolder) });
        mCorpseShouldTick = AccessTools.PropertyGetter(typeof(Corpse), nameof(Corpse.ShouldTickContents));
        mTwcTick = AccessTools.DeclaredMethod(typeof(ThingWithComps), "Tick", Type.EmptyTypes);
        mTwcInterval = AccessTools.DeclaredMethod(typeof(ThingWithComps), "TickInterval", new[] { typeof(int) });
        mCompTick = AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.CompTick), Type.EmptyTypes);
        mCompInterval = AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.CompTickInterval), new[] { typeof(int) });
        mRectTriggerTick = AccessTools.DeclaredMethod(typeof(RectTrigger), "Tick", Type.EmptyTypes);

        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mContentsSuspended, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mCorpseShouldTick, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mTwcTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mTwcInterval, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mCompTick, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mCompInterval, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.DormantStaticThingTick, mRectTriggerTick, GuardMode.ObserveCoexist);

        RefreshForeignFlags();
        CompatManager.OnAuditCompleted += OnAuditCompleted;
        GameLifecycleHooks.OnSessionReset += ClearAllState;
    }

    private static void RefreshForeignFlags()
    {
        foreignContentsSuspended = ReflectionUtil.HasForeignPatch(mContentsSuspended);
        foreignCorpseShouldTick = ReflectionUtil.HasForeignPatch(mCorpseShouldTick);
        foreignTwcTick = ReflectionUtil.HasForeignPatch(mTwcTick, ReflectionUtil.WppOwnerPrefix);
        foreignTwcInterval = ReflectionUtil.HasForeignPatch(mTwcInterval, ReflectionUtil.WppOwnerPrefix);
        foreignBaseCompTick = ReflectionUtil.HasForeignPatch(mCompTick);
        foreignBaseCompInterval = ReflectionUtil.HasForeignPatch(mCompInterval);
        foreignDoorTick = ReflectionUtil.HasForeignPatch(mDoorTick, ReflectionUtil.WppOwnerPrefix);
        foreignDoorFreePassage = ReflectionUtil.HasForeignPatch(mDoorFreePassage);
        foreignGeyserTick = ReflectionUtil.HasForeignPatch(mGeyserTick);
        foreignSprayerTick = ReflectionUtil.HasForeignPatch(mSprayerTick);
        foreignRectTriggerTick = ReflectionUtil.HasForeignPatch(mRectTriggerTick);
    }

    private static void OnAuditCompleted()
    {
        RefreshForeignFlags();
        CompOverridesTickCache.Clear();
        CompOverridesIntervalCache.Clear();

        if (DormantByThing.Count == 0)
        {
            if (CompatManager.IsActive(FeatureId.DormantStaticThingTick) && Current.Game?.tickManager != null)
            {
                needsRescanOnEnable = true;
            }
            return;
        }

        TickList? normalList = GetNormalTickList();
        if (normalList == null)
        {
            return;
        }

        int now = Find.TickManager?.TicksGame ?? 0;
        TempWakeBuffer.Clear();
        foreach (KeyValuePair<Thing, DormantEntry> kv in DormantByThing)
        {
            if (!IsCategorySafe(kv.Value.Category))
            {
                TempWakeBuffer.Add(kv.Value);
            }
        }

        for (int i = 0; i < TempWakeBuffer.Count; i++)
        {
            WakeEntry(TempWakeBuffer[i], normalList, now);
        }
        TempWakeBuffer.Clear();
    }

    private static void ClearAllState()
    {
        DormantByThing.Clear();
        ScheduleHeap.Clear();
        PendingClassify.Clear();
        PendingClassifySet.Clear();
        TempWakeBuffer.Clear();
        CompOverridesTickCache.Clear();
        CompOverridesIntervalCache.Clear();
        needsRescanOnEnable = false;
        inTickListPrefix = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TickList? GetNormalTickList()
    {
        TickManager? tm = Current.Game?.tickManager;
        return tm != null ? tickListNormalRef!(tm) : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextHashIntervalTick(int hashOffset, int interval, int minTick)
    {
        int sum = unchecked(minTick + hashOffset);
        int rem = sum % interval;
        int add = rem == 0 ? 0 : (rem > 0 ? (interval - rem) : -rem);
        if (sum >= 0 && add > int.MaxValue - sum)
        {
            minTick += (int.MaxValue - sum) + 1;
            sum = unchecked(minTick + hashOffset);
            rem = sum % interval;
            add = rem == 0 ? 0 : (rem > 0 ? (interval - rem) : -rem);
        }
        return minTick + add;
    }

    private static bool IsCategorySafe(EntityCategory cat) => cat switch
    {
        EntityCategory.CryptosleepCasket => !foreignContentsSuspended,
        EntityCategory.CasketContainer => true,
        EntityCategory.CorpseHolderCasket => !foreignCorpseShouldTick,
        EntityCategory.Mineable => !foreignTwcTick && !foreignTwcInterval && !foreignBaseCompTick && !foreignBaseCompInterval,
        EntityCategory.Door => !foreignDoorTick && !foreignDoorFreePassage && !foreignTwcTick && !foreignTwcInterval && !foreignBaseCompTick && !foreignBaseCompInterval,
        EntityCategory.Geyser => !foreignGeyserTick && !foreignSprayerTick && !foreignTwcTick && !foreignTwcInterval && !foreignBaseCompTick && !foreignBaseCompInterval,
        EntityCategory.SpawnedCorpse => !foreignCorpseShouldTick,
        EntityCategory.StaticZeroCompThing => !foreignTwcTick && !foreignTwcInterval && !foreignBaseCompTick && !foreignBaseCompInterval,
        EntityCategory.RectTrigger => !foreignRectTriggerTick && !foreignTwcTick && !foreignTwcInterval && !foreignBaseCompTick && !foreignBaseCompInterval,
        _ => false
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCandidateType(Thing? t)
    {
        if (t == null || t is Pawn)
        {
            return false;
        }

        Type type = t.GetType();
        return type == typeof(Mineable)
            || type == typeof(Building_Door)
            || type == typeof(Building_SteamGeyser)
            || type == typeof(Building_CryptosleepCasket)
            || type == typeof(Building_AncientCryptosleepCasket)
            || type == typeof(Building_Casket)
            || type == typeof(Building_Grave)
            || type == typeof(Building_Sarcophagus)
            || type == typeof(Building_Crate)
            || type == typeof(Corpse)
            || type == typeof(Building)
            || type == typeof(ThingWithComps)
            || type == typeof(RectTrigger);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompOverridesTick(Type t)
    {
        return CompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(ThingComp.CompTick), Type.EmptyTypes);
            return m != null && (m.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompOverridesInterval(Type t)
    {
        return CompOverridesIntervalCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(ThingComp.CompTickInterval), new[] { typeof(int) });
            return m != null && (m.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool HasNoActiveNormalComps(ThingWithComps twc)
    {
        if (foreignBaseCompTick || foreignBaseCompInterval)
        {
            return false;
        }

        List<ThingComp>? comps = twcCompsRef!(twc);
        if (comps == null || comps.Count == 0)
        {
            return true;
        }

        for (int i = 0; i < comps.Count; i++)
        {
            ThingComp? c = comps[i];
            if (c == null)
            {
                continue;
            }
            Type ct = c.GetType();
            if (CompOverridesTick(ct) || CompOverridesInterval(ct))
            {
                return false;
            }
        }
        return true;
    }

    private static void EnqueueForClassification(Thing t)
    {
        if (PendingClassifySet.Add(t))
        {
            PendingClassify.Add(t);
        }
    }

    // --- Binary Min-Heap Helpers ---

    private static void HeapInsert(DormantEntry entry)
    {
        int i = ScheduleHeap.Count;
        ScheduleHeap.Add(entry);
        entry.HeapIndex = i;
        HeapSiftUp(i);
    }

    private static void HeapRemove(DormantEntry entry)
    {
        int idx = entry.HeapIndex;
        if (idx < 0 || idx >= ScheduleHeap.Count)
        {
            entry.HeapIndex = -1;
            return;
        }

        int last = ScheduleHeap.Count - 1;
        entry.HeapIndex = -1;
        if (idx == last)
        {
            ScheduleHeap.RemoveAt(last);
            return;
        }

        DormantEntry moved = ScheduleHeap[last];
        ScheduleHeap.RemoveAt(last);
        ScheduleHeap[idx] = moved;
        moved.HeapIndex = idx;
        HeapSiftDown(idx);
        if (moved.HeapIndex == idx)
        {
            HeapSiftUp(idx);
        }
    }

    private static void HeapUpdateRoot()
    {
        if (ScheduleHeap.Count > 1)
        {
            HeapSiftDown(0);
        }
    }

    private static void HeapSiftUp(int i)
    {
        DormantEntry item = ScheduleHeap[i];
        int due = item.NextDueTick;
        while (i > 0)
        {
            int parentIdx = (i - 1) >> 1;
            DormantEntry parent = ScheduleHeap[parentIdx];
            if (due >= parent.NextDueTick)
            {
                break;
            }
            ScheduleHeap[i] = parent;
            parent.HeapIndex = i;
            i = parentIdx;
        }
        ScheduleHeap[i] = item;
        item.HeapIndex = i;
    }

    private static void HeapSiftDown(int i)
    {
        int count = ScheduleHeap.Count;
        DormantEntry item = ScheduleHeap[i];
        int due = item.NextDueTick;
        int half = count >> 1;
        while (i < half)
        {
            int left = (i << 1) + 1;
            int right = left + 1;
            DormantEntry best = ScheduleHeap[left];
            int bestIdx = left;
            if (right < count && ScheduleHeap[right].NextDueTick < best.NextDueTick)
            {
                best = ScheduleHeap[right];
                bestIdx = right;
            }
            if (due <= best.NextDueTick)
            {
                break;
            }
            ScheduleHeap[i] = best;
            best.HeapIndex = i;
            i = bestIdx;
        }
        ScheduleHeap[i] = item;
        item.HeapIndex = i;
    }

    // --- State Transitions (Sleep / Wake) ---

    private static void PutDormant(DormantEntry entry, TickList normalList)
    {
        DormantByThing[entry.Thing] = entry;
        if (entry.Kind != DormantKind.PermanentSleep)
        {
            HeapInsert(entry);
        }
        normalList.DeregisterThing(entry.Thing);
    }

    private static void RemoveDormantRecord(DormantEntry entry, int now, bool restoreGeyserCountdown)
    {
        if (entry.HeapIndex >= 0)
        {
            HeapRemove(entry);
        }
        DormantByThing.Remove(entry.Thing);

        if (restoreGeyserCountdown
            && entry.Kind == DormantKind.IdleGeyser
            && entry.Thing is Building_SteamGeyser geyser
            && !geyser.Destroyed)
        {
            IntermittentSteamSprayer? sprayer = geyserSprayerRef!(geyser);
            if (sprayer != null && sprayerSprayTicksLeftRef!(sprayer) <= 0)
            {
                int remaining = inTickListPrefix
                    ? (entry.NextDueTick - now + 1)
                    : (entry.NextDueTick - now);
                sprayerTicksUntilRef!(sprayer) = Math.Max(1, remaining);
            }
        }
    }

    private static void WakeEntry(DormantEntry entry, TickList normalList, int now)
    {
        Thing t = entry.Thing;
        RemoveDormantRecord(entry, now, restoreGeyserCountdown: true);
        if (!t.Destroyed && t.Spawned)
        {
            normalList.RegisterThing(t);
        }
    }

    private static void WakeAllDormant(TickList normalList, int now)
    {
        if (DormantByThing.Count == 0)
        {
            return;
        }

        TempWakeBuffer.Clear();
        foreach (KeyValuePair<Thing, DormantEntry> kv in DormantByThing)
        {
            TempWakeBuffer.Add(kv.Value);
        }

        for (int i = 0; i < TempWakeBuffer.Count; i++)
        {
            DormantEntry entry = TempWakeBuffer[i];
            if (entry.Kind == DormantKind.IdleGeyser
                && entry.Thing is Building_SteamGeyser geyser
                && !geyser.Destroyed)
            {
                IntermittentSteamSprayer? sprayer = geyserSprayerRef!(geyser);
                if (sprayer != null && sprayerSprayTicksLeftRef!(sprayer) <= 0)
                {
                    int remaining = inTickListPrefix
                        ? (entry.NextDueTick - now + 1)
                        : (entry.NextDueTick - now);
                    sprayerTicksUntilRef!(sprayer) = Math.Max(1, remaining);
                }
            }
            entry.HeapIndex = -1;
            if (!entry.Thing.Destroyed && entry.Thing.Spawned)
            {
                normalList.RegisterThing(entry.Thing);
            }
        }

        DormantByThing.Clear();
        ScheduleHeap.Clear();
        TempWakeBuffer.Clear();
    }

    private static bool TryClassifyAndSleep(Thing t, TickList normalList, int now, bool tickAlreadyRan)
    {
        if (t.Destroyed || !t.Spawned || DormantByThing.ContainsKey(t) || t is Pawn)
        {
            return false;
        }

        Type type = t.GetType();
        if (type == typeof(Building_CryptosleepCasket) || type == typeof(Building_AncientCryptosleepCasket))
        {
            if (t.def.tickerType == TickerType.Never && !foreignContentsSuspended)
            {
                PutDormant(new DormantEntry
                {
                    Thing = t,
                    Kind = DormantKind.PermanentSleep,
                    Category = EntityCategory.CryptosleepCasket
                }, normalList);
                return true;
            }
            return false;
        }

        if (type == typeof(Mineable))
        {
            if (t.def.tickerType == TickerType.Normal
                && t is not IThingHolder
                && !foreignTwcTick
                && !foreignTwcInterval
                && t is Mineable mineable
                && HasNoActiveNormalComps(mineable))
            {
                PutDormant(new DormantEntry
                {
                    Thing = t,
                    Kind = DormantKind.PermanentSleep,
                    Category = EntityCategory.Mineable
                }, normalList);
                return true;
            }
            return false;
        }

        if (type == typeof(Building_Casket)
            || type == typeof(Building_Grave)
            || type == typeof(Building_Sarcophagus)
            || type == typeof(Building_Crate))
        {
            if (t.def.tickerType != TickerType.Never || t is not Building_Casket casket)
            {
                return false;
            }

            ThingOwner? held = casket.GetDirectlyHeldThings();
            if (held == null)
            {
                return false;
            }

            int count = held.Count;
            if (count == 0)
            {
                PutDormant(new DormantEntry
                {
                    Thing = t,
                    Kind = DormantKind.PermanentSleep,
                    Category = EntityCategory.CasketContainer
                }, normalList);
                return true;
            }

            if (count == 1
                && (type == typeof(Building_Grave) || type == typeof(Building_Sarcophagus))
                && !foreignCorpseShouldTick)
            {
                Thing item = held[0];
                if (item != null && !item.Destroyed && item.GetType() == typeof(Corpse) && item.def.tickerType == TickerType.Rare)
                {
                    int hashOff = item.thingIDNumber.HashOffset();
                    int minTick = tickAlreadyRan ? now + 1 : now;
                    PutDormant(new DormantEntry
                    {
                        Thing = t,
                        Kind = DormantKind.DirectPeriodicTick,
                        Category = EntityCategory.CorpseHolderCasket,
                        NextDueTick = NextHashIntervalTick(hashOff, 250, minTick),
                        Interval = 250,
                        HashOffset = hashOff,
                        TrackedContent = item
                    }, normalList);
                    return true;
                }
            }

            bool allStatic = true;
            for (int i = 0; i < count; i++)
            {
                Thing? item = held[i];
                if (item != null && !item.Destroyed && (item.def.tickerType != TickerType.Never || item is IThingHolder))
                {
                    allStatic = false;
                    break;
                }
            }

            if (allStatic)
            {
                PutDormant(new DormantEntry
                {
                    Thing = t,
                    Kind = DormantKind.PermanentSleep,
                    Category = EntityCategory.CasketContainer
                }, normalList);
                return true;
            }
            return false;
        }

        if (type == typeof(Corpse))
        {
            if (t.def.tickerType == TickerType.Rare && !foreignCorpseShouldTick)
            {
                int hashOff = t.thingIDNumber.HashOffset();
                int minTick = tickAlreadyRan ? now + 1 : now;
                PutDormant(new DormantEntry
                {
                    Thing = t,
                    Kind = DormantKind.DirectPeriodicTick,
                    Category = EntityCategory.SpawnedCorpse,
                    NextDueTick = NextHashIntervalTick(hashOff, 250, minTick),
                    Interval = 250,
                    HashOffset = hashOff
                }, normalList);
                return true;
            }
            return false;
        }

        if (type == typeof(Building_Door))
        {
            if (t.def.tickerType == TickerType.Normal
                && !foreignDoorTick
                && !foreignDoorFreePassage
                && !foreignTwcTick
                && !foreignTwcInterval
                && t is Building_Door door
                && HasNoActiveNormalComps(door)
                && !doorOpenIntRef!(door)
                && doorTicksSinceOpenRef!(door) == 0
                && !doorFreePassageClearedRef!(door))
            {
                int eqInterval = door.def?.building?.doorTempEqualizeIntervalClosed ?? 0;
                if (eqInterval > 0)
                {
                    int hashOff = door.thingIDNumber.HashOffset();
                    int minTick = tickAlreadyRan ? now + 1 : now;
                    PutDormant(new DormantEntry
                    {
                        Thing = door,
                        Kind = DormantKind.DirectPeriodicTick,
                        Category = EntityCategory.Door,
                        NextDueTick = NextHashIntervalTick(hashOff, eqInterval, minTick),
                        Interval = eqInterval,
                        HashOffset = hashOff
                    }, normalList);
                    return true;
                }
            }
            return false;
        }

        if (type == typeof(Building_SteamGeyser))
        {
            if (t.def.tickerType == TickerType.Normal
                && !foreignGeyserTick
                && !foreignSprayerTick
                && !foreignTwcTick
                && !foreignTwcInterval
                && t is Building_SteamGeyser geyser
                && HasNoActiveNormalComps(geyser)
                && geyserSustainerRef!(geyser) == null)
            {
                if (geyser.harvester != null)
                {
                    PutDormant(new DormantEntry
                    {
                        Thing = geyser,
                        Kind = DormantKind.HarvestedGeyser,
                        Category = EntityCategory.Geyser,
                        NextDueTick = now + 250,
                        Interval = 250
                    }, normalList);
                    return true;
                }

                IntermittentSteamSprayer? sprayer = geyserSprayerRef!(geyser);
                if (sprayer != null && sprayerSprayTicksLeftRef!(sprayer) <= 0)
                {
                    ref int ticksUntil = ref sprayerTicksUntilRef!(sprayer);
                    if (ticksUntil > 2)
                    {
                        int wakeTick = tickAlreadyRan ? (now + ticksUntil) : (now + ticksUntil - 1);
                        ticksUntil = 1;
                        PutDormant(new DormantEntry
                        {
                            Thing = geyser,
                            Kind = DormantKind.IdleGeyser,
                            Category = EntityCategory.Geyser,
                            NextDueTick = wakeTick
                        }, normalList);
                        return true;
                    }
                }
            }
            return false;
        }

        if (type == typeof(Building) || type == typeof(ThingWithComps))
        {
            if (t.def.tickerType == TickerType.Normal
                && t is not IThingHolder
                && !foreignTwcTick
                && !foreignTwcInterval
                && t is ThingWithComps twc
                && HasNoActiveNormalComps(twc))
            {
                PutDormant(new DormantEntry
                {
                    Thing = t,
                    Kind = DormantKind.PermanentSleep,
                    Category = EntityCategory.StaticZeroCompThing
                }, normalList);
                return true;
            }
            return false;
        }

        if (type == typeof(RectTrigger))
        {
            if (t.def.tickerType == TickerType.Normal
                && t is not IThingHolder
                && !foreignRectTriggerTick
                && t is RectTrigger rt
                && !rt.destroyIfUnfogged)
            {
                int hashOff = rt.thingIDNumber.HashOffset();
                int minTick = tickAlreadyRan ? now + 1 : now;
                PutDormant(new DormantEntry
                {
                    Thing = rt,
                    Kind = DormantKind.DirectPeriodicTick,
                    Category = EntityCategory.RectTrigger,
                    NextDueTick = NextHashIntervalTick(hashOff, 60, minTick),
                    Interval = 60,
                    HashOffset = hashOff
                }, normalList);
                return true;
            }
            return false;
        }

        return false;
    }

    private static void RunDirectDoTick(Thing thing)
    {
        if (thing.Destroyed)
        {
            return;
        }
        try
        {
            thing.DoTick();
        }
        catch (Exception ex)
        {
            string loc = thing.Spawned ? $" (at {thing.Position})" : "";
            if (Prefs.DevMode)
            {
                Log.Error($"Exception ticking {thing.ToStringSafe()}{loc}: {ex}");
            }
            else
            {
                Log.ErrorOnce($"Exception ticking {thing.ToStringSafe()}{loc}. Suppressing further errors. Exception: {ex}", thing.thingIDNumber ^ 0x22627165);
            }
        }
    }

    // --- Harmony Hooks ---

    private static void TickListTickPrefix(TickList __instance)
    {
        TickList? normalList = GetNormalTickList();
        if (normalList == null || !ReferenceEquals(__instance, normalList))
        {
            return;
        }

        int now = Find.TickManager.TicksGame;
        if (!CompatManager.IsActive(FeatureId.DormantStaticThingTick))
        {
            if (DormantByThing.Count > 0)
            {
                inTickListPrefix = true;
                try
                {
                    WakeAllDormant(normalList, now);
                }
                finally
                {
                    inTickListPrefix = false;
                }
                needsRescanOnEnable = true;
            }
            PendingClassify.Clear();
            PendingClassifySet.Clear();
            return;
        }

        try
        {
            if (DebugSettings.fastEcology)
            {
                if (DormantByThing.Count > 0)
                {
                    inTickListPrefix = true;
                    try
                    {
                        WakeAllDormant(normalList, now);
                    }
                    finally
                    {
                        inTickListPrefix = false;
                    }
                    needsRescanOnEnable = true;
                }
                PendingClassify.Clear();
                PendingClassifySet.Clear();
                return;
            }

            if (needsRescanOnEnable)
            {
                needsRescanOnEnable = false;
                List<List<Thing>> lists = tickListsRef!(normalList);
                if (lists.Count > 0)
                {
                    List<Thing> items = lists[0];
                    for (int i = 0; i < items.Count; i++)
                    {
                        Thing t = items[i];
                        if (IsCandidateType(t))
                        {
                            EnqueueForClassification(t);
                        }
                    }
                }
            }

            inTickListPrefix = true;
            try
            {
                if (PendingClassify.Count > 0)
                {
                    for (int i = 0; i < PendingClassify.Count; i++)
                    {
                        Thing t = PendingClassify[i];
                        if (TryClassifyAndSleep(t, normalList, now, tickAlreadyRan: false))
                        {
                            CompatManager.RecordSkip(FeatureId.DormantStaticThingTick);
                        }
                    }
                    PendingClassify.Clear();
                    PendingClassifySet.Clear();
                }

                while (ScheduleHeap.Count > 0 && ScheduleHeap[0].NextDueTick <= now)
                {
                    DormantEntry entry = ScheduleHeap[0];
                    Thing t = entry.Thing;

                    if (t.Destroyed || !t.Spawned || !IsCategorySafe(entry.Category))
                    {
                        WakeEntry(entry, normalList, now);
                        continue;
                    }

                    if (entry.Kind == DormantKind.HarvestedGeyser)
                    {
                        var geyser = (Building_SteamGeyser)t;
                        if (geyser.harvester == null || geyserSustainerRef!(geyser) != null)
                        {
                            WakeEntry(entry, normalList, now);
                        }
                        else
                        {
                            entry.NextDueTick = now + 250;
                            HeapUpdateRoot();
                        }
                        continue;
                    }

                    if (entry.Kind == DormantKind.IdleGeyser)
                    {
                        var geyser = (Building_SteamGeyser)t;
                        if (geyser.harvester != null && geyserSustainerRef!(geyser) == null)
                        {
                            entry.Kind = DormantKind.HarvestedGeyser;
                            entry.Interval = 250;
                            entry.NextDueTick = now + 250;
                            HeapUpdateRoot();
                        }
                        else
                        {
                            WakeEntry(entry, normalList, now);
                            CompatManager.RecordHit(FeatureId.DormantStaticThingTick);
                        }
                        continue;
                    }

                    // DormantKind.DirectPeriodicTick
                    if (entry.Category == EntityCategory.Door)
                    {
                        var door = (Building_Door)t;
                        if (doorOpenIntRef!(door)
                            || doorTicksSinceOpenRef!(door) != 0
                            || doorFreePassageClearedRef!(door))
                        {
                            WakeEntry(entry, normalList, now);
                            continue;
                        }

                        RunDirectDoTick(door);
                        CompatManager.RecordHit(FeatureId.DormantStaticThingTick);

                        if (door.Destroyed || !door.Spawned || doorOpenIntRef!(door) || doorTicksSinceOpenRef!(door) != 0 || doorFreePassageClearedRef!(door))
                        {
                            WakeEntry(entry, normalList, now);
                        }
                        else
                        {
                            entry.NextDueTick = NextHashIntervalTick(entry.HashOffset, entry.Interval, now + 1);
                            HeapUpdateRoot();
                        }
                        continue;
                    }

                    if (entry.Category == EntityCategory.CorpseHolderCasket)
                    {
                        var casket = (Building_Casket)t;
                        ThingOwner? held = casket.GetDirectlyHeldThings();
                        if (held == null || held.Count != 1 || !ReferenceEquals(held[0], entry.TrackedContent))
                        {
                            WakeEntry(entry, normalList, now);
                            EnqueueForClassification(casket);
                            continue;
                        }

                        RunDirectDoTick(casket);
                        CompatManager.RecordHit(FeatureId.DormantStaticThingTick);

                        if (casket.Destroyed || !casket.Spawned)
                        {
                            WakeEntry(entry, normalList, now);
                        }
                        else
                        {
                            ThingOwner? heldAfter = casket.GetDirectlyHeldThings();
                            if (heldAfter == null || heldAfter.Count != 1 || !ReferenceEquals(heldAfter[0], entry.TrackedContent))
                            {
                                WakeEntry(entry, normalList, now);
                                EnqueueForClassification(casket);
                            }
                            else
                            {
                                entry.NextDueTick = NextHashIntervalTick(entry.HashOffset, 250, now + 1);
                                HeapUpdateRoot();
                            }
                        }
                        continue;
                    }

                    // EntityCategory.SpawnedCorpse or RectTrigger
                    RunDirectDoTick(t);
                    CompatManager.RecordHit(FeatureId.DormantStaticThingTick);
                    if (t.Destroyed || !t.Spawned)
                    {
                        WakeEntry(entry, normalList, now);
                    }
                    else
                    {
                        entry.NextDueTick = NextHashIntervalTick(entry.HashOffset, entry.Interval, now + 1);
                        HeapUpdateRoot();
                    }
                }
            }
            finally
            {
                inTickListPrefix = false;
            }

            if (DormantByThing.Count > 0)
            {
                CompatManager.RecordSkip(FeatureId.DormantStaticThingTick);
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.DormantStaticThingTick, ex);
            try
            {
                WakeAllDormant(normalList, now);
            }
            catch
            {
                ClearAllState();
            }
        }
    }

    private static void RegisterTickabilityPostfix(Thing t)
    {
        if (!CompatManager.IsActive(FeatureId.DormantStaticThingTick) || !IsCandidateType(t))
        {
            return;
        }

        try
        {
            if (DormantByThing.TryGetValue(t, out DormantEntry? existing))
            {
                int now = Find.TickManager?.TicksGame ?? 0;
                RemoveDormantRecord(existing, now, restoreGeyserCountdown: true);
            }

            EnqueueForClassification(t);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.DormantStaticThingTick, ex);
        }
    }

    private static bool DeregisterTickabilityPrefix(Thing t)
    {
        if (t == null || t is Pawn)
        {
            return true;
        }

        try
        {
            PendingClassifySet.Remove(t);
            if (DormantByThing.TryGetValue(t, out DormantEntry? entry))
            {
                int now = Find.TickManager?.TicksGame ?? 0;
                RemoveDormantRecord(entry, now, restoreGeyserCountdown: true);
                return false;
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.DormantStaticThingTick, ex);
        }

        return true;
    }

    private static void TickListResetPostfix(TickList __instance)
    {
        TickList? normalList = GetNormalTickList();
        if (normalList != null && ReferenceEquals(__instance, normalList))
        {
            ClearAllState();
        }
    }

    private static void TickListRemoveWherePostfix(TickList __instance, Predicate<Thing> predicate)
    {
        TickList? normalList = GetNormalTickList();
        if (normalList == null || !ReferenceEquals(__instance, normalList))
        {
            return;
        }

        if (DormantByThing.Count > 0)
        {
            int now = Find.TickManager?.TicksGame ?? 0;
            TempWakeBuffer.Clear();
            foreach (KeyValuePair<Thing, DormantEntry> kv in DormantByThing)
            {
                if (predicate(kv.Key))
                {
                    TempWakeBuffer.Add(kv.Value);
                }
            }
            for (int i = 0; i < TempWakeBuffer.Count; i++)
            {
                RemoveDormantRecord(TempWakeBuffer[i], now, restoreGeyserCountdown: true);
            }
            TempWakeBuffer.Clear();
        }

        if (PendingClassifySet.Count > 0)
        {
            PendingClassifySet.RemoveWhere(predicate);
        }
    }

    private static void DoorTickPostfix(Building_Door __instance)
    {
        if (!CompatManager.IsActive(FeatureId.DormantStaticThingTick) || __instance.GetType() != typeof(Building_Door))
        {
            return;
        }

        if (DormantByThing.ContainsKey(__instance)
            || doorOpenIntRef!(__instance)
            || doorTicksSinceOpenRef!(__instance) != 0
            || doorFreePassageClearedRef!(__instance))
        {
            return;
        }

        TickList? normalList = GetNormalTickList();
        if (normalList == null)
        {
            return;
        }

        int now = Find.TickManager.TicksGame;
        if (TryClassifyAndSleep(__instance, normalList, now, tickAlreadyRan: true))
        {
            CompatManager.RecordSkip(FeatureId.DormantStaticThingTick);
        }
    }

    private static void DoorWakePostfix(Building_Door __instance)
    {
        if (DormantByThing.TryGetValue(__instance, out DormantEntry? entry))
        {
            TickList? normalList = GetNormalTickList();
            if (normalList != null)
            {
                WakeEntry(entry, normalList, Find.TickManager.TicksGame);
            }
        }
    }

    private static void GeyserTickPostfix(Building_SteamGeyser __instance)
    {
        if (!CompatManager.IsActive(FeatureId.DormantStaticThingTick)
            || __instance.GetType() != typeof(Building_SteamGeyser)
            || DormantByThing.ContainsKey(__instance))
        {
            return;
        }

        TickList? normalList = GetNormalTickList();
        if (normalList == null)
        {
            return;
        }

        int now = Find.TickManager.TicksGame;
        if (TryClassifyAndSleep(__instance, normalList, now, tickAlreadyRan: true))
        {
            CompatManager.RecordSkip(FeatureId.DormantStaticThingTick);
        }
    }

    private static void CompPowerPlantSteamPostDeSpawnPostfix(CompPowerPlantSteam __instance)
    {
        Building_SteamGeyser? geyser = steamCompGeyserRef!(__instance);
        if (geyser != null && DormantByThing.TryGetValue(geyser, out DormantEntry? entry))
        {
            TickList? normalList = GetNormalTickList();
            if (normalList != null)
            {
                WakeEntry(entry, normalList, Find.TickManager.TicksGame);
            }
        }
    }

    private static void ThingOwnerNotifyAddedPostfix(ThingOwner __instance)
    {
        if (!CompatManager.IsActive(FeatureId.DormantStaticThingTick))
        {
            return;
        }

        if (__instance.Owner is Building_Casket casket && casket is not Building_CryptosleepCasket)
        {
            if (DormantByThing.TryGetValue(casket, out DormantEntry? entry))
            {
                TickList? normalList = GetNormalTickList();
                if (normalList != null)
                {
                    WakeEntry(entry, normalList, Find.TickManager?.TicksGame ?? 0);
                }
            }
            if (casket.Spawned && IsCandidateType(casket))
            {
                EnqueueForClassification(casket);
            }
        }
    }

    private static void ThingOwnerNotifyRemovedPostfix(ThingOwner __instance)
    {
        if (!CompatManager.IsActive(FeatureId.DormantStaticThingTick))
        {
            return;
        }

        if (__instance.Owner is Building_Casket casket && casket is not Building_CryptosleepCasket)
        {
            if (DormantByThing.TryGetValue(casket, out DormantEntry? entry))
            {
                TickList? normalList = GetNormalTickList();
                if (normalList != null)
                {
                    WakeEntry(entry, normalList, Find.TickManager?.TicksGame ?? 0);
                }
            }
            if (casket.Spawned && IsCandidateType(casket))
            {
                EnqueueForClassification(casket);
            }
        }
    }
}
