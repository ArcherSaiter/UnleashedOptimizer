using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

/// <summary>
/// Eliminates untouched high-frequency hotspots inside Pawn.Tick() and Pawn.TickInterval():
/// A. Pawn_AgeTracker.AgeTickInterval: avoids 64-bit divisions until birthday tick and caches BiologicalTicksPerTick.
/// B. Pawn_MindState.MindStateTickInterval: guards empty trackers/mood, WildMan, BedThoughts posture, and Primary weapon checks.
/// C. PawnObserver.ObserveSurroundingThings: filters IObservedThoughtGiver and TerrorSource candidates before GenSight LOS raycasts.
/// D. IdeoUtility.GetStyleDominance: avoids GetStatValue and TryGetComp&lt;CompRelicContainer&gt; on ~99% of non-styled things.
/// E. JobDriver.DriverTick &amp; DriverTickInterval: caches CurToil, inlines condition checks, and fast-exits idle interval toils.
/// </summary>
internal static class FastPawnDeepTickOpt
{
    private sealed class AgeCache
    {
        public bool Initialized;
        public long LastBioTicks = long.MinValue;
        public int CachedBioYears = -1;
        public long NextBirthdayBioTicks = long.MinValue;
        public Difficulty? LastDifficulty;
        public float LastAdultRate;
        public float LastChildRate;
        public IThingHolder? LastParentHolder;
        public bool LastWasChildSide;
        public bool RateCached;
        public float CachedRate = 1f;
        public int ForeignRateTick = -1;
    }

    private sealed class TerrorPolicy
    {
        public StatDef? TerrorStat;
        public bool NeverHasTerror;
        public bool AllMayHaveTerror;
        public bool AnyQualityDefMayHaveTerror;
        public HashSet<ThingDef>? QualityOffsetDefs;
        public readonly ConcurrentDictionary<ThingDef, bool> DefMayHaveTerror = new();
        public readonly ConcurrentDictionary<ThingDef, bool> StuffMayHaveTerror = new();
    }

    private const long BioTicksPerYear = 3600000L;
    private const long MinRampBioTicks = 11L * BioTicksPerYear;
    private const long MaxRampBioTicks = 20L * BioTicksPerYear;

    // --- Sub-patch A: Pawn_AgeTracker ---
    private static readonly ConditionalWeakTable<Pawn_AgeTracker, AgeCache> AgeCaches = new();
    private static AccessTools.FieldRef<Pawn_AgeTracker, Pawn>? agePawnRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, long>? ageBioTicksRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, float>? ageProgressRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, long>? ageNextGrowthTickRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, long>? ageReversalAtRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, bool>? ageReversalInitRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, bool>? ageLifeStageChangeRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, int>? ageLockedStageRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, int>? ageCachedStageRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, bool?>? geneAffectAgeRef;

    private static Action<Pawn_AgeTracker>? agePostResolveFn;
    private static Action<Pawn_AgeTracker, int>? ageCalcGrowthFn;
    private static Action<Pawn_AgeTracker>? ageCheckReversalFn;
    private static Action<Pawn_AgeTracker, int>? ageBirthdayFn;

    // --- Sub-patch B: Pawn_MindState ---
    private static AccessTools.FieldRef<Pawn_MindState, bool>? mindWildManOutsideRef;
    private static AccessTools.FieldRef<MentalStateHandler, MentalState?>? mshCurStateRef;
    private static AccessTools.FieldRef<MentalBreaker, int>? mbCooldownRef;
    private static AccessTools.FieldRef<MentalFitGenerator, int>? mfgCooldownRef;
    private static AccessTools.FieldRef<InspirationHandler, Inspiration?>? inspCurStateRef;

    private static MethodInfo? mMshTick;
    private static MethodInfo? mMbTick;
    private static MethodInfo? mMfgTick;
    private static MethodInfo? mInspTick;
    private static volatile bool foreignMshTick;
    private static volatile bool foreignMbTick;
    private static volatile bool foreignMfgTick;
    private static volatile bool foreignInspTick;

    // --- Sub-patch C: PawnObserver ---
    private static AccessTools.FieldRef<PawnObserver, Pawn>? obsPawnRef;
    private static AccessTools.FieldRef<PawnObserver, List<Thought_MemoryObservationTerror>>? obsTerrorListRef;
    private static AccessTools.FieldRef<StatPart_Quality_Offset, List<ThingDef>?>? spQoDefsRef;
    private static readonly ConcurrentDictionary<Type, bool> CompStatOffsetOverrides = new();
    private static volatile TerrorPolicy? currentTerrorPolicy;

    // --- Sub-patch D: IdeoUtility.GetStyleDominance ---
    private static readonly ConcurrentDictionary<ThingDef, bool> DefHasRelicCache = new();
    private static MethodInfo? mInitComps;
    private static MethodInfo? mBioRateGetter;
    private static MethodInfo? mAdultAgeMult;
    private static MethodInfo? mChildAgeMult;
    private static MethodInfo? mGeneBioFactor;
    private static volatile bool foreignInitComps;
    private static volatile bool foreignBioRateGetter;

    // --- Sub-patch E: JobDriver ---
    private static AccessTools.FieldRef<JobDriver, List<Toil>>? jdToilsRef;
    private static AccessTools.FieldRef<JobDriver, int>? jdCurToilIndexRef;
    private static AccessTools.FieldRef<JobDriver, bool>? jdWantNextToilRef;
    private static Func<JobDriver, bool>? jdCanStartBusyFn;
    private static Action<JobDriver>? jdTryStartNextFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPawnDeepTick).SubId;

        // Sub-patch A: Pawn_AgeTracker.AgeTickInterval
        agePawnRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.pawn not found.");
        ageBioTicksRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, long>("ageBiologicalTicksInt")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.ageBiologicalTicksInt not found.");
        ageProgressRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, float>("progressToNextBiologicalTick")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.progressToNextBiologicalTick not found.");
        ageNextGrowthTickRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, long>("nextGrowthCheckTick")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.nextGrowthCheckTick not found.");
        ageReversalAtRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, long>("ageReversalDemandedAtAgeTicks")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.ageReversalDemandedAtAgeTicks not found.");
        ageReversalInitRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, bool>("initializedAgeReversalDemand")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.initializedAgeReversalDemand not found.");
        ageLifeStageChangeRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, bool>("lifeStageChange")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.lifeStageChange not found.");
        ageLockedStageRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, int>("lockedLifeStageIndex")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.lockedLifeStageIndex not found.");
        ageCachedStageRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, int>("cachedLifeStageIndex")
            ?? throw new InvalidOperationException("Pawn_AgeTracker.cachedLifeStageIndex not found.");
        geneAffectAgeRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, bool?>("cachedGenesAffectAge");

        MethodInfo? mAgeTick = AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.AgeTickInterval), new[] { typeof(int) });
        MethodInfo? mPostResolve = AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.PostResolveLifeStageChange));
        MethodInfo? mCalcGrowth = AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), "CalculateGrowth", new[] { typeof(int) });
        MethodInfo? mCheckRev = AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), "CheckAgeReversalDemand");
        MethodInfo? mBirthday = AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), "BirthdayBiological", new[] { typeof(int) });

        if (mAgeTick != null && mPostResolve != null && mCalcGrowth != null && mCheckRev != null && mBirthday != null)
        {
            agePostResolveFn = (Action<Pawn_AgeTracker>)mPostResolve.CreateDelegate(typeof(Action<Pawn_AgeTracker>));
            ageCalcGrowthFn = (Action<Pawn_AgeTracker, int>)mCalcGrowth.CreateDelegate(typeof(Action<Pawn_AgeTracker, int>));
            ageCheckReversalFn = (Action<Pawn_AgeTracker>)mCheckRev.CreateDelegate(typeof(Action<Pawn_AgeTracker>));
            ageBirthdayFn = (Action<Pawn_AgeTracker, int>)mBirthday.CreateDelegate(typeof(Action<Pawn_AgeTracker, int>));

            var hAge = new Harmony(baseId + ".age");
            hAge.Patch(mAgeTick, prefix: new HarmonyMethod(typeof(FastPawnDeepTickOpt), nameof(AgeTickIntervalPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mAgeTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hAge);
            mBioRateGetter = AccessTools.PropertyGetter(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.BiologicalTicksPerTick));
            mAdultAgeMult = AccessTools.PropertyGetter(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.AdultAgingMultiplier));
            mChildAgeMult = AccessTools.PropertyGetter(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.ChildAgingMultiplier));
            mGeneBioFactor = AccessTools.PropertyGetter(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.BiologicalAgeTickFactor));
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mBioRateGetter, GuardMode.ObserveCoexist, subHarmony: hAge);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mAdultAgeMult, GuardMode.ObserveCoexist, subHarmony: hAge);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mChildAgeMult, GuardMode.ObserveCoexist, subHarmony: hAge);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mGeneBioFactor, GuardMode.ObserveCoexist, subHarmony: hAge);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mCheckRev,
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hAge);
        }

        // Sub-patch B: Pawn_MindState.MindStateTickInterval
        mindWildManOutsideRef = ReflectionUtil.TryFieldRef<Pawn_MindState, bool>("wildManEverReachedOutsideInt")
            ?? throw new InvalidOperationException("Pawn_MindState.wildManEverReachedOutsideInt not found.");
        mshCurStateRef = ReflectionUtil.TryFieldRef<MentalStateHandler, MentalState?>("curStateInt")
            ?? throw new InvalidOperationException("MentalStateHandler.curStateInt not found.");
        mbCooldownRef = ReflectionUtil.TryFieldRef<MentalBreaker, int>("ticksUntilCanDoMentalBreak")
            ?? throw new InvalidOperationException("MentalBreaker.ticksUntilCanDoMentalBreak not found.");
        mfgCooldownRef = ReflectionUtil.TryFieldRef<MentalFitGenerator, int>("ticksUntilCanDoMentalFit")
            ?? throw new InvalidOperationException("MentalFitGenerator.ticksUntilCanDoMentalFit not found.");
        inspCurStateRef = ReflectionUtil.TryFieldRef<InspirationHandler, Inspiration?>("curState")
            ?? throw new InvalidOperationException("InspirationHandler.curState not found.");

        MethodInfo? mMindTick = AccessTools.DeclaredMethod(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval), new[] { typeof(int) });
        mMshTick = AccessTools.DeclaredMethod(typeof(MentalStateHandler), nameof(MentalStateHandler.MentalStateHandlerTickInterval), new[] { typeof(int) });
        mMbTick = AccessTools.DeclaredMethod(typeof(MentalBreaker), nameof(MentalBreaker.MentalBreakerTickInterval), new[] { typeof(int) });
        mMfgTick = AccessTools.DeclaredMethod(typeof(MentalFitGenerator), nameof(MentalFitGenerator.TickInterval), new[] { typeof(int) });
        mInspTick = AccessTools.DeclaredMethod(typeof(InspirationHandler), nameof(InspirationHandler.InspirationHandlerTickInterval), new[] { typeof(int) });

        if (mMindTick != null)
        {
            var hMind = new Harmony(baseId + ".mindstate");
            hMind.Patch(mMindTick, prefix: new HarmonyMethod(typeof(FastPawnDeepTickOpt), nameof(MindStateTickIntervalPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mMindTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hMind);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mMshTick, GuardMode.ObserveCoexist, subHarmony: hMind);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mMbTick, GuardMode.ObserveCoexist, subHarmony: hMind);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mMfgTick, GuardMode.ObserveCoexist, subHarmony: hMind);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mInspTick, GuardMode.ObserveCoexist, subHarmony: hMind);
        }

        // Sub-patch C: PawnObserver.ObserveSurroundingThings
        obsPawnRef = ReflectionUtil.TryFieldRef<PawnObserver, Pawn>("pawn")
            ?? throw new InvalidOperationException("PawnObserver.pawn not found.");
        obsTerrorListRef = ReflectionUtil.TryFieldRef<PawnObserver, List<Thought_MemoryObservationTerror>>("terrorThoughts")
            ?? throw new InvalidOperationException("PawnObserver.terrorThoughts not found.");
        spQoDefsRef = ReflectionUtil.TryFieldRef<StatPart_Quality_Offset, List<ThingDef>?>("thingDefs");

        MethodInfo? mObserve = AccessTools.DeclaredMethod(typeof(PawnObserver), "ObserveSurroundingThings");
        if (mObserve != null)
        {
            var hObs = new Harmony(baseId + ".observer");
            hObs.Patch(mObserve, prefix: new HarmonyMethod(typeof(FastPawnDeepTickOpt), nameof(ObserveSurroundingThingsPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mObserve,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hObs);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                AccessTools.DeclaredMethod(typeof(TerrorUtility), nameof(TerrorUtility.TryCreateTerrorThought)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hObs);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                AccessTools.DeclaredMethod(typeof(TerrorUtility), nameof(TerrorUtility.RemoveAllTerrorThoughts), new[] { typeof(Pawn) }),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hObs);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                AccessTools.DeclaredMethod(typeof(TerrorUtility), nameof(TerrorUtility.TakeTopTerrorThoughts)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hObs);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                AccessTools.DeclaredMethod(typeof(PawnObserver), "PossibleToObserve", new[] { typeof(Thing) }),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hObs);
        }

        // Sub-patch D: IdeoUtility.GetStyleDominance
        mInitComps = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps));
        MethodInfo? mStyleDom = AccessTools.DeclaredMethod(typeof(IdeoUtility), "GetStyleDominance", new[] { typeof(Thing), typeof(Ideo) });
        if (mStyleDom != null)
        {
            var hStyle = new Harmony(baseId + ".styledom");
            hStyle.Patch(mStyleDom, prefix: new HarmonyMethod(typeof(FastPawnDeepTickOpt), nameof(GetStyleDominancePrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mStyleDom,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hStyle);
            CompatManager.RegisterGuard(FeatureId.FastPawnDeepTick, mInitComps, GuardMode.ObserveCoexist, subHarmony: hStyle);
        }

        // Sub-patch E: JobDriver.DriverTick & DriverTickInterval
        jdToilsRef = ReflectionUtil.TryFieldRef<JobDriver, List<Toil>>("toils")
            ?? throw new InvalidOperationException("JobDriver.toils not found.");
        jdCurToilIndexRef = ReflectionUtil.TryFieldRef<JobDriver, int>("curToilIndex")
            ?? throw new InvalidOperationException("JobDriver.curToilIndex not found.");
        jdWantNextToilRef = ReflectionUtil.TryFieldRef<JobDriver, bool>("wantBeginNextToil")
            ?? throw new InvalidOperationException("JobDriver.wantBeginNextToil not found.");

        MethodInfo? mCanBusy = AccessTools.PropertyGetter(typeof(JobDriver), "CanStartNextToilInBusyStance");
        MethodInfo? mTryNext = AccessTools.DeclaredMethod(typeof(JobDriver), "TryActuallyStartNextToil");
        MethodInfo? mDriverTick = AccessTools.DeclaredMethod(typeof(JobDriver), nameof(JobDriver.DriverTick));
        MethodInfo? mDriverInt = AccessTools.DeclaredMethod(typeof(JobDriver), nameof(JobDriver.DriverTickInterval), new[] { typeof(int) });
        MethodInfo? mCheckEnd = AccessTools.DeclaredMethod(typeof(JobDriver), "CheckCurrentToilEndOrFail");

        if (mCanBusy != null && mTryNext != null && mDriverTick != null && mDriverInt != null)
        {
            jdCanStartBusyFn = (Func<JobDriver, bool>)mCanBusy.CreateDelegate(typeof(Func<JobDriver, bool>));
            jdTryStartNextFn = (Action<JobDriver>)mTryNext.CreateDelegate(typeof(Action<JobDriver>));

            var hJob = new Harmony(baseId + ".jobdriver");
            hJob.Patch(mDriverTick, prefix: new HarmonyMethod(typeof(FastPawnDeepTickOpt), nameof(DriverTickPrefix)) { priority = Priority.Low });
            hJob.Patch(mDriverInt, prefix: new HarmonyMethod(typeof(FastPawnDeepTickOpt), nameof(DriverTickIntervalPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mDriverTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hJob);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mDriverInt,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hJob);
            CompatManager.RegisterGuard(
                FeatureId.FastPawnDeepTick,
                mCheckEnd,
                GuardMode.StepAsideOnAnyForeignPatch,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hJob);
        }

        RefreshPolicies();
        CompatManager.OnAuditCompleted += RefreshPolicies;
        GameLifecycleHooks.OnSessionReset += ResetSessionCaches;
    }

    private static void RefreshPolicies()
    {
        foreignMshTick = ReflectionUtil.HasForeignPatch(mMshTick);
        foreignMbTick = ReflectionUtil.HasForeignPatch(mMbTick);
        foreignMfgTick = ReflectionUtil.HasForeignPatch(mMfgTick);
        foreignInspTick = ReflectionUtil.HasForeignPatch(mInspTick);
        foreignInitComps = ReflectionUtil.HasForeignPatch(mInitComps);
        foreignBioRateGetter = ReflectionUtil.HasForeignPatch(mBioRateGetter)
            || ReflectionUtil.HasForeignPatch(mAdultAgeMult)
            || ReflectionUtil.HasForeignPatch(mChildAgeMult)
            || ReflectionUtil.HasForeignPatch(mGeneBioFactor);
        ResetSessionCaches();
    }

    private static void ResetSessionCaches()
    {
        AgeCaches.Clear();
        CompStatOffsetOverrides.Clear();
        DefHasRelicCache.Clear();
        currentTerrorPolicy = null;
    }

    // --- Sub-patch A: Pawn_AgeTracker.AgeTickInterval ---

    private static bool AgeTickIntervalPrefix(Pawn_AgeTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnDeepTick))
        {
            return true;
        }

        try
        {
            if (ageLifeStageChangeRef!(__instance))
            {
                agePostResolveFn!(__instance);
            }

            Pawn? pawn = agePawnRef!(__instance);
            if (pawn == null || pawn.RaceProps == null)
            {
                return true;
            }
            AgeCache cache = AgeCaches.GetOrCreateValue(__instance);
            ref long bioTicks = ref ageBioTicksRef!(__instance);

            int oldYears;
            long nextBirthdayTicks;
            if (cache.Initialized && bioTicks == cache.LastBioTicks && cache.CachedBioYears >= 0)
            {
                oldYears = cache.CachedBioYears;
                nextBirthdayTicks = cache.NextBirthdayBioTicks;
            }
            else
            {
                oldYears = (int)(bioTicks / BioTicksPerYear);
                nextBirthdayTicks = (oldYears + 1L) * BioTicksPerYear;
                cache.CachedBioYears = oldYears;
                cache.NextBirthdayBioTicks = nextBirthdayTicks;
                cache.RateCached = false;
                cache.Initialized = true;
            }

            IThingHolder? holder = pawn.ParentHolder;
            Difficulty? diff = Find.Storyteller?.difficulty;
            float bioRate;

            if (foreignBioRateGetter)
            {
                int ticksNow = Find.TickManager.TicksGame;
                if (cache.ForeignRateTick >= 0
                    && (uint)(ticksNow - cache.ForeignRateTick) < 15u
                    && ReferenceEquals(holder, cache.LastParentHolder))
                {
                    bioRate = cache.CachedRate;
                }
                else
                {
                    bioRate = __instance.BiologicalTicksPerTick;
                    cache.CachedRate = bioRate;
                    cache.ForeignRateTick = ticksNow;
                    cache.LastParentHolder = holder;
                }
            }
            else if (!pawn.RaceProps.Humanlike)
            {
                bioRate = 1f;
            }
            else if (ModsConfig.BiotechActive && holder is Building_GrowthVat)
            {
                bioRate = 1f;
            }
            else
            {
                Pawn_GeneTracker? genes = pawn.genes;
                bool genesCanAffect = genes != null && (!ModsConfig.BiotechActive || geneAffectAgeRef == null || geneAffectAgeRef(genes) != false);
                bool isChildSide = bioTicks <= MinRampBioTicks;
                bool outsideRamp = isChildSide || bioTicks >= MaxRampBioTicks;

                if (cache.RateCached
                    && outsideRamp
                    && !genesCanAffect
                    && cache.LastWasChildSide == isChildSide
                    && diff != null
                    && ReferenceEquals(diff, cache.LastDifficulty)
                    && ReferenceEquals(holder, cache.LastParentHolder)
                    && cache.LastAdultRate == diff.adultAgingRate
                    && cache.LastChildRate == diff.childAgingRate)
                {
                    bioRate = cache.CachedRate;
                }
                else
                {
                    bioRate = __instance.BiologicalTicksPerTick;
                    if (outsideRamp && !genesCanAffect && diff != null)
                    {
                        cache.LastDifficulty = diff;
                        cache.LastAdultRate = diff.adultAgingRate;
                        cache.LastChildRate = diff.childAgingRate;
                        cache.LastParentHolder = holder;
                        cache.LastWasChildSide = isChildSide;
                        cache.CachedRate = bioRate;
                        cache.RateCached = true;
                    }
                    else
                    {
                        cache.RateCached = false;
                    }
                }
            }

            ref float prog = ref ageProgressRef!(__instance);
            prog += bioRate * delta;
            int whole = Mathf.FloorToInt(prog);
            if (whole > 0)
            {
                prog -= whole;
                bioTicks += whole;
            }
            cache.LastBioTicks = bioTicks;

            if (ageLockedStageRef!(__instance) >= 0 || (pawn.IsMutant && pawn.mutant?.Def?.disableAging == true))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
                return false;
            }

            if (Find.TickManager != null && Find.TickManager.TicksGame >= ageNextGrowthTickRef!(__instance))
            {
                ageCalcGrowthFn!(__instance, 240);
            }

            if (ModsConfig.IdeologyActive
                && !ageReversalInitRef!(__instance)
                && pawn.Faction == Faction.OfPlayer
                && pawn.MapHeld != null
                && pawn.IsHashIntervalTick(60000, delta))
            {
                ageCheckReversalFn!(__instance);
            }

            if (bioTicks >= 0 && bioTicks < nextBirthdayTicks)
            {
                // No birthday crossed; avoid 64-bit division entirely.
            }
            else
            {
                int newYears = (int)(bioTicks / BioTicksPerYear);
                cache.CachedBioYears = newYears;
                cache.NextBirthdayBioTicks = (newYears + 1L) * BioTicksPerYear;
                if (oldYears < newYears)
                {
                    ageBirthdayFn!(__instance, newYears);
                }
            }

            if (ageReversalInitRef!(__instance)
                && pawn.MapHeld is { } heldMap
                && pawn.IsHashIntervalTick(2500, delta))
            {
                ThoughtDef? ageRevThought = ThoughtDefOf.AgeReversalDemanded;
                ExpectationDef? curExp = ExpectationsUtility.CurrentExpectationFor(heldMap);
                if (ageRevThought?.minExpectation != null && curExp != null && curExp.order < ageRevThought.minExpectation.order)
                {
                    ageReversalAtRef!(__instance) += 2500L;
                }
            }

            if (pawn.IsFreeColonist)
            {
                int lsIdx = ageCachedStageRef!(__instance);
                List<LifeStageAge>? stages = pawn.RaceProps.lifeStageAges;
                LifeStageDef? cachedStageDef = (stages != null && lsIdx >= 0 && lsIdx < stages.Count) ? stages[lsIdx]?.def : null;
                bool skipLesson = cachedStageDef != null
                    && cachedStageDef.developmentalStage != DevelopmentalStage.Baby
                    && cachedStageDef.developmentalStage != DevelopmentalStage.Child;

                if (!skipLesson && pawn.IsHashIntervalTick(1000, delta))
                {
                    LifeStageDef? curStage = __instance.CurLifeStage;
                    if (curStage != null)
                    {
                        DevelopmentalStage devStage = curStage.developmentalStage;
                        if (devStage == DevelopmentalStage.Baby)
                        {
                            LessonAutoActivator.TeachOpportunity(ConceptDefOf.Babies, OpportunityType.Important);
                        }
                        else if (devStage == DevelopmentalStage.Child)
                        {
                            LessonAutoActivator.TeachOpportunity(ConceptDefOf.Children, OpportunityType.Important);
                        }
                    }
                }
            }

            CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnDeepTick, ex);
            return true;
        }
    }

    // --- Sub-patch B: Pawn_MindState.MindStateTickInterval ---

    private static bool MindStateTickIntervalPrefix(Pawn_MindState __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnDeepTick))
        {
            return true;
        }

        try
        {
            Pawn? pawn = __instance.pawn;
            if (pawn == null)
            {
                return true;
            }
            if (__instance.wantsToTradeWithColony)
            {
                TradeUtility.CheckInteractWithTradersTeachOpportunity(pawn);
            }
            if (__instance.meleeThreat != null && !__instance.MeleeThreatStillThreat)
            {
                __instance.meleeThreat = null;
            }

            MentalStateHandler? msh = __instance.mentalStateHandler;
            if (msh != null && (foreignMshTick || mshCurStateRef!(msh) != null))
            {
                msh.MentalStateHandlerTickInterval(delta);
            }

            MentalBreaker? mb = __instance.mentalBreaker;
            if (mb != null)
            {
                if (foreignMbTick)
                {
                    mb.MentalBreakerTickInterval(delta);
                }
                else if (pawn.IsHashIntervalTick(150, delta))
                {
                    mb.MentalBreakerTickInterval(delta);
                }
                else
                {
                    ref int mbCooldown = ref mbCooldownRef!(mb);
                    if (mbCooldown > 0 && pawn.Awake())
                    {
                        mbCooldown -= delta;
                    }
                }
            }

            MentalFitGenerator? mfg = __instance.mentalFitGenerator;
            if (mfg != null)
            {
                if (foreignMfgTick)
                {
                    mfg.TickInterval(delta);
                }
                else
                {
                    ref int fitCooldown = ref mfgCooldownRef!(mfg);
                    if (fitCooldown > 0)
                    {
                        if (pawn.Awake())
                        {
                            fitCooldown -= delta;
                        }
                    }
                    else if (DefDatabase<MentalFitDef>.DefCount > 0 && pawn.IsHashIntervalTick(150, delta))
                    {
                        mfg.TickInterval(delta);
                    }
                }
            }

            InspirationHandler? insp = __instance.inspirationHandler;
            if (insp != null && (foreignInspTick || inspCurStateRef!(insp) != null || pawn.IsHashIntervalTick(100, delta)))
            {
                insp.InspirationHandlerTickInterval(delta);
            }

            if (__instance.applyBedThoughtsTick != 0 && !pawn.GetPosture().Laying())
            {
                __instance.applyBedThoughtsTick = 0;
            }

            if (pawn.IsHashIntervalTick(100, delta))
            {
                if (pawn.Spawned)
                {
                    int regionsToScan = __instance.anyCloseHostilesRecently ? 24 : 18;
                    __instance.anyCloseHostilesRecently = PawnUtility.EnemiesAreNearby(pawn, regionsToScan, passDoors: true);
                }
                else
                {
                    __instance.anyCloseHostilesRecently = false;
                }
            }

            if (__instance.WillJoinColonyIfRescued && __instance.AnythingPreventsJoiningColonyIfRescued)
            {
                __instance.WillJoinColonyIfRescued = false;
            }

            if (!mindWildManOutsideRef!(__instance)
                && pawn.Spawned
                && pawn.IsWildMan()
                && !__instance.WildManEverReachedOutside
                && pawn.GetDistrict() is { } district
                && district.TouchesMapEdge)
            {
                __instance.WildManEverReachedOutside = true;
            }

            if (pawn.Spawned
                && pawn.Map is { } map
                && pawn.RaceProps != null
                && pawn.RaceProps.IsFlesh
                && pawn.needs?.mood?.thoughts?.memories is { } mems
                && pawn.IsHashIntervalTick(120, delta))
            {
                IntVec3 pos = pawn.Position;
                TerrainDef? terrain = pos.GetTerrain(map);
                ThoughtDef? travThought = terrain?.traversedThought;
                if (travThought != null && (travThought != ThoughtDefOf.SoakingWet || GenTicks.TicksGame - __instance.lastSwamTick >= 7500))
                {
                    mems.TryGainMemoryFast(travThought);
                }

                WeatherDef? weather = map.weatherManager?.CurWeatherLerped;
                ThoughtDef? wThought = weather?.weatherThought;
                if (wThought != null
                    && wThought.stages != null
                    && wThought.stages.Count > 0
                    && (wThought != ThoughtDefOf.SoakingWet || GenTicks.TicksGame - __instance.lastSwamTick >= 7500))
                {
                    bool roofed = pos.Roofed(map);
                    bool singleStage = wThought.stages.Count == 1;
                    if (!roofed || !singleStage)
                    {
                        int stage = !(singleStage | roofed) ? 1 : 0;
                        mems.TryGainMemoryFast(wThought, stage);
                    }
                }

                if (pos.GasDensity(map, GasType.RotStink) > 0 && GasUtility.IsAffectedByExposure(pawn))
                {
                    __instance.lastRotStinkTick = Find.TickManager.TicksGame;
                }
            }

            if (__instance.droppedWeapon != null && !__instance.droppedWeapon.Spawned)
            {
                __instance.droppedWeapon = null;
            }

            int dayTick = GenLocalDate.DayTick(pawn);
            if (dayTick < __instance.lastDayInteractionTick)
            {
                __instance.interactionsToday = 0;
            }
            __instance.lastDayInteractionTick = dayTick;

            if (pawn.equipment?.Primary != null || (pawn.IsFighting() && pawn.CurJob?.def != JobDefOf.Wait_Combat))
            {
                __instance.lastCombatantTick = Find.TickManager.TicksGame;
            }

            if (__instance.enemyTarget is Pawn { mindState: not null } enemyPawn)
            {
                enemyPawn.mindState.lastCombatantTick = Find.TickManager.TicksGame;
            }

            CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnDeepTick, ex);
            return true;
        }
    }

    // --- Sub-patch C: PawnObserver.ObserveSurroundingThings ---

    private static TerrorPolicy GetTerrorPolicy()
    {
        TerrorPolicy? p = currentTerrorPolicy;
        if (p != null)
        {
            return p;
        }

        StatDef? terrorStat = ModsConfig.IdeologyActive ? StatDefOf.TerrorSource : null;
        if (terrorStat == null)
        {
            p = new TerrorPolicy { NeverHasTerror = true };
            currentTerrorPolicy = p;
            return p;
        }

        bool allMay = terrorStat.defaultBaseValue > 0f || terrorStat.workerClass != typeof(StatWorker);
        bool anyQual = false;
        HashSet<ThingDef>? qualDefs = null;

        List<StatPart>? parts = terrorStat.parts;
        if (parts != null)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                StatPart part = parts[i];
                if (part is StatPart_Quality_Offset qo)
                {
                    List<ThingDef>? defs = spQoDefsRef != null ? spQoDefsRef(qo) : qo.thingDefs;
                    if (defs == null || defs.Count == 0)
                    {
                        anyQual = true;
                    }
                    else
                    {
                        qualDefs ??= new HashSet<ThingDef>();
                        for (int j = 0; j < defs.Count; j++)
                        {
                            qualDefs.Add(defs[j]);
                        }
                    }
                }
                else if (part is not StatPart_Quality && part is not StatPart_Outdoors)
                {
                    allMay = true;
                }
            }
        }

        p = new TerrorPolicy
        {
            TerrorStat = terrorStat,
            NeverHasTerror = false,
            AllMayHaveTerror = allMay,
            AnyQualityDefMayHaveTerror = anyQual,
            QualityOffsetDefs = qualDefs
        };
        currentTerrorPolicy = p;
        return p;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompOverridesGetStatOffset(Type t)
    {
        return CompStatOffsetOverrides.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(ThingComp.GetStatOffset), new[] { typeof(StatDef) });
            return m != null && (m.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool DefMayHaveTerror(TerrorPolicy policy, ThingDef def)
    {
        if (policy.AllMayHaveTerror)
        {
            return true;
        }

        return policy.DefMayHaveTerror.GetOrAdd(def, d =>
        {
            StatDef stat = policy.TerrorStat!;
            if (d.statBases.StatListContains(stat))
            {
                return true;
            }
            if (policy.QualityOffsetDefs != null && policy.QualityOffsetDefs.Contains(d))
            {
                return true;
            }
            if (policy.AnyQualityDefMayHaveTerror && d.HasComp(typeof(CompQuality)))
            {
                return true;
            }
            List<CompProperties>? comps = d.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    Type? ct = comps[i]?.compClass;
                    if (ct == null || CompOverridesGetStatOffset(ct))
                    {
                        return true;
                    }
                }
            }
            return false;
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ThingMayHaveTerror(TerrorPolicy policy, Thing thing)
    {
        if (thing?.def == null)
        {
            return false;
        }
        if (DefMayHaveTerror(policy, thing.def))
        {
            return true;
        }
        ThingDef? stuff = thing.Stuff;
        if (stuff == null)
        {
            return false;
        }
        return policy.StuffMayHaveTerror.GetOrAdd(stuff, s =>
        {
            StuffProperties? sp = s.stuffProps;
            if (sp == null)
            {
                return false;
            }
            StatDef stat = policy.TerrorStat!;
            if (sp.statOffsets.StatListContains(stat))
            {
                return true;
            }
            List<StatModifierQuality>? offQual = sp.statOffsetsQuality;
            if (offQual != null)
            {
                for (int i = 0; i < offQual.Count; i++)
                {
                    if (offQual[i]?.stat == stat)
                    {
                        return true;
                    }
                }
            }
            return false;
        });
    }

    private static bool ObserveSurroundingThingsPrefix(PawnObserver __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnDeepTick))
        {
            return true;
        }

        try
        {
            Pawn? pawn = obsPawnRef!(__instance);
            List<Thought_MemoryObservationTerror>? terrorThoughts = obsTerrorListRef!(__instance);
            if (pawn == null || terrorThoughts == null)
            {
                return true;
            }

            MemoryThoughtHandler? memHandler = pawn.needs?.mood?.thoughts?.memories;
            if (memHandler?.Memories is { } memories)
            {
                for (int i = memories.Count - 1; i >= 0; i--)
                {
                    if (memories[i] is Thought_MemoryObservationTerror terrorMem)
                    {
                        memHandler.RemoveMemory(terrorMem);
                    }
                }
            }

            terrorThoughts.Clear();

            if (PawnUtility.IsBiologicallyOrArtificiallyBlind(pawn) || !pawn.Awake() || memHandler == null || !pawn.Spawned || pawn.Map == null)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
                return false;
            }

            IntVec3 pawnPos = pawn.Position;
            Map map = pawn.Map;
            bool checkTerror = ModsConfig.IdeologyActive;
            TerrorPolicy? terrorPolicy = checkTerror ? GetTerrorPolicy() : null;
            if (terrorPolicy != null && terrorPolicy.NeverHasTerror)
            {
                checkTerror = false;
            }

            RegionTraverser.BreadthFirstTraverse(
                pawnPos,
                map,
                (Region _, Region to) => pawnPos.InHorDistOf(to.extentsClose.ClosestCellTo(pawnPos), 5f),
                (Region reg) =>
                {
                    ListerThings? lister = reg.ListerThings;
                    if (lister == null)
                    {
                        return false;
                    }

                    List<Thing>? corpses = lister.ThingsInGroup(ThingRequestGroup.Corpse);
                    if (corpses != null)
                    {
                        for (int i = 0; i < corpses.Count; i++)
                        {
                            Thing item = corpses[i];
                            if (item != null
                                && item.Position.InHorDistOf(pawnPos, 5f)
                                && GenSight.LineOfSight(item.Position, pawnPos, map, skipFirstCell: true))
                            {
                                ObserveCandidate(item, pawn, memHandler, terrorThoughts, checkTerror, terrorPolicy);
                            }
                        }
                    }

                    List<Thing>? pawns = lister.ThingsInGroup(ThingRequestGroup.Pawn);
                    if (pawns != null)
                    {
                        for (int i = 0; i < pawns.Count; i++)
                        {
                            Thing item = pawns[i];
                            if (item != null
                                && (item is IObservedThoughtGiver || (checkTerror && ThingMayHaveTerror(terrorPolicy!, item)))
                                && item.Position.InHorDistOf(pawnPos, 5f)
                                && GenSight.LineOfSight(item.Position, pawnPos, map, skipFirstCell: true))
                            {
                                ObserveCandidate(item, pawn, memHandler, terrorThoughts, checkTerror, terrorPolicy);
                            }
                        }
                    }

                    List<Thing>? buildings = lister.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
                    if (buildings != null)
                    {
                        for (int i = 0; i < buildings.Count; i++)
                        {
                            Thing item = buildings[i];
                            if (item != null
                                && (item is IObservedThoughtGiver || (checkTerror && ThingMayHaveTerror(terrorPolicy!, item)))
                                && item.Position.InHorDistOf(pawnPos, 5f)
                                && GenSight.LineOfSight(item.Position, pawnPos, map, skipFirstCell: true))
                            {
                                ObserveCandidate(item, pawn, memHandler, terrorThoughts, checkTerror, terrorPolicy);
                            }
                        }
                    }

                    return false;
                });

            int terrorCount = terrorThoughts.Count;
            if (terrorCount > 0)
            {
                if (terrorCount <= 3)
                {
                    // Emit in descending intensity order (matching OrderByDescending) without allocating.
                    int best0 = -1, best1 = -1, best2 = -1;
                    for (int i = 0; i < terrorCount; i++)
                    {
                        int intensity = terrorThoughts[i].intensity;
                        if (best0 < 0 || intensity > terrorThoughts[best0].intensity)
                        {
                            best2 = best1;
                            best1 = best0;
                            best0 = i;
                        }
                        else if (best1 < 0 || intensity > terrorThoughts[best1].intensity)
                        {
                            best2 = best1;
                            best1 = i;
                        }
                        else if (best2 < 0 || intensity > terrorThoughts[best2].intensity)
                        {
                            best2 = i;
                        }
                    }
                    memHandler.TryGainMemory(terrorThoughts[best0]);
                    if (best1 >= 0) memHandler.TryGainMemory(terrorThoughts[best1]);
                    if (best2 >= 0) memHandler.TryGainMemory(terrorThoughts[best2]);
                }
                else
                {
                    int idx0 = -1, idx1 = -1, idx2 = -1;
                    int val0 = int.MinValue, val1 = int.MinValue, val2 = int.MinValue;
                    for (int i = 0; i < terrorCount; i++)
                    {
                        int v = terrorThoughts[i].intensity;
                        if (v > val0)
                        {
                            idx2 = idx1; val2 = val1;
                            idx1 = idx0; val1 = val0;
                            idx0 = i; val0 = v;
                        }
                        else if (v > val1)
                        {
                            idx2 = idx1; val2 = val1;
                            idx1 = i; val1 = v;
                        }
                        else if (v > val2)
                        {
                            idx2 = i; val2 = v;
                        }
                    }
                    if (idx0 >= 0) memHandler.TryGainMemory(terrorThoughts[idx0]);
                    if (idx1 >= 0) memHandler.TryGainMemory(terrorThoughts[idx1]);
                    if (idx2 >= 0) memHandler.TryGainMemory(terrorThoughts[idx2]);
                }
                terrorThoughts.Clear();
            }

            CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnDeepTick, ex);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ObserveCandidate(
        Thing thing,
        Pawn pawn,
        MemoryThoughtHandler memHandler,
        List<Thought_MemoryObservationTerror> terrorThoughts,
        bool checkTerror,
        TerrorPolicy? policy)
    {
        if (checkTerror && ThingMayHaveTerror(policy!, thing) && TerrorUtility.TryCreateTerrorThought(thing, out Thought_MemoryObservationTerror terror))
        {
            terrorThoughts.Add(terror);
        }

        if (thing is IObservedThoughtGiver giver)
        {
            Thought_Memory? thought = giver.GiveObservedThought(pawn);
            if (thought != null)
            {
                memHandler.TryGainMemory(thought);
            }

            HistoryEventDef? hist = giver.GiveObservedHistoryEvent(pawn);
            if (hist != null)
            {
                Find.HistoryEventsManager.RecordEvent(new HistoryEvent(hist, pawn.Named(HistoryEventArgsNames.Doer), thing.Named(HistoryEventArgsNames.Subject)));
            }
        }
    }

    // --- Sub-patch D: IdeoUtility.GetStyleDominance ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DefMayHaveRelicContainer(ThingDef def)
    {
        if (foreignInitComps)
        {
            return true;
        }
        return DefHasRelicCache.GetOrAdd(def, static d =>
        {
            List<CompProperties>? comps = d.comps;
            if (comps == null)
            {
                return false;
            }
            for (int i = 0; i < comps.Count; i++)
            {
                Type? ct = comps[i]?.compClass;
                if (ct == null || typeof(CompRelicContainer).IsAssignableFrom(ct))
                {
                    return true;
                }
            }
            return false;
        });
    }

    private static bool GetStyleDominancePrefix(Thing? t, Ideo? ideo, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnDeepTick) || t == null || t.def == null || ideo == null)
        {
            return true;
        }

        try
        {
            ThingDef def = t.def;
            if (t is ThingWithComps && DefMayHaveRelicContainer(def))
            {
                CompRelicContainer? relic = t.TryGetComp<CompRelicContainer>();
                if (relic != null && relic.Full)
                {
                    CompStyleable? compStyleable = (relic.ContainedThing as ThingWithComps)?.compStyleable;
                    Ideo? relicIdeo = compStyleable?.SourcePrecept?.ideo;
                    if (relicIdeo != null)
                    {
                        float val = t.GetStatValue(StatDefOf.StyleDominance);
                        __result = relicIdeo == ideo ? val : -val;
                        CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                        return false;
                    }
                }
            }

            ThingStyleDef? styleDef = t.GetStyleDef();
            if (styleDef != null)
            {
                float val = t.GetStatValue(StatDefOf.StyleDominance);
                __result = ideo.GetStyleFor(def) == styleDef ? val : -val;
                CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                return false;
            }

            if (!def.canGenerateDefaultDesignator)
            {
                float val = t.GetStatValue(StatDefOf.StyleDominance);
                bool matches = (ideo.cachedPossibleBuildables != null && ideo.cachedPossibleBuildables.Contains(def))
                    || (t.StyleSourcePrecept != null && ideo.PreceptsListForReading != null && ideo.PreceptsListForReading.Contains(t.StyleSourcePrecept));
                __result = matches ? val : -val;
                CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                return false;
            }

            __result = 0f;
            CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnDeepTick, ex);
            return true;
        }
    }

    // --- Sub-patch E: JobDriver.DriverTick & DriverTickInterval ---

    private static bool CheckEndConditionsInline(JobDriver driver, Pawn pawn, Job job, int toilIdx, Toil? curToil)
    {
        try
        {
            List<Func<JobCondition>>? globals = driver.globalFailConditions;
            if (globals != null)
            {
                int count = globals.Count;
                for (int i = 0; i < count; i++)
                {
                    Func<JobCondition>? fn = globals[i];
                    if (fn == null) continue;
                    JobCondition cond = fn();
                    if (cond != JobCondition.Ongoing)
                    {
                        if (pawn.jobs != null && pawn.jobs.debugLog)
                        {
                            pawn.jobs.DebugLogEvent(driver.GetType().Name + " ends current job " + job.ToStringSafe() + " because of globalFailConditions[" + i + "]");
                        }
                        driver.EndJobWith(cond);
                        return true;
                    }
                }
            }

            if (curToil != null && curToil.endConditions != null)
            {
                List<Func<JobCondition>> endConds = curToil.endConditions;
                int count = endConds.Count;
                for (int j = 0; j < count; j++)
                {
                    Func<JobCondition>? fn = endConds[j];
                    if (fn == null) continue;
                    JobCondition cond = fn();
                    if (cond != JobCondition.Ongoing)
                    {
                        if (pawn.jobs != null && pawn.jobs.debugLog)
                        {
                            pawn.jobs.DebugLogEvent($"{driver.GetType().Name} ends current job {job.ToStringSafe()} because of toil {curToil.ToStringSafe()} at toils[{toilIdx}].endConditions[{j}]");
                        }
                        driver.EndJobWith(cond);
                        return true;
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            JobUtility.TryStartErrorRecoverJob(pawn, "Exception in CheckCurrentToilEndOrFail for pawn " + pawn.ToStringSafe(), ex, driver);
            return true;
        }
    }

    private static bool DriverTickPrefix(JobDriver __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnDeepTick))
        {
            return true;
        }

        Pawn pawn = __instance.pawn;
        if (pawn == null)
        {
            return true;
        }
        try
        {
            __instance.ticksLeftThisToil--;
            __instance.debugTicksSpentThisToil++;

            Job? job = __instance.job;
            int idx = jdCurToilIndexRef!(__instance);
            List<Toil>? toils = jdToilsRef!(__instance);
            Toil? curToil = null;

            if (idx >= 0 && job != null && toils != null && pawn.CurJob == job)
            {
                if (idx >= toils.Count)
                {
                    Log.Error(pawn.ToString() + " with job " + pawn.CurJob?.ToString() + " tried to get CurToil with curToilIndex=" + idx + " but only has " + toils.Count + " toils.");
                }
                else
                {
                    curToil = toils[idx];
                }
            }

            if (curToil == null)
            {
                if (pawn.stances == null || !pawn.stances.FullBodyBusy || jdCanStartBusyFn!(__instance))
                {
                    __instance.ReadyForNextToil();
                }
                CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                return false;
            }

            if (CheckEndConditionsInline(__instance, pawn, job!, idx, curToil))
            {
                CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                return false;
            }

            switch (curToil.defaultCompleteMode)
            {
                case ToilCompleteMode.Instant:
                    __instance.ReadyForNextToil();
                    CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                    return false;
                case ToilCompleteMode.Delay:
                    if (__instance.ticksLeftThisToil <= 0)
                    {
                        __instance.ReadyForNextToil();
                        CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                        return false;
                    }
                    break;
                case ToilCompleteMode.FinishedBusy:
                    if (pawn.stances == null || !pawn.stances.FullBodyBusy)
                    {
                        __instance.ReadyForNextToil();
                        CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                        return false;
                    }
                    break;
            }

            if (jdWantNextToilRef!(__instance))
            {
                jdTryStartNextFn!(__instance);
                CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                return false;
            }

            Job? startingJob = pawn.CurJob;
            if (startingJob == null)
            {
                CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                return false;
            }
            int startingJobId = startingJob.loadID;

            List<Action>? preTick = curToil.preTickActions;
            if (preTick != null && preTick.Count > 0)
            {
                for (int i = 0; i < preTick.Count; i++)
                {
                    preTick[i]();
                    Job? nowJob = pawn.CurJob;
                    int nowIdx = jdCurToilIndexRef(__instance);
                    if (nowJob != startingJob
                        || nowJob.loadID != startingJobId
                        || nowIdx != idx
                        || __instance.job != nowJob
                        || jdWantNextToilRef(__instance))
                    {
                        CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                        return false;
                    }
                }
            }

            Action? tickAct = curToil.tickAction;
            if (tickAct != null)
            {
                tickAct();
                Job? nowJob = pawn.CurJob;
                if (nowJob != startingJob || nowJob.loadID != startingJobId)
                {
                    CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
                    return false;
                }
            }

            job!.mote?.Maintain();
            CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
            return false;
        }
        catch (Exception ex)
        {
            JobUtility.TryStartErrorRecoverJob(pawn, "Exception in JobDriver fixed tick for pawn " + pawn.ToStringSafe(), ex, __instance);
            return false;
        }
    }

    private static bool DriverTickIntervalPrefix(JobDriver __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnDeepTick))
        {
            return true;
        }

        try
        {
            if (jdWantNextToilRef!(__instance))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
                return false;
            }

            Job? job = __instance.job;
            Pawn? pawn = __instance.pawn;
            int idx = jdCurToilIndexRef!(__instance);
            List<Toil>? toils = jdToilsRef!(__instance);
            if (pawn == null || toils == null || idx < 0 || job == null || pawn.CurJob != job || idx >= toils.Count)
            {
                return true;
            }

            Toil? curToil = toils[idx];
            if (curToil == null)
            {
                return true;
            }
            if ((curToil.preTickIntervalActions == null || curToil.preTickIntervalActions.Count == 0)
                && curToil.tickIntervalAction == null)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnDeepTick);
                return false;
            }

            CompatManager.RecordHit(FeatureId.FastPawnDeepTick);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnDeepTick, ex);
            return true;
        }
    }
}
