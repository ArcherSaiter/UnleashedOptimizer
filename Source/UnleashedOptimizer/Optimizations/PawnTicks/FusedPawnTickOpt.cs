using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using UnleashedOptimizer.Core;
using UnleashedOptimizer.Optimizations.Lookups;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

/// <summary>
/// Collapses ~15 per-tick Harmony dispatches, ConditionalWeakTable lookups, ProfilerBlock scopes,
/// FogGrid/BloodRain checks, and trivial sub-tracker calls inside Pawn.Tick() into a single
/// flat-indexed O(1) PawnTickPrefix while automatically delegating any foreign-patched inner method.
/// </summary>
internal static class FusedPawnTickOpt
{
    private const int TableSize = 8192;
    private const int TableMask = TableSize - 1;

    private sealed class PawnTickState
    {
        public Pawn Pawn = null!;

        public List<ThingComp>? CompList;
        public int CompVer = -1;
        public int CompCount = -1;
        public int CompEpoch = -1;
        public ThingComp[] ActiveComps = Array.Empty<ThingComp>();

        public List<Hediff>? HediffList;
        public int HediffVer = -1;
        public int HediffCount = -1;
        public int HediffEpoch = -1;
        public int HealthDirtyGen;
        public int HealthLastSweepGen = -1;
        public Hediff[] ActiveHediffs = Array.Empty<Hediff>();
        public Hediff[] DynRemoveHediffs = Array.Empty<Hediff>();
        public Hediff[] PassiveHediffs = Array.Empty<Hediff>();

        public List<Gene>? XenoList;
        public List<Gene>? EndoList;
        public int XenoVer = -1;
        public int XenoCount = -1;
        public int EndoVer = -1;
        public int EndoCount = -1;
        public int GeneEpoch = -1;
        public Gene[] ActiveGenes = Array.Empty<Gene>();
    }

    private sealed class MapBloodRainSnap
    {
        public int Tick = -1;
        public bool Active;
    }

    private sealed class EquippableHolder
    {
        public List<ThingComp>? CompsList;
        public int CompsVersion = -1;
        public CompEquippable? Comp;
    }

    private static readonly PawnTickState?[] DirectTable = new PawnTickState?[TableSize];
    private static readonly ConditionalWeakTable<Pawn, PawnTickState> OverflowStates = new();
    private static readonly ConditionalWeakTable<HediffSet, PawnTickState> StatesByHediffSet = new();
    private static readonly ConditionalWeakTable<Map, MapBloodRainSnap> BloodRainCache = new();
    private static readonly ConditionalWeakTable<ThingWithComps, EquippableHolder> EquippableCache = new();

    private static readonly ConcurrentDictionary<Type, bool> CompOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, byte> HediffFlagsCache = new();
    private static readonly ConcurrentDictionary<Type, byte> HediffCompFlagsCache = new();
    private static readonly ConcurrentDictionary<Type, bool> GeneOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> AbilityOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> AbilityCompOverridesTickCache = new();

    private static Action<ThingWithComps>? callBaseTwcTick;
    private static HashSet<Hediff>? vanillaRemovedHediffs;

    // Field refs
    private static AccessTools.FieldRef<ThingWithComps, List<ThingComp>?>? twcCompsRef;
    private static AccessTools.FieldRef<List<ThingComp>, int>? compListVerRef;
    private static AccessTools.FieldRef<List<Hediff>, int>? hediffListVerRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoRef;
    private static AccessTools.FieldRef<List<Gene>, int>? geneListVerRef;

    private static AccessTools.FieldRef<Pawn_PathFollower, bool>? patherMovingRef;
    private static AccessTools.FieldRef<Pawn_PathFollower, bool>? patherCachedCollideRef;
    private static AccessTools.FieldRef<Pawn_PathFollower, Pawn?>? patherLastBlockerRef;

    private static AccessTools.FieldRef<Pawn_RopeTracker, LocalTargetInfo>? ropedToRef;
    private static AccessTools.FieldRef<Pawn_RopeTracker, List<Pawn>>? ropeesRef;

    private static AccessTools.FieldRef<Pawn_FlightTracker, int>? flightCooldownRef;
    private static AccessTools.FieldRef<Pawn_FlightTracker, AnimationDef?>? flightPlayingRef;
    private static Func<Pawn_FlightTracker, int>? getFlightStateInt;

    private static AccessTools.FieldRef<StunHandler, int>? stunTicksLeftRef;
    private static AccessTools.FieldRef<StunHandler, Effecter?>? empEffecterRef;
    private static AccessTools.FieldRef<StunHandler, Dictionary<DamageDef, int>>? adaptationDictRef;
    private static AccessTools.FieldRef<StunHandler, bool>? disableRotationRef;
    private static AccessTools.FieldRef<StaggerHandler, int>? staggerTicksLeftRef;
    private static AccessTools.FieldRef<StaggerHandler, int>? staggerEffectTicksLeftRef;
    private static AccessTools.FieldRef<StaggerHandler, Effecter?>? staggerEffecterRef;

    private static AccessTools.FieldRef<Pawn_JobTracker, int>? jobsGivenRef;
    private static AccessTools.FieldRef<Pawn_JobTracker, string>? jobsGivenTextRef;
    private static AccessTools.FieldRef<JobDriver, List<Toil>>? jdToilsRef;
    private static AccessTools.FieldRef<JobDriver, int>? jdCurToilIndexRef;
    private static AccessTools.FieldRef<JobDriver, bool>? jdWantNextToilRef;

    private static AccessTools.FieldRef<Pawn_InventoryTracker, bool>? invUnloadRef;
    private static AccessTools.FieldRef<VerbTracker, List<Verb>?>? trackerVerbsRef;
    private static AccessTools.FieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? verbEffectersRef;

    private static AccessTools.FieldRef<Ability, VerbTracker?>? abilVerbTrackerRef;
    private static AccessTools.FieldRef<Ability, bool>? abilInCooldownRef;
    private static AccessTools.FieldRef<Ability, int>? abilCooldownEndRef;
    private static AccessTools.FieldRef<Ability, bool>? abilWasCastingRef;
    private static AccessTools.FieldRef<Ability, Effecter?>? abilWarmupEffecterRef;
    private static AccessTools.FieldRef<Ability, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? abilEffectersRef;

    private static AccessTools.FieldRef<Pawn, Sustainer?>? sustainerAmbientRef;
    private static AccessTools.FieldRef<Pawn, Sustainer?>? sustainerMovingRef;
    private static Func<PawnRenderer, IList?>? getEffecterPairsFn;

    // Inner method foreign patch tracking (exact: ignore only unleashed.optimizer & profilers; NEVER ignore WPP so WPP sub-patches are respected!)
    private static MethodInfo? mTwcTick;
    private static MethodInfo? mCompTick;
    private static MethodInfo? mPawnSuspended;
    private static MethodInfo? mIsWorldPawn;
    private static MethodInfo? mWorldPawnsGetSituation;
    private static MethodInfo? mQuestReserved;
    private static MethodInfo? mPatherTick;
    private static MethodInfo? mShouldCollide;
    private static MethodInfo? mAnyBlocking;
    private static MethodInfo? mVerbsTick;
    private static MethodInfo? mVerbTick;
    private static MethodInfo? mNativeVerbsTick;
    private static MethodInfo? mRopingTick;
    private static MethodInfo? mFlightTick;
    private static MethodInfo? mFlightCheckAnim;
    private static MethodInfo? mStanceTick;
    private static MethodInfo? mStunTick;
    private static MethodInfo? mStaggerTick;
    private static MethodInfo? mStanceBaseTick;
    private static MethodInfo? mStanceBusy;
    private static MethodInfo? mJobTrackerTick;
    private static MethodInfo? mDriverTick;
    private static MethodInfo? mCheckEndOrFail;
    private static MethodInfo? mHealthTick;
    private static MethodInfo? mHediffTick;
    private static MethodInfo? mHediffPostTick;
    private static MethodInfo? mHwcPostTick;
    private static MethodInfo? mHediffCompPostTick;
    private static MethodInfo? mHediffShouldRemove;
    private static MethodInfo? mHwcShouldRemove;
    private static MethodInfo? mHediffCompShouldRemove;
    private static MethodInfo? mIsHidden;
    private static MethodInfo? mEquipTick;
    private static MethodInfo? mAbilitiesTick;
    private static MethodInfo? mAbilityTick;
    private static MethodInfo? mAbilityCompTick;
    private static MethodInfo? mInvTick;
    private static MethodInfo? mGeneTrackerTick;
    private static MethodInfo? mGeneTick;
    private static MethodInfo? mMutantTick;
    private static MethodInfo? mBloodRainTick;
    private static MethodInfo? mEffectersTick;
    private static MethodInfo? mStatusEffTick;

    private static volatile bool foreignTwcTick;
    private static volatile bool foreignSuspended;
    private static volatile bool foreignIsWorldPawn;
    private static volatile bool foreignGetSituation;
    private static volatile bool foreignPatherTick;
    private static volatile bool foreignShouldCollide;
    private static volatile bool foreignVerbsTick;
    private static volatile bool foreignNativeVerbsTick;
    private static volatile bool foreignRopingTick;
    private static volatile bool foreignFlightTick;
    private static volatile bool foreignStanceTick;
    private static volatile bool foreignJobTick;
    private static volatile bool foreignHealthTick;
    private static volatile bool foreignHediffShouldRemove;
    private static volatile bool foreignIsHidden;
    private static volatile bool foreignEquipTick;
    private static volatile bool foreignAbilitiesTick;
    private static volatile bool foreignAbilityInner;
    private static volatile bool foreignInvTick;
    private static volatile bool foreignGeneTick;
    private static volatile bool foreignMutantTick;
    private static volatile bool foreignBloodRainTick;
    private static volatile bool foreignEffectersTick;

    private static int classEpoch = 1;

    [ThreadStatic]
    private static HashSet<Hediff>? tlRemovedHediffs;

    public static void Install(Harmony harmony)
    {
        HediffSetSnapshotCache.EnsureInitialized();
        IdleVanillaCompFilter.EnsureInitialized(harmony);

        MethodInfo mPawnTick = AccessTools.DeclaredMethod(typeof(Pawn), "Tick", Type.EmptyTypes)
            ?? throw new InvalidOperationException("Pawn.Tick not found.");
        mTwcTick = AccessTools.DeclaredMethod(typeof(ThingWithComps), "Tick", Type.EmptyTypes)
            ?? throw new InvalidOperationException("ThingWithComps.Tick not found.");

        // Non-virtual base.Tick() delegate for fallback when ThingWithComps.Tick or ThingComp.CompTick has a foreign patch.
        var dmBaseTwc = new DynamicMethod("UO_BaseTwcTick", typeof(void), new[] { typeof(ThingWithComps) }, typeof(ThingWithComps), skipVisibility: true);
        ILGenerator ilTwc = dmBaseTwc.GetILGenerator();
        ilTwc.Emit(OpCodes.Ldarg_0);
        ilTwc.Emit(OpCodes.Call, mTwcTick);
        ilTwc.Emit(OpCodes.Ret);
        callBaseTwcTick = (Action<ThingWithComps>)dmBaseTwc.CreateDelegate(typeof(Action<ThingWithComps>));

        twcCompsRef = ReflectionUtil.TryFieldRef<ThingWithComps, List<ThingComp>?>("comps")
            ?? throw new InvalidOperationException("ThingWithComps.comps not found.");
        compListVerRef = ReflectionUtil.TryListVersionRef<ThingComp>()
            ?? throw new InvalidOperationException("List<ThingComp>._version not found.");
        hediffListVerRef = ReflectionUtil.TryListVersionRef<Hediff>()
            ?? throw new InvalidOperationException("List<Hediff>._version not found.");
        vanillaRemovedHediffs = AccessTools.Field(typeof(Pawn_HealthTracker), "tmpRemovedHediffs")?.GetValue(null) as HashSet<Hediff>
            ?? throw new InvalidOperationException("Pawn_HealthTracker.tmpRemovedHediffs not found.");

        xenoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.xenogenes not found.");
        endoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.endogenes not found.");
        geneListVerRef = ReflectionUtil.TryListVersionRef<Gene>()
            ?? throw new InvalidOperationException("List<Gene>._version not found.");

        patherMovingRef = ReflectionUtil.TryFieldRef<Pawn_PathFollower, bool>("moving")
            ?? throw new InvalidOperationException("Pawn_PathFollower.moving not found.");
        patherCachedCollideRef = ReflectionUtil.TryFieldRef<Pawn_PathFollower, bool>("cachedWillCollideNextCell")
            ?? throw new InvalidOperationException("Pawn_PathFollower.cachedWillCollideNextCell not found.");
        patherLastBlockerRef = ReflectionUtil.TryFieldRef<Pawn_PathFollower, Pawn?>("lastBlocker")
            ?? throw new InvalidOperationException("Pawn_PathFollower.lastBlocker not found.");

        ropedToRef = ReflectionUtil.TryFieldRef<Pawn_RopeTracker, LocalTargetInfo>("ropedTo")
            ?? throw new InvalidOperationException("Pawn_RopeTracker.ropedTo not found.");
        ropeesRef = ReflectionUtil.TryFieldRef<Pawn_RopeTracker, List<Pawn>>("ropees")
            ?? throw new InvalidOperationException("Pawn_RopeTracker.ropees not found.");

        flightCooldownRef = ReflectionUtil.TryFieldRef<Pawn_FlightTracker, int>("flightCooldownTicks")
            ?? throw new InvalidOperationException("Pawn_FlightTracker.flightCooldownTicks not found.");
        flightPlayingRef = ReflectionUtil.TryFieldRef<Pawn_FlightTracker, AnimationDef?>("playing")
            ?? throw new InvalidOperationException("Pawn_FlightTracker.playing not found.");
        FieldInfo fFlightState = AccessTools.Field(typeof(Pawn_FlightTracker), "flightState")
            ?? throw new InvalidOperationException("Pawn_FlightTracker.flightState not found.");
        var dmFlight = new DynamicMethod("UO_FusedFlightState", typeof(int), new[] { typeof(Pawn_FlightTracker) }, typeof(Pawn_FlightTracker), skipVisibility: true);
        ILGenerator ilFl = dmFlight.GetILGenerator();
        ilFl.Emit(OpCodes.Ldarg_0);
        ilFl.Emit(OpCodes.Ldfld, fFlightState);
        ilFl.Emit(OpCodes.Ret);
        getFlightStateInt = (Func<Pawn_FlightTracker, int>)dmFlight.CreateDelegate(typeof(Func<Pawn_FlightTracker, int>));

        stunTicksLeftRef = ReflectionUtil.TryFieldRef<StunHandler, int>("stunTicksLeft")
            ?? throw new InvalidOperationException("StunHandler.stunTicksLeft not found.");
        empEffecterRef = ReflectionUtil.TryFieldRef<StunHandler, Effecter?>("empEffecter")
            ?? throw new InvalidOperationException("StunHandler.empEffecter not found.");
        adaptationDictRef = ReflectionUtil.TryFieldRef<StunHandler, Dictionary<DamageDef, int>>("adaptationTicksLeft")
            ?? throw new InvalidOperationException("StunHandler.adaptationTicksLeft not found.");
        disableRotationRef = ReflectionUtil.TryFieldRef<StunHandler, bool>("disableRotation")
            ?? throw new InvalidOperationException("StunHandler.disableRotation not found.");
        staggerTicksLeftRef = ReflectionUtil.TryFieldRef<StaggerHandler, int>("staggerTicksLeft")
            ?? throw new InvalidOperationException("StaggerHandler.staggerTicksLeft not found.");
        staggerEffectTicksLeftRef = ReflectionUtil.TryFieldRef<StaggerHandler, int>("staggerEffectTicksLeft")
            ?? throw new InvalidOperationException("StaggerHandler.staggerEffectTicksLeft not found.");
        staggerEffecterRef = ReflectionUtil.TryFieldRef<StaggerHandler, Effecter?>("effecter")
            ?? throw new InvalidOperationException("StaggerHandler.effecter not found.");

        jobsGivenRef = ReflectionUtil.TryFieldRef<Pawn_JobTracker, int>("jobsGivenThisTick")
            ?? throw new InvalidOperationException("Pawn_JobTracker.jobsGivenThisTick not found.");
        jobsGivenTextRef = ReflectionUtil.TryFieldRef<Pawn_JobTracker, string>("jobsGivenThisTickTextual")
            ?? throw new InvalidOperationException("Pawn_JobTracker.jobsGivenThisTickTextual not found.");
        jdToilsRef = ReflectionUtil.TryFieldRef<JobDriver, List<Toil>>("toils")
            ?? throw new InvalidOperationException("JobDriver.toils not found.");
        jdCurToilIndexRef = ReflectionUtil.TryFieldRef<JobDriver, int>("curToilIndex")
            ?? throw new InvalidOperationException("JobDriver.curToilIndex not found.");
        jdWantNextToilRef = ReflectionUtil.TryFieldRef<JobDriver, bool>("wantBeginNextToil")
            ?? throw new InvalidOperationException("JobDriver.wantBeginNextToil not found.");

        invUnloadRef = ReflectionUtil.TryFieldRef<Pawn_InventoryTracker, bool>("unloadEverything")
            ?? throw new InvalidOperationException("Pawn_InventoryTracker.unloadEverything not found.");
        trackerVerbsRef = ReflectionUtil.TryFieldRef<VerbTracker, List<Verb>?>("verbs")
            ?? throw new InvalidOperationException("VerbTracker.verbs not found.");
        verbEffectersRef = ReflectionUtil.TryFieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters")
            ?? throw new InvalidOperationException("Verb.maintainedEffecters not found.");

        abilVerbTrackerRef = ReflectionUtil.TryFieldRef<Ability, VerbTracker?>("verbTracker")
            ?? throw new InvalidOperationException("Ability.verbTracker not found.");
        abilInCooldownRef = ReflectionUtil.TryFieldRef<Ability, bool>("inCooldown")
            ?? throw new InvalidOperationException("Ability.inCooldown not found.");
        abilCooldownEndRef = ReflectionUtil.TryFieldRef<Ability, int>("cooldownEndTick")
            ?? throw new InvalidOperationException("Ability.cooldownEndTick not found.");
        abilWasCastingRef = ReflectionUtil.TryFieldRef<Ability, bool>("wasCastingOnPrevTick")
            ?? throw new InvalidOperationException("Ability.wasCastingOnPrevTick not found.");
        abilWarmupEffecterRef = ReflectionUtil.TryFieldRef<Ability, Effecter?>("warmupEffecter")
            ?? throw new InvalidOperationException("Ability.warmupEffecter not found.");
        abilEffectersRef = ReflectionUtil.TryFieldRef<Ability, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters")
            ?? throw new InvalidOperationException("Ability.maintainedEffecters not found.");

        sustainerAmbientRef = ReflectionUtil.TryFieldRef<Pawn, Sustainer?>("sustainerAmbient")
            ?? throw new InvalidOperationException("Pawn.sustainerAmbient not found.");
        sustainerMovingRef = ReflectionUtil.TryFieldRef<Pawn, Sustainer?>("sustainerMoving")
            ?? throw new InvalidOperationException("Pawn.sustainerMoving not found.");

        FieldInfo fEffecters = AccessTools.Field(typeof(PawnRenderer), "effecters")
            ?? throw new InvalidOperationException("PawnRenderer.effecters not found.");
        Type? statusEffType = AccessTools.TypeByName("Verse.PawnStatusEffecters");
        FieldInfo fPairs = (statusEffType != null ? AccessTools.Field(statusEffType, "pairs") : null)
            ?? throw new InvalidOperationException("PawnStatusEffecters.pairs not found.");
        ParameterExpression pr = Expression.Parameter(typeof(PawnRenderer), "r");
        getEffecterPairsFn = Expression.Lambda<Func<PawnRenderer, IList?>>(
            Expression.Convert(Expression.Field(Expression.Field(pr, fEffecters), fPairs), typeof(IList)), pr).Compile();

        // Patch Pawn.Tick
        harmony.Patch(mPawnTick, prefix: new HarmonyMethod(typeof(FusedPawnTickOpt), nameof(PawnTickPrefix)) { priority = Priority.Low });
        CompatManager.RegisterGuard(
            FeatureId.FusedPawnTick,
            mPawnTick,
            GuardMode.StepAsideOnTranspilerOrLowerPrefix,
            allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        // Hediff dirty trackers so inlined ActiveHediffTick knows when passive sweep is due
        MethodInfo? mDirtyCache = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.DirtyCache));
        if (mDirtyCache != null) harmony.Patch(mDirtyCache, postfix: new HarmonyMethod(typeof(FusedPawnTickOpt), nameof(OnHediffSetDirty)));
        MethodInfo? mNotifyChanged = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_HediffChanged));
        if (mNotifyChanged != null) harmony.Patch(mNotifyChanged, postfix: new HarmonyMethod(typeof(FusedPawnTickOpt), nameof(OnHealthNotify)));
        MethodInfo? mSetSeverity = AccessTools.PropertySetter(typeof(Hediff), nameof(Hediff.Severity));
        if (mSetSeverity != null) harmony.Patch(mSetSeverity, postfix: new HarmonyMethod(typeof(FusedPawnTickOpt), nameof(OnSeveritySet)));

        // Lookup inner method refs for dynamic foreign-patch delegation
        mCompTick = AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.CompTick), Type.EmptyTypes);
        mPawnSuspended = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.Suspended));
        mIsWorldPawn = AccessTools.DeclaredMethod(typeof(WorldPawnsUtility), nameof(WorldPawnsUtility.IsWorldPawn), new[] { typeof(Pawn) });
        mWorldPawnsGetSituation = AccessTools.DeclaredMethod(typeof(WorldPawns), nameof(WorldPawns.GetSituation), new[] { typeof(Pawn) });
        mQuestReserved = AccessTools.DeclaredMethod(typeof(QuestUtility), nameof(QuestUtility.IsReservedByQuestOrQuestBeingGenerated), new[] { typeof(Pawn) });
        mPatherTick = AccessTools.DeclaredMethod(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick));
        mShouldCollide = AccessTools.DeclaredMethod(typeof(PawnUtility), nameof(PawnUtility.ShouldCollideWithPawns), new[] { typeof(Pawn) });
        mAnyBlocking = AccessTools.DeclaredMethod(typeof(PawnUtility), nameof(PawnUtility.AnyPawnBlockingPathAt),
            new[] { typeof(IntVec3), typeof(Pawn), typeof(bool), typeof(bool), typeof(bool), typeof(bool) });
        mVerbsTick = AccessTools.DeclaredMethod(typeof(VerbTracker), nameof(VerbTracker.VerbsTick));
        mVerbTick = AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.VerbTick));
        mNativeVerbsTick = AccessTools.DeclaredMethod(typeof(Pawn_NativeVerbs), nameof(Pawn_NativeVerbs.NativeVerbsTick));
        mRopingTick = AccessTools.DeclaredMethod(typeof(Pawn_RopeTracker), nameof(Pawn_RopeTracker.RopingTick));
        mFlightTick = AccessTools.DeclaredMethod(typeof(Pawn_FlightTracker), nameof(Pawn_FlightTracker.FlightTick));
        mFlightCheckAnim = AccessTools.DeclaredMethod(typeof(Pawn_FlightTracker), "CheckFlyAnimation");
        mStanceTick = AccessTools.DeclaredMethod(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.StanceTrackerTick));
        mStunTick = AccessTools.DeclaredMethod(typeof(StunHandler), nameof(StunHandler.StunHandlerTick));
        mStaggerTick = AccessTools.DeclaredMethod(typeof(StaggerHandler), nameof(StaggerHandler.StaggerHandlerTick));
        mStanceBaseTick = AccessTools.DeclaredMethod(typeof(Stance), nameof(Stance.StanceTick));
        mStanceBusy = AccessTools.PropertyGetter(typeof(Stance), nameof(Stance.StanceBusy));
        mJobTrackerTick = AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTick));
        mDriverTick = AccessTools.DeclaredMethod(typeof(JobDriver), nameof(JobDriver.DriverTick));
        mCheckEndOrFail = AccessTools.DeclaredMethod(typeof(JobDriver), "CheckCurrentToilEndOrFail");
        mHealthTick = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick));
        mHediffTick = AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.Tick));
        mHediffPostTick = AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.PostTick));
        mHwcPostTick = AccessTools.DeclaredMethod(typeof(HediffWithComps), nameof(HediffWithComps.PostTick));
        mHediffCompPostTick = AccessTools.DeclaredMethod(typeof(HediffComp), nameof(HediffComp.CompPostTick));
        mHediffShouldRemove = AccessTools.PropertyGetter(typeof(Hediff), nameof(Hediff.ShouldRemove));
        mHwcShouldRemove = AccessTools.PropertyGetter(typeof(HediffWithComps), nameof(HediffWithComps.ShouldRemove));
        mHediffCompShouldRemove = AccessTools.PropertyGetter(typeof(HediffComp), nameof(HediffComp.CompShouldRemove));
        mIsHidden = AccessTools.DeclaredMethod(typeof(InvisibilityUtility), nameof(InvisibilityUtility.IsHiddenFromPlayer), new[] { typeof(Pawn) });
        mEquipTick = AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.EquipmentTrackerTick));
        mAbilitiesTick = AccessTools.DeclaredMethod(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.AbilitiesTick));
        mAbilityTick = AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.AbilityTick));
        mAbilityCompTick = AccessTools.DeclaredMethod(typeof(AbilityComp), nameof(AbilityComp.CompTick));
        mInvTick = AccessTools.DeclaredMethod(typeof(Pawn_InventoryTracker), nameof(Pawn_InventoryTracker.InventoryTrackerTick));
        mGeneTrackerTick = AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GeneTrackerTick));
        mGeneTick = AccessTools.DeclaredMethod(typeof(Gene), nameof(Gene.Tick), Type.EmptyTypes);
        mMutantTick = AccessTools.DeclaredMethod(typeof(Pawn_MutantTracker), nameof(Pawn_MutantTracker.MutantTrackerTick));
        mBloodRainTick = AccessTools.DeclaredMethod(typeof(BloodRainUtility), nameof(BloodRainUtility.BloodRainTick), new[] { typeof(Pawn) });
        mEffectersTick = AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.EffectersTick), new[] { typeof(bool) });
        mStatusEffTick = statusEffType != null ? AccessTools.DeclaredMethod(statusEffType, "EffectersTick", new[] { typeof(bool) }) : null;

        // Observe key inner methods so coexistence notes surface delegation cleanly without stepping aside the whole module
        CompatManager.RegisterGuard(FeatureId.FusedPawnTick, mHealthTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(FeatureId.FusedPawnTick, mStanceTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(FeatureId.FusedPawnTick, mPatherTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(FeatureId.FusedPawnTick, mDriverTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        RefreshState();
        WppResumeBridge.EnsureInitialized();
        CompatManager.OnAuditCompleted += OnAuditCompleted;
        GameLifecycleHooks.OnSessionReset += ClearSessionState;
    }

    private static void OnAuditCompleted()
    {
        RefreshState();
        ClearClassificationCaches();
    }

    private static void ClearSessionState()
    {
        Array.Clear(DirectTable, 0, DirectTable.Length);
        OverflowStates.Clear();
        StatesByHediffSet.Clear();
        BloodRainCache.Clear();
        ClearClassificationCaches();
    }

    private static void ClearClassificationCaches()
    {
        CompOverridesTickCache.Clear();
        HediffFlagsCache.Clear();
        HediffCompFlagsCache.Clear();
        GeneOverridesTickCache.Clear();
        AbilityOverridesTickCache.Clear();
        AbilityCompOverridesTickCache.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static void RefreshState()
    {
        foreignTwcTick = ReflectionUtil.HasForeignPatch(mTwcTick, ReflectionUtil.WppOwnerPrefix) || ReflectionUtil.HasForeignPatch(mCompTick);
        foreignSuspended = ReflectionUtil.HasForeignPatch(mPawnSuspended, ReflectionUtil.WppOwnerPrefix)
            || ReflectionUtil.HasForeignPatch(mQuestReserved, ReflectionUtil.WppOwnerPrefix);
        foreignIsWorldPawn = ReflectionUtil.HasForeignPatch(mIsWorldPawn, ReflectionUtil.WppOwnerPrefix);
        foreignGetSituation = ReflectionUtil.HasForeignPatch(mWorldPawnsGetSituation);
        foreignPatherTick = ReflectionUtil.HasForeignSkippingPrefix(mPatherTick, ReflectionUtil.WppOwnerPrefix)
            || ReflectionUtil.HasForeignPatch(mAnyBlocking);
        foreignShouldCollide = ReflectionUtil.HasForeignPatch(mShouldCollide);
        foreignVerbsTick = ReflectionUtil.HasForeignPatch(mVerbsTick) || ReflectionUtil.HasForeignPatch(mVerbTick);
        foreignNativeVerbsTick = ReflectionUtil.HasForeignPatch(mNativeVerbsTick);
        foreignRopingTick = ReflectionUtil.HasForeignPatch(mRopingTick);
        foreignFlightTick = ReflectionUtil.HasForeignPatch(mFlightTick) || ReflectionUtil.HasForeignPatch(mFlightCheckAnim);
        foreignStanceTick = ReflectionUtil.HasForeignPatch(mStanceTick)
            || ReflectionUtil.HasForeignPatch(mStunTick)
            || ReflectionUtil.HasForeignPatch(mStaggerTick)
            || ReflectionUtil.HasForeignPatch(mStanceBaseTick)
            || ReflectionUtil.HasForeignPatch(mStanceBusy);
        foreignJobTick = ReflectionUtil.HasForeignPatch(mJobTrackerTick)
            || ReflectionUtil.HasForeignPatch(mDriverTick)
            || ReflectionUtil.HasForeignPatch(mCheckEndOrFail, ReflectionUtil.WppOwnerPrefix);
        foreignHealthTick = ReflectionUtil.HasForeignPatch(mHealthTick)
            || ReflectionUtil.HasForeignPatch(mHediffTick)
            || ReflectionUtil.HasForeignPatch(mHediffPostTick)
            || ReflectionUtil.HasForeignPatch(mHwcPostTick)
            || ReflectionUtil.HasForeignPatch(mHediffCompPostTick)
            || ReflectionUtil.HasForeignPatch(mHediffCompShouldRemove);
        foreignHediffShouldRemove = ReflectionUtil.HasForeignPatch(mHediffShouldRemove) || ReflectionUtil.HasForeignPatch(mHwcShouldRemove);
        foreignIsHidden = ReflectionUtil.HasForeignPatch(mIsHidden);
        foreignEquipTick = ReflectionUtil.HasForeignPatch(mEquipTick, ReflectionUtil.WppOwnerPrefix);
        foreignAbilitiesTick = ReflectionUtil.HasForeignPatch(mAbilitiesTick);
        foreignAbilityInner = ReflectionUtil.HasForeignPatch(mAbilityTick) || ReflectionUtil.HasForeignPatch(mAbilityCompTick);
        foreignInvTick = ReflectionUtil.HasForeignPatch(mInvTick);
        foreignGeneTick = ReflectionUtil.HasForeignPatch(mGeneTrackerTick) || ReflectionUtil.HasForeignPatch(mGeneTick);
        foreignMutantTick = ReflectionUtil.HasForeignPatch(mMutantTick);
        foreignBloodRainTick = ReflectionUtil.HasForeignPatch(mBloodRainTick);
        foreignEffectersTick = ReflectionUtil.HasForeignPatch(mEffectersTick, ReflectionUtil.WppOwnerPrefix)
            || ReflectionUtil.HasForeignPatch(mStatusEffTick, ReflectionUtil.WppOwnerPrefix);
    }

    private static void OnHediffSetDirty(HediffSet __instance)
    {
        if (__instance != null && StatesByHediffSet.TryGetValue(__instance, out PawnTickState? st))
        {
            Interlocked.Increment(ref st.HealthDirtyGen);
        }
    }

    private static void OnHealthNotify(Pawn_HealthTracker __instance)
    {
        HediffSet? hs = __instance?.hediffSet;
        if (hs != null && StatesByHediffSet.TryGetValue(hs, out PawnTickState? st))
        {
            Interlocked.Increment(ref st.HealthDirtyGen);
        }
    }

    private static void OnSeveritySet(Hediff __instance, float value)
    {
        if (value <= 0f && __instance.pawn?.health?.hediffSet is { } hs && StatesByHediffSet.TryGetValue(hs, out PawnTickState? st))
        {
            Interlocked.Increment(ref st.HealthDirtyGen);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PawnTickState GetOrCreateState(Pawn pawn)
    {
        int slot = pawn.thingIDNumber & TableMask;
        PawnTickState? st = Volatile.Read(ref DirectTable[slot]);
        if (st != null && ReferenceEquals(st.Pawn, pawn))
        {
            return st;
        }
        return BindState(pawn, slot);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PawnTickState BindState(Pawn pawn, int slot)
    {
        PawnTickState st = OverflowStates.GetValue(pawn, static p =>
        {
            var s = new PawnTickState { Pawn = p };
            if (p.health?.hediffSet != null)
            {
                StatesByHediffSet.AddOrUpdate(p.health.hediffSet, s);
            }
            return s;
        });
        Volatile.Write(ref DirectTable[slot], st);
        return st;
    }

    private static bool CompOverridesTick(Type t)
    {
        return CompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(ThingComp.CompTick), Type.EmptyTypes);
            return m != null && (m.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static byte GetHediffFlags(Type t)
    {
        return HediffFlagsCache.GetOrAdd(t, static type =>
        {
            MethodInfo? mTick = AccessTools.Method(type, nameof(Hediff.Tick));
            bool tick = mTick != null && (mTick.DeclaringType != typeof(Hediff) || ReflectionUtil.HasForeignPatch(mTick));
            MethodInfo? mPost = AccessTools.Method(type, nameof(Hediff.PostTick));
            bool post = mPost != null && ((mPost.DeclaringType != typeof(Hediff) && mPost.DeclaringType != typeof(HediffWithComps)) || ReflectionUtil.HasForeignPatch(mPost));
            MethodInfo? mRem = AccessTools.PropertyGetter(type, nameof(Hediff.ShouldRemove));
            bool rem = mRem != null
                && ((mRem.DeclaringType != typeof(Hediff) && mRem.DeclaringType != typeof(HediffWithComps) && mRem.DeclaringType != typeof(Hediff_MissingPart))
                    || (mRem.DeclaringType == typeof(Hediff_MissingPart) && ReflectionUtil.HasForeignPatch(mRem)));
            return (byte)((tick || post ? 1 : 0) | (rem ? 2 : 0));
        });
    }

    private static byte GetHediffCompFlags(Type t)
    {
        return HediffCompFlagsCache.GetOrAdd(t, static type =>
        {
            MethodInfo? mPost = AccessTools.Method(type, nameof(HediffComp.CompPostTick));
            bool post = mPost != null && (mPost.DeclaringType != typeof(HediffComp) || ReflectionUtil.HasForeignPatch(mPost));
            MethodInfo? mRem = AccessTools.PropertyGetter(type, nameof(HediffComp.CompShouldRemove));
            bool rem = mRem != null && (mRem.DeclaringType != typeof(HediffComp) || ReflectionUtil.HasForeignPatch(mRem));
            return (byte)((post ? 1 : 0) | (rem ? 2 : 0));
        });
    }

    private static bool GeneOverridesTick(Type t)
    {
        return GeneOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Gene.Tick), Type.EmptyTypes);
            return m != null && (m.DeclaringType != typeof(Gene) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool AbilityOverridesTick(Type t)
    {
        return AbilityOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Ability.AbilityTick));
            return m != null && (m.DeclaringType != typeof(Ability) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool AbilityCompOverridesTick(Type t)
    {
        return AbilityCompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(AbilityComp.CompTick));
            return m != null && (m.DeclaringType != typeof(AbilityComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSuspendedFast(Pawn pawn, bool spawned)
    {
        if (spawned && pawn.becameWorldPawnTickAbs < 0)
        {
            return false;
        }

        IThingHolder? holder = pawn.ParentHolder;
        if (holder != null && ThingOwnerUtility.ContentsSuspended(holder))
        {
            return true;
        }

        if (foreignGetSituation)
        {
            return pawn.Suspended;
        }

        if (pawn.Dead || pawn.Destroyed || pawn.wasLeftBehindStartingPawn)
        {
            return false;
        }

        if (QuestGen.quest != null)
        {
            return pawn.Suspended;
        }

        QuestManager? qm = Find.QuestManager;
        if (qm == null || qm.ActiveQuestsListForReading.Count == 0 || !qm.IsReservedByAnyQuest(pawn))
        {
            return false;
        }

        return pawn.Suspended;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TickVerbTrackerInline(VerbTracker? vt)
    {
        if (vt == null) return;
        List<Verb>? verbs = trackerVerbsRef!(vt);
        if (verbs == null || verbs.Count == 0) return;
        for (int i = 0; i < verbs.Count; i++)
        {
            Verb v = verbs[i];
            if (v.state == VerbState.Bursting || verbEffectersRef!(v).Count > 0)
            {
                v.VerbTick();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasActiveVerb(VerbTracker? vt)
    {
        if (vt == null) return false;
        List<Verb>? verbs = trackerVerbsRef!(vt);
        if (verbs == null || verbs.Count == 0) return false;
        for (int i = 0; i < verbs.Count; i++)
        {
            Verb v = verbs[i];
            if (v.state == VerbState.Bursting || verbEffectersRef!(v).Count > 0)
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CompEquippable? GetEquippableFast(ThingWithComps eq)
    {
        List<ThingComp>? comps = twcCompsRef!(eq);
        if (comps == null || comps.Count == 0) return null;
        EquippableHolder holder = EquippableCache.GetOrCreateValue(eq);
        int ver = compListVerRef!(comps);
        if (ReferenceEquals(Volatile.Read(ref holder.CompsList), comps) && Volatile.Read(ref holder.CompsVersion) == ver)
        {
            return Volatile.Read(ref holder.Comp);
        }

        CompEquippable? found = null;
        for (int i = 0; i < comps.Count; i++)
        {
            if (comps[i] is CompEquippable ce)
            {
                found = ce;
                break;
            }
        }
        Volatile.Write(ref holder.Comp, found);
        Volatile.Write(ref holder.CompsList, comps);
        Volatile.Write(ref holder.CompsVersion, ver);
        return found;
    }

    private static bool MapHasActiveBloodRain(Map map, int ticksGame)
    {
        MapBloodRainSnap snap = BloodRainCache.GetOrCreateValue(map);
        if (Volatile.Read(ref snap.Tick) == ticksGame)
        {
            return snap.Active;
        }
        GameCondition_BloodRain? cond = map.gameConditionManager?.GetActiveCondition<GameCondition_BloodRain>();
        bool active = cond != null && cond.TicksPassed > 2000 && !cond.HiddenByOtherCondition(map);
        snap.Active = active;
        Volatile.Write(ref snap.Tick, ticksGame);
        return active;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearDirectSlot(Pawn pawn)
    {
        int slot = pawn.thingIDNumber & TableMask;
        PawnTickState? cur = Volatile.Read(ref DirectTable[slot]);
        if (cur != null && ReferenceEquals(cur.Pawn, pawn))
        {
            Volatile.Write(ref DirectTable[slot], null);
        }
    }

    private static bool PawnTickPrefix(Pawn __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FusedPawnTick))
        {
            return true;
        }

        if (__instance == null || __instance.GetType() != typeof(Pawn))
        {
            return true;
        }

        try
        {
            if (DebugSettings.noAnimals && __instance.Spawned && __instance.IsAnimal)
            {
                __instance.Destroy();
                ClearDirectSlot(__instance);
                return false;
            }

            int ep = Volatile.Read(ref classEpoch);
            PawnTickState st = GetOrCreateState(__instance);

            // 1. Base ThingWithComps.Tick() active-only comps
            if (foreignTwcTick)
            {
                callBaseTwcTick!(__instance);
            }
            else
            {
                List<ThingComp>? comps = twcCompsRef!(__instance);
                if (comps != null && comps.Count > 0)
                {
                    int cCount = comps.Count;
                    int cVer = compListVerRef!(comps);
                    if (!ReferenceEquals(st.CompList, comps) || st.CompVer != cVer || st.CompCount != cCount || st.CompEpoch != ep)
                    {
                        List<ThingComp>? active = null;
                        for (int i = 0; i < cCount; i++)
                        {
                            ThingComp c = comps[i];
                            if (c != null && CompOverridesTick(c.GetType()))
                            {
                                (active ??= new List<ThingComp>(2)).Add(c);
                            }
                        }
                        st.ActiveComps = active != null ? active.ToArray() : Array.Empty<ThingComp>();
                        st.CompList = comps;
                        st.CompVer = cVer;
                        st.CompCount = cCount;
                        st.CompEpoch = ep;
                    }

                    ThingComp[] activeComps = st.ActiveComps;
                    for (int i = 0; i < activeComps.Length; i++)
                    {
                        ThingComp comp = activeComps[i];
                        if (!IdleVanillaCompFilter.ShouldSkipCompTick(comp))
                        {
                            comp.CompTick();
                        }
                    }
                }
            }

            if (__instance.IsHashIntervalTick(250))
            {
                __instance.TickRare();
            }

            if (__instance.Destroyed)
            {
                ClearDirectSlot(__instance);
                CompatManager.RecordSkip(FeatureId.FusedPawnTick);
                return false;
            }

            int now = GenTicks.TicksGame;
            bool spawnedNow = __instance.Spawned;
            bool isWorldPawn = (!foreignIsWorldPawn && spawnedNow && __instance.becameWorldPawnTickAbs < 0)
                ? false
                : __instance.IsWorldPawn();
            bool suspended = !foreignSuspended
                ? IsSuspendedFast(__instance, spawnedNow)
                : __instance.Suspended;

            if (!suspended)
            {
                if (__instance.Spawned)
                {
                    // Pather
                    Pawn_PathFollower? pather = __instance.pather;
                    if (pather != null)
                    {
                        if (foreignPatherTick)
                        {
                            pather.PatherTick();
                        }
                        else if (!__instance.RaceProps.doesntMove && !pather.debugDisabled)
                        {
                            bool idleSkip = false;
                            if (!patherMovingRef!(pather) && pather.curPath == null && pather.curPathRequest == null)
                            {
                                bool noCollision = false;
                                if (!foreignShouldCollide
                                    && !__instance.IsMutant
                                    && (__instance.Downed || __instance.Dead || (__instance.mindState != null && !__instance.mindState.anyCloseHostilesRecently)))
                                {
                                    noCollision = true;
                                }
                                else if (pather.nextCell == __instance.Position && __instance.Map is { } pMap && __instance.Position.InBounds(pMap))
                                {
                                    List<Thing> cellThings = pMap.thingGrid.ThingsListAtFast(__instance.Position);
                                    bool otherPawn = false;
                                    for (int i = 0; i < cellThings.Count; i++)
                                    {
                                        if (cellThings[i] is Pawn other && other != __instance)
                                        {
                                            otherPawn = true;
                                            break;
                                        }
                                    }
                                    if (!otherPawn)
                                    {
                                        noCollision = true;
                                    }
                                }

                                if (noCollision)
                                {
                                    ref bool cachedCollide = ref patherCachedCollideRef!(pather);
                                    ref Pawn? lastBlocker = ref patherLastBlockerRef!(pather);
                                    if ((cachedCollide || lastBlocker != null) && (__instance.stances == null || !__instance.stances.FullBodyBusy))
                                    {
                                        cachedCollide = false;
                                        lastBlocker = null;
                                    }
                                    idleSkip = true;
                                }
                            }

                            if (!idleSkip)
                            {
                                pather.PatherTick();
                            }
                        }
                    }
                }

                if (__instance.Spawned)
                {
                    // Pawn own VerbTracker
                    if (foreignVerbsTick)
                    {
                        __instance.verbTracker?.VerbsTick();
                    }
                    else
                    {
                        TickVerbTrackerInline(__instance.verbTracker);
                    }
                }

                if (__instance.Spawned)
                {
                    // Roping
                    Pawn_RopeTracker? roping = __instance.roping;
                    if (roping != null)
                    {
                        if (foreignRopingTick || ropedToRef!(roping).IsValid || ropeesRef!(roping).Count > 0)
                        {
                            roping.RopingTick();
                        }
                    }

                    // Flight
                    Pawn_FlightTracker? flight = __instance.flight;
                    if (flight != null)
                    {
                        if (foreignFlightTick
                            || getFlightStateInt!(flight) != 0
                            || flightPlayingRef!(flight) != null
                            || flightCooldownRef!(flight) > 0
                            || (__instance.CurJob != null && __instance.CurJob.flying))
                        {
                            flight.FlightTick();
                        }
                    }

                    // NativeVerbs
                    Pawn_NativeVerbs? natives = __instance.natives;
                    if (natives != null)
                    {
                        if (foreignNativeVerbsTick || foreignVerbsTick)
                        {
                            natives.NativeVerbsTick();
                        }
                        else
                        {
                            TickVerbTrackerInline(natives.verbTracker);
                        }
                    }
                }

                if (__instance.Spawned)
                {
                    // Stances
                    Pawn_StanceTracker? stances = __instance.stances;
                    if (stances != null)
                    {
                        if (foreignStanceTick)
                        {
                            stances.StanceTrackerTick();
                        }
                        else
                        {
                            Stance? cur = stances.curStance;
                            StunHandler stunner = stances.stunner;
                            StaggerHandler stagger = stances.stagger;
                            if (cur == null
                                || cur.GetType() != typeof(Stance_Mobile)
                                || stunTicksLeftRef!(stunner) > 0
                                || empEffecterRef!(stunner) != null
                                || disableRotationRef!(stunner)
                                || adaptationDictRef!(stunner) is { Count: > 0 }
                                || staggerTicksLeftRef!(stagger) > 0
                                || staggerEffectTicksLeftRef!(stagger) > 0
                                || staggerEffecterRef!(stagger) != null)
                            {
                                stances.StanceTrackerTick();
                            }
                            else if (ModsConfig.AnomalyActive && stunner.Hypnotized)
                            {
                                stances.lastTickFullBodyBusy = now;
                            }
                        }
                    }
                }

                // Jobs
                Pawn_JobTracker? jobs = __instance.jobs;
                if (jobs != null)
                {
                    bool wpForJobs = (!foreignIsWorldPawn && __instance.Spawned && __instance.becameWorldPawnTickAbs < 0)
                        ? false
                        : __instance.IsWorldPawn();
                    if (!wpForJobs)
                    {
                        if (foreignJobTick)
                        {
                            jobs.JobTrackerTick();
                        }
                        else
                        {
                            JobDriver? driver = jobs.curDriver;
                            if (driver != null)
                            {
                                Job? job = driver.job;
                                int idx = jdCurToilIndexRef!(driver);
                                List<Toil> toils = jdToilsRef!(driver);
                                if (!jdWantNextToilRef!(driver)
                                    && idx >= 0
                                    && job != null
                                    && jobs.curJob == job
                                    && idx < toils.Count)
                                {
                                    Toil curToil = toils[idx];
                                    bool canInlineIdleToil = (curToil.defaultCompleteMode == ToilCompleteMode.Never
                                            || (curToil.defaultCompleteMode == ToilCompleteMode.Delay && driver.ticksLeftThisToil > 1))
                                        && (driver.globalFailConditions == null || driver.globalFailConditions.Count == 0)
                                        && (curToil.endConditions == null || curToil.endConditions.Count == 0)
                                        && (curToil.preTickActions == null || curToil.preTickActions.Count == 0)
                                        && curToil.tickAction == null
                                        && job.mote == null;

                                    if (canInlineIdleToil)
                                    {
                                        driver.ticksLeftThisToil--;
                                        driver.debugTicksSpentThisToil++;
                                    }
                                    else
                                    {
                                        driver.DriverTick();
                                    }
                                }
                                else
                                {
                                    driver.DriverTick();
                                }
                            }

                            if (jobsGivenRef!(jobs) != 0)
                            {
                                jobsGivenRef!(jobs) = 0;
                            }
                            if (!string.IsNullOrEmpty(jobsGivenTextRef!(jobs)))
                            {
                                jobsGivenTextRef!(jobs) = "";
                            }
                        }
                    }
                }

                // Health
                Pawn_HealthTracker? health = __instance.health;
                if (health != null)
                {
                    if (foreignHealthTick)
                    {
                        health.HealthTick();
                    }
                    else if (!health.Dead)
                    {
                        RunHealthTickInline(health, __instance, st, ep, now);
                    }
                }

                // Hidden selection check (guard with SelectedObjects.Count > 0; check IsSelected before IsHiddenFromPlayer when unpatched!)
                if (__instance.Spawned && Find.Selector != null && Find.Selector.SelectedObjects.Count > 0)
                {
                    bool hideSelected = foreignIsHidden
                        ? (__instance.IsHiddenFromPlayer() && Find.Selector.IsSelected(__instance))
                        : (Find.Selector.IsSelected(__instance) && __instance.IsHiddenFromPlayer());
                    if (hideSelected)
                    {
                        Find.Selector.Deselect(__instance);
                    }
                }

                // Equipment
                Pawn_EquipmentTracker? equipment = __instance.equipment;
                if (equipment != null)
                {
                    if (foreignEquipTick)
                    {
                        equipment.EquipmentTrackerTick();
                    }
                    else
                    {
                        List<ThingWithComps> eqList = equipment.AllEquipmentListForReading;
                        int eqCount = eqList.Count;
                        for (int i = 0; i < eqCount; i++)
                        {
                            ThingWithComps eq = eqList[i];
                            if (eq.def.tickerType == TickerType.Normal)
                            {
                                continue;
                            }
                            CompEquippable? ce = GetEquippableFast(eq);
                            if (ce != null)
                            {
                                if (foreignVerbsTick)
                                {
                                    ce.verbTracker.VerbsTick();
                                }
                                else
                                {
                                    TickVerbTrackerInline(ce.verbTracker);
                                }
                            }
                        }
                    }
                }

                // Abilities
                Pawn_AbilityTracker? abilities = __instance.abilities;
                if (abilities != null)
                {
                    if (foreignAbilitiesTick || foreignAbilityInner)
                    {
                        if (abilities.AllAbilitiesForReading.Count > 0 || foreignAbilitiesTick)
                        {
                            abilities.AbilitiesTick();
                        }
                    }
                    else
                    {
                        List<Ability> abList = abilities.AllAbilitiesForReading;
                        int abCount = abList.Count;
                        if (abCount > 0)
                        {
                            bool pawnCasting = (__instance.stances?.curStance is Stance_Warmup)
                                || (__instance.CurJobDef != null && __instance.CurJobDef.abilityCasting)
                                || (__instance.jobs?.curDriver is JobDriver_CastAbilityWorld);
                            for (int i = 0; i < abCount; i++)
                            {
                                Ability a = abList[i];
                                VerbTracker? vt = abilVerbTrackerRef!(a);
                                bool needsFull = pawnCasting
                                    || abilWasCastingRef!(a)
                                    || (abilInCooldownRef!(a) && now >= abilCooldownEndRef!(a))
                                    || abilWarmupEffecterRef!(a) != null
                                    || abilEffectersRef!(a).Count > 0
                                    || AbilityOverridesTick(a.GetType())
                                    || HasTickingAbilityComp(a)
                                    || (!foreignVerbsTick && HasActiveVerb(vt));

                                if (needsFull)
                                {
                                    a.AbilityTick();
                                }
                                else if (foreignVerbsTick && vt != null)
                                {
                                    vt.VerbsTick();
                                }
                            }
                        }
                    }
                }

                // Inventory
                Pawn_InventoryTracker? inv = __instance.inventory;
                if (inv != null)
                {
                    if (foreignInvTick)
                    {
                        inv.InventoryTrackerTick();
                    }
                    else if (invUnloadRef!(inv))
                    {
                        inv.InventoryTrackerTick();
                    }
                }

                // Genes
                Pawn_GeneTracker? genes = __instance.genes;
                if (genes != null && ModLister.BiotechInstalled)
                {
                    if (foreignGeneTick)
                    {
                        genes.GeneTrackerTick();
                    }
                    else
                    {
                        RunGeneTickInline(genes, st, ep);
                    }
                }

                // Anomaly Mutant & BloodRain
                if (ModsConfig.AnomalyActive && __instance.Spawned)
                {
                    Pawn_MutantTracker? mutant = __instance.mutant;
                    if (mutant != null)
                    {
                        if (foreignMutantTick || foreignVerbsTick)
                        {
                            mutant.MutantTrackerTick();
                        }
                        else
                        {
                            TickVerbTrackerInline(mutant.verbTracker);
                        }
                    }

                    if (foreignBloodRainTick)
                    {
                        BloodRainUtility.BloodRainTick(__instance);
                    }
                    else if (__instance.Map is { } brMap && MapHasActiveBloodRain(brMap, now))
                    {
                        BloodRainUtility.BloodRainTick(__instance);
                    }
                }
            }

            if (__instance.Destroyed)
            {
                ClearDirectSlot(__instance);
                CompatManager.RecordSkip(FeatureId.FusedPawnTick);
                return false;
            }

            // Ambient / Moving sound sustainers (avoid FogGrid check when no RaceProps sound is defined/active)
            if (__instance.Spawned && __instance.Map is { } sMap)
            {
                RaceProperties rp = __instance.RaceProps;
                bool hasAmb = rp.soundAmbience != null || sustainerAmbientRef!(__instance) != null;
                bool hasMov = rp.soundMoving != null && __instance.pather != null && __instance.pather.Moving;
                if ((hasAmb || hasMov) && !__instance.Position.Fogged(sMap))
                {
                    if (hasAmb)
                    {
                        ref Sustainer? amb = ref sustainerAmbientRef!(__instance);
                        if (rp.soundAmbience != null && (amb == null || amb.Ended))
                        {
                            amb = rp.soundAmbience.TrySpawnSustainer(SoundInfo.InMap(__instance, MaintenanceType.PerTick));
                        }
                        amb?.Maintain();
                    }
                    if (hasMov)
                    {
                        ref Sustainer? mov = ref sustainerMovingRef!(__instance);
                        if (mov == null || mov.Ended)
                        {
                            mov = rp.soundMoving!.TrySpawnSustainer(SoundInfo.InMap(__instance, MaintenanceType.PerTick));
                        }
                        mov?.Maintain();
                    }
                }
            }

            // Status effecters
            PawnRenderer? ren = __instance.Drawer?.renderer;
            if (ren != null)
            {
                bool effSuspended = suspended || isWorldPawn || (!__instance.Spawned && __instance.IsWorldPawn());
                if (foreignEffectersTick)
                {
                    ren.EffectersTick(effSuspended);
                }
                else
                {
                    RunEffectersTickInline(ren, __instance, effSuspended);
                }
            }

            CompatManager.RecordSkip(FeatureId.FusedPawnTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FusedPawnTick, ex);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasTickingAbilityComp(Ability a)
    {
        List<AbilityComp>? comps = a.comps;
        if (comps == null || comps.Count == 0) return false;
        for (int i = 0; i < comps.Count; i++)
        {
            AbilityComp? c = comps[i];
            if (c != null && AbilityCompOverridesTick(c.GetType()))
            {
                return true;
            }
        }
        return false;
    }

    private static void RunGeneTickInline(Pawn_GeneTracker genes, PawnTickState st, int ep)
    {
        List<Gene> xeno = xenoRef!(genes);
        List<Gene> endo = endoRef!(genes);
        int xc = xeno.Count;
        int ec = endo.Count;
        if (xc == 0 && ec == 0) return;

        int xv = geneListVerRef!(xeno);
        int ev = geneListVerRef!(endo);
        if (!ReferenceEquals(st.XenoList, xeno)
            || !ReferenceEquals(st.EndoList, endo)
            || st.XenoVer != xv
            || st.XenoCount != xc
            || st.EndoVer != ev
            || st.EndoCount != ec
            || st.GeneEpoch != ep)
        {
            List<Gene>? active = null;
            for (int i = xc - 1; i >= 0; i--)
            {
                Gene g = xeno[i];
                if (g != null && GeneOverridesTick(g.GetType()))
                {
                    (active ??= new List<Gene>(2)).Add(g);
                }
            }
            for (int i = ec - 1; i >= 0; i--)
            {
                Gene g = endo[i];
                if (g != null && GeneOverridesTick(g.GetType()))
                {
                    (active ??= new List<Gene>(2)).Add(g);
                }
            }
            st.ActiveGenes = active != null ? active.ToArray() : Array.Empty<Gene>();
            st.XenoList = xeno;
            st.EndoList = endo;
            st.XenoVer = xv;
            st.XenoCount = xc;
            st.EndoVer = ev;
            st.EndoCount = ec;
            st.GeneEpoch = ep;
        }

        Gene[] activeGenes = st.ActiveGenes;
        for (int i = 0; i < activeGenes.Length; i++)
        {
            Gene g = activeGenes[i];
            if (g.Active)
            {
                g.Tick();
            }
        }
    }

    private static void RunHealthTickInline(Pawn_HealthTracker health, Pawn pawn, PawnTickState st, int ep, int now)
    {
        HediffSet? hs = health.hediffSet;
        if (hs == null) return;
        List<Hediff> hediffs = hs.hediffs;
        int count = hediffs.Count;
        if (count == 0) return;

        int ver = hediffListVerRef!(hediffs);
        if (!ReferenceEquals(st.HediffList, hediffs) || st.HediffVer != ver || st.HediffCount != count || st.HediffEpoch != ep)
        {
            List<Hediff>? active = null;
            List<Hediff>? dyn = null;
            List<Hediff>? passive = null;
            bool extRem = foreignHediffShouldRemove;

            for (int i = 0; i < count; i++)
            {
                Hediff h = hediffs[i];
                if (h == null) continue;
                byte hf = GetHediffFlags(h.GetType());
                bool needsTick = (hf & 1) != 0;
                bool dynRemove = (hf & 2) != 0;

                if (h is HediffWithComps hwc && hwc.comps != null && (!needsTick || !dynRemove))
                {
                    List<HediffComp> hComps = hwc.comps;
                    for (int j = 0; j < hComps.Count; j++)
                    {
                        HediffComp c = hComps[j];
                        if (c == null) continue;
                        if (c is HediffComp_TendDuration td)
                        {
                            if (!td.TProps.TendIsPermanent) needsTick = true;
                            if (td.TProps.disappearsAtTotalTendQuality >= 0) dynRemove = true;
                            continue;
                        }
                        byte cf = GetHediffCompFlags(c.GetType());
                        if ((cf & 1) != 0) needsTick = true;
                        if ((cf & 2) != 0) dynRemove = true;
                        if (needsTick && dynRemove) break;
                    }
                }

                if (needsTick)
                {
                    (active ??= new List<Hediff>(4)).Add(h);
                }
                else if (dynRemove)
                {
                    (dyn ??= new List<Hediff>(2)).Add(h);
                }
                else if (extRem || h is not Hediff_MissingPart)
                {
                    (passive ??= new List<Hediff>(count)).Add(h);
                }
            }

            st.ActiveHediffs = active != null ? active.ToArray() : Array.Empty<Hediff>();
            st.DynRemoveHediffs = dyn != null ? dyn.ToArray() : Array.Empty<Hediff>();
            st.PassiveHediffs = passive != null ? passive.ToArray() : Array.Empty<Hediff>();
            st.HediffList = hediffs;
            st.HediffVer = ver;
            st.HediffCount = count;
            st.HediffEpoch = ep;
        }

        int dirtyGen = Volatile.Read(ref st.HealthDirtyGen);
        bool extShouldRemove = foreignHediffShouldRemove;
        int sweepMask = extShouldRemove ? 15 : 63;
        bool needPassiveSweep = st.PassiveHediffs.Length > 0
            && (dirtyGen != Volatile.Read(ref st.HealthLastSweepGen)
                || ((now + pawn.thingIDNumber) & sweepMask) == 0);

        Hediff[] activeArr = st.ActiveHediffs;
        Hediff[] dynArr = st.DynRemoveHediffs;

        if (activeArr.Length == 0 && dynArr.Length == 0)
        {
            if (needPassiveSweep)
            {
                Hediff[] passArr = st.PassiveHediffs;
                if (extShouldRemove)
                {
                    for (int i = passArr.Length - 1; i >= 0; i--)
                    {
                        Hediff ph = passArr[i];
                        if (WppResumeBridge.CheckShouldRemove(ph) && hediffs.Contains(ph))
                        {
                            health.RemoveHediff(ph);
                        }
                    }
                }
                else
                {
                    for (int i = passArr.Length - 1; i >= 0; i--)
                    {
                        Hediff ph = passArr[i];
                        if (ph.Severity <= 0f)
                        {
                            health.RemoveHediff(ph);
                        }
                    }
                }
                Volatile.Write(ref st.HealthLastSweepGen, dirtyGen);
            }
            return;
        }

        bool onMain = UnityData.IsInMainThread;
        if (onMain)
        {
            vanillaRemovedHediffs!.Clear();
        }
        HashSet<Hediff>? localRemoved = null;

        for (int i = 0; i < activeArr.Length; i++)
        {
            Hediff h = activeArr[i];
            if (onMain && vanillaRemovedHediffs!.Contains(h)) continue;
            if (localRemoved != null && localRemoved.Contains(h)) continue;

            try
            {
                WppResumeBridge.HTick(h);
                WppResumeBridge.HPostTick(h);
            }
            catch (Exception ex)
            {
                if (ReflectionUtil.IsWppMainOnlyException(ex))
                {
                    localRemoved?.Clear();
                    throw;
                }
                Log.Error($"Exception ticking hediff {h.ToStringSafe()} for pawn {pawn.ToStringSafe()}. Removing hediff... Exception: {ex}");
                try
                {
                    health.RemoveHediff(h);
                    (localRemoved ??= tlRemovedHediffs ??= new HashSet<Hediff>()).Add(h);
                }
                catch (Exception ex2)
                {
                    if (ReflectionUtil.IsWppMainOnlyException(ex2))
                    {
                        localRemoved?.Clear();
                        throw;
                    }
                    Log.Error($"Error while removing hediff: {ex2}");
                }
            }

            if (health.Dead)
            {
                localRemoved?.Clear();
                return;
            }
        }
        localRemoved?.Clear();

        if (needPassiveSweep)
        {
            for (int i = hediffs.Count - 1; i >= 0; i--)
            {
                Hediff h = hediffs[i];
                if (WppResumeBridge.CheckShouldRemove(h))
                {
                    health.RemoveHediff(h);
                }
            }
            Volatile.Write(ref st.HealthLastSweepGen, dirtyGen);
        }
        else
        {
            for (int i = activeArr.Length - 1; i >= 0; i--)
            {
                Hediff h = activeArr[i];
                if (WppResumeBridge.CheckShouldRemove(h) && hediffs.Contains(h))
                {
                    health.RemoveHediff(h);
                }
            }
            for (int i = dynArr.Length - 1; i >= 0; i--)
            {
                Hediff h = dynArr[i];
                if (WppResumeBridge.CheckShouldRemove(h) && hediffs.Contains(h))
                {
                    health.RemoveHediff(h);
                }
            }
        }
    }

    private static void RunEffectersTickInline(PawnRenderer ren, Pawn pawn, bool suspended)
    {
        IList? pairs = getEffecterPairsFn!(ren);
        if (pairs != null && pairs.Count > 0)
        {
            ren.EffectersTick(suspended);
            return;
        }
        if (suspended) return;

        HediffSet? hs = pawn.health?.hediffSet;
        if (hs != null && hs.hediffs.Count > 0)
        {
            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(hs, hs.hediffs, hs.hediffs.Count);
            HediffComp_Effecter[] effComps = snap.EffecterComps;
            for (int i = 0; i < effComps.Length; i++)
            {
                if (effComps[i].CurrentStateEffecter() != null)
                {
                    ren.EffectersTick(false);
                    return;
                }
            }
        }

        MentalState? curState = pawn.mindState?.mentalStateHandler?.CurState;
        if (curState != null && curState.CurrentStateEffecter() != null)
        {
            ren.EffectersTick(false);
        }
    }
}
