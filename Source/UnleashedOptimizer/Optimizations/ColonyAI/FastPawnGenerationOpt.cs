using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class FastPawnGenerationOpt
{
    private sealed class BackstoryFilterCache
    {
        public int AllDefsCount;
        public BackstoryDef[] ChildhoodAll = Array.Empty<BackstoryDef>();
        public BackstoryDef[] AdulthoodAll = Array.Empty<BackstoryDef>();
        public BackstoryDef[] ChildhoodCompat = Array.Empty<BackstoryDef>();
    }

    private sealed class WeaponIndex
    {
        public List<ThingStuffPair>? SourceList;
        public int SourceCount = -1;
        public Dictionary<string, List<ThingStuffPair>> ByTag = new(StringComparer.Ordinal);
        public Dictionary<PawnKindDef, List<ThingStuffPair>> ByKind = new();
    }

    private sealed class ApparelIndex
    {
        public List<ThingStuffPair>? SourceList;
        public int SourceCount = -1;
        public Dictionary<ThingDef, List<ThingStuffPair>> ByThingDef = new();
        public Dictionary<string, List<ThingStuffPair>> ByTag = new(StringComparer.Ordinal);
        public List<ThingStuffPair> FreeWarmth = new();
        public List<ThingStuffPair> FreeToxic = new();
        public List<ThingStuffPair> FreeVacuum = new();
        public Dictionary<PawnKindDef, List<ThingStuffPair>> ByKindNoSpecReq = new();
        public List<ThingStuffPair> EmptyList = new(0);
    }

    private sealed class TraitGenderTable
    {
        public TraitDef[] Defs = Array.Empty<TraitDef>();
        public float[] PrefixSums = Array.Empty<float>();
        public float TotalWeight;
    }

    private sealed class RelationPoolCacheEntry
    {
        public ThingDef? RaceDef;
        public int Tick;
        public int Signature;
        public Pawn[] Pawns = Array.Empty<Pawn>();
        public int PlayerCount;
    }

    private static readonly ConditionalWeakTable<BackstoryCategoryFilter, BackstoryFilterCache> BackstoryCaches = new();
    private static WeaponIndex weaponIdx = new();
    private static ApparelIndex apparelIdx = new();
    private static List<ThingStuffPair>? fullApparelList;
    private static int apparelNarrowDepth;

    private static int cachedTraitDefCount = -1;
    private static readonly TraitGenderTable?[] TraitTables = new TraitGenderTable?[3];

    private static readonly RelationPoolCacheEntry[] RelPoolCache = new RelationPoolCacheEntry[4];
    private static int relPoolCursor;

    // Reflection handles
    private static AccessTools.FieldRef<BackstoryCategoryFilter>? fallbackFilterRef;
    private static Func<BackstoryDef, float>? backstoryWeightFn;

    private static AccessTools.FieldRef<List<ThingStuffPair>>? allWeaponPairsRef;
    private static AccessTools.FieldRef<List<ThingStuffPair>>? allApparelPairsRef;
    private static AccessTools.FieldRef<float>? freeParkaMaxPriceRef;
    private static AccessTools.FieldRef<float>? freeHatMaxPriceRef;
    private static AccessTools.FieldRef<float>? freeToxicMaxPriceRef;
    private static AccessTools.FieldRef<float>? freeVacuumMaxPriceRef;

    private static AccessTools.FieldRef<object>? workingSetRef;
    private static AccessTools.FieldRef<List<ThingStuffPair>>? usableApparelRef;
    private static Func<Pawn, float, bool, float>? genSpecReqFn;
    private static Func<Pawn, ThingStuffPair, bool>? canUseStuffFn;
    private static Action<object, Pawn>? wsResetFn;
    private static Func<object, ThingStuffPair, bool>? wsOverlapsFn;
    private static Action<object, ThingStuffPair>? wsAddFn;

    private static AccessTools.FieldRef<PawnRelationDef[]>? relBloodRef;
    private static AccessTools.FieldRef<PawnRelationDef[]>? relNonBloodRef;
    private static AccessTools.FieldRef<RimWorld.Planet.WorldPawns, HashSet<Pawn>>? wpAliveRef;
    private static AccessTools.FieldRef<RimWorld.Planet.WorldPawns, HashSet<Pawn>>? wpMothRef;
    private static AccessTools.FieldRef<RimWorld.Planet.WorldPawns, HashSet<Pawn>>? wpDeadRef;

    private static readonly List<BackstoryDef> SampledBackstories = new(20);
    private static readonly List<BackstoryDef> FilteredBackstories = new(20);

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPawnGeneration).SubId;

        // Sub-patch A: PawnBioAndNameGenerator.FillBackstorySlotShuffled
        FieldInfo? fFallback = AccessTools.Field(typeof(PawnBioAndNameGenerator), "FallbackCategoryGroup");
        MethodInfo? mBsWeight = AccessTools.DeclaredMethod(typeof(PawnBioAndNameGenerator), "BackstorySelectionWeight", new[] { typeof(BackstoryDef) });
        MethodInfo? mFillBs = AccessTools.DeclaredMethod(
            typeof(PawnBioAndNameGenerator),
            nameof(PawnBioAndNameGenerator.FillBackstorySlotShuffled),
            new[] { typeof(Pawn), typeof(BackstorySlot), typeof(List<BackstoryCategoryFilter>), typeof(FactionDef), typeof(BackstorySlot?) });

        if (fFallback != null && mBsWeight != null && mFillBs != null)
        {
            fallbackFilterRef = AccessTools.StaticFieldRefAccess<BackstoryCategoryFilter>(fFallback);
            backstoryWeightFn = (Func<BackstoryDef, float>)mBsWeight.CreateDelegate(typeof(Func<BackstoryDef, float>));

            var hBio = new Harmony(baseId + ".backstory");
            hBio.Patch(mFillBs, prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(FillBackstoryPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mFillBs, GuardMode.StepAsideOnConflict, subHarmony: hBio);
        }

        // Sub-patch B: PawnWeaponGenerator.TryGenerateWeaponFor (non-invasive allWeaponPairs narrowing)
        FieldInfo? fWeaponPairs = AccessTools.Field(typeof(PawnWeaponGenerator), "allWeaponPairs");
        MethodInfo? mTryWeapon = AccessTools.DeclaredMethod(
            typeof(PawnWeaponGenerator),
            nameof(PawnWeaponGenerator.TryGenerateWeaponFor),
            new[] { typeof(Pawn), typeof(PawnGenerationRequest) });

        if (fWeaponPairs != null && mTryWeapon != null)
        {
            allWeaponPairsRef = AccessTools.StaticFieldRefAccess<List<ThingStuffPair>>(fWeaponPairs);
            var hWep = new Harmony(baseId + ".weapon");
            hWep.Patch(
                mTryWeapon,
                prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(WeaponPre)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(WeaponPost)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(WeaponFin)) { priority = Priority.First });
            CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mTryWeapon, GuardMode.ObserveCoexist, subHarmony: hWep);
        }

        // Sub-patch C & D: PawnApparelGenerator narrowing + working-set builder
        FieldInfo? fAppPairs = AccessTools.Field(typeof(PawnApparelGenerator), "allApparelPairs");
        FieldInfo? fParka = AccessTools.Field(typeof(PawnApparelGenerator), "freeWarmParkaMaxPrice");
        FieldInfo? fHat = AccessTools.Field(typeof(PawnApparelGenerator), "freeWarmHatMaxPrice");
        FieldInfo? fToxic = AccessTools.Field(typeof(PawnApparelGenerator), "freeToxicEnvironmentResistanceApparelMaxPrice");
        FieldInfo? fVac = AccessTools.Field(typeof(PawnApparelGenerator), "freeVacuumResistanceApparelMaxPrice");

        if (fAppPairs != null && fParka != null && fHat != null && fToxic != null && fVac != null)
        {
            allApparelPairsRef = AccessTools.StaticFieldRefAccess<List<ThingStuffPair>>(fAppPairs);
            freeParkaMaxPriceRef = AccessTools.StaticFieldRefAccess<float>(fParka);
            freeHatMaxPriceRef = AccessTools.StaticFieldRefAccess<float>(fHat);
            freeToxicMaxPriceRef = AccessTools.StaticFieldRefAccess<float>(fToxic);
            freeVacuumMaxPriceRef = AccessTools.StaticFieldRefAccess<float>(fVac);

            var hAppNarrow = new Harmony(baseId + ".apparel_narrow");

            MethodInfo? mStartApp = AccessTools.DeclaredMethod(
                typeof(PawnApparelGenerator),
                nameof(PawnApparelGenerator.GenerateStartingApparelFor),
                new[] { typeof(Pawn), typeof(PawnGenerationRequest) });
            if (mStartApp != null)
            {
                hAppNarrow.Patch(
                    mStartApp,
                    prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(StartApparelPre)) { priority = Priority.Last },
                    postfix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestorePost)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestoreFin)) { priority = Priority.First });
                CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mStartApp, GuardMode.ObserveCoexist, subHarmony: hAppNarrow);
            }

            MethodInfo? mAppOfDef = AccessTools.DeclaredMethod(
                typeof(PawnApparelGenerator),
                nameof(PawnApparelGenerator.GenerateApparelOfDefFor),
                new[] { typeof(Pawn), typeof(ThingDef) });
            if (mAppOfDef != null)
            {
                hAppNarrow.Patch(
                    mAppOfDef,
                    prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelOfDefPre)) { priority = Priority.Last },
                    postfix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestorePost)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestoreFin)) { priority = Priority.First });
                CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mAppOfDef, GuardMode.ObserveCoexist, subHarmony: hAppNarrow);
            }

            Type? possibleSetType = AccessTools.Inner(typeof(PawnApparelGenerator), "PossibleApparelSet");
            if (possibleSetType != null)
            {
                MethodInfo? mWarm = AccessTools.DeclaredMethod(possibleSetType, "AddFreeWarmthAsNeeded");
                if (mWarm != null)
                {
                    hAppNarrow.Patch(
                        mWarm,
                        prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(FreeWarmthPre)) { priority = Priority.Last },
                        postfix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestorePost)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestoreFin)) { priority = Priority.First });
                    CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mWarm, GuardMode.ObserveCoexist, subHarmony: hAppNarrow);
                }

                MethodInfo? mTox = AccessTools.DeclaredMethod(possibleSetType, "AddFreeToxicEnvironmentResistanceAsNeeded");
                if (mTox != null)
                {
                    hAppNarrow.Patch(
                        mTox,
                        prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(FreeToxicPre)) { priority = Priority.Last },
                        postfix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestorePost)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestoreFin)) { priority = Priority.First });
                    CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mTox, GuardMode.ObserveCoexist, subHarmony: hAppNarrow);
                }

                MethodInfo? mVacMethod = AccessTools.DeclaredMethod(possibleSetType, "AddFreeVacuumResistanceAsNeeded");
                if (mVacMethod != null)
                {
                    hAppNarrow.Patch(
                        mVacMethod,
                        prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(FreeVacuumPre)) { priority = Priority.Last },
                        postfix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestorePost)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(ApparelRestoreFin)) { priority = Priority.First });
                    CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mVacMethod, GuardMode.ObserveCoexist, subHarmony: hAppNarrow);
                }

                // Sub-patch D: GenerateWorkingPossibleApparelSetFor
                FieldInfo? fWs = AccessTools.Field(typeof(PawnApparelGenerator), "workingSet");
                FieldInfo? fUsable = AccessTools.Field(typeof(PawnApparelGenerator), "usableApparel");
                MethodInfo? mGenSpec = AccessTools.DeclaredMethod(typeof(PawnApparelGenerator), "GenerateSpecificRequiredApparel");
                MethodInfo? mCanStuff = AccessTools.DeclaredMethod(typeof(PawnApparelGenerator), "CanUseStuff");
                MethodInfo? mWsReset = AccessTools.DeclaredMethod(possibleSetType, "Reset", new[] { typeof(Pawn) });
                MethodInfo? mWsOverlap = AccessTools.DeclaredMethod(possibleSetType, "PairOverlapsAnything", new[] { typeof(ThingStuffPair) });
                MethodInfo? mWsAdd = AccessTools.DeclaredMethod(possibleSetType, "Add", new[] { typeof(ThingStuffPair) });
                MethodInfo? mWorkSetGen = AccessTools.DeclaredMethod(typeof(PawnApparelGenerator), "GenerateWorkingPossibleApparelSetFor");

                if (fWs != null && fUsable != null && mGenSpec != null && mCanStuff != null
                    && mWsReset != null && mWsOverlap != null && mWsAdd != null && mWorkSetGen != null)
                {
                    workingSetRef = AccessTools.StaticFieldRefAccess<object>(fWs);
                    usableApparelRef = AccessTools.StaticFieldRefAccess<List<ThingStuffPair>>(fUsable);
                    genSpecReqFn = (Func<Pawn, float, bool, float>)mGenSpec.CreateDelegate(typeof(Func<Pawn, float, bool, float>));
                    canUseStuffFn = (Func<Pawn, ThingStuffPair, bool>)mCanStuff.CreateDelegate(typeof(Func<Pawn, ThingStuffPair, bool>));

                    ParameterExpression pObj = Expression.Parameter(typeof(object), "ws");
                    UnaryExpression pTyped = Expression.Convert(pObj, possibleSetType);
                    ParameterExpression pPawn = Expression.Parameter(typeof(Pawn), "p");
                    ParameterExpression pPair = Expression.Parameter(typeof(ThingStuffPair), "pair");

                    wsResetFn = Expression.Lambda<Action<object, Pawn>>(Expression.Call(pTyped, mWsReset, pPawn), pObj, pPawn).Compile();
                    wsOverlapsFn = Expression.Lambda<Func<object, ThingStuffPair, bool>>(Expression.Call(pTyped, mWsOverlap, pPair), pObj, pPair).Compile();
                    wsAddFn = Expression.Lambda<Action<object, ThingStuffPair>>(Expression.Call(pTyped, mWsAdd, pPair), pObj, pPair).Compile();

                    var hAppWork = new Harmony(baseId + ".apparel_workset");
                    hAppWork.Patch(mWorkSetGen, prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(WorkSetGenPrefix)));
                    CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mWorkSetGen, GuardMode.StepAsideOnConflict, subHarmony: hAppWork);
                }
            }
        }

        // Sub-patch E: PawnGenerator.GenerateTraitsFor & TryGenerateSexualityTraitFor
        MethodInfo? mGenTraits = AccessTools.DeclaredMethod(
            typeof(PawnGenerator),
            nameof(PawnGenerator.GenerateTraitsFor),
            new[] { typeof(Pawn), typeof(int), typeof(PawnGenerationRequest?), typeof(bool) });
        MethodInfo? mTrySex = AccessTools.DeclaredMethod(
            typeof(PawnGenerator),
            nameof(PawnGenerator.TryGenerateSexualityTraitFor),
            new[] { typeof(Pawn), typeof(bool) });

        if (mGenTraits != null || mTrySex != null)
        {
            var hTraits = new Harmony(baseId + ".traits");
            if (mGenTraits != null)
            {
                hTraits.Patch(mGenTraits, prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(GenerateTraitsForPrefix)));
                CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mGenTraits, GuardMode.StepAsideOnConflict, subHarmony: hTraits);
            }
            if (mTrySex != null)
            {
                hTraits.Patch(mTrySex, prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(TryGenerateSexualityTraitPrefix)));
                CompatManager.RegisterGuard(FeatureId.FastPawnGeneration, mTrySex, GuardMode.StepAsideOnConflict, subHarmony: hTraits);
            }
        }

        // Sub-patch F: PawnGenerator.GeneratePawnRelations
        FieldInfo? fBlood = AccessTools.Field(typeof(PawnGenerator), "relationsGeneratableBlood");
        FieldInfo? fNonBlood = AccessTools.Field(typeof(PawnGenerator), "relationsGeneratableNonblood");
        wpAliveRef = ReflectionUtil.TryFieldRef<RimWorld.Planet.WorldPawns, HashSet<Pawn>>("pawnsAlive");
        wpMothRef = ReflectionUtil.TryFieldRef<RimWorld.Planet.WorldPawns, HashSet<Pawn>>("pawnsMothballed");
        wpDeadRef = ReflectionUtil.TryFieldRef<RimWorld.Planet.WorldPawns, HashSet<Pawn>>("pawnsDead");
        MethodInfo? mGenRel = AccessTools.DeclaredMethod(
            typeof(PawnGenerator),
            "GeneratePawnRelations",
            new[] { typeof(Pawn), typeof(PawnGenerationRequest).MakeByRefType() });

        if (fBlood != null && fNonBlood != null && wpAliveRef != null && wpMothRef != null && wpDeadRef != null && mGenRel != null)
        {
            relBloodRef = AccessTools.StaticFieldRefAccess<PawnRelationDef[]>(fBlood);
            relNonBloodRef = AccessTools.StaticFieldRefAccess<PawnRelationDef[]>(fNonBlood);

            var hRel = new Harmony(baseId + ".relations");
            hRel.Patch(mGenRel, prefix: new HarmonyMethod(typeof(FastPawnGenerationOpt), nameof(GeneratePawnRelationsPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnGeneration,
                mGenRel,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hRel);
        }

        CompatManager.OnAuditCompleted += ClearAllCaches;
        GameLifecycleHooks.OnSessionReset += ClearAllCaches;
    }

    private static void ClearAllCaches()
    {
        BackstoryCaches.Clear();
        weaponIdx = new WeaponIndex();
        apparelIdx = new ApparelIndex();
        fullApparelList = null;
        apparelNarrowDepth = 0;
        cachedTraitDefCount = -1;
        TraitTables[0] = null;
        TraitTables[1] = null;
        TraitTables[2] = null;
        for (int i = 0; i < RelPoolCache.Length; i++)
        {
            RelPoolCache[i] = null!;
        }
        relPoolCursor = 0;
    }

    // --- Sub-patch A: Backstory cache ---

    private static BackstoryFilterCache GetBackstoryCache(BackstoryCategoryFilter filter)
    {
        List<BackstoryDef> allDefs = DefDatabase<BackstoryDef>.AllDefsListForReading;
        int defCount = allDefs.Count;
        if (BackstoryCaches.TryGetValue(filter, out BackstoryFilterCache? cached) && cached.AllDefsCount == defCount)
        {
            return cached;
        }

        var childList = new List<BackstoryDef>(64);
        var adultList = new List<BackstoryDef>(64);
        for (int i = 0; i < defCount; i++)
        {
            BackstoryDef bs = allDefs[i];
            if (bs.shuffleable && filter.Matches(bs))
            {
                if (bs.slot == BackstorySlot.Childhood)
                {
                    childList.Add(bs);
                }
                else
                {
                    adultList.Add(bs);
                }
            }
        }

        var childCompat = new List<BackstoryDef>(childList.Count);
        for (int i = 0; i < childList.Count; i++)
        {
            BackstoryDef cs = childList[i];
            for (int j = 0; j < adultList.Count; j++)
            {
                if (!adultList[j].requiredWorkTags.OverlapsWithOnAnyWorkType(cs.workDisables))
                {
                    childCompat.Add(cs);
                    break;
                }
            }
        }

        var built = new BackstoryFilterCache
        {
            AllDefsCount = defCount,
            ChildhoodAll = childList.Count > 0 ? childList.ToArray() : Array.Empty<BackstoryDef>(),
            AdulthoodAll = adultList.Count > 0 ? adultList.ToArray() : Array.Empty<BackstoryDef>(),
            ChildhoodCompat = childCompat.Count > 0 ? childCompat.ToArray() : Array.Empty<BackstoryDef>()
        };
        BackstoryCaches.AddOrUpdate(filter, built);
        return built;
    }

    private static bool FillBackstoryPrefix(
        Pawn pawn,
        BackstorySlot slot,
        List<BackstoryCategoryFilter> backstoryCategories,
        FactionDef factionType,
        BackstorySlot? mustBeCompatibleTo)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnGeneration))
        {
            return true;
        }

        try
        {
            if (backstoryCategories == null || backstoryCategories.Count == 0 || (mustBeCompatibleTo.HasValue && mustBeCompatibleTo.Value != BackstorySlot.Adulthood))
            {
                return true;
            }

            BackstoryCategoryFilter categoryFilter = backstoryCategories.RandomElementByWeight(c => c.commonality) ?? fallbackFilterRef!();
            BackstoryFilterCache cache = GetBackstoryCache(categoryFilter);

            BackstoryDef[] pool = slot == BackstorySlot.Childhood
                ? (mustBeCompatibleTo.HasValue ? cache.ChildhoodCompat : cache.ChildhoodAll)
                : cache.AdulthoodAll;

            SampledBackstories.Clear();
            FilteredBackstories.Clear();

            int len = pool.Length;
            if (len > 0)
            {
                if (len <= 20)
                {
                    for (int i = 0; i < len; i++)
                    {
                        SampledBackstories.Add(pool[i]);
                    }
                }
                else
                {
                    // Uniform random sample of 20 distinct indices without shuffling all defs.
                    var chosen = new HashSet<int>(20);
                    while (chosen.Count < 20)
                    {
                        int idx = Rand.Range(0, len);
                        if (chosen.Add(idx))
                        {
                            SampledBackstories.Add(pool[idx]);
                        }
                    }
                }

                WorkTags childDisables = slot == BackstorySlot.Adulthood && pawn.story.Childhood != null
                    ? pawn.story.Childhood.workDisables
                    : WorkTags.None;

                for (int i = 0; i < SampledBackstories.Count; i++)
                {
                    BackstoryDef bs = SampledBackstories[i];
                    if (slot != BackstorySlot.Adulthood
                        || bs.requiredWorkTags == WorkTags.None
                        || !bs.requiredWorkTags.OverlapsWithOnAnyWorkType(childDisables))
                    {
                        FilteredBackstories.Add(bs);
                    }
                }
            }

            if (!FilteredBackstories.TryRandomElementByWeight(backstoryWeightFn!, out BackstoryDef? result))
            {
                Log.Error($"No shuffled {slot} found for {pawn.ToStringSafe()} of {factionType.ToStringSafe()}. Choosing random.");
                result = DefDatabase<BackstoryDef>.AllDefsListForReading.Where(bs => bs.slot == slot).RandomElement();
            }

            if (slot == BackstorySlot.Adulthood)
            {
                pawn.story.Adulthood = result;
            }
            else
            {
                pawn.story.Childhood = result;
            }

            SampledBackstories.Clear();
            FilteredBackstories.Clear();
            CompatManager.RecordHit(FeatureId.FastPawnGeneration);
            return false;
        }
        catch (Exception ex)
        {
            SampledBackstories.Clear();
            FilteredBackstories.Clear();
            CompatManager.ReportRuntimeError(FeatureId.FastPawnGeneration, ex);
            return true;
        }
    }

    // --- Sub-patch B: Weapon narrowing ---

    private static WeaponIndex EnsureWeaponIndex(List<ThingStuffPair> orig)
    {
        if (ReferenceEquals(weaponIdx.SourceList, orig) && weaponIdx.SourceCount == orig.Count)
        {
            return weaponIdx;
        }

        var byTag = new Dictionary<string, List<ThingStuffPair>>(64, StringComparer.Ordinal);
        for (int i = 0; i < orig.Count; i++)
        {
            ThingStuffPair w = orig[i];
            if (w.stuff != null && !w.stuff.stuffProps.allowedInStuffGeneration)
            {
                continue;
            }
            List<string>? tags = w.thing.weaponTags;
            if (tags == null)
            {
                continue;
            }
            for (int j = 0; j < tags.Count; j++)
            {
                string tag = tags[j];
                if (!byTag.TryGetValue(tag, out List<ThingStuffPair>? list))
                {
                    list = new List<ThingStuffPair>(16);
                    byTag.Add(tag, list);
                }
                list.Add(w);
            }
        }

        weaponIdx = new WeaponIndex
        {
            SourceList = orig,
            SourceCount = orig.Count,
            ByTag = byTag,
            ByKind = new Dictionary<PawnKindDef, List<ThingStuffPair>>(64)
        };
        return weaponIdx;
    }

    private static void WeaponPre(Pawn pawn, bool __runOriginal, out List<ThingStuffPair>? __state)
    {
        __state = null;
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastPawnGeneration) || !UnityData.IsInMainThread)
        {
            return;
        }

        if (pawn?.kindDef == null || pawn.kindDef.weaponTags == null || pawn.kindDef.weaponTags.Count == 0)
        {
            return;
        }

        List<ThingStuffPair> orig = allWeaponPairsRef!();
        if (orig == null || orig.Count == 0)
        {
            return;
        }

        WeaponIndex idx = EnsureWeaponIndex(orig);
        PawnKindDef kind = pawn.kindDef;
        if (!idx.ByKind.TryGetValue(kind, out List<ThingStuffPair>? narrowed))
        {
            List<string> kindTags = kind.weaponTags;
            if (kindTags.Count == 1)
            {
                narrowed = idx.ByTag.TryGetValue(kindTags[0], out List<ThingStuffPair>? single) ? new List<ThingStuffPair>(single) : new List<ThingStuffPair>(0);
            }
            else
            {
                var seen = new HashSet<ThingStuffPair>();
                narrowed = new List<ThingStuffPair>(64);
                for (int i = 0; i < kindTags.Count; i++)
                {
                    if (idx.ByTag.TryGetValue(kindTags[i], out List<ThingStuffPair>? tagList))
                    {
                        for (int j = 0; j < tagList.Count; j++)
                        {
                            ThingStuffPair pair = tagList[j];
                            if (seen.Add(pair))
                            {
                                narrowed.Add(pair);
                            }
                        }
                    }
                }
            }

            if (kind.weaponStuffOverride != null && narrowed.Count > 0)
            {
                ThingDef stuffOverride = kind.weaponStuffOverride;
                narrowed.RemoveAll(p => p.stuff != stuffOverride);
            }

            idx.ByKind[kind] = narrowed;
        }

        __state = orig;
        allWeaponPairsRef() = narrowed;
        CompatManager.RecordHit(FeatureId.FastPawnGeneration);
    }

    private static void WeaponPost(ref List<ThingStuffPair>? __state)
    {
        if (__state != null)
        {
            allWeaponPairsRef!() = __state;
            __state = null;
        }
    }

    private static void WeaponFin(ref List<ThingStuffPair>? __state)
    {
        if (__state != null)
        {
            allWeaponPairsRef!() = __state;
            __state = null;
        }
    }

    // --- Sub-patch C & D: Apparel index & narrowing ---

    private static ApparelIndex EnsureApparelIndex(List<ThingStuffPair> orig)
    {
        if (ReferenceEquals(apparelIdx.SourceList, orig) && apparelIdx.SourceCount == orig.Count)
        {
            return apparelIdx;
        }

        var byDef = new Dictionary<ThingDef, List<ThingStuffPair>>(256);
        var byTag = new Dictionary<string, List<ThingStuffPair>>(64, StringComparer.Ordinal);
        var warmth = new List<ThingStuffPair>(32);
        var toxic = new List<ThingStuffPair>(32);
        var vacuum = new List<ThingStuffPair>(32);

        float maxWarmPrice = Math.Max(freeParkaMaxPriceRef!(), freeHatMaxPriceRef!());
        float maxToxicPrice = freeToxicMaxPriceRef!();
        float maxVacPrice = freeVacuumMaxPriceRef!();

        for (int i = 0; i < orig.Count; i++)
        {
            ThingStuffPair p = orig[i];
            ApparelProperties? ap = p.thing.apparel;
            if (ap == null)
            {
                continue;
            }

            if (!byDef.TryGetValue(p.thing, out List<ThingStuffPair>? defList))
            {
                defList = new List<ThingStuffPair>(8);
                byDef.Add(p.thing, defList);
            }
            defList.Add(p);

            List<string>? tags = ap.tags;
            if (tags != null)
            {
                for (int j = 0; j < tags.Count; j++)
                {
                    string tag = tags[j];
                    if (!byTag.TryGetValue(tag, out List<ThingStuffPair>? tagList))
                    {
                        tagList = new List<ThingStuffPair>(32);
                        byTag.Add(tag, tagList);
                    }
                    tagList.Add(p);
                }
            }

            if ((ap.canBeGeneratedToSatisfyWarmth && p.InsulationCold > 0f && p.Price <= maxWarmPrice)
                || (ap.canBeGeneratedToSatisfyWarmth && p.InsulationCold >= 7f && p.Price <= maxWarmPrice))
            {
                warmth.Add(p);
            }

            if (ap.canBeGeneratedToSatisfyToxicEnvironmentResistance && p.ToxicEnvironmentResistance > 0.25f && p.Price <= maxToxicPrice)
            {
                toxic.Add(p);
            }

            if (ap.canBeGeneratedToSatisfyVacuumResistance && p.VacuumResistance >= 0.1f && p.Price <= maxVacPrice)
            {
                vacuum.Add(p);
            }
        }

        apparelIdx = new ApparelIndex
        {
            SourceList = orig,
            SourceCount = orig.Count,
            ByThingDef = byDef,
            ByTag = byTag,
            FreeWarmth = warmth,
            FreeToxic = toxic,
            FreeVacuum = vacuum,
            ByKindNoSpecReq = new Dictionary<PawnKindDef, List<ThingStuffPair>>(64)
        };
        return apparelIdx;
    }

    private static List<ThingStuffPair> CaptureFullApparelList(List<ThingStuffPair> cur)
    {
        if (apparelNarrowDepth == 0)
        {
            fullApparelList = cur;
        }
        return fullApparelList ?? cur;
    }

    private static List<ThingStuffPair> GetByThingDef(ApparelIndex idx, ThingDef def)
    {
        return idx.ByThingDef.TryGetValue(def, out List<ThingStuffPair>? list) ? list : idx.EmptyList;
    }

    private static void StartApparelPre(Pawn pawn, bool __runOriginal, out List<ThingStuffPair>? __state)
    {
        __state = null;
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastPawnGeneration) || !UnityData.IsInMainThread)
        {
            return;
        }

        PawnKindDef? kind = pawn?.kindDef;
        if (kind == null)
        {
            return;
        }

        // CRITICAL: Never touch allApparelPairs when specificApparelRequirements is present so WOWGAG GppReqApparel stays 100% cache-hot.
        if (!kind.specificApparelRequirements.NullOrEmpty() || kind.apparelTags == null || kind.apparelTags.Count == 0)
        {
            return;
        }

        List<ThingStuffPair> orig = allApparelPairsRef!();
        if (orig == null || orig.Count == 0)
        {
            return;
        }

        ApparelIndex idx = EnsureApparelIndex(CaptureFullApparelList(orig));
        if (!idx.ByKindNoSpecReq.TryGetValue(kind, out List<ThingStuffPair>? narrowed))
        {
            var seen = new HashSet<ThingStuffPair>();
            narrowed = new List<ThingStuffPair>(64);

            for (int i = 0; i < kind.apparelTags.Count; i++)
            {
                if (idx.ByTag.TryGetValue(kind.apparelTags[i], out List<ThingStuffPair>? tagList))
                {
                    for (int j = 0; j < tagList.Count; j++)
                    {
                        if (seen.Add(tagList[j]))
                        {
                            narrowed.Add(tagList[j]);
                        }
                    }
                }
            }

            if (kind.apparelRequired != null)
            {
                for (int i = 0; i < kind.apparelRequired.Count; i++)
                {
                    List<ThingStuffPair> reqList = GetByThingDef(idx, kind.apparelRequired[i]);
                    for (int j = 0; j < reqList.Count; j++)
                    {
                        if (seen.Add(reqList[j]))
                        {
                            narrowed.Add(reqList[j]);
                        }
                    }
                }
            }

            for (int i = 0; i < idx.FreeWarmth.Count; i++)
            {
                if (seen.Add(idx.FreeWarmth[i]))
                {
                    narrowed.Add(idx.FreeWarmth[i]);
                }
            }
            for (int i = 0; i < idx.FreeToxic.Count; i++)
            {
                if (seen.Add(idx.FreeToxic[i]))
                {
                    narrowed.Add(idx.FreeToxic[i]);
                }
            }
            for (int i = 0; i < idx.FreeVacuum.Count; i++)
            {
                if (seen.Add(idx.FreeVacuum[i]))
                {
                    narrowed.Add(idx.FreeVacuum[i]);
                }
            }

            idx.ByKindNoSpecReq[kind] = narrowed;
        }

        __state = orig;
        apparelNarrowDepth++;
        allApparelPairsRef() = narrowed;
        CompatManager.RecordHit(FeatureId.FastPawnGeneration);
    }

    private static void ApparelOfDefPre(ThingDef apparelDef, bool __runOriginal, out List<ThingStuffPair>? __state)
    {
        __state = null;
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastPawnGeneration) || !UnityData.IsInMainThread || apparelDef == null)
        {
            return;
        }

        List<ThingStuffPair> orig = allApparelPairsRef!();
        if (orig == null || orig.Count == 0)
        {
            return;
        }

        ApparelIndex idx = EnsureApparelIndex(CaptureFullApparelList(orig));
        __state = orig;
        apparelNarrowDepth++;
        allApparelPairsRef() = GetByThingDef(idx, apparelDef);
        CompatManager.RecordHit(FeatureId.FastPawnGeneration);
    }

    private static void FreeWarmthPre(bool __runOriginal, out List<ThingStuffPair>? __state)
    {
        __state = null;
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastPawnGeneration) || !UnityData.IsInMainThread)
        {
            return;
        }

        List<ThingStuffPair> orig = allApparelPairsRef!();
        if (orig == null || orig.Count == 0)
        {
            return;
        }

        ApparelIndex idx = EnsureApparelIndex(CaptureFullApparelList(orig));
        __state = orig;
        apparelNarrowDepth++;
        allApparelPairsRef() = idx.FreeWarmth;
    }

    private static void FreeToxicPre(bool __runOriginal, out List<ThingStuffPair>? __state)
    {
        __state = null;
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastPawnGeneration) || !UnityData.IsInMainThread)
        {
            return;
        }

        List<ThingStuffPair> orig = allApparelPairsRef!();
        if (orig == null || orig.Count == 0)
        {
            return;
        }

        ApparelIndex idx = EnsureApparelIndex(CaptureFullApparelList(orig));
        __state = orig;
        apparelNarrowDepth++;
        allApparelPairsRef() = idx.FreeToxic;
    }

    private static void FreeVacuumPre(bool __runOriginal, out List<ThingStuffPair>? __state)
    {
        __state = null;
        if (!__runOriginal || !CompatManager.IsActive(FeatureId.FastPawnGeneration) || !UnityData.IsInMainThread)
        {
            return;
        }

        List<ThingStuffPair> orig = allApparelPairsRef!();
        if (orig == null || orig.Count == 0)
        {
            return;
        }

        ApparelIndex idx = EnsureApparelIndex(CaptureFullApparelList(orig));
        __state = orig;
        apparelNarrowDepth++;
        allApparelPairsRef() = idx.FreeVacuum;
    }

    private static void ApparelRestorePost(ref List<ThingStuffPair>? __state)
    {
        if (__state != null)
        {
            allApparelPairsRef!() = __state;
            __state = null;
            if (apparelNarrowDepth > 0)
            {
                apparelNarrowDepth--;
            }
        }
    }

    private static void ApparelRestoreFin(ref List<ThingStuffPair>? __state)
    {
        if (__state != null)
        {
            allApparelPairsRef!() = __state;
            __state = null;
            if (apparelNarrowDepth > 0)
            {
                apparelNarrowDepth--;
            }
        }
    }

    private static bool WorkSetGenPrefix(Pawn pawn, float money, List<ThingStuffPair> apparelCandidates)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnGeneration))
        {
            return true;
        }

        try
        {
            object ws = workingSetRef!();
            wsResetFn!(ws, pawn);
            float moneyLeft = genSpecReqFn!(pawn, money, false);

            List<ThingDef>? reqApparel = pawn.kindDef.apparelRequired;
            if (reqApparel != null && reqApparel.Count > 0)
            {
                ApparelIndex idx = EnsureApparelIndex(CaptureFullApparelList(allApparelPairsRef!()));
                for (int i = 0; i < reqApparel.Count; i++)
                {
                    ThingDef reqDef = reqApparel[i];
                    if (!reqDef.apparel.CorrectAgeForWearing(pawn))
                    {
                        continue;
                    }

                    List<ThingStuffPair> defPairs = GetByThingDef(idx, reqDef);
                    float totalWeight = 0f;
                    for (int j = 0; j < defPairs.Count; j++)
                    {
                        ThingStuffPair pa = defPairs[j];
                        if (canUseStuffFn!(pawn, pa) && !wsOverlapsFn!(ws, pa))
                        {
                            totalWeight += pa.Commonality;
                        }
                    }
                    if (totalWeight <= 0f)
                    {
                        continue;
                    }

                    float target = Rand.Value * totalWeight;
                    float acc = 0f;
                    ThingStuffPair chosen = default;
                    bool found = false;
                    for (int j = 0; j < defPairs.Count; j++)
                    {
                        ThingStuffPair pa = defPairs[j];
                        if (!canUseStuffFn!(pawn, pa) || wsOverlapsFn!(ws, pa))
                        {
                            continue;
                        }
                        acc += pa.Commonality;
                        chosen = pa;
                        found = true;
                        if (acc >= target)
                        {
                            break;
                        }
                    }
                    if (found)
                    {
                        wsAddFn!(ws, chosen);
                        moneyLeft -= chosen.Price;
                    }
                }
            }

            List<ThingStuffPair> usable = usableApparelRef!();
            usable.Clear();
            for (int i = 0; i < apparelCandidates.Count; i++)
            {
                ThingStuffPair cand = apparelCandidates[i];
                if (!wsOverlapsFn!(ws, cand) && canUseStuffFn!(pawn, cand))
                {
                    usable.Add(cand);
                }
            }

            while ((pawn.Ideo == null || !pawn.Ideo.IdeoPrefersNudityForGender(pawn.gender) || (pawn.Faction != null && pawn.Faction.IsPlayer))
                && (pawn.IsColonist || pawn.story?.traits == null || !pawn.story.traits.HasTrait(TraitDefOf.Nudist))
                && (!(Rand.Value < 0.1f) || !(money < 9999999f))
                && usable.Count > 0)
            {
                float totalW = 0f;
                for (int i = 0; i < usable.Count; i++)
                {
                    totalW += usable[i].Commonality;
                }
                if (totalW <= 0f)
                {
                    break;
                }

                float target = Rand.Value * totalW;
                float acc = 0f;
                ThingStuffPair result = default;
                bool picked = false;
                for (int i = 0; i < usable.Count; i++)
                {
                    acc += usable[i].Commonality;
                    result = usable[i];
                    picked = true;
                    if (acc >= target)
                    {
                        break;
                    }
                }
                if (!picked)
                {
                    break;
                }

                wsAddFn!(ws, result);
                moneyLeft -= result.Price;
                for (int num2 = usable.Count - 1; num2 >= 0; num2--)
                {
                    if (usable[num2].Price > moneyLeft || wsOverlapsFn!(ws, usable[num2]))
                    {
                        usable.RemoveAt(num2);
                    }
                }
            }

            CompatManager.RecordHit(FeatureId.FastPawnGeneration);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnGeneration, ex);
            return true;
        }
    }

    // --- Sub-patch E: Trait cumulative-weight tables ---

    private static TraitGenderTable GetTraitTable(Gender gender)
    {
        List<TraitDef> all = DefDatabase<TraitDef>.AllDefsListForReading;
        if (cachedTraitDefCount != all.Count)
        {
            cachedTraitDefCount = all.Count;
            TraitTables[0] = null;
            TraitTables[1] = null;
            TraitTables[2] = null;
        }

        int gIdx = (int)gender;
        if (gIdx < 0 || gIdx > 2)
        {
            gIdx = 0;
        }

        TraitGenderTable? tbl = TraitTables[gIdx];
        if (tbl != null)
        {
            return tbl;
        }

        var defs = new List<TraitDef>(all.Count);
        var sums = new List<float>(all.Count);
        float total = 0f;

        for (int i = 0; i < all.Count; i++)
        {
            TraitDef tr = all[i];
            float w = tr.GetGenderSpecificCommonality(gender);
            if (w > 0f)
            {
                total += w;
                defs.Add(tr);
                sums.Add(total);
            }
        }

        tbl = new TraitGenderTable
        {
            Defs = defs.ToArray(),
            PrefixSums = sums.ToArray(),
            TotalWeight = total
        };
        TraitTables[gIdx] = tbl;
        return tbl;
    }

    private static bool TryGenerateSexualityTraitPrefix(Pawn pawn, bool allowGay)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnGeneration))
        {
            return true;
        }

        try
        {
            TraitSet traits = pawn.story.traits;
            if (traits.HasTrait(TraitDefOf.Gay) || traits.HasTrait(TraitDefOf.Bisexual) || traits.HasTrait(TraitDefOf.Asexual))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnGeneration);
                return false;
            }

            TraitGenderTable tbl = GetTraitTable(pawn.gender);
            float second = tbl.TotalWeight;
            List<Trait> existing = traits.allTraits;
            for (int i = 0; i < existing.Count; i++)
            {
                second -= existing[i].def.GetGenderSpecificCommonality(pawn.gender);
            }

            float gayW = TraitDefOf.Gay.GetGenderSpecificCommonality(pawn.gender);
            float biW = TraitDefOf.Bisexual.GetGenderSpecificCommonality(pawn.gender);
            float aceW = TraitDefOf.Asexual.GetGenderSpecificCommonality(pawn.gender);
            second = Mathf.Max(second - (gayW + biW + aceW), 0f);

            float total = second + (allowGay ? gayW : 0f) + biW + aceW;
            if (total > 0f)
            {
                float r = Rand.Value * total;
                TraitDef? chosen = null;
                if (r >= second)
                {
                    r -= second;
                    if (allowGay)
                    {
                        if (r < gayW)
                        {
                            chosen = TraitDefOf.Gay;
                        }
                        else
                        {
                            r -= gayW;
                            chosen = r < biW ? TraitDefOf.Bisexual : TraitDefOf.Asexual;
                        }
                    }
                    else
                    {
                        chosen = r < biW ? TraitDefOf.Bisexual : TraitDefOf.Asexual;
                    }
                }

                if (chosen != null)
                {
                    traits.GainTrait(new Trait(chosen, PawnGenerator.RandomTraitDegree(chosen)));
                }
            }

            CompatManager.RecordHit(FeatureId.FastPawnGeneration);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnGeneration, ex);
            return true;
        }
    }

    private static bool GenerateTraitsForPrefix(
        Pawn pawn,
        int traitCount,
        PawnGenerationRequest? req,
        bool growthMomentTrait,
        ref List<Trait> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnGeneration))
        {
            return true;
        }

        try
        {
            TraitGenderTable tbl = GetTraitTable(pawn.gender);
            TraitDef[] defs = tbl.Defs;
            float[] sums = tbl.PrefixSums;
            float total = tbl.TotalWeight;
            if (defs.Length == 0 || total <= 0f)
            {
                __result = new List<Trait>(0);
                return false;
            }

            var list = new List<Trait>(traitCount);
            int attempts = 0;
            bool hostile = req.HasValue && req.Value.Faction != null && Faction.OfPlayerSilentFail != null && req.Value.Faction.HostileTo(Faction.OfPlayer);

            while (list.Count < traitCount && ++attempts < traitCount + 500)
            {
                float target = Rand.Value * total;
                int idx = Array.BinarySearch(sums, target);
                if (idx < 0)
                {
                    idx = ~idx;
                }
                if (idx >= defs.Length)
                {
                    idx = defs.Length - 1;
                }

                TraitDef newTraitDef = defs[idx];
                if (pawn.story.traits.HasTrait(newTraitDef))
                {
                    continue;
                }

                bool inList = false;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].def == newTraitDef)
                    {
                        inList = true;
                        break;
                    }
                }
                if (inList)
                {
                    continue;
                }

                if (newTraitDef == TraitDefOf.Gay
                    && (LovePartnerRelationUtility.HasAnyLovePartnerOfTheOppositeGender(pawn)
                        || LovePartnerRelationUtility.HasAnyExLovePartnerOfTheOppositeGender(pawn)))
                {
                    continue;
                }

                if (growthMomentTrait
                    && ModsConfig.BiotechActive
                    && (newTraitDef == TraitDefOf.Gay || newTraitDef == TraitDefOf.Bisexual || newTraitDef == TraitDefOf.Asexual))
                {
                    continue;
                }

                if (req.HasValue)
                {
                    PawnGenerationRequest value = req.Value;
                    if (value.KindDef.disallowedTraits.NotNullAndContains(newTraitDef)
                        || (newTraitDef == TraitDefOf.Gay && !value.AllowGay)
                        || (value.KindDef.requiredWorkTags != WorkTags.None && (newTraitDef.disabledWorkTags & value.KindDef.requiredWorkTags) != 0)
                        || (value.ProhibitedTraits != null && value.ProhibitedTraits.Contains(newTraitDef))
                        || (hostile && !newTraitDef.allowOnHostileSpawn))
                    {
                        continue;
                    }

                    if (value.KindDef.disallowedTraitsWithDegree != null)
                    {
                        bool disDeg = false;
                        for (int i = 0; i < value.KindDef.disallowedTraitsWithDegree.Count; i++)
                        {
                            TraitRequirement t = value.KindDef.disallowedTraitsWithDegree[i];
                            if (t.def == newTraitDef && !t.degree.HasValue)
                            {
                                disDeg = true;
                                break;
                            }
                        }
                        if (disDeg)
                        {
                            continue;
                        }
                    }
                }

                List<Trait> existingTraits = pawn.story.traits.allTraits;
                bool conflicts = false;
                for (int i = 0; i < existingTraits.Count; i++)
                {
                    if (newTraitDef.ConflictsWith(existingTraits[i]))
                    {
                        conflicts = true;
                        break;
                    }
                }
                if (conflicts)
                {
                    continue;
                }

                if ((newTraitDef.requiredWorkTypes != null && pawn.OneOfWorkTypesIsDisabled(newTraitDef.requiredWorkTypes))
                    || pawn.WorkTagIsDisabled(newTraitDef.requiredWorkTags))
                {
                    continue;
                }

                if (newTraitDef.forcedPassions != null && pawn.workSettings != null)
                {
                    bool disPass = false;
                    WorkTags disTags = pawn.story.DisabledWorkTagsBackstoryTraitsAndGenes;
                    List<WorkTypeDef> disWorkTypes = pawn.GetDisabledWorkTypes(permanentOnly: true);
                    for (int i = 0; i < newTraitDef.forcedPassions.Count; i++)
                    {
                        if (newTraitDef.forcedPassions[i].IsDisabled(disTags, disWorkTypes))
                        {
                            disPass = true;
                            break;
                        }
                    }
                    if (disPass)
                    {
                        continue;
                    }
                }

                int degree = PawnGenerator.RandomTraitDegree(newTraitDef);
                if ((pawn.story.Childhood != null && pawn.story.Childhood.DisallowsTrait(newTraitDef, degree))
                    || (pawn.story.Adulthood != null && pawn.story.Adulthood.DisallowsTrait(newTraitDef, degree)))
                {
                    continue;
                }

                var trait = new Trait(newTraitDef, degree);
                if (!pawn.kindDef.disallowedTraitsWithDegree.NullOrEmpty())
                {
                    bool match = false;
                    for (int i = 0; i < pawn.kindDef.disallowedTraitsWithDegree.Count; i++)
                    {
                        if (pawn.kindDef.disallowedTraitsWithDegree[i].Matches(trait))
                        {
                            match = true;
                            break;
                        }
                    }
                    if (match)
                    {
                        continue;
                    }
                }

                if (pawn.mindState?.mentalBreaker != null
                    && (pawn.mindState.mentalBreaker.BreakThresholdMinor + trait.OffsetOfStat(StatDefOf.MentalBreakThreshold)) * trait.MultiplierOfStat(StatDefOf.MentalBreakThreshold) > 0.5f)
                {
                    continue;
                }

                list.Add(trait);
            }

            if (attempts >= traitCount + 500)
            {
                Log.Warning($"Tried to generate {traitCount} traits for {pawn} over {500} extra times and failed.");
            }

            CompatManager.RecordHit(FeatureId.FastPawnGeneration);
            __result = list;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnGeneration, ex);
            return true;
        }
    }

    // --- Sub-patch F: Pawn relations batch cache ---

    private static int ComputeWorldSignature()
    {
        var wp = Find.World != null ? Find.WorldPawns : null;
        int wpCount = wp != null ? (wpAliveRef!(wp).Count + wpMothRef!(wp).Count + wpDeadRef!(wp).Count) : 0;
        int mapPawnSum = 0;
        List<Map>? maps = Find.Maps;
        int mCount = maps?.Count ?? 0;
        if (maps != null)
        {
            for (int i = 0; i < mCount; i++)
            {
                mapPawnSum += maps[i].mapPawns.AllPawnsCount;
            }
        }

        int genSum = 0;
        List<List<Pawn>>? genNow = PawnGroupKindWorker.pawnsBeingGeneratedNow;
        if (genNow != null)
        {
            for (int i = 0; i < genNow.Count; i++)
            {
                List<Pawn>? grp = genNow[i];
                if (grp != null)
                {
                    genSum = unchecked((genSum * 31) + grp.Count);
                }
            }
        }

        int startCount = Find.GameInitData?.startingAndOptionalPawns?.Count ?? 0;
        return unchecked((wpCount * 397) ^ (mapPawnSum * 31) ^ (genSum * 17) ^ (startCount * 13) ^ mCount);
    }

    private static bool GeneratePawnRelationsPrefix(Pawn pawn, ref PawnGenerationRequest request)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnGeneration))
        {
            return true;
        }

        try
        {
            if (!pawn.RaceProps.Humanlike)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnGeneration);
                return false;
            }

            int now = GenTicks.TicksGame;
            int sig = ComputeWorldSignature();
            ThingDef raceDef = pawn.def;

            RelationPoolCacheEntry? hit = null;
            for (int i = 0; i < RelPoolCache.Length; i++)
            {
                RelationPoolCacheEntry? e = RelPoolCache[i];
                if (e != null && ReferenceEquals(e.RaceDef, raceDef) && e.Tick == now && e.Signature == sig)
                {
                    hit = e;
                    break;
                }
            }

            if (hit == null)
            {
                Pawn[] arr = PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead.Where(x => x.def == raceDef).ToArray();
                int playerCount = 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    Pawn p2 = arr[i];
                    if (p2.Discarded)
                    {
                        Log.Warning($"Warning during generating pawn relations for {pawn}: Pawn {p2} is discarded, yet he was yielded by PawnUtility. Discarding a pawn means that he is no longer managed by anything.");
                    }
                    else if (p2.Faction != null && p2.Faction.IsPlayer)
                    {
                        playerCount++;
                    }
                }

                hit = new RelationPoolCacheEntry
                {
                    RaceDef = raceDef,
                    Tick = now,
                    Signature = sig,
                    Pawns = arr,
                    PlayerCount = playerCount
                };
                RelPoolCache[relPoolCursor & 3] = hit;
                relPoolCursor++;
            }

            Pawn[] array = hit.Pawns;
            if (array.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnGeneration);
                return false;
            }

            float baseWeight = 45f + (float)hit.PlayerCount * 2.7f;
            PawnGenerationRequest localReq = request;

            PawnRelationDef[] bloodRels = relBloodRef!();
            var bloodSamples = new Pair<Pawn, PawnRelationDef>[40];
            for (int i = 0; i < 40; i++)
            {
                bloodSamples[i] = new Pair<Pawn, PawnRelationDef>(array[Rand.Range(0, array.Length)], bloodRels[Rand.Range(0, bloodRels.Length)]);
            }
            Pair<Pawn, PawnRelationDef> chosenBlood = bloodSamples.RandomElementByWeightWithDefault(
                x => x.Second.generationChanceFactor * x.Second.Worker.GenerationChance(pawn, x.First, localReq),
                baseWeight * 40f / (float)(array.Length * bloodRels.Length));
            if (chosenBlood.First != null)
            {
                chosenBlood.Second.Worker.CreateRelation(pawn, chosenBlood.First, ref request);
            }

            if (pawn.kindDef.generateInitialNonFamilyRelations)
            {
                PawnRelationDef[] nonBloodRels = relNonBloodRef!();
                var nonBloodSamples = new Pair<Pawn, PawnRelationDef>[40];
                for (int i = 0; i < 40; i++)
                {
                    nonBloodSamples[i] = new Pair<Pawn, PawnRelationDef>(array[Rand.Range(0, array.Length)], nonBloodRels[Rand.Range(0, nonBloodRels.Length)]);
                }
                Pair<Pawn, PawnRelationDef> chosenNonBlood = nonBloodSamples.RandomElementByWeightWithDefault(
                    x => x.Second.generationChanceFactor * x.Second.Worker.GenerationChance(pawn, x.First, localReq),
                    baseWeight * 40f / (float)(array.Length * nonBloodRels.Length));
                if (chosenNonBlood.First != null)
                {
                    chosenNonBlood.Second.Worker.CreateRelation(pawn, chosenNonBlood.First, ref request);
                }
            }

            CompatManager.RecordHit(FeatureId.FastPawnGeneration);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnGeneration, ex);
            return true;
        }
    }
}
