using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

/// <summary>
/// Accelerates AttackTargetFinder across independent sub-patches so combat targeting stays optimized
/// even when Combat Extended (Transpiler) and Vanilla Psycasts Expanded (Prefix) patch BestAttackTarget:
/// 1. (.besttarget) Full single-pass ranged BestAttackTarget path at Priority.Low (runs maxDist before
///    ShouldIgnoreNoncombatant LOS, evaluates innerValidator once, and reuses CanShootAtFromCurrentPosition;
///    coexists with higher-priority prefixes like VPE and steps aside cleanly if a mod transpiles BestAttackTarget).
/// 2. (.scope + .canshootmemo / .canseememo / .canreachmemo) Lightweight ObserveCoexist scope around
///    BestAttackTarget that memoizes CanShootAtFromCurrentPosition (including CE ballistic raycasts),
///    CanSee (multi-ray Bresenham LOS), and CanReach strictly within the active BestAttackTarget call,
///    eliminating the 2x duplicate pass-1 vs pass-2 / scoring evaluations even under CE's transpiler!
/// 3. (.autotarget) O(1) ThingDef-indexed AttackTargetFinder.IsAutoTargetable fast-path eliminating
///    two linear TryGetComp scans (CompCanBeDormant + CompInitiatable) on every candidate target.
/// </summary>
internal static class FastAttackTargetSearchOpt
{
    private const byte DefFlagInit = 1;
    private const byte DefFlagDormant = 2;
    private const byte DefFlagInitiatable = 4;
    private const byte DefFlagMechanoid = 8;

    private sealed class SearchScratch
    {
        public readonly List<IAttackTarget> ValidTargets = new(64);
        public readonly List<bool> CanShoot = new(64);
        public readonly List<float> Scores = new(64);
        public readonly List<Pair<IAttackTarget, float>> ScoredAvail = new(32);
    }

    [ThreadStatic]
    private static SearchScratch? tlScratch;

    [ThreadStatic]
    private static int tlScopeDepth;

    [ThreadStatic]
    private static bool tlScopeActive;

    [ThreadStatic]
    private static bool tlHandledByFastBest;

    [ThreadStatic]
    private static IAttackTargetSearcher? tlScopeSearcher;

    [ThreadStatic]
    private static Thing? tlScopeSearcherThing;

    [ThreadStatic]
    private static Verb? tlScopeVerb;

    [ThreadStatic]
    private static bool tlCanSeeValidatorInit;

    [ThreadStatic]
    private static Func<IntVec3, bool>? tlCanSeeValidator;

    [ThreadStatic]
    private static int tlCanReachFlags;

    [ThreadStatic]
    private static Dictionary<IAttackTarget, bool>? tlCanShootMemo;

    [ThreadStatic]
    private static Dictionary<Thing, bool>? tlCanSeeMemo;

    [ThreadStatic]
    private static Dictionary<Thing, bool>? tlCanReachMemo;

    private static byte[]? autoTargetDefFlags;
    private static readonly object DefFlagsLock = new();
    private static AccessTools.FieldRef<ThingWithComps, List<ThingComp>?>? twcCompsRef;

    private static Func<IAttackTargetSearcher, bool>? hasRangedAttackFn;
    private static Func<Thing, IAttackTarget, TargetScanFlags, bool>? shouldIgnoreNoncombatantFn;
    private static Func<Thing, Thing, bool, bool, bool>? canReachFn;
    private static Func<IAttackTarget, IAttackTargetSearcher, Verb, float>? getShootingScoreFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastAttackTargetSearch).SubId;

        MethodInfo? mHasRanged = AccessTools.DeclaredMethod(typeof(AttackTargetFinder), "HasRangedAttack", new[] { typeof(IAttackTargetSearcher) });
        MethodInfo? mIgnoreNonc = AccessTools.DeclaredMethod(typeof(AttackTargetFinder), "ShouldIgnoreNoncombatant", new[] { typeof(Thing), typeof(IAttackTarget), typeof(TargetScanFlags) });
        MethodInfo? mCanReach = AccessTools.DeclaredMethod(typeof(AttackTargetFinder), "CanReach", new[] { typeof(Thing), typeof(Thing), typeof(bool), typeof(bool) });
        MethodInfo? mScore = AccessTools.DeclaredMethod(typeof(AttackTargetFinder), "GetShootingTargetScore", new[] { typeof(IAttackTarget), typeof(IAttackTargetSearcher), typeof(Verb) });
        MethodInfo? mCanShoot = AccessTools.DeclaredMethod(typeof(AttackTargetFinder), "CanShootAtFromCurrentPosition", new[] { typeof(IAttackTarget), typeof(IAttackTargetSearcher), typeof(Verb) });
        MethodInfo? mCanSee = AccessTools.DeclaredMethod(typeof(AttackTargetFinder), nameof(AttackTargetFinder.CanSee), new[] { typeof(Thing), typeof(Thing), typeof(Func<IntVec3, bool>) });
        MethodInfo? mIsAuto = AccessTools.DeclaredMethod(typeof(AttackTargetFinder), nameof(AttackTargetFinder.IsAutoTargetable), new[] { typeof(IAttackTarget) });

        MethodInfo? mBest = AccessTools.DeclaredMethod(
            typeof(AttackTargetFinder),
            nameof(AttackTargetFinder.BestAttackTarget),
            new[]
            {
                typeof(IAttackTargetSearcher),
                typeof(TargetScanFlags),
                typeof(Predicate<Thing>),
                typeof(float),
                typeof(float),
                typeof(IntVec3),
                typeof(float),
                typeof(bool),
                typeof(bool),
                typeof(bool),
                typeof(bool)
            });

        // Sub-patch A: Single-pass ranged BestAttackTarget (coexists with normal-priority prefixes like VPE; steps aside cleanly on transpilers like CE)
        if (mHasRanged != null && mIgnoreNonc != null && mCanReach != null && mScore != null && mBest != null)
        {
            hasRangedAttackFn = (Func<IAttackTargetSearcher, bool>)mHasRanged.CreateDelegate(typeof(Func<IAttackTargetSearcher, bool>));
            shouldIgnoreNoncombatantFn = (Func<Thing, IAttackTarget, TargetScanFlags, bool>)mIgnoreNonc.CreateDelegate(typeof(Func<Thing, IAttackTarget, TargetScanFlags, bool>));
            canReachFn = (Func<Thing, Thing, bool, bool, bool>)mCanReach.CreateDelegate(typeof(Func<Thing, Thing, bool, bool, bool>));
            getShootingScoreFn = (Func<IAttackTarget, IAttackTargetSearcher, Verb, float>)mScore.CreateDelegate(typeof(Func<IAttackTarget, IAttackTargetSearcher, Verb, float>));

            var hBest = new Harmony(baseId + ".besttarget");
            hBest.Patch(
                mBest,
                prefix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(BestAttackTargetPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastAttackTargetSearch,
                mBest,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hBest);
        }

        // Sub-patch B: Lightweight ObserveCoexist call-scope wrapper around BestAttackTarget (always coexists with CE & VPE)
        if (mBest != null && (mCanShoot != null || mCanSee != null || mCanReach != null))
        {
            var hScope = new Harmony(baseId + ".scope");
            hScope.Patch(
                mBest,
                prefix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(BestScopePrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(BestScopeFinalizer)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastAttackTargetSearch,
                mBest,
                GuardMode.ObserveCoexist,
                subHarmony: hScope);
        }

        // Sub-patch C: Call-scoped memoization of CanShootAtFromCurrentPosition (eliminates 2x CE/vanilla ballistic raycasts)
        if (mCanShoot != null)
        {
            var hShoot = new Harmony(baseId + ".canshootmemo");
            hShoot.Patch(
                mCanShoot,
                prefix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(CanShootPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(CanShootPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastAttackTargetSearch,
                mCanShoot,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hShoot);
        }

        // Sub-patch D: Call-scoped memoization of AttackTargetFinder.CanSee (eliminates 2x Bresenham LOS passes inside BestAttackTarget)
        if (mCanSee != null)
        {
            var hSee = new Harmony(baseId + ".canseememo");
            hSee.Patch(
                mCanSee,
                prefix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(CanSeePrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(CanSeePostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastAttackTargetSearch,
                mCanSee,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hSee);
        }

        // Sub-patch E: Call-scoped memoization of AttackTargetFinder.CanReach (eliminates 2x reachability passes)
        if (mCanReach != null)
        {
            var hReach = new Harmony(baseId + ".canreachmemo");
            hReach.Patch(
                mCanReach,
                prefix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(CanReachPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(CanReachPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(
                FeatureId.FastAttackTargetSearch,
                mCanReach,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hReach);
        }

        // Sub-patch F: O(1) ThingDef-indexed IsAutoTargetable (eliminates 2x TryGetComp scans on every target)
        twcCompsRef = ReflectionUtil.TryFieldRef<ThingWithComps, List<ThingComp>?>("comps");
        if (mIsAuto != null)
        {
            var hAuto = new Harmony(baseId + ".autotarget");
            hAuto.Patch(
                mIsAuto,
                prefix: new HarmonyMethod(typeof(FastAttackTargetSearchOpt), nameof(IsAutoTargetablePrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastAttackTargetSearch,
                mIsAuto,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hAuto);
        }

        CompatManager.OnAuditCompleted += ResetDefCache;
        GameLifecycleHooks.OnSessionReset += ResetDefCache;
    }

    private static void ResetDefCache()
    {
        Volatile.Write(ref autoTargetDefFlags, null);
    }

    // --- Sub-patch B: BestAttackTarget call-scope ---

    private static void BestScopePrefix(IAttackTargetSearcher? searcher, out bool __state)
    {
        if (!CompatManager.IsActive(FeatureId.FastAttackTargetSearch) || searcher == null)
        {
            __state = false;
            return;
        }

        __state = true;
        int depth = tlScopeDepth;
        tlScopeDepth = depth + 1;
        if (depth == 0)
        {
            tlScopeActive = true;
            tlHandledByFastBest = false;
            tlScopeSearcher = searcher;
            tlScopeSearcherThing = searcher.Thing;
            tlScopeVerb = null;
            tlCanSeeValidatorInit = false;
            tlCanSeeValidator = null;
            tlCanReachFlags = -1;
            if (tlCanShootMemo is { Count: > 0 }) tlCanShootMemo.Clear();
            if (tlCanSeeMemo is { Count: > 0 }) tlCanSeeMemo.Clear();
            if (tlCanReachMemo is { Count: > 0 }) tlCanReachMemo.Clear();
        }
    }

    private static Exception? BestScopeFinalizer(Exception? __exception, bool __state)
    {
        if (__state)
        {
            int next = tlScopeDepth - 1;
            tlScopeDepth = next > 0 ? next : 0;
            if (next <= 0)
            {
                tlScopeActive = false;
                tlHandledByFastBest = false;
                tlScopeSearcher = null;
                tlScopeSearcherThing = null;
                tlScopeVerb = null;
                tlCanSeeValidatorInit = false;
                tlCanSeeValidator = null;
                tlCanReachFlags = -1;
                if (tlCanShootMemo is { Count: > 0 }) tlCanShootMemo.Clear();
                if (tlCanSeeMemo is { Count: > 0 }) tlCanSeeMemo.Clear();
                if (tlCanReachMemo is { Count: > 0 }) tlCanReachMemo.Clear();
            }
        }
        return __exception;
    }

    // --- Sub-patch C: Call-scoped CanShootAtFromCurrentPosition memo ---

    private static bool CanShootPrefix(
        IAttackTarget? target,
        IAttackTargetSearcher? searcher,
        Verb? verb,
        ref bool __result,
        out IAttackTarget? __state)
    {
        __state = null;
        if (!tlScopeActive
            || tlHandledByFastBest
            || !CompatManager.IsActive(FeatureId.FastAttackTargetSearch)
            || target == null
            || verb == null
            || !ReferenceEquals(searcher, tlScopeSearcher))
        {
            return true;
        }

        if (tlScopeVerb == null)
        {
            tlScopeVerb = verb;
        }
        else if (!ReferenceEquals(verb, tlScopeVerb))
        {
            return true;
        }

        if (tlCanShootMemo != null && tlCanShootMemo.TryGetValue(target, out bool cached))
        {
            __result = cached;
            CompatManager.RecordSkip(FeatureId.FastAttackTargetSearch);
            return false;
        }

        __state = target;
        return true;
    }

    private static void CanShootPostfix(bool __result, IAttackTarget? __state)
    {
        if (__state != null && tlScopeActive && !tlHandledByFastBest)
        {
            (tlCanShootMemo ??= new Dictionary<IAttackTarget, bool>(64))[__state] = __result;
            CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
        }
    }

    // --- Sub-patch D: Call-scoped CanSee memo ---

    private static bool CanSeePrefix(
        Thing? seer,
        Thing? target,
        Func<IntVec3, bool>? validator,
        ref bool __result,
        out Thing? __state)
    {
        __state = null;
        if (!tlScopeActive
            || tlHandledByFastBest
            || !CompatManager.IsActive(FeatureId.FastAttackTargetSearch)
            || target == null
            || !ReferenceEquals(seer, tlScopeSearcherThing))
        {
            return true;
        }

        if (!tlCanSeeValidatorInit)
        {
            tlCanSeeValidator = validator;
            tlCanSeeValidatorInit = true;
        }
        else if (!ReferenceEquals(validator, tlCanSeeValidator))
        {
            return true;
        }

        if (tlCanSeeMemo != null && tlCanSeeMemo.TryGetValue(target, out bool cached))
        {
            __result = cached;
            CompatManager.RecordSkip(FeatureId.FastAttackTargetSearch);
            return false;
        }

        __state = target;
        return true;
    }

    private static void CanSeePostfix(bool __result, Thing? __state)
    {
        if (__state != null && tlScopeActive && !tlHandledByFastBest)
        {
            (tlCanSeeMemo ??= new Dictionary<Thing, bool>(64))[__state] = __result;
            CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
        }
    }

    // --- Sub-patch E: Call-scoped CanReach memo ---

    private static bool CanReachPrefix(
        Thing? searcher,
        Thing? target,
        bool canBashDoors,
        bool canBashFences,
        ref bool __result,
        out Thing? __state)
    {
        __state = null;
        if (!tlScopeActive
            || tlHandledByFastBest
            || !CompatManager.IsActive(FeatureId.FastAttackTargetSearch)
            || target == null
            || !ReferenceEquals(searcher, tlScopeSearcherThing))
        {
            return true;
        }

        int rFlags = (canBashDoors ? 1 : 0) | (canBashFences ? 2 : 0);
        if (tlCanReachFlags < 0)
        {
            tlCanReachFlags = rFlags;
        }
        else if (tlCanReachFlags != rFlags)
        {
            return true;
        }

        if (tlCanReachMemo != null && tlCanReachMemo.TryGetValue(target, out bool cached))
        {
            __result = cached;
            CompatManager.RecordSkip(FeatureId.FastAttackTargetSearch);
            return false;
        }

        __state = target;
        return true;
    }

    private static void CanReachPostfix(bool __result, Thing? __state)
    {
        if (__state != null && tlScopeActive && !tlHandledByFastBest)
        {
            (tlCanReachMemo ??= new Dictionary<Thing, bool>(64))[__state] = __result;
            CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
        }
    }

    // --- Sub-patch F: O(1) IsAutoTargetable ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetAutoTargetDefFlags(ThingDef def)
    {
        ushort idx = def.index;
        byte[]? arr = Volatile.Read(ref autoTargetDefFlags);
        if (arr != null && idx < arr.Length)
        {
            byte v = Volatile.Read(ref arr[idx]);
            if (v != 0)
            {
                return v;
            }
        }
        return ComputeAutoTargetDefFlags(def, idx);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte ComputeAutoTargetDefFlags(ThingDef def, ushort idx)
    {
        byte flags = DefFlagInit;
        if (def.HasComp(typeof(CompCanBeDormant))) flags |= DefFlagDormant;
        if (def.HasComp(typeof(CompInitiatable))) flags |= DefFlagInitiatable;
        if (def.race != null && def.race.IsMechanoid) flags |= DefFlagMechanoid;

        lock (DefFlagsLock)
        {
            byte[]? arr = autoTargetDefFlags;
            if (arr == null || idx >= arr.Length)
            {
                int newLen = Math.Max(DefDatabase<ThingDef>.DefCount + 64, idx + 64);
                var resized = new byte[newLen];
                if (arr != null)
                {
                    Array.Copy(arr, resized, arr.Length);
                }
                resized[idx] = flags;
                Volatile.Write(ref autoTargetDefFlags, resized);
            }
            else
            {
                Volatile.Write(ref arr[idx], flags);
            }
        }
        return flags;
    }

    private static bool IsAutoTargetablePrefix(IAttackTarget? target, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastAttackTargetSearch))
        {
            return true;
        }

        try
        {
            Thing? thing = target?.Thing;
            if (thing == null)
            {
                return true;
            }

            ThingDef def = thing.def;
            if (thing is ThingWithComps twc && twcCompsRef != null)
            {
                int actualComps = twcCompsRef(twc)?.Count ?? 0;
                int defComps = def.comps?.Count ?? 0;
                if (actualComps != defComps)
                {
                    return true;
                }
            }

            byte flags = GetAutoTargetDefFlags(def);
            if ((flags & (DefFlagDormant | DefFlagInitiatable | DefFlagMechanoid)) == 0)
            {
                __result = true;
                CompatManager.RecordSkip(FeatureId.FastAttackTargetSearch);
                return false;
            }

            if ((flags & DefFlagDormant) != 0)
            {
                CompCanBeDormant? dormant = thing.TryGetComp<CompCanBeDormant>();
                if (dormant != null && !dormant.Awake)
                {
                    __result = false;
                    CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
                    return false;
                }
            }

            if ((flags & DefFlagInitiatable) != 0)
            {
                CompInitiatable? init = thing.TryGetComp<CompInitiatable>();
                if (init != null && !init.Initiated)
                {
                    __result = false;
                    CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
                    return false;
                }
            }

            if ((flags & DefFlagMechanoid) != 0 && thing is Pawn pawn && !pawn.Awake())
            {
                __result = false;
                CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
                return false;
            }

            __result = true;
            CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastAttackTargetSearch, ex);
            return true;
        }
    }

    // --- Sub-patch A: Single-pass ranged BestAttackTarget ---

    private static bool BestAttackTargetPrefix(
        IAttackTargetSearcher searcher,
        TargetScanFlags flags,
        Predicate<Thing>? validator,
        float minDist,
        float maxDist,
        IntVec3 locus,
        float maxTravelRadiusFromLocus,
        bool canBashDoors,
        bool canTakeTargetsCloserThanEffectiveMinRange,
        bool canBashFences,
        bool onlyRanged,
        ref IAttackTarget? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastAttackTargetSearch))
        {
            return true;
        }

        try
        {
            Pawn? searcherPawn = searcher as Pawn;
            // Only optimize the ranged path (melee/aggro falls straight through to vanilla).
            if (!(hasRangedAttackFn!(searcher) || onlyRanged) || (searcherPawn != null && searcherPawn.InAggroMentalState))
            {
                return true;
            }

            Thing searcherThing = searcher.Thing;
            Verb? verb = searcher.CurrentEffectiveVerb;
            if (verb == null)
            {
                Log.Error($"BestAttackTarget with {searcher.ToStringSafe()} who has no attack verb.");
                __result = null;
                return false;
            }

            Map? map = searcherThing.Map;
            if (map == null)
            {
                return true;
            }

            bool prevFastBest = tlHandledByFastBest;
            tlHandledByFastBest = true;

            try
            {
                List<IAttackTarget> potential = map.attackTargetsCache.GetPotentialTargetsFor(searcher);
                int potCount = potential.Count;
                if (potCount == 0)
                {
                    CompatManager.RecordSkip(FeatureId.FastAttackTargetSearch);
                    __result = null;
                    return false;
                }

                bool onlyTargetMachines = verb.IsEMP();
                float minDistSq = minDist * minDist;
                float maxDistSq = maxDist * maxDist;
                bool checkLocus = maxTravelRadiusFromLocus < 9999f;
                float maxLocusDist = maxTravelRadiusFromLocus + verb.EffectiveRange;
                float maxLocusDistSq = maxLocusDist * maxLocusDist;

                bool needNotThickRoof = (flags & TargetScanFlags.NeedNotUnderThickRoof) != 0;
                bool needLosAll = (flags & TargetScanFlags.NeedLOSToAll) != 0;
                bool needLosPawns = (flags & TargetScanFlags.NeedLOSToPawns) != 0;
                bool needLosNonPawns = (flags & TargetScanFlags.NeedLOSToNonPawns) != 0;
                bool needThreat = (flags & TargetScanFlags.NeedThreat) != 0;
                bool needAutoTarget = (flags & TargetScanFlags.NeedAutoTargetable) != 0;
                bool needActiveThreat = (flags & TargetScanFlags.NeedActiveThreat) != 0;
                bool needNonBurning = (flags & TargetScanFlags.NeedNonBurning) != 0;
                bool needReachable = (flags & TargetScanFlags.NeedReachable) != 0;
                bool needReachIfCantShoot = (flags & TargetScanFlags.NeedReachableIfCantHitFromMyPos) != 0;

                Func<IntVec3, bool>? losValidator = null;
                if ((verb.EquipmentSource == null
                        || !verb.EquipmentSource.TryGetComp(out CompUniqueWeapon compUnique)
                        || !compUnique.IgnoreAccuracyMaluses)
                    && (flags & TargetScanFlags.LOSBlockableByGas) != 0)
                {
                    losValidator = vec3 => !vec3.AnyGas(map, GasType.BlindSmoke);
                }

                IntVec3 sPos = searcherThing.Position;
                bool losSearcherBlocked = needLosAll && losValidator != null && !losValidator(sPos);
                Lord? searcherLord = searcherPawn?.GetLord();
                bool smartExplosive = searcherThing.def.race != null && (int)searcherThing.def.race.intelligence >= 2;
                bool isPlayerSearcher = (searcherPawn != null && searcherPawn.IsColonist) || searcherThing.Faction == Faction.OfPlayer;
                Faction? searcherFaction = searcherThing.Faction;

                SearchScratch scratch = tlScratch ??= new SearchScratch();
                List<IAttackTarget> validTargets = scratch.ValidTargets;
                List<bool> canShootList = scratch.CanShoot;
                List<float> scores = scratch.Scores;
                List<Pair<IAttackTarget, float>> scoredAvail = scratch.ScoredAvail;

                validTargets.Clear();
                canShootList.Clear();
                scores.Clear();
                scoredAvail.Clear();

                try
                {
                    bool anyShootable = false;

                    for (int i = 0; i < potCount; i++)
                    {
                        IAttackTarget t = potential[i];
                        if (t == searcher)
                        {
                            continue;
                        }

                        Thing thing = t.Thing;
                        IntVec3 tPos = thing.Position;
                        int dx = sPos.x - tPos.x;
                        int dz = sPos.z - tPos.z;
                        float distSq = dx * dx + dz * dz;

                        // 1. Cheap distance bounds FIRST (before ShouldIgnoreNoncombatant LOS & innerValidator!)
                        if (distSq > maxDistSq)
                        {
                            continue;
                        }
                        if (minDistSq > 0f && distSq < minDistSq)
                        {
                            continue;
                        }
                        if (!canTakeTargetsCloserThanEffectiveMinRange)
                        {
                            float effMin = verb.verbProps.EffectiveMinRange(thing, searcherThing);
                            if (effMin > 0f && distSq < effMin * effMin)
                            {
                                continue;
                            }
                        }
                        if (checkLocus)
                        {
                            int ldx = tPos.x - locus.x;
                            int ldz = tPos.z - locus.z;
                            if (ldx * ldx + ldz * ldz > maxLocusDistSq)
                            {
                                continue;
                            }
                        }

                        // 2. Cheap non-LOS target checks
                        if (losSearcherBlocked)
                        {
                            continue;
                        }

                        Pawn? tPawn = t as Pawn;
                        if (onlyTargetMachines && tPawn != null && tPawn.RaceProps.IsFlesh)
                        {
                            continue;
                        }
                        if (needNonBurning && thing.IsBurning())
                        {
                            continue;
                        }
                        if (!searcherThing.HostileTo(thing))
                        {
                            continue;
                        }
                        if (needNotThickRoof)
                        {
                            RoofDef? roof = tPos.GetRoof(thing.Map);
                            if (roof != null && roof.isThickRoof)
                            {
                                continue;
                            }
                        }
                        if (isPlayerSearcher)
                        {
                            IntVec2 sz = thing.def.size;
                            if (sz.x == 1 && sz.z == 1)
                            {
                                if (tPos.Fogged(thing.Map))
                                {
                                    continue;
                                }
                            }
                            else
                            {
                                bool anyUnfogged = false;
                                CellRect occ = thing.OccupiedRect();
                                for (int z = occ.minZ; z <= occ.maxZ && !anyUnfogged; z++)
                                {
                                    for (int x = occ.minX; x <= occ.maxX; x++)
                                    {
                                        if (!new IntVec3(x, 0, z).Fogged(thing.Map))
                                        {
                                            anyUnfogged = true;
                                            break;
                                        }
                                    }
                                }
                                if (!anyUnfogged)
                                {
                                    continue;
                                }
                            }
                        }
                        if ((needThreat || needAutoTarget) && t.ThreatDisabled(searcher))
                        {
                            continue;
                        }
                        if (needAutoTarget && !AttackTargetFinder.IsAutoTargetable(t))
                        {
                            continue;
                        }
                        if (needActiveThreat && !GenHostility.IsActiveThreatTo(t, searcherFaction))
                        {
                            continue;
                        }
                        if (smartExplosive)
                        {
                            CompExplosive? compExp = thing.TryGetComp<CompExplosive>();
                            if (compExp != null && compExp.wickStarted)
                            {
                                continue;
                            }
                        }
                        if (searcherLord != null && !searcherLord.LordJob.ValidateAttackTarget(searcherPawn, thing))
                        {
                            continue;
                        }
                        if (validator != null && !validator(thing))
                        {
                            continue;
                        }

                        // 3. Expensive LOS / Noncombatant / Reachability checks ONLY on surviving candidates
                        if (shouldIgnoreNoncombatantFn!(searcherThing, t, flags))
                        {
                            continue;
                        }
                        if (needLosAll)
                        {
                            if (losValidator != null && !losValidator(tPos))
                            {
                                continue;
                            }
                            if (!searcherThing.CanSee(thing, losValidator))
                            {
                                if (tPawn != null)
                                {
                                    if (needLosPawns)
                                    {
                                        continue;
                                    }
                                }
                                else if (needLosNonPawns)
                                {
                                    continue;
                                }
                            }
                        }
                        if (needReachable && !canReachFn!(searcherThing, thing, canBashDoors, canBashFences))
                        {
                            continue;
                        }

                        // 4. Single CanShootAtFromCurrentPosition evaluation (reused directly for scoring!)
                        bool canShoot = verb.CanHitTargetFrom(sPos, thing);
                        if (canShoot)
                        {
                            anyShootable = true;
                        }
                        validTargets.Add(t);
                        canShootList.Add(canShoot);
                    }

                    int vCount = validTargets.Count;
                    if (vCount == 0)
                    {
                        CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
                        __result = null;
                        return false;
                    }

                    if (anyShootable)
                    {
                        float maxScore = 0f;
                        IAttackTarget? bestTarget = null;
                        for (int i = 0; i < vCount; i++)
                        {
                            if (!canShootList[i])
                            {
                                scores.Add(float.MinValue);
                                continue;
                            }
                            IAttackTarget cand = validTargets[i];
                            float sc = getShootingScoreFn!(cand, searcher, verb);
                            scores.Add(sc);
                            if (bestTarget == null || sc > maxScore)
                            {
                                bestTarget = cand;
                                maxScore = sc;
                            }
                        }

                        if (maxScore < 1f)
                        {
                            __result = bestTarget;
                        }
                        else
                        {
                            float cutoff = maxScore - 30f;
                            for (int i = 0; i < vCount; i++)
                            {
                                if (canShootList[i])
                                {
                                    float sc = scores[i];
                                    if (sc >= cutoff)
                                    {
                                        float w = Mathf.InverseLerp(cutoff, maxScore, sc);
                                        scoredAvail.Add(new Pair<IAttackTarget, float>(validTargets[i], w));
                                    }
                                }
                            }

                            __result = scoredAvail.TryRandomElementByWeight(static x => x.Second, out Pair<IAttackTarget, float> chosen)
                                ? chosen.First
                                : null;
                        }
                    }
                    else
                    {
                        // No target shootable from current position: find closest valid (and reachable if required) target.
                        bool checkReach = needReachIfCantShoot && !needReachable;
                        IAttackTarget? closest = null;
                        float bestDistSq = float.MaxValue;

                        for (int i = 0; i < vCount; i++)
                        {
                            IAttackTarget cand = validTargets[i];
                            Thing th = cand.Thing;
                            IntVec3 pos = th.Position;
                            int dx = pos.x - sPos.x;
                            int dz = pos.z - sPos.z;
                            float dSq = dx * dx + dz * dz;
                            if (dSq >= bestDistSq)
                            {
                                continue;
                            }
                            if (checkReach && !canReachFn!(searcherThing, th, canBashDoors, canBashFences))
                            {
                                continue;
                            }
                            bestDistSq = dSq;
                            closest = cand;
                        }

                        __result = closest;
                    }

                    CompatManager.RecordHit(FeatureId.FastAttackTargetSearch);
                    return false;
                }
                finally
                {
                    validTargets.Clear();
                    canShootList.Clear();
                    scores.Clear();
                    scoredAvail.Clear();
                }
            }
            finally
            {
                tlHandledByFastBest = prevFastBest;
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastAttackTargetSearch, ex);
            return true;
        }
    }
}
