using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using UnleashedOptimizer.Optimizations.Lookups;
using UnityEngine;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class FastWorldTickOpt
{
    private enum WorldObjTier : byte
    {
        AlwaysActive = 0,
        IntervalOnly = 1,
        PassiveIdle = 2
    }

    private sealed class CompTickBinding
    {
        public WorldObject Obj = null!;
        public WorldObjectComp[] TickComps = Array.Empty<WorldObjectComp>();
    }

    private sealed class PassiveSettlementRef
    {
        public int PassiveIndex;
        public Settlement Sett = null!;
    }

    private sealed class HolderPlan
    {
        public List<WorldObject>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public int Epoch = -1;
        public WorldObject[] AlwaysActive = Array.Empty<WorldObject>();
        public WorldObject[] IntervalOnly = Array.Empty<WorldObject>();
        public int[] IntervalLastTick = Array.Empty<int>();
        public WorldObject[] Passive = Array.Empty<WorldObject>();
        public int[] PassiveLastTick = Array.Empty<int>();
        public CompTickBinding[] CompTickBindings = Array.Empty<CompTickBinding>();
        public PassiveSettlementRef[] PassiveSettlements = Array.Empty<PassiveSettlementRef>();
        public Dictionary<WorldObject, int> ManagedIndex = new();
    }

    private sealed class AliveSnapshot
    {
        public HashSet<Pawn>? SourceSet;
        public int Version;
        public int Count;
        public Pawn[] Pawns = Array.Empty<Pawn>();
    }

    private sealed class WorldPawnFastState
    {
        public List<ThingComp>? CompList;
        public int CompVer = -1;
        public int CompCount = -1;
        public int CompEpoch = -1;
        public bool HasActiveCompTick;

        public List<Gene>? XenoList;
        public int XenoVer = -1;
        public int XenoCount = -1;
        public List<Gene>? EndoList;
        public int EndoVer = -1;
        public int EndoCount = -1;
        public int GeneEpoch = -1;
        public bool HasActiveGeneTick;

        public List<Hediff>? HediffList;
        public int HediffVer = -1;
        public int HediffCount = -1;
        public int HediffEpoch = -1;
        public bool HasActiveHealthTick;
        public Hediff[] PassiveHediffs = Array.Empty<Hediff>();

        public bool HeldInit;
        public List<Thing>? InvList;
        public int InvVer = -1;
        public int InvCount = -1;
        public List<Thing>? CarryList;
        public int CarryVer = -1;
        public int CarryCount = -1;
        public List<ThingWithComps>? EquipList;
        public int EquipVer = -1;
        public int EquipCount = -1;
        public List<Apparel>? ApparelList;
        public int ApparelVer = -1;
        public int ApparelCount = -1;
        public bool HasNormalOrHolderHeld;
        public Thing[] RareHeld = Array.Empty<Thing>();
        public Thing[] LongHeld = Array.Empty<Thing>();
    }

    private sealed class WoCompPlan
    {
        public List<WorldObjectComp>? SourceList;
        public int Version;
        public int Count;
        public int Epoch;
        public WorldObjectComp[] ActiveTick = Array.Empty<WorldObjectComp>();
        public WorldObjectComp[] ActiveInterval = Array.Empty<WorldObjectComp>();
    }

    private static readonly ConditionalWeakTable<WorldObjectsHolder, HolderPlan> HolderPlans = new();
    private static readonly ConditionalWeakTable<WorldPawns, AliveSnapshot> AliveSnapshots = new();
    private static readonly ConditionalWeakTable<Pawn, WorldPawnFastState> PawnFastStates = new();
    private static readonly ConditionalWeakTable<WorldObject, WoCompPlan> WoCompPlans = new();
    private static readonly ConcurrentDictionary<Type, byte> TypeTierCache = new();
    private static readonly ConcurrentDictionary<Type, byte> CompTierCache = new();
    private static readonly ConcurrentDictionary<Type, bool> EmptySitePartWorkerCache = new();
    private static readonly ConcurrentDictionary<Type, bool> WoCompOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> WoCompOverridesIntervalCache = new();

    private static readonly ConcurrentDictionary<Type, bool> ThingCompOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> GeneOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> AbilityOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, bool> AbilityCompOverridesTickCache = new();
    private static readonly ConcurrentDictionary<Type, byte> HediffTickFlagsCache = new();
    private static readonly ConcurrentDictionary<Type, byte> HediffCompFlagsCache = new();

    private static AccessTools.FieldRef<WorldObjectsHolder, List<WorldObject>>? worldObjectsRef;
    private static AccessTools.FieldRef<List<WorldObject>, int>? worldObjectsVerRef;
    private static AccessTools.FieldRef<WorldObject, int>? worldObjectTickDeltaRef;
    private static AccessTools.FieldRef<WorldObject, List<WorldObjectComp>>? worldObjectCompsRef;
    private static AccessTools.FieldRef<List<WorldObjectComp>, int>? worldObjectCompVerRef;
    private static AccessTools.FieldRef<Settlement_TraderTracker, ThingOwner<Thing>?>? settlementTraderStockRef;

    private static AccessTools.FieldRef<WorldPawns, HashSet<Pawn>>? pawnsAliveRef;
    private static AccessTools.FieldRef<HashSet<Pawn>, int>? pawnsAliveVerRef;
    private static AccessTools.FieldRef<WorldPawns, HashSet<Pawn>>? pawnsDeadRef;
    private static AccessTools.FieldRef<List<Pawn>>? tmpPawnsToTickRef;
    private static AccessTools.FieldRef<List<Pawn>>? tmpPawnsToRemoveRef;
    private static Func<WorldPawns, Pawn, bool>? shouldAutoTendFn;
    private static Action<WorldPawns>? doMothballFn;

    private static AccessTools.FieldRef<Thing, int>? thingTickDeltaRef;
    private static Func<Thing, int>? maxTickRateFn;
    private static Func<Thing, int>? minTickRateFn;
    private static AccessTools.FieldRef<ThingWithComps, List<ThingComp>?>? twcCompsRef;
    private static AccessTools.FieldRef<List<ThingComp>, int>? compListVerRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoRef;
    private static AccessTools.FieldRef<List<Gene>, int>? geneListVerRef;
    private static AccessTools.FieldRef<List<Hediff>, int>? hediffListVerRef;
    private static AccessTools.FieldRef<Pawn_InventoryTracker, bool>? invUnloadRef;
    private static AccessTools.FieldRef<List<Thing>, int>? thingListVerRef;
    private static AccessTools.FieldRef<List<ThingWithComps>, int>? twcListVerRef;
    private static AccessTools.FieldRef<List<Apparel>, int>? apparelListVerRef;
    private static AccessTools.FieldRef<Ability, VerbTracker?>? abilVerbTrackerRef;
    private static AccessTools.FieldRef<Ability, bool>? abilInCooldownRef;
    private static AccessTools.FieldRef<Ability, int>? abilCooldownEndRef;
    private static AccessTools.FieldRef<Ability, bool>? abilWasCastingRef;
    private static AccessTools.FieldRef<Ability, Effecter?>? abilWarmupEffecterRef;
    private static AccessTools.FieldRef<Ability, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? abilEffectersRef;
    private static AccessTools.FieldRef<VerbTracker, List<Verb>?>? trackerVerbsRef;
    private static AccessTools.FieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? verbEffectersRef;
    private static Func<PawnRenderer, IList?>? getEffecterPairsFn;

    private static MethodInfo? mThingDoTick;
    private static MethodInfo? mPawnTick;
    private static MethodInfo? mTwcTick;
    private static MethodInfo? mThingCompTick;
    private static MethodInfo? mHediffTick;
    private static MethodInfo? mHediffPostTick;
    private static MethodInfo? mHediffShouldRemove;
    private static MethodInfo? mHediffCompPostTick;
    private static MethodInfo? mHediffCompShouldRemove;
    private static MethodInfo? mGeneTick;
    private static MethodInfo? mHealthTick;
    private static MethodInfo? mEquipTick;
    private static MethodInfo? mAbilTick;
    private static MethodInfo? mAbilityTick;
    private static MethodInfo? mAbilityCompTick;
    private static MethodInfo? mInvTick;
    private static MethodInfo? mGeneTrackerTick;
    private static MethodInfo? mEffectersTick;
    private static MethodInfo? mVerbsTick;
    private static MethodInfo? mVerbTick;

    private static bool worldPawnFastReady;
    private static volatile bool canFastSkipWorldPawns;
    private static volatile bool foreignHealthTick;
    private static volatile bool foreignHediffShouldRemove;

    private static AccessTools.FieldRef<Faction, int>? naturalGoodwillTimerRef;

    private static readonly HashSet<WorldObject> TickedMapOrSelected = new(8);
    private static int classEpoch = 1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastWorldTick).SubId;

        // Sub-patch A: WorldObjectsHolder.WorldObjectsHolderTick (coexists cleanly with WOWGAG GppWorldIdle)
        worldObjectsRef = ReflectionUtil.TryFieldRef<WorldObjectsHolder, List<WorldObject>>("worldObjects")
            ?? throw new InvalidOperationException("WorldObjectsHolder.worldObjects not found.");
        worldObjectsVerRef = ReflectionUtil.TryListVersionRef<WorldObject>()
            ?? throw new InvalidOperationException("List<WorldObject>._version not found.");
        worldObjectTickDeltaRef = ReflectionUtil.TryFieldRef<WorldObject, int>("tickDelta")
            ?? throw new InvalidOperationException("WorldObject.tickDelta not found.");
        worldObjectCompsRef = ReflectionUtil.TryFieldRef<WorldObject, List<WorldObjectComp>>("comps")
            ?? throw new InvalidOperationException("WorldObject.comps not found.");
        settlementTraderStockRef = ReflectionUtil.TryFieldRef<Settlement_TraderTracker, ThingOwner<Thing>?>("stock");

        MethodInfo? mHolderTick = AccessTools.DeclaredMethod(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick));
        if (mHolderTick != null)
        {
            var hWo = new Harmony(baseId + ".worldobjects");
            hWo.Patch(mHolderTick, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(WorldObjectsHolderTickPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHolderTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWo);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, AccessTools.DeclaredMethod(typeof(WorldObject), nameof(WorldObject.DoTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWo);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, AccessTools.DeclaredMethod(typeof(WorldObject), "Tick"), GuardMode.StepAsideOnAnyForeignPatch, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWo);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, AccessTools.DeclaredMethod(typeof(WorldObject), "TickInterval", new[] { typeof(int) }), GuardMode.StepAsideOnAnyForeignPatch, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWo);
        }

        // Sub-patch B: WorldPawns.WorldPawnsTick
        pawnsAliveRef = ReflectionUtil.TryFieldRef<WorldPawns, HashSet<Pawn>>("pawnsAlive")
            ?? throw new InvalidOperationException("WorldPawns.pawnsAlive not found.");
        pawnsAliveVerRef = ReflectionUtil.TryHashSetVersionRef<Pawn>();
        pawnsDeadRef = ReflectionUtil.TryFieldRef<WorldPawns, HashSet<Pawn>>("pawnsDead")
            ?? throw new InvalidOperationException("WorldPawns.pawnsDead not found.");

        FieldInfo? fTmpTick = AccessTools.Field(typeof(WorldPawns), "tmpPawnsToTick");
        FieldInfo? fTmpRemove = AccessTools.Field(typeof(WorldPawns), "tmpPawnsToRemove");
        MethodInfo? mAutoTend = AccessTools.DeclaredMethod(typeof(WorldPawns), "ShouldAutoTendTo", new[] { typeof(Pawn) });
        MethodInfo? mMothball = AccessTools.DeclaredMethod(typeof(WorldPawns), "DoMothballProcessing");
        MethodInfo? mWpTick = AccessTools.DeclaredMethod(typeof(WorldPawns), nameof(WorldPawns.WorldPawnsTick));

        if (fTmpTick != null && fTmpRemove != null && mAutoTend != null && mMothball != null && mWpTick != null)
        {
            tmpPawnsToTickRef = AccessTools.StaticFieldRefAccess<List<Pawn>>(fTmpTick);
            tmpPawnsToRemoveRef = AccessTools.StaticFieldRefAccess<List<Pawn>>(fTmpRemove);
            shouldAutoTendFn = (Func<WorldPawns, Pawn, bool>)mAutoTend.CreateDelegate(typeof(Func<WorldPawns, Pawn, bool>));
            doMothballFn = (Action<WorldPawns>)mMothball.CreateDelegate(typeof(Action<WorldPawns>));

            var hWp = new Harmony(baseId + ".worldpawns");
            hWp.Patch(mWpTick, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(WorldPawnsTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mWpTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mAutoTend, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWp);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mMothball, GuardMode.StepAsideOnAnyForeignPatch, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);

            InitWorldPawnFastSkip(hWp);
        }

        // Sub-patch C: Faction.CheckReachNaturalGoodwill
        naturalGoodwillTimerRef = ReflectionUtil.TryFieldRef<Faction, int>("naturalGoodwillTimer")
            ?? throw new InvalidOperationException("Faction.naturalGoodwillTimer not found.");

        MethodInfo? mGoodwill = AccessTools.DeclaredMethod(typeof(Faction), "CheckReachNaturalGoodwill");
        if (mGoodwill != null)
        {
            var hFac = new Harmony(baseId + ".faction");
            hFac.Patch(mGoodwill, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(CheckReachNaturalGoodwillPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mGoodwill, GuardMode.StepAsideOnConflict, subHarmony: hFac);
        }

        // Sub-patches D & E: Active-only WorldObjectComp dispatch in WorldObject.Tick & TickInterval
        worldObjectCompVerRef = ReflectionUtil.TryListVersionRef<WorldObjectComp>();
        MethodInfo? mWoTick = AccessTools.DeclaredMethod(typeof(WorldObject), "Tick", Type.EmptyTypes);
        MethodInfo? mWoInt = AccessTools.DeclaredMethod(typeof(WorldObject), "TickInterval", new[] { typeof(int) });
        MethodInfo? mWoCompTick = AccessTools.DeclaredMethod(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTick));
        MethodInfo? mWoCompInt = AccessTools.DeclaredMethod(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTickInterval), new[] { typeof(int) });

        if (worldObjectCompVerRef != null && mWoTick != null)
        {
            var hWoTick = new Harmony(baseId + ".wocomptick");
            hWoTick.Patch(mWoTick, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(WorldObjectTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastWorldTick,
                mWoTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hWoTick);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mWoCompTick, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWoTick);
        }

        if (worldObjectCompVerRef != null && mWoInt != null)
        {
            var hWoInt = new Harmony(baseId + ".wocompinterval");
            hWoInt.Patch(mWoInt, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(WorldObjectTickIntervalPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastWorldTick,
                mWoInt,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hWoInt);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mWoCompInt, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWoInt);
        }

        RefreshWorldPawnFastFlags();
        CompatManager.OnAuditCompleted += OnAuditCompleted;
        GameLifecycleHooks.OnSessionReset += ResetClassification;
    }

    private static void InitWorldPawnFastSkip(Harmony hWp)
    {
        HediffSetSnapshotCache.EnsureInitialized();
        thingTickDeltaRef = ReflectionUtil.TryFieldRef<Thing, int>("tickDelta");
        MethodInfo? mMaxRate = AccessTools.PropertyGetter(typeof(Thing), "MaxTickIntervalRate");
        if (mMaxRate != null)
        {
            maxTickRateFn = (Func<Thing, int>)Delegate.CreateDelegate(typeof(Func<Thing, int>), mMaxRate);
        }
        MethodInfo? mMinRate = AccessTools.PropertyGetter(typeof(Thing), "MinTickIntervalRate");
        if (mMinRate != null)
        {
            minTickRateFn = (Func<Thing, int>)Delegate.CreateDelegate(typeof(Func<Thing, int>), mMinRate);
        }
        twcCompsRef = ReflectionUtil.TryFieldRef<ThingWithComps, List<ThingComp>?>("comps");
        compListVerRef = ReflectionUtil.TryListVersionRef<ThingComp>();
        xenoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes");
        endoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes");
        geneListVerRef = ReflectionUtil.TryListVersionRef<Gene>();
        hediffListVerRef = ReflectionUtil.TryListVersionRef<Hediff>();
        invUnloadRef = ReflectionUtil.TryFieldRef<Pawn_InventoryTracker, bool>("unloadEverything");
        thingListVerRef = ReflectionUtil.TryListVersionRef<Thing>();
        twcListVerRef = ReflectionUtil.TryListVersionRef<ThingWithComps>();
        apparelListVerRef = ReflectionUtil.TryListVersionRef<Apparel>();

        abilVerbTrackerRef = ReflectionUtil.TryFieldRef<Ability, VerbTracker?>("verbTracker");
        abilInCooldownRef = ReflectionUtil.TryFieldRef<Ability, bool>("inCooldown");
        abilCooldownEndRef = ReflectionUtil.TryFieldRef<Ability, int>("cooldownEndTick");
        abilWasCastingRef = ReflectionUtil.TryFieldRef<Ability, bool>("wasCastingOnPrevTick");
        abilWarmupEffecterRef = ReflectionUtil.TryFieldRef<Ability, Effecter?>("warmupEffecter");
        abilEffectersRef = ReflectionUtil.TryFieldRef<Ability, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters");
        trackerVerbsRef = ReflectionUtil.TryFieldRef<VerbTracker, List<Verb>?>("verbs");
        verbEffectersRef = ReflectionUtil.TryFieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters");

        FieldInfo? fEffecters = AccessTools.Field(typeof(PawnRenderer), "effecters");
        Type? statusEffType = AccessTools.TypeByName("Verse.PawnStatusEffecters");
        FieldInfo? fPairs = statusEffType != null ? AccessTools.Field(statusEffType, "pairs") : null;
        if (fEffecters != null && fPairs != null)
        {
            ParameterExpression pr = Expression.Parameter(typeof(PawnRenderer), "r");
            MemberExpression effExpr = Expression.Field(pr, fEffecters);
            MemberExpression pairsExpr = Expression.Field(effExpr, fPairs);
            UnaryExpression castExpr = Expression.Convert(pairsExpr, typeof(IList));
            getEffecterPairsFn = Expression.Lambda<Func<PawnRenderer, IList?>>(castExpr, pr).Compile();
        }

        worldPawnFastReady = thingTickDeltaRef != null
            && twcCompsRef != null
            && compListVerRef != null
            && xenoRef != null
            && endoRef != null
            && geneListVerRef != null
            && hediffListVerRef != null
            && invUnloadRef != null
            && thingListVerRef != null
            && twcListVerRef != null
            && apparelListVerRef != null
            && abilVerbTrackerRef != null
            && abilInCooldownRef != null
            && abilCooldownEndRef != null
            && abilWasCastingRef != null
            && abilWarmupEffecterRef != null
            && abilEffectersRef != null
            && trackerVerbsRef != null
            && verbEffectersRef != null
            && getEffecterPairsFn != null;

        mThingDoTick = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DoTick));
        mPawnTick = AccessTools.DeclaredMethod(typeof(Pawn), "Tick", Type.EmptyTypes);
        mTwcTick = AccessTools.DeclaredMethod(typeof(ThingWithComps), "Tick", Type.EmptyTypes);
        mThingCompTick = AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.CompTick), Type.EmptyTypes);
        mHediffTick = AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.Tick));
        mHediffPostTick = AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.PostTick));
        mHediffShouldRemove = AccessTools.PropertyGetter(typeof(Hediff), nameof(Hediff.ShouldRemove));
        mHediffCompPostTick = AccessTools.DeclaredMethod(typeof(HediffComp), nameof(HediffComp.CompPostTick));
        mHediffCompShouldRemove = AccessTools.PropertyGetter(typeof(HediffComp), nameof(HediffComp.CompShouldRemove));
        mGeneTick = AccessTools.DeclaredMethod(typeof(Gene), nameof(Gene.Tick), Type.EmptyTypes);
        mHealthTick = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick));
        mEquipTick = AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.EquipmentTrackerTick));
        mAbilTick = AccessTools.DeclaredMethod(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.AbilitiesTick));
        mAbilityTick = AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.AbilityTick));
        mAbilityCompTick = AccessTools.DeclaredMethod(typeof(AbilityComp), nameof(AbilityComp.CompTick));
        mInvTick = AccessTools.DeclaredMethod(typeof(Pawn_InventoryTracker), nameof(Pawn_InventoryTracker.InventoryTrackerTick));
        mGeneTrackerTick = AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GeneTrackerTick));
        mEffectersTick = AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.EffectersTick), new[] { typeof(bool) });
        mVerbsTick = AccessTools.DeclaredMethod(typeof(VerbTracker), nameof(VerbTracker.VerbsTick));
        mVerbTick = AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.VerbTick));

        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mThingDoTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mPawnTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mTwcTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mThingCompTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHediffTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHediffPostTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHediffShouldRemove, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHediffCompPostTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHediffCompShouldRemove, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mGeneTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHealthTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mEquipTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mAbilTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mAbilityTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mAbilityCompTick, GuardMode.ObserveCoexist, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mInvTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mGeneTrackerTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mEffectersTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mVerbsTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
        CompatManager.RegisterGuard(FeatureId.FastWorldTick, mVerbTick, GuardMode.ObserveCoexist, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hWp);
    }

    private static void RefreshWorldPawnFastFlags()
    {
        foreignHealthTick = ReflectionUtil.HasForeignPatch(mHealthTick, ReflectionUtil.WppOwnerPrefix);
        foreignHediffShouldRemove = ReflectionUtil.HasForeignPatch(mHediffShouldRemove);
        canFastSkipWorldPawns = worldPawnFastReady
            && !ReflectionUtil.HasForeignPatch(mThingDoTick)
            && !ReflectionUtil.HasForeignPatch(mPawnTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mTwcTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mThingCompTick)
            && !ReflectionUtil.HasForeignPatch(mHediffTick)
            && !ReflectionUtil.HasForeignPatch(mHediffPostTick)
            && !ReflectionUtil.HasForeignPatch(mHediffCompPostTick)
            && !ReflectionUtil.HasForeignPatch(mHediffCompShouldRemove)
            && !ReflectionUtil.HasForeignPatch(mGeneTick)
            && !ReflectionUtil.HasForeignPatch(mEquipTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mAbilTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mAbilityTick)
            && !ReflectionUtil.HasForeignPatch(mAbilityCompTick)
            && !ReflectionUtil.HasForeignPatch(mInvTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mGeneTrackerTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mEffectersTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mVerbsTick, ReflectionUtil.WppOwnerPrefix)
            && !ReflectionUtil.HasForeignPatch(mVerbTick, ReflectionUtil.WppOwnerPrefix);
    }

    private static void OnAuditCompleted()
    {
        RefreshWorldPawnFastFlags();
        ResetClassification();
    }

    private static void ResetClassification()
    {
        TypeTierCache.Clear();
        CompTierCache.Clear();
        EmptySitePartWorkerCache.Clear();
        WoCompOverridesTickCache.Clear();
        WoCompOverridesIntervalCache.Clear();
        ThingCompOverridesTickCache.Clear();
        GeneOverridesTickCache.Clear();
        AbilityOverridesTickCache.Clear();
        AbilityCompOverridesTickCache.Clear();
        HediffTickFlagsCache.Clear();
        HediffCompFlagsCache.Clear();
        AliveSnapshots.Clear();
        PawnFastStates.Clear();
        WoCompPlans.Clear();
        TickedMapOrSelected.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static bool IsKnownSafeVanillaWorldObjectType(Type type)
    {
        return type == typeof(Settlement)
            || type == typeof(DestroyedSettlement)
            || type == typeof(PeaceTalks)
            || type == typeof(MapParent)
            || type == typeof(Site)
            || type == typeof(WorldObject);
    }

    private static bool IsEmptySitePartWorker(Type workerType)
    {
        return EmptySitePartWorkerCache.GetOrAdd(workerType, static t =>
        {
            MethodInfo? m = AccessTools.Method(t, nameof(SitePartWorker.SitePartWorkerTick), new[] { typeof(SitePart) });
            return m != null && m.DeclaringType == typeof(SitePartWorker) && !ReflectionUtil.HasForeignPatch(m);
        });
    }

    private static WorldObjTier GetTypeTier(Type objType)
    {
        return (WorldObjTier)TypeTierCache.GetOrAdd(objType, static type =>
        {
            // Non-MapParent IThingHolders may tick held things directly via WorldObject.DoTick().
            if (typeof(IThingHolder).IsAssignableFrom(type) && !typeof(MapParent).IsAssignableFrom(type))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            // Any custom UpdateRateTicks (e.g., Caravan, TravellingTransporters, gravship) stays in AlwaysActive.
            MethodInfo? mRate = AccessTools.PropertyGetter(type, "UpdateRateTicks");
            if (mRate == null || mRate.DeclaringType != typeof(WorldObject) || ReflectionUtil.HasForeignPatch(mRate))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            // Custom Tick() overrides must run every tick (except vanilla Site whose empty part workers are checked per-instance).
            MethodInfo? mTick = AccessTools.Method(type, "Tick", Type.EmptyTypes);
            if (mTick == null || ReflectionUtil.HasForeignPatch(mTick, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }
            if (mTick.DeclaringType != typeof(WorldObject) && type != typeof(Site))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            if (IsKnownSafeVanillaWorldObjectType(type))
            {
                return (byte)WorldObjTier.PassiveIdle;
            }

            // Modded WorldObject subclasses that only use TickInterval(int) cleanly fit the lossless 15-tick IntervalOnly tier.
            return (byte)WorldObjTier.IntervalOnly;
        });
    }

    private static WorldObjTier GetCompTier(Type compType, out bool hasCustomTick, out bool hasForeignPatch)
    {
        byte cached = CompTierCache.GetOrAdd(compType, static t =>
        {
            MethodInfo? mTick = AccessTools.Method(t, nameof(WorldObjectComp.CompTick));
            bool foreignTick = mTick == null || ReflectionUtil.HasForeignPatch(mTick);
            bool customTick = mTick != null && mTick.DeclaringType != typeof(WorldObjectComp);

            MethodInfo? mInt = AccessTools.Method(t, nameof(WorldObjectComp.CompTickInterval), new[] { typeof(int) });
            bool foreignInt = mInt == null || ReflectionUtil.HasForeignPatch(mInt);

            if (foreignTick || foreignInt)
            {
                return (byte)(0x80 | (byte)WorldObjTier.AlwaysActive);
            }

            byte tierByte;
            if (mInt!.DeclaringType == typeof(WorldObjectComp))
            {
                tierByte = (byte)WorldObjTier.PassiveIdle;
            }
            else
            {
#pragma warning disable CS0612
                if (t == typeof(TimeoutComp)
                    || t == typeof(TimedDetectionRaids)
                    || t == typeof(FormCaravanComp)
                    || t == typeof(TimedForcedExit)
                    || t == typeof(TimedMakeFactionHostile)
                    || t == typeof(DefeatAllEnemiesQuestComp))
                {
                    tierByte = (byte)WorldObjTier.PassiveIdle;
                }
                else
                {
                    tierByte = (byte)WorldObjTier.IntervalOnly;
                }
#pragma warning restore CS0612
            }

            if (customTick)
            {
                tierByte |= 0x40;
            }
            return tierByte;
        });

        hasForeignPatch = (cached & 0x80) != 0;
        hasCustomTick = (cached & 0x40) != 0;
        return (WorldObjTier)(cached & 0x0F);
    }

    private static WorldObjTier ClassifyWorldObject(WorldObject wo, out WorldObjectComp[]? activeTickComps)
    {
        activeTickComps = null;
        if (wo == null || wo.Destroyed)
        {
            return WorldObjTier.AlwaysActive;
        }

        WorldObjTier tier = GetTypeTier(wo.GetType());
        if (tier == WorldObjTier.AlwaysActive)
        {
            return WorldObjTier.AlwaysActive;
        }

        if (wo is Site site)
        {
            List<SitePart>? parts = site.parts;
            if (parts != null)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    SitePart? part = parts[i];
                    SitePartWorker? worker = part?.def?.Worker;
                    if (worker == null || !IsEmptySitePartWorker(worker.GetType()))
                    {
                        return WorldObjTier.AlwaysActive;
                    }
                }
            }
        }

        List<WorldObjectComp>? comps = worldObjectCompsRef!(wo);
        List<WorldObjectComp>? tickComps = null;
        if (comps != null)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                WorldObjectComp? comp = comps[i];
                if (comp == null)
                {
                    continue;
                }
                WorldObjTier compTier = GetCompTier(comp.GetType(), out bool hasCustomTick, out bool hasForeignPatch);
                if (hasForeignPatch || compTier == WorldObjTier.AlwaysActive)
                {
                    return WorldObjTier.AlwaysActive;
                }
                if (hasCustomTick)
                {
                    (tickComps ??= new List<WorldObjectComp>(2)).Add(comp);
                }
                if (compTier == WorldObjTier.IntervalOnly && tier == WorldObjTier.PassiveIdle)
                {
                    tier = WorldObjTier.IntervalOnly;
                }
            }
        }

        if (tickComps != null)
        {
            activeTickComps = tickComps.ToArray();
        }
        return tier;
    }

    private static HolderPlan RebuildPlan(HolderPlan plan, List<WorldObject> all, int ver, int count, int ep, int now)
    {
        var always = new List<WorldObject>(16);
        var intervalList = new List<WorldObject>(16);
        var passive = new List<WorldObject>(count);
        var bindings = new List<CompTickBinding>(16);
        var passiveSettlements = new List<PassiveSettlementRef>(16);

        for (int i = 0; i < count; i++)
        {
            WorldObject wo = all[i];
            if (wo == null)
            {
                continue;
            }
            WorldObjTier tier = ClassifyWorldObject(wo, out WorldObjectComp[]? tickComps);
            if (tier == WorldObjTier.PassiveIdle)
            {
                int pIdx = passive.Count;
                passive.Add(wo);
                if (wo is Settlement sett)
                {
                    passiveSettlements.Add(new PassiveSettlementRef { PassiveIndex = pIdx, Sett = sett });
                }
                if (tickComps != null)
                {
                    bindings.Add(new CompTickBinding { Obj = wo, TickComps = tickComps });
                }
            }
            else if (tier == WorldObjTier.IntervalOnly)
            {
                intervalList.Add(wo);
                if (tickComps != null)
                {
                    bindings.Add(new CompTickBinding { Obj = wo, TickComps = tickComps });
                }
            }
            else
            {
                always.Add(wo);
            }
        }

        var oldLast = new Dictionary<WorldObject, int>(plan.IntervalLastTick.Length + plan.PassiveLastTick.Length);
        for (int i = 0; i < plan.IntervalOnly.Length; i++)
        {
            if (plan.IntervalOnly[i] != null)
            {
                oldLast[plan.IntervalOnly[i]] = plan.IntervalLastTick[i];
            }
        }
        for (int i = 0; i < plan.Passive.Length; i++)
        {
            if (plan.Passive[i] != null)
            {
                oldLast[plan.Passive[i]] = plan.PassiveLastTick[i];
            }
        }

        plan.SourceList = all;
        plan.Version = ver;
        plan.Count = count;
        plan.Epoch = ep;
        plan.AlwaysActive = always.Count > 0 ? always.ToArray() : Array.Empty<WorldObject>();
        plan.IntervalOnly = intervalList.Count > 0 ? intervalList.ToArray() : Array.Empty<WorldObject>();
        plan.Passive = passive.Count > 0 ? passive.ToArray() : Array.Empty<WorldObject>();
        plan.CompTickBindings = bindings.Count > 0 ? bindings.ToArray() : Array.Empty<CompTickBinding>();
        plan.PassiveSettlements = passiveSettlements.Count > 0 ? passiveSettlements.ToArray() : Array.Empty<PassiveSettlementRef>();
        plan.IntervalLastTick = new int[plan.IntervalOnly.Length];
        plan.PassiveLastTick = new int[plan.Passive.Length];
        plan.ManagedIndex.Clear();

        for (int i = 0; i < plan.IntervalOnly.Length; i++)
        {
            WorldObject wo = plan.IntervalOnly[i];
            plan.ManagedIndex[wo] = i;
            plan.IntervalLastTick[i] = oldLast.TryGetValue(wo, out int prevTick) ? prevTick : now;
        }
        for (int i = 0; i < plan.Passive.Length; i++)
        {
            WorldObject wo = plan.Passive[i];
            plan.ManagedIndex[wo] = ~i;
            plan.PassiveLastTick[i] = oldLast.TryGetValue(wo, out int prevTick) ? prevTick : now;
        }

        return plan;
    }

    private static void TickStaggeredSlice(
        WorldObject[] items,
        int[] lastTicks,
        int now,
        int interval,
        bool forceAllEveryTick)
    {
        int len = items.Length;
        if (len == 0)
        {
            return;
        }

        if (forceAllEveryTick || interval <= 1)
        {
            for (int i = 0; i < len; i++)
            {
                WorldObject wo = items[i];
                if (wo.Destroyed || !TickedMapOrSelected.Add(wo))
                {
                    lastTicks[i] = now;
                    continue;
                }
                int prev = lastTicks[i];
                int elapsed = (prev > 0 && now > prev) ? Math.Min(now - prev, 250) : 1;
                lastTicks[i] = now;
                if (elapsed > 1)
                {
                    ref int td = ref worldObjectTickDeltaRef!(wo);
                    td += elapsed - 1;
                }
                wo.DoTick();
            }
            return;
        }

        int slot = now % interval;
        if (slot < 0)
        {
            slot += interval;
        }

        for (int i = slot; i < len; i += interval)
        {
            WorldObject wo = items[i];
            if (wo.Destroyed || !TickedMapOrSelected.Add(wo))
            {
                lastTicks[i] = now;
                continue;
            }

            int prev = lastTicks[i];
            int elapsed = (prev > 0 && now > prev) ? Math.Min(now - prev, interval * 2) : interval;
            lastTicks[i] = now;

            if (elapsed > 1)
            {
                ref int td = ref worldObjectTickDeltaRef!(wo);
                td += elapsed - 1;
            }
            wo.DoTick();
        }
    }

    private static bool WorldObjectsHolderTickPrefix(WorldObjectsHolder __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            List<WorldObject> list = worldObjectsRef!(__instance);
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            int ver = worldObjectsVerRef!(list);
            int ep = Volatile.Read(ref classEpoch);
            int now = GenTicks.TicksGame;

            HolderPlan plan = HolderPlans.GetOrCreateValue(__instance);
            if (!ReferenceEquals(plan.SourceList, list) || plan.Version != ver || plan.Count != count || plan.Epoch != ep)
            {
                RebuildPlan(plan, list, ver, count, ep, now);
            }

            WorldObject[] always = plan.AlwaysActive;
            for (int i = 0; i < always.Length; i++)
            {
                WorldObject wo = always[i];
                if (!wo.Destroyed)
                {
                    wo.DoTick();
                }
            }

            TickedMapOrSelected.Clear();

            List<Map>? maps = Find.Maps;
            if (maps != null)
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    MapParent? parent = maps[i]?.Parent;
                    if (parent != null && !parent.Destroyed && plan.ManagedIndex.TryGetValue(parent, out int encodedIdx))
                    {
                        if (TickedMapOrSelected.Add(parent))
                        {
                            StampManagedLastTick(plan, encodedIdx, now);
                            parent.DoTick();
                        }
                    }
                }
            }

            bool worldSelected = WorldRendererUtility.WorldSelected;
            if (worldSelected)
            {
                WorldObject? sel = Find.WorldSelector?.SingleSelectedObject;
                if (sel != null && !sel.Destroyed && plan.ManagedIndex.TryGetValue(sel, out int encodedIdx) && TickedMapOrSelected.Add(sel))
                {
                    StampManagedLastTick(plan, encodedIdx, now);
                    sel.DoTick();
                }
            }

            // Tier 2 (IntervalOnly): 100% lossless 15-tick off-screen / every-tick world-selected cadence.
            TickStaggeredSlice(plan.IntervalOnly, plan.IntervalLastTick, now, 15, forceAllEveryTick: worldSelected);

            // Settlements with live trader stocks run at least on the 15-tick cadence so TraderTrackerTicks stay exact.
            PassiveSettlementRef[] passSetts = plan.PassiveSettlements;
            if (passSetts.Length > 0 && settlementTraderStockRef != null)
            {
                for (int i = 0; i < passSetts.Length; i++)
                {
                    PassiveSettlementRef ps = passSetts[i];
                    Settlement sett = ps.Sett;
                    Settlement_TraderTracker? tr = sett.trader;
                    if (tr == null || sett.Destroyed || settlementTraderStockRef(tr) == null)
                    {
                        continue;
                    }
                    int pIdx = ps.PassiveIndex;
                    int prev = plan.PassiveLastTick[pIdx];
                    int elapsed = (prev > 0 && now > prev) ? now - prev : 15;
                    if (elapsed >= 15 && TickedMapOrSelected.Add(sett))
                    {
                        plan.PassiveLastTick[pIdx] = now;
                        int capped = Math.Min(elapsed, 250);
                        if (capped > 1)
                        {
                            ref int td = ref worldObjectTickDeltaRef!(sett);
                            td += capped - 1;
                        }
                        sett.DoTick();
                    }
                }
            }

            // Tier 3 (PassiveIdle): configurable interval (default 180, lossless 15).
            int passiveInterval = Math.Clamp(UnleashedOptimizerMod.Settings?.WorldObjectTickInterval ?? 180, 1, 250);
            TickStaggeredSlice(plan.Passive, plan.PassiveLastTick, now, passiveInterval, forceAllEveryTick: false);

            // Run active custom CompTick() overrides on off-tick cycles without triggering full DoTick().
            CompTickBinding[] compBindings = plan.CompTickBindings;
            for (int i = 0; i < compBindings.Length; i++)
            {
                CompTickBinding binding = compBindings[i];
                if (!binding.Obj.Destroyed && !TickedMapOrSelected.Contains(binding.Obj))
                {
                    WorldObjectComp[] tc = binding.TickComps;
                    for (int j = 0; j < tc.Length; j++)
                    {
                        tc[j].CompTick();
                    }
                }
            }

            if (plan.Passive.Length > 0 || (plan.IntervalOnly.Length > 0 && !worldSelected))
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
            }
            else
            {
                CompatManager.RecordHit(FeatureId.FastWorldTick);
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StampManagedLastTick(HolderPlan plan, int encodedIdx, int now)
    {
        if (encodedIdx >= 0)
        {
            plan.IntervalLastTick[encodedIdx] = now;
        }
        else
        {
            plan.PassiveLastTick[~encodedIdx] = now;
        }
    }

    // --- WorldPawns 14/15 Idle DoTick Bypass ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ThingCompOverridesTick(Type t)
    {
        return ThingCompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(ThingComp.CompTick), Type.EmptyTypes);
            return m != null && (m.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool GeneOverridesTick(Type t)
    {
        return GeneOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Gene.Tick), Type.EmptyTypes);
            return m != null && (m.DeclaringType != typeof(Gene) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AbilityOverridesTick(Type t)
    {
        return AbilityOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Ability.AbilityTick));
            return m != null && (m.DeclaringType != typeof(Ability) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AbilityCompOverridesTick(Type t)
    {
        return AbilityCompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(AbilityComp.CompTick));
            return m != null && (m.DeclaringType != typeof(AbilityComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetHediffFlags(Type t)
    {
        return HediffTickFlagsCache.GetOrAdd(t, static type =>
        {
            MethodInfo? mTick = AccessTools.Method(type, nameof(Hediff.Tick));
            bool tick = mTick != null && (mTick.DeclaringType != typeof(Hediff) || ReflectionUtil.HasForeignPatch(mTick));

            MethodInfo? mPost = AccessTools.Method(type, nameof(Hediff.PostTick));
            bool post = mPost != null
                && ((mPost.DeclaringType != typeof(Hediff) && mPost.DeclaringType != typeof(HediffWithComps))
                    || ReflectionUtil.HasForeignPatch(mPost));

            MethodInfo? mRem = AccessTools.PropertyGetter(type, nameof(Hediff.ShouldRemove));
            bool rem = mRem != null
                && ((mRem.DeclaringType != typeof(Hediff)
                        && mRem.DeclaringType != typeof(HediffWithComps)
                        && mRem.DeclaringType != typeof(Hediff_MissingPart))
                    || (mRem.DeclaringType == typeof(Hediff_MissingPart) && ReflectionUtil.HasForeignPatch(mRem)));

            return (byte)((tick || post ? 1 : 0) | (rem ? 2 : 0));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    private static bool CheckPawnHasActiveComps(Pawn p, WorldPawnFastState st, int ep)
    {
        List<ThingComp>? comps = twcCompsRef!(p);
        if (comps == null || comps.Count == 0)
        {
            return false;
        }
        int count = comps.Count;
        int ver = compListVerRef!(comps);
        if (ReferenceEquals(st.CompList, comps) && st.CompVer == ver && st.CompCount == count && st.CompEpoch == ep)
        {
            return st.HasActiveCompTick;
        }

        bool active = false;
        for (int i = 0; i < count; i++)
        {
            ThingComp? c = comps[i];
            if (c != null && ThingCompOverridesTick(c.GetType()))
            {
                active = true;
                break;
            }
        }
        st.CompList = comps;
        st.CompVer = ver;
        st.CompCount = count;
        st.CompEpoch = ep;
        st.HasActiveCompTick = active;
        return active;
    }

    private static bool CheckPawnHasActiveGenes(Pawn p, WorldPawnFastState st, int ep)
    {
        Pawn_GeneTracker? genes = p.genes;
        if (!ModLister.BiotechInstalled || genes == null)
        {
            return false;
        }

        List<Gene> xeno = xenoRef!(genes);
        List<Gene> endo = endoRef!(genes);
        int xc = xeno.Count;
        int ec = endo.Count;
        if (xc == 0 && ec == 0)
        {
            return false;
        }

        int xv = geneListVerRef!(xeno);
        int ev = geneListVerRef!(endo);
        if (ReferenceEquals(st.XenoList, xeno)
            && ReferenceEquals(st.EndoList, endo)
            && st.XenoVer == xv
            && st.XenoCount == xc
            && st.EndoVer == ev
            && st.EndoCount == ec
            && st.GeneEpoch == ep)
        {
            return st.HasActiveGeneTick;
        }

        bool active = false;
        for (int i = 0; i < xc; i++)
        {
            Gene? g = xeno[i];
            if (g != null && GeneOverridesTick(g.GetType()))
            {
                active = true;
                break;
            }
        }
        if (!active)
        {
            for (int i = 0; i < ec; i++)
            {
                Gene? g = endo[i];
                if (g != null && GeneOverridesTick(g.GetType()))
                {
                    active = true;
                    break;
                }
            }
        }

        st.XenoList = xeno;
        st.EndoList = endo;
        st.XenoVer = xv;
        st.XenoCount = xc;
        st.EndoVer = ev;
        st.EndoCount = ec;
        st.GeneEpoch = ep;
        st.HasActiveGeneTick = active;
        return active;
    }

    private static bool CheckPawnHasActiveHealth(Pawn p, WorldPawnFastState st, int ep)
    {
        Pawn_HealthTracker? health = p.health;
        if (health == null || health.Dead)
        {
            return false;
        }
        HediffSet? hs = health.hediffSet;
        if (hs == null)
        {
            return false;
        }
        List<Hediff> hediffs = hs.hediffs;
        int count = hediffs.Count;
        if (count == 0)
        {
            return false;
        }

        int ver = hediffListVerRef!(hediffs);
        if (!ReferenceEquals(st.HediffList, hediffs)
            || st.HediffVer != ver
            || st.HediffCount != count
            || st.HediffEpoch != ep)
        {
            bool active = false;
            List<Hediff>? passive = null;
            bool extRem = foreignHediffShouldRemove;

            for (int i = 0; i < count; i++)
            {
                Hediff? h = hediffs[i];
                if (h == null)
                {
                    continue;
                }
                byte hf = GetHediffFlags(h.GetType());
                if (hf != 0)
                {
                    active = true;
                    break;
                }
                if (h is HediffWithComps hwc && hwc.comps != null)
                {
                    List<HediffComp> hComps = hwc.comps;
                    for (int j = 0; j < hComps.Count; j++)
                    {
                        HediffComp? c = hComps[j];
                        if (c == null)
                        {
                            continue;
                        }
                        if (c is HediffComp_TendDuration td)
                        {
                            if (!td.TProps.TendIsPermanent || td.TProps.disappearsAtTotalTendQuality >= 0)
                            {
                                active = true;
                                break;
                            }
                        }
                        else if (GetHediffCompFlags(c.GetType()) != 0)
                        {
                            active = true;
                            break;
                        }
                    }
                    if (active)
                    {
                        break;
                    }
                }
                if (extRem || h is not Hediff_MissingPart)
                {
                    (passive ??= new List<Hediff>(4)).Add(h);
                }
            }

            st.HediffList = hediffs;
            st.HediffVer = ver;
            st.HediffCount = count;
            st.HediffEpoch = ep;
            st.HasActiveHealthTick = active;
            st.PassiveHediffs = passive != null ? passive.ToArray() : Array.Empty<Hediff>();
        }

        if (st.HasActiveHealthTick)
        {
            return true;
        }

        Hediff[] passArr = st.PassiveHediffs;
        for (int i = 0; i < passArr.Length; i++)
        {
            if (passArr[i].Severity <= 0f)
            {
                return true;
            }
        }
        return false;
    }

    private static void EnsureHeldItemsCache(Pawn p, WorldPawnFastState st)
    {
        List<Thing>? inv = p.inventory?.innerContainer?.InnerListForReading;
        List<Thing>? carry = p.carryTracker?.innerContainer?.InnerListForReading;
        List<ThingWithComps>? equip = p.equipment?.AllEquipmentListForReading;
        List<Apparel>? app = p.apparel?.WornApparel;

        int invVer = inv != null ? thingListVerRef!(inv) : 0;
        int invCount = inv?.Count ?? 0;
        int carryVer = carry != null ? thingListVerRef!(carry) : 0;
        int carryCount = carry?.Count ?? 0;
        int equipVer = equip != null ? twcListVerRef!(equip) : 0;
        int equipCount = equip?.Count ?? 0;
        int appVer = app != null ? apparelListVerRef!(app) : 0;
        int appCount = app?.Count ?? 0;

        if (st.HeldInit
            && ReferenceEquals(st.InvList, inv) && st.InvVer == invVer && st.InvCount == invCount
            && ReferenceEquals(st.CarryList, carry) && st.CarryVer == carryVer && st.CarryCount == carryCount
            && ReferenceEquals(st.EquipList, equip) && st.EquipVer == equipVer && st.EquipCount == equipCount
            && ReferenceEquals(st.ApparelList, app) && st.ApparelVer == appVer && st.ApparelCount == appCount)
        {
            return;
        }

        bool normalOrHolder = false;
        List<Thing>? rare = null;
        List<Thing>? longList = null;

        void InspectThing(Thing? t)
        {
            if (t == null || t.Destroyed)
            {
                return;
            }
            if (t is IThingHolder || t.def.tickerType == TickerType.Normal)
            {
                normalOrHolder = true;
                return;
            }
            if (t.def.tickerType == TickerType.Rare)
            {
                (rare ??= new List<Thing>(4)).Add(t);
            }
            else if (t.def.tickerType == TickerType.Long)
            {
                (longList ??= new List<Thing>(4)).Add(t);
            }
        }

        for (int i = 0; i < invCount && !normalOrHolder; i++) InspectThing(inv![i]);
        for (int i = 0; i < carryCount && !normalOrHolder; i++) InspectThing(carry![i]);
        for (int i = 0; i < equipCount && !normalOrHolder; i++) InspectThing(equip![i]);
        for (int i = 0; i < appCount && !normalOrHolder; i++) InspectThing(app![i]);

        st.HeldInit = true;
        st.InvList = inv; st.InvVer = invVer; st.InvCount = invCount;
        st.CarryList = carry; st.CarryVer = carryVer; st.CarryCount = carryCount;
        st.EquipList = equip; st.EquipVer = equipVer; st.EquipCount = equipCount;
        st.ApparelList = app; st.ApparelVer = appVer; st.ApparelCount = appCount;
        st.HasNormalOrHolderHeld = normalOrHolder;
        st.RareHeld = (!normalOrHolder && rare != null) ? rare.ToArray() : Array.Empty<Thing>();
        st.LongHeld = (!normalOrHolder && longList != null) ? longList.ToArray() : Array.Empty<Thing>();
    }

    private static bool HasActiveEquipmentVerb(Pawn p)
    {
        List<ThingWithComps>? equip = p.equipment?.AllEquipmentListForReading;
        if (equip == null || equip.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < equip.Count; i++)
        {
            CompEquippable? eq = equip[i]?.GetComp<CompEquippable>();
            if (eq?.VerbTracker == null)
            {
                continue;
            }
            List<Verb>? verbs = trackerVerbsRef!(eq.VerbTracker);
            if (verbs == null)
            {
                continue;
            }
            for (int j = 0; j < verbs.Count; j++)
            {
                Verb v = verbs[j];
                if (v.state == VerbState.Bursting || verbEffectersRef!(v).Count > 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasActiveAbility(Pawn p, int now)
    {
        List<Ability>? all = p.abilities?.AllAbilitiesForReading;
        if (all == null || all.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < all.Count; i++)
        {
            Ability a = all[i];
            if (abilWasCastingRef!(a)
                || (abilInCooldownRef!(a) && now >= abilCooldownEndRef!(a))
                || abilWarmupEffecterRef!(a) != null
                || abilEffectersRef!(a).Count > 0
                || AbilityOverridesTick(a.GetType()))
            {
                return true;
            }

            List<AbilityComp>? aComps = a.comps;
            if (aComps != null)
            {
                for (int j = 0; j < aComps.Count; j++)
                {
                    AbilityComp? c = aComps[j];
                    if (c != null && AbilityCompOverridesTick(c.GetType()))
                    {
                        return true;
                    }
                }
            }

            VerbTracker? vt = abilVerbTrackerRef!(a);
            if (vt != null)
            {
                List<Verb>? verbs = trackerVerbsRef!(vt);
                if (verbs != null)
                {
                    for (int j = 0; j < verbs.Count; j++)
                    {
                        Verb v = verbs[j];
                        if (v.state == VerbState.Bursting || verbEffectersRef!(v).Count > 0)
                        {
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    private static bool TryFastSkipWorldPawnDoTick(Pawn p, int now)
    {
        if (!canFastSkipWorldPawns
            || p == null
            || p.Destroyed
            || p.Spawned
            || p.MapHeld != null
            || p.GetType() != typeof(Pawn)
            || p.def.tickerType != TickerType.Normal)
        {
            return false;
        }

        int maxRate = maxTickRateFn != null ? maxTickRateFn(p) : 15;
        int minRate = minTickRateFn != null ? minTickRateFn(p) : 1;
        int interval = Mathf.Min(Mathf.Max(p.UpdateRateTicks, minRate), maxRate);
        if (interval < 1) interval = 1;

        ref int td = ref thingTickDeltaRef!(p);
        int nextTd = td + 1;
        if (nextTd >= interval || GenTicks.IsTickInterval(p.thingIDNumber.HashOffset(), interval) || p.IsHashIntervalTick(250))
        {
            return false;
        }

        int ep = Volatile.Read(ref classEpoch);
        WorldPawnFastState st = PawnFastStates.GetOrCreateValue(p);

        if (CheckPawnHasActiveComps(p, st, ep))
        {
            return false;
        }

        EnsureHeldItemsCache(p, st);
        if (st.HasNormalOrHolderHeld)
        {
            return false;
        }

        Thing[] rareHeld = st.RareHeld;
        for (int i = 0; i < rareHeld.Length; i++)
        {
            Thing item = rareHeld[i];
            if (!item.Destroyed && item.IsHashIntervalTick(250))
            {
                return false;
            }
        }

        Thing[] longHeld = st.LongHeld;
        for (int i = 0; i < longHeld.Length; i++)
        {
            Thing item = longHeld[i];
            if (!item.Destroyed && item.IsHashIntervalTick(2000))
            {
                return false;
            }
        }

        PawnRenderer? ren = p.Drawer?.renderer;
        if (ren != null && getEffecterPairsFn!(ren) is { Count: > 0 })
        {
            return false;
        }

        bool needsNonSuspWork = CheckPawnHasActiveGenes(p, st, ep)
            || (p.inventory != null && invUnloadRef!(p.inventory))
            || CheckPawnHasActiveHealth(p, st, ep)
            || HasActiveEquipmentVerb(p)
            || HasActiveAbility(p, now);

        if (needsNonSuspWork)
        {
            if (!p.Suspended)
            {
                return false;
            }
        }
        else if (foreignHealthTick)
        {
            if (!p.Suspended && p.health != null)
            {
                p.health.HealthTick();
            }
        }

        td = nextTd;
        return true;
    }

    private static bool WorldPawnsTickPrefix(WorldPawns __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            int ticksGame = Find.TickManager.TicksGame;
            bool anyPawnSkipped = false;
            HashSet<Pawn> alive = pawnsAliveRef!(__instance);
            int aliveCount = alive.Count;
            if (aliveCount > 0)
            {
                Func<WorldPawns, Pawn, bool> autoTend = shouldAutoTendFn!;
                if (pawnsAliveVerRef != null)
                {
                    int ver = pawnsAliveVerRef(alive);
                    AliveSnapshot snap = AliveSnapshots.GetOrCreateValue(__instance);
                    if (!ReferenceEquals(snap.SourceSet, alive) || snap.Version != ver || snap.Count != aliveCount)
                    {
                        Pawn[] rebuilt = new Pawn[aliveCount];
                        alive.CopyTo(rebuilt);
                        snap.SourceSet = alive;
                        snap.Version = ver;
                        snap.Count = aliveCount;
                        snap.Pawns = rebuilt;
                    }

                    Pawn[] pawns = snap.Pawns;
                    for (int i = 0; i < pawns.Length; i++)
                    {
                        Pawn p = pawns[i];
                        try
                        {
                            if (TryFastSkipWorldPawnDoTick(p, ticksGame))
                            {
                                anyPawnSkipped = true;
                            }
                            else
                            {
                                p.DoTick();
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.ErrorOnce($"Exception ticking world pawn {p.ToStringSafe()}. Suppressing further errors. {ex}", p.thingIDNumber ^ 0x4475CF1F);
                        }

                        try
                        {
                            if (!p.Dead && !p.Destroyed && p.IsHashIntervalTick(7500) && autoTend(__instance, p))
                            {
                                TendUtility.DoTend(null, p, null);
                                GeneUtility.SatisfyChemicalGenes(p);
                            }
                        }
                        catch (Exception ex2)
                        {
                            Log.ErrorOnce($"Exception tending to a world pawn {p.ToStringSafe()}. Suppressing further errors. {ex2}", p.thingIDNumber ^ 0x85C154);
                        }
                    }
                }
                else
                {
                    List<Pawn> tmpTick = tmpPawnsToTickRef!();
                    tmpTick.Clear();
                    tmpTick.AddRange(alive);

                    for (int i = 0; i < tmpTick.Count; i++)
                    {
                        Pawn p = tmpTick[i];
                        try
                        {
                            if (TryFastSkipWorldPawnDoTick(p, ticksGame))
                            {
                                anyPawnSkipped = true;
                            }
                            else
                            {
                                p.DoTick();
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.ErrorOnce($"Exception ticking world pawn {p.ToStringSafe()}. Suppressing further errors. {ex}", p.thingIDNumber ^ 0x4475CF1F);
                        }

                        try
                        {
                            if (!p.Dead && !p.Destroyed && p.IsHashIntervalTick(7500) && autoTend(__instance, p))
                            {
                                TendUtility.DoTend(null, p, null);
                                GeneUtility.SatisfyChemicalGenes(p);
                            }
                        }
                        catch (Exception ex2)
                        {
                            Log.ErrorOnce($"Exception tending to a world pawn {p.ToStringSafe()}. Suppressing further errors. {ex2}", p.thingIDNumber ^ 0x85C154);
                        }
                    }
                    tmpTick.Clear();
                }
            }

            if (anyPawnSkipped)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
            }

            if (ticksGame % 15000 == 0)
            {
                doMothballFn!(__instance);
            }

            // Dead world pawn null/discarded sanity sweep only needs periodic execution instead of scanning the full HashSet every tick.
            if (ticksGame % 250 == 0)
            {
                HashSet<Pawn> dead = pawnsDeadRef!(__instance);
                if (dead.Count > 0)
                {
                    List<Pawn> tmpRem = tmpPawnsToRemoveRef!();
                    tmpRem.Clear();
                    foreach (Pawn item in dead)
                    {
                        if (item == null)
                        {
                            Log.ErrorOnce("Dead null world pawn detected, discarding.", 94424128);
                            tmpRem.Add(item!);
                        }
                        else if (item.Discarded)
                        {
                            Log.Error($"World pawn {item} has been discarded while still being a world pawn. This should never happen, because discard destroy mode means that the pawn is no longer managed by anything. Pawn should have been removed from the world first.");
                            tmpRem.Add(item);
                        }
                    }
                    for (int j = 0; j < tmpRem.Count; j++)
                    {
                        dead.Remove(tmpRem[j]);
                    }
                    tmpRem.Clear();
                }
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
            }

            try
            {
                __instance.gc.WorldPawnGCTick();
            }
            catch (Exception ex3)
            {
                Log.Error("Error in WorldPawnGCTick(): " + ex3);
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }

    private static bool CheckReachNaturalGoodwillPrefix(Faction __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            if (__instance.IsPlayer || !__instance.HasGoodwill || __instance.def.permanentEnemy)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            if (((GenTicks.TicksGame + __instance.loadID) & 63) != 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            Faction? player = Faction.OfPlayerSilentFail;
            if (player == null)
            {
                return false;
            }

            int baseGoodwill = __instance.BaseGoodwillWith(player);
            int nat = __instance.NaturalGoodwill;
            int min = nat - 50;
            int max = nat + 50;

            ref int timer = ref naturalGoodwillTimerRef!(__instance);
            if (baseGoodwill >= min && baseGoodwill <= max)
            {
                timer = 0;
                CompatManager.RecordHit(FeatureId.FastWorldTick);
                return false;
            }

            timer += 64;
            if (baseGoodwill < min)
            {
                if (timer >= 3000000)
                {
                    __instance.TryAffectGoodwillWith(
                        player,
                        Mathf.Min(10, min - baseGoodwill),
                        canSendMessage: true,
                        canSendHostilityLetter: !__instance.temporary,
                        reason: HistoryEventDefOf.ReachNaturalGoodwill);
                    timer = 0;
                }
            }
            else if (timer >= 3000000)
            {
                __instance.TryAffectGoodwillWith(
                    player,
                    -Mathf.Min(10, baseGoodwill - max),
                    canSendMessage: true,
                    canSendHostilityLetter: !__instance.temporary,
                    reason: HistoryEventDefOf.ReachNaturalGoodwill);
                timer = 0;
            }

            CompatManager.RecordHit(FeatureId.FastWorldTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }

    private static bool WoCompOverridesTick(Type t)
    {
        return WoCompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(WorldObjectComp.CompTick));
            return m != null && (m.DeclaringType != typeof(WorldObjectComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool WoCompOverridesInterval(Type t)
    {
        return WoCompOverridesIntervalCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(WorldObjectComp.CompTickInterval), new[] { typeof(int) });
            return m != null && (m.DeclaringType != typeof(WorldObjectComp) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static WoCompPlan GetOrBuildWoCompPlan(WorldObject wo, List<WorldObjectComp> comps, int ver, int count, int ep)
    {
        WoCompPlan plan = WoCompPlans.GetOrCreateValue(wo);
        if (ReferenceEquals(plan.SourceList, comps) && plan.Version == ver && plan.Count == count && plan.Epoch == ep)
        {
            return plan;
        }

        List<WorldObjectComp>? activeTick = null;
        List<WorldObjectComp>? activeInt = null;
        for (int i = 0; i < count; i++)
        {
            WorldObjectComp? c = comps[i];
            if (c == null)
            {
                continue;
            }
            Type ct = c.GetType();
            if (WoCompOverridesTick(ct))
            {
                (activeTick ??= new List<WorldObjectComp>(2)).Add(c);
            }
            if (WoCompOverridesInterval(ct))
            {
                (activeInt ??= new List<WorldObjectComp>(2)).Add(c);
            }
        }

        plan.SourceList = comps;
        plan.Version = ver;
        plan.Count = count;
        plan.Epoch = ep;
        plan.ActiveTick = activeTick != null ? activeTick.ToArray() : Array.Empty<WorldObjectComp>();
        plan.ActiveInterval = activeInt != null ? activeInt.ToArray() : Array.Empty<WorldObjectComp>();
        return plan;
    }

    private static bool WorldObjectTickPrefix(WorldObject __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            List<WorldObjectComp>? comps = worldObjectCompsRef!(__instance);
            if (comps == null || comps.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            int count = comps.Count;
            int ver = worldObjectCompVerRef!(comps);
            int ep = Volatile.Read(ref classEpoch);
            WoCompPlan plan = GetOrBuildWoCompPlan(__instance, comps, ver, count, ep);

            WorldObjectComp[] active = plan.ActiveTick;
            if (active.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            for (int i = 0; i < active.Length; i++)
            {
                active[i].CompTick();
            }
            CompatManager.RecordHit(FeatureId.FastWorldTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }

    private static bool WorldObjectTickIntervalPrefix(WorldObject __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            List<WorldObjectComp>? comps = worldObjectCompsRef!(__instance);
            if (comps == null || comps.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            int count = comps.Count;
            int ver = worldObjectCompVerRef!(comps);
            int ep = Volatile.Read(ref classEpoch);
            WoCompPlan plan = GetOrBuildWoCompPlan(__instance, comps, ver, count, ep);

            WorldObjectComp[] active = plan.ActiveInterval;
            if (active.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            for (int i = 0; i < active.Length; i++)
            {
                active[i].CompTickInterval(delta);
            }
            CompatManager.RecordHit(FeatureId.FastWorldTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }
}
