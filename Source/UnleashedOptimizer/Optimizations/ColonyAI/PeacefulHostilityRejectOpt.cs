using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class PeacefulHostilityRejectOpt
{
    private struct ForeignPeaceEntry
    {
        public int ExpireTick;
        public int TargetCount;
        public bool Peaceful;
    }

    private sealed class ForeignPeaceMapCache
    {
        public int LastTargetCount = -1;
        public readonly Dictionary<int, ForeignPeaceEntry> Entries = new(32);
    }

    private static readonly ConditionalWeakTable<Map, ForeignPeaceMapCache> MapPeaceCache = new();

    private static AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>>? aggroMentalRef;
    private static AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>>? factionlessHumanlikesRef;
    private static AccessTools.FieldRef<AttackTargetsCache, HashSet<IAttackTarget>>? allTargetsRef;

    private static MethodInfo? mHostileThing;
    private static MethodInfo? mHostileFaction;
    private static volatile bool foreignHostileTo;

    public static void Install(Harmony harmony)
    {
        aggroMentalRef = ReflectionUtil.TryFieldRef<AttackTargetsCache, HashSet<Pawn>>("pawnsInAggroMentalState")
            ?? throw new InvalidOperationException("AttackTargetsCache.pawnsInAggroMentalState not found.");
        factionlessHumanlikesRef = ReflectionUtil.TryFieldRef<AttackTargetsCache, HashSet<Pawn>>("factionlessHumanlikes")
            ?? throw new InvalidOperationException("AttackTargetsCache.factionlessHumanlikes not found.");
        allTargetsRef = ReflectionUtil.TryFieldRef<AttackTargetsCache, HashSet<IAttackTarget>>("allTargets")
            ?? throw new InvalidOperationException("AttackTargetsCache.allTargets not found.");

        MethodInfo enemiesNearby = AccessTools.DeclaredMethod(
            typeof(PawnUtility),
            nameof(PawnUtility.EnemiesAreNearby),
            new[] { typeof(Pawn), typeof(int), typeof(bool), typeof(float), typeof(int), typeof(bool) })
            ?? throw new InvalidOperationException("PawnUtility.EnemiesAreNearby not found.");

        MethodInfo turretFindTarget = AccessTools.DeclaredMethod(
            typeof(Building_TurretGun),
            nameof(Building_TurretGun.TryFindNewTarget))
            ?? throw new InvalidOperationException("Building_TurretGun.TryFindNewTarget not found.");

        harmony.Patch(enemiesNearby, prefix: new HarmonyMethod(typeof(PeacefulHostilityRejectOpt), nameof(EnemiesAreNearbyPrefix)));
        harmony.Patch(turretFindTarget, prefix: new HarmonyMethod(typeof(PeacefulHostilityRejectOpt), nameof(TurretFindTargetPrefix)));

        CompatManager.RegisterGuard(FeatureId.PeacefulHostilityReject, enemiesNearby, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.PeacefulHostilityReject, turretFindTarget, GuardMode.StepAsideOnConflict);

        mHostileThing = AccessTools.DeclaredMethod(typeof(GenHostility), nameof(GenHostility.HostileTo), new[] { typeof(Thing), typeof(Thing) });
        mHostileFaction = AccessTools.DeclaredMethod(typeof(GenHostility), nameof(GenHostility.HostileTo), new[] { typeof(Thing), typeof(Faction) });

        // Observe coexistence when foreign mods patch GenHostility.HostileTo (e.g., Isekai addons),
        // falling back to a cached scan of AttackTargetsCache.allTargets that invokes the real HostileTo.
        CompatManager.RegisterGuard(FeatureId.PeacefulHostilityReject, mHostileThing, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.PeacefulHostilityReject, mHostileFaction, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(
            FeatureId.PeacefulHostilityReject,
            AccessTools.DeclaredMethod(typeof(AttackTargetsCache), "RegisterTarget"),
            GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(
            FeatureId.PeacefulHostilityReject,
            AccessTools.DeclaredMethod(typeof(AttackTargetsCache), "DeregisterTarget"),
            GuardMode.StepAsideOnAnyForeignPatch);

        RefreshForeignHostility();
        CompatManager.OnAuditCompleted += RefreshForeignHostility;
    }

    private static void RefreshForeignHostility()
    {
        foreignHostileTo = ReflectionUtil.HasForeignPatch(mHostileThing) || ReflectionUtil.HasForeignPatch(mHostileFaction);
    }

    internal static bool TryIsMapPeacefulFor(Map? map, Thing? searcher, out bool peaceful)
    {
        if (aggroMentalRef == null || factionlessHumanlikesRef == null || allTargetsRef == null)
        {
            peaceful = false;
            return false;
        }

        peaceful = IsMapPeacefulFor(map, searcher);
        return true;
    }

    private static bool IsMapPeacefulFor(Map? map, Thing? searcher)
    {
        if (map?.attackTargetsCache == null || searcher == null || !searcher.Spawned)
        {
            return false;
        }

        Faction? faction = searcher.Faction;
        if (faction == null)
        {
            return false;
        }

        if (searcher is Pawn p)
        {
            if (p.InMentalState
                || p.kindDef.hostileToAll
                || PrisonBreakUtility.IsPrisonBreaking(p)
                || (ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(p)))
            {
                return false;
            }
        }

        AttackTargetsCache cache = map.attackTargetsCache;
        if (cache.TargetsHostileToFaction(faction).Count > 0)
        {
            return false;
        }
        if (aggroMentalRef!(cache).Count > 0)
        {
            return false;
        }
        if (factionlessHumanlikesRef!(cache).Count > 0)
        {
            return false;
        }

        if (!foreignHostileTo)
        {
            return true;
        }

        // Guard against worker threads (e.g. parallel pawn tick) iterating AttackTargetsCache.allTargets concurrently.
        if (!UnityData.IsInMainThread)
        {
            return false;
        }

        HashSet<IAttackTarget> allTargets = allTargetsRef!(cache);
        int targetCount = allTargets.Count;
        if (targetCount == 0)
        {
            return true;
        }

        int now = GenTicks.TicksGame;
        ForeignPeaceMapCache mapCache = MapPeaceCache.GetOrCreateValue(map);
        if (mapCache.LastTargetCount != targetCount || mapCache.Entries.Count > 512)
        {
            mapCache.Entries.Clear();
            mapCache.LastTargetCount = targetCount;
        }

        int key = searcher.thingIDNumber;
        if (mapCache.Entries.TryGetValue(key, out ForeignPeaceEntry cached)
            && now < cached.ExpireTick
            && cached.TargetCount == targetCount)
        {
            return cached.Peaceful;
        }

        IAttackTargetSearcher? targetSearcher = searcher as IAttackTargetSearcher;
        bool peaceful = true;
        foreach (IAttackTarget target in allTargets)
        {
            Thing? thing = target?.Thing;
            if (thing != null && thing != searcher && thing.Spawned && !target!.ThreatDisabled(targetSearcher) && GenHostility.HostileTo(thing, searcher))
            {
                peaceful = false;
                break;
            }
        }

        mapCache.Entries[key] = new ForeignPeaceEntry
        {
            ExpireTick = now + 15,
            TargetCount = targetCount,
            Peaceful = peaceful
        };
        return peaceful;
    }

    private static bool EnemiesAreNearbyPrefix(Pawn pawn, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.PeacefulHostilityReject))
        {
            return true;
        }

        try
        {
            if (IsMapPeacefulFor(pawn?.Map, pawn))
            {
                CompatManager.RecordSkip(FeatureId.PeacefulHostilityReject);
                __result = false;
                return false;
            }

            CompatManager.RecordHit(FeatureId.PeacefulHostilityReject);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.PeacefulHostilityReject, ex);
            return true;
        }
    }

    private static bool TurretFindTargetPrefix(Building_TurretGun __instance, ref LocalTargetInfo __result)
    {
        if (!CompatManager.IsActive(FeatureId.PeacefulHostilityReject))
        {
            return true;
        }

        try
        {
            if (__instance == null || !__instance.Spawned)
            {
                return true;
            }

            // Enemy overhead artillery/mortars have a separate 50% player-building targeting roll.
            Faction? f = __instance.Faction;
            if (f != null && f != Faction.OfPlayer && f.HostileTo(Faction.OfPlayer))
            {
                return true;
            }

            if (IsMapPeacefulFor(__instance.Map, __instance))
            {
                CompatManager.RecordSkip(FeatureId.PeacefulHostilityReject);
                __result = LocalTargetInfo.Invalid;
                return false;
            }

            CompatManager.RecordHit(FeatureId.PeacefulHostilityReject);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.PeacefulHostilityReject, ex);
            return true;
        }
    }
}
