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

namespace UnleashedOptimizer.Optimizations.Lookups;

/// <summary>
/// Thread-safe, version-validated O(1) snapshot index for ReservationManager hot queries
/// (CanReserve, CanReserveStack, TryGetReserver, FirstRespectedReserver, ReservedBy, OnlyReservationsForJobDef).
/// Eliminates the duplicate IsAlreadyReserved scan inside CanReserve, replaces O(R) linear scans with O(1)
/// lookups, and uses thread-local scratch storage so concurrent WPP threads never race on tmpReservers.
/// Steps aside cleanly per sub-patch when Axen or another mod patches any individual method.
/// </summary>
internal static class FastReservationIndexOpt
{
    private sealed class ReservationSnapshot
    {
        public static readonly ReservationSnapshot Empty = new();

        public List<ReservationManager.Reservation>? SourceList;
        public int Version;
        public int Count;
        public Dictionary<Thing, ReservationManager.Reservation[]>? ByThing;
        public Dictionary<IntVec3, ReservationManager.Reservation[]>? ByCell;
    }

    private sealed class Holder
    {
        public ReservationSnapshot? Current;
    }

    private static readonly ConditionalWeakTable<ReservationManager, Holder> Snapshots = new();

    private static AccessTools.FieldRef<ReservationManager, Map>? mapRef;
    private static AccessTools.FieldRef<ReservationManager, List<ReservationManager.Reservation>>? listRef;
    private static AccessTools.FieldRef<List<ReservationManager.Reservation>, int>? listVerRef;
    private static Func<Pawn, Pawn, bool>? respectsPawnFn;

    [ThreadStatic]
    private static List<Pawn>? tlReservers;

    public static void Install(Harmony harmony)
    {
        mapRef = ReflectionUtil.TryFieldRef<ReservationManager, Map>("map");
        listRef = ReflectionUtil.TryFieldRef<ReservationManager, List<ReservationManager.Reservation>>("reservations");
        listVerRef = ReflectionUtil.TryListVersionRef<ReservationManager.Reservation>();

        MethodInfo? mRespectsPawn = AccessTools.DeclaredMethod(
            typeof(ReservationManager),
            "RespectsReservationsOf",
            new[] { typeof(Pawn), typeof(Pawn) });
        if (mRespectsPawn != null)
        {
            respectsPawnFn = (Func<Pawn, Pawn, bool>)mRespectsPawn.CreateDelegate(typeof(Func<Pawn, Pawn, bool>));
        }

        if (mapRef == null || listRef == null || listVerRef == null || respectsPawnFn == null)
        {
            return;
        }

        string baseId = FeatureRegistry.Get(FeatureId.FastReservationIndex).SubId;

        // 1. CanReserve
        MethodInfo? mCanReserve = AccessTools.DeclaredMethod(
            typeof(ReservationManager),
            nameof(ReservationManager.CanReserve),
            new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(int), typeof(int), typeof(ReservationLayerDef), typeof(bool) });
        if (mCanReserve != null)
        {
            var h = new Harmony(baseId + ".canreserve");
            h.Patch(mCanReserve, prefix: new HarmonyMethod(typeof(FastReservationIndexOpt), nameof(CanReservePrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastReservationIndex,
                mCanReserve,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: h);
        }

        // 2. CanReserveStack
        MethodInfo? mCanReserveStack = AccessTools.DeclaredMethod(
            typeof(ReservationManager),
            nameof(ReservationManager.CanReserveStack),
            new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(int), typeof(ReservationLayerDef), typeof(bool) });
        if (mCanReserveStack != null)
        {
            var h = new Harmony(baseId + ".canreservestack");
            h.Patch(mCanReserveStack, prefix: new HarmonyMethod(typeof(FastReservationIndexOpt), nameof(CanReserveStackPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastReservationIndex,
                mCanReserveStack,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: h);
        }

        // 3. TryGetReserver (also accelerates IsReservedByAnyoneOf)
        MethodInfo? mTryGet = AccessTools.DeclaredMethod(
            typeof(ReservationManager),
            nameof(ReservationManager.TryGetReserver),
            new[] { typeof(LocalTargetInfo), typeof(Faction), typeof(Pawn).MakeByRefType() });
        if (mTryGet != null)
        {
            var h = new Harmony(baseId + ".trygetreserver");
            h.Patch(mTryGet, prefix: new HarmonyMethod(typeof(FastReservationIndexOpt), nameof(TryGetReserverPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastReservationIndex,
                mTryGet,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: h);
        }

        // 4. FirstRespectedReserver
        MethodInfo? mFirstRespected = AccessTools.DeclaredMethod(
            typeof(ReservationManager),
            nameof(ReservationManager.FirstRespectedReserver),
            new[] { typeof(LocalTargetInfo), typeof(Pawn), typeof(ReservationLayerDef) });
        if (mFirstRespected != null)
        {
            var h = new Harmony(baseId + ".firstrespected");
            h.Patch(mFirstRespected, prefix: new HarmonyMethod(typeof(FastReservationIndexOpt), nameof(FirstRespectedReserverPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastReservationIndex,
                mFirstRespected,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: h);
        }

        // 5. ReservedBy(LocalTargetInfo, Pawn, Job)
        MethodInfo? mReservedBy = AccessTools.DeclaredMethod(
            typeof(ReservationManager),
            nameof(ReservationManager.ReservedBy),
            new[] { typeof(LocalTargetInfo), typeof(Pawn), typeof(Job) });
        if (mReservedBy != null)
        {
            var h = new Harmony(baseId + ".reservedby");
            h.Patch(mReservedBy, prefix: new HarmonyMethod(typeof(FastReservationIndexOpt), nameof(ReservedByPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastReservationIndex,
                mReservedBy,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: h);
        }

        // 6. OnlyReservationsForJobDef
        MethodInfo? mOnlyJob = AccessTools.DeclaredMethod(
            typeof(ReservationManager),
            nameof(ReservationManager.OnlyReservationsForJobDef),
            new[] { typeof(LocalTargetInfo), typeof(JobDef), typeof(bool) });
        if (mOnlyJob != null)
        {
            var h = new Harmony(baseId + ".onlyforjob");
            h.Patch(mOnlyJob, prefix: new HarmonyMethod(typeof(FastReservationIndexOpt), nameof(OnlyForJobDefPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastReservationIndex,
                mOnlyJob,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: h);
        }

        GameLifecycleHooks.OnSessionReset += Snapshots.Clear;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReservationSnapshot GetSnapshot(ReservationManager mgr)
    {
        List<ReservationManager.Reservation> list = listRef!(mgr);
        int count = list.Count;
        if (count == 0)
        {
            return ReservationSnapshot.Empty;
        }

        int ver = listVerRef!(list);
        Holder holder = Snapshots.GetOrCreateValue(mgr);
        ReservationSnapshot? snap = Volatile.Read(ref holder.Current);
        if (snap != null && ReferenceEquals(snap.SourceList, list) && snap.Version == ver && snap.Count == count)
        {
            return snap;
        }

        return RebuildSnapshot(holder, list, ver, count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReservationSnapshot RebuildSnapshot(
        Holder holder,
        List<ReservationManager.Reservation> list,
        int ver,
        int count)
    {
        Dictionary<Thing, List<ReservationManager.Reservation>>? thingLists = null;
        Dictionary<IntVec3, List<ReservationManager.Reservation>>? cellLists = null;

        for (int i = 0; i < count; i++)
        {
            ReservationManager.Reservation r = list[i];
            LocalTargetInfo target = r.Target;
            if (!target.IsValid)
            {
                continue;
            }

            if (target.HasThing)
            {
                Thing th = target.Thing;
                thingLists ??= new Dictionary<Thing, List<ReservationManager.Reservation>>(count);
                if (!thingLists.TryGetValue(th, out List<ReservationManager.Reservation>? bucket))
                {
                    bucket = new List<ReservationManager.Reservation>(2);
                    thingLists.Add(th, bucket);
                }
                bucket.Add(r);
            }
            else
            {
                IntVec3 cell = target.Cell;
                cellLists ??= new Dictionary<IntVec3, List<ReservationManager.Reservation>>(Math.Min(count, 32));
                if (!cellLists.TryGetValue(cell, out List<ReservationManager.Reservation>? bucket))
                {
                    bucket = new List<ReservationManager.Reservation>(2);
                    cellLists.Add(cell, bucket);
                }
                bucket.Add(r);
            }
        }

        Dictionary<Thing, ReservationManager.Reservation[]>? byThing = null;
        if (thingLists != null)
        {
            byThing = new Dictionary<Thing, ReservationManager.Reservation[]>(thingLists.Count);
            foreach (KeyValuePair<Thing, List<ReservationManager.Reservation>> kvp in thingLists)
            {
                byThing.Add(kvp.Key, kvp.Value.ToArray());
            }
        }

        Dictionary<IntVec3, ReservationManager.Reservation[]>? byCell = null;
        if (cellLists != null)
        {
            byCell = new Dictionary<IntVec3, ReservationManager.Reservation[]>(cellLists.Count);
            foreach (KeyValuePair<IntVec3, List<ReservationManager.Reservation>> kvp in cellLists)
            {
                byCell.Add(kvp.Key, kvp.Value.ToArray());
            }
        }

        var built = new ReservationSnapshot
        {
            SourceList = list,
            Version = ver,
            Count = count,
            ByThing = byThing,
            ByCell = byCell
        };
        Volatile.Write(ref holder.Current, built);
        return built;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReservationManager.Reservation[]? Lookup(ReservationSnapshot snap, LocalTargetInfo target)
    {
        if (target.HasThing)
        {
            Dictionary<Thing, ReservationManager.Reservation[]>? dict = snap.ByThing;
            return dict != null && dict.TryGetValue(target.Thing, out ReservationManager.Reservation[]? arr) ? arr : null;
        }

        Dictionary<IntVec3, ReservationManager.Reservation[]>? cDict = snap.ByCell;
        return cDict != null && cDict.TryGetValue(target.Cell, out ReservationManager.Reservation[]? cArr) ? cArr : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAlreadyReservedIn(
        ReservationManager.Reservation[]? arr,
        Pawn claimant,
        ReservationLayerDef? layer,
        int toReserveResolved)
    {
        if (arr == null)
        {
            return false;
        }
        for (int i = 0; i < arr.Length; i++)
        {
            ReservationManager.Reservation r = arr[i];
            if (r.Layer == layer && r.Claimant == claimant && (r.StackCount == -1 || r.StackCount >= toReserveResolved))
            {
                return true;
            }
        }
        return false;
    }

    private static bool CanReservePrefix(
        ReservationManager __instance,
        Pawn claimant,
        LocalTargetInfo target,
        int maxPawns,
        int stackCount,
        ReservationLayerDef? layer,
        bool ignoreOtherReservations,
        ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastReservationIndex))
        {
            return true;
        }

        try
        {
            if (claimant == null)
            {
                Log.Error("CanReserve with null claimant");
                __result = false;
                return false;
            }

            Map map = mapRef!(__instance);
            if (!claimant.Spawned || claimant.Map != map || !target.IsValid || target.ThingDestroyed)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            if (target.HasThing && target.Thing.SpawnedOrAnyParentSpawned && target.Thing.MapHeld != map)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            int stackTotal = target.HasThing ? target.Thing.stackCount : 1;
            int toReserve = stackCount == -1 ? stackTotal : stackCount;
            if (toReserve > stackTotal)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            if (!ignoreOtherReservations)
            {
                PhysicalInteractionReservationManager phys = map.physicalInteractionReservationManager;
                if (phys.IsReserved(target) && !phys.IsReservedBy(claimant, target))
                {
                    CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                    __result = false;
                    return false;
                }

                ReservationSnapshot snap = GetSnapshot(__instance);
                ReservationManager.Reservation[]? arr = Lookup(snap, target);
                if (IsAlreadyReservedIn(arr, claimant, layer, toReserve))
                {
                    CompatManager.RecordHit(FeatureId.FastReservationIndex);
                    __result = true;
                    return false;
                }

                if (target.HasThing && target.Thing is Building building && building.def.hasInteractionCell)
                {
                    IntVec3 interactionCell = building.InteractionCell;
                    Building? edifice = interactionCell.GetEdifice(claimant.Map);
                    if (edifice != null)
                    {
                        if (claimant.Map.reservationManager.TryGetReserver(edifice, claimant.Faction, out Pawn reserver)
                            && reserver.Spawned
                            && reserver != claimant)
                        {
                            CompatManager.RecordHit(FeatureId.FastReservationIndex);
                            __result = false;
                            return false;
                        }
                    }
                    else if (claimant.Map.reservationManager.TryGetReserver(interactionCell, claimant.Faction, out Pawn reserver2)
                        && reserver2.Spawned
                        && reserver2 != claimant)
                    {
                        CompatManager.RecordHit(FeatureId.FastReservationIndex);
                        __result = false;
                        return false;
                    }
                }

                if (arr == null)
                {
                    CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                    __result = true;
                    return false;
                }

                List<Pawn> seen = tlReservers ??= new List<Pawn>(8);
                seen.Clear();
                try
                {
                    int otherCount = 0;
                    int reservedStacks = 0;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        ReservationManager.Reservation r = arr[i];
                        if (r.Layer == layer
                            && r.Claimant != claimant
                            && !seen.Contains(r.Claimant)
                            && respectsPawnFn!(claimant, r.Claimant))
                        {
                            if (r.MaxPawns != maxPawns)
                            {
                                CompatManager.RecordHit(FeatureId.FastReservationIndex);
                                __result = false;
                                return false;
                            }
                            seen.Add(r.Claimant);
                            otherCount++;
                            reservedStacks += r.StackCount != -1 ? r.StackCount : stackTotal;
                            if (otherCount >= maxPawns || toReserve + reservedStacks > stackTotal)
                            {
                                CompatManager.RecordHit(FeatureId.FastReservationIndex);
                                __result = false;
                                return false;
                            }
                        }
                    }
                }
                finally
                {
                    seen.Clear();
                }
            }

            CompatManager.RecordHit(FeatureId.FastReservationIndex);
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReservationIndex, ex);
            return true;
        }
    }

    private static bool CanReserveStackPrefix(
        ReservationManager __instance,
        Pawn claimant,
        LocalTargetInfo target,
        int maxPawns,
        ReservationLayerDef? layer,
        bool ignoreOtherReservations,
        ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastReservationIndex))
        {
            return true;
        }

        try
        {
            if (claimant == null)
            {
                Log.Error("CanReserve with null claimant");
                __result = 0;
                return false;
            }

            Map map = mapRef!(__instance);
            if (!claimant.Spawned || claimant.Map != map || !target.IsValid || target.ThingDestroyed)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = 0;
                return false;
            }

            if (target.HasThing && target.Thing.SpawnedOrAnyParentSpawned && target.Thing.MapHeld != map)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = 0;
                return false;
            }

            int stackTotal = target.HasThing ? target.Thing.stackCount : 1;
            int reservedStacks = 0;
            if (!ignoreOtherReservations)
            {
                PhysicalInteractionReservationManager phys = map.physicalInteractionReservationManager;
                if (phys.IsReserved(target) && !phys.IsReservedBy(claimant, target))
                {
                    CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                    __result = 0;
                    return false;
                }

                ReservationSnapshot snap = GetSnapshot(__instance);
                ReservationManager.Reservation[]? arr = Lookup(snap, target);
                if (arr != null)
                {
                    int otherCount = 0;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        ReservationManager.Reservation r = arr[i];
                        if (r.Layer == layer && r.Claimant != claimant && respectsPawnFn!(claimant, r.Claimant))
                        {
                            if (r.MaxPawns != maxPawns)
                            {
                                CompatManager.RecordHit(FeatureId.FastReservationIndex);
                                __result = 0;
                                return false;
                            }
                            otherCount++;
                            reservedStacks += r.StackCount != -1 ? r.StackCount : stackTotal;
                            if (otherCount >= maxPawns || reservedStacks >= stackTotal)
                            {
                                CompatManager.RecordHit(FeatureId.FastReservationIndex);
                                __result = 0;
                                return false;
                            }
                        }
                    }
                }
            }

            int avail = stackTotal - reservedStacks;
            __result = avail > 0 ? avail : 0;
            CompatManager.RecordHit(FeatureId.FastReservationIndex);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReservationIndex, ex);
            return true;
        }
    }

    private static bool TryGetReserverPrefix(
        ReservationManager __instance,
        LocalTargetInfo target,
        Faction? faction,
        out Pawn? reserver,
        ref bool __result)
    {
        reserver = null;
        if (!CompatManager.IsActive(FeatureId.FastReservationIndex))
        {
            return true;
        }

        try
        {
            if (!target.IsValid)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            ReservationSnapshot snap = GetSnapshot(__instance);
            ReservationManager.Reservation[]? arr = Lookup(snap, target);
            if (arr == null)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            for (int i = 0; i < arr.Length; i++)
            {
                ReservationManager.Reservation r = arr[i];
                if (r.Claimant.Faction == faction)
                {
                    reserver = r.Claimant;
                    CompatManager.RecordHit(FeatureId.FastReservationIndex);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastReservationIndex);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReservationIndex, ex);
            return true;
        }
    }

    private static bool FirstRespectedReserverPrefix(
        ReservationManager __instance,
        LocalTargetInfo target,
        Pawn claimant,
        ReservationLayerDef? layer,
        ref Pawn? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastReservationIndex))
        {
            return true;
        }

        try
        {
            if (!target.IsValid)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = null;
                return false;
            }

            ReservationSnapshot snap = GetSnapshot(__instance);
            ReservationManager.Reservation[]? arr = Lookup(snap, target);
            if (arr == null)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = null;
                return false;
            }

            for (int i = 0; i < arr.Length; i++)
            {
                ReservationManager.Reservation r = arr[i];
                if ((layer == null || r.Layer == layer) && respectsPawnFn!(claimant, r.Claimant))
                {
                    CompatManager.RecordHit(FeatureId.FastReservationIndex);
                    __result = r.Claimant;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastReservationIndex);
            __result = null;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReservationIndex, ex);
            return true;
        }
    }

    private static bool ReservedByPrefix(
        ReservationManager __instance,
        LocalTargetInfo target,
        Pawn claimant,
        Job? job,
        ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastReservationIndex))
        {
            return true;
        }

        try
        {
            if (!target.IsValid)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            ReservationSnapshot snap = GetSnapshot(__instance);
            ReservationManager.Reservation[]? arr = Lookup(snap, target);
            if (arr == null)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            for (int i = 0; i < arr.Length; i++)
            {
                ReservationManager.Reservation r = arr[i];
                if (r.Claimant == claimant && (job == null || r.Job == job))
                {
                    CompatManager.RecordHit(FeatureId.FastReservationIndex);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastReservationIndex);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReservationIndex, ex);
            return true;
        }
    }

    private static bool OnlyForJobDefPrefix(
        ReservationManager __instance,
        LocalTargetInfo target,
        JobDef requiredJobDef,
        bool requireAtLeastOne,
        ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastReservationIndex))
        {
            return true;
        }

        try
        {
            if (!target.IsValid)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = false;
                return false;
            }

            ReservationSnapshot snap = GetSnapshot(__instance);
            ReservationManager.Reservation[]? arr = Lookup(snap, target);
            if (arr == null)
            {
                CompatManager.RecordSkip(FeatureId.FastReservationIndex);
                __result = !requireAtLeastOne;
                return false;
            }

            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i].Job.def != requiredJobDef)
                {
                    CompatManager.RecordHit(FeatureId.FastReservationIndex);
                    __result = false;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastReservationIndex);
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReservationIndex, ex);
            return true;
        }
    }
}
