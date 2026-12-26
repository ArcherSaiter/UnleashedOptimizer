using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class FastTraderStockGenOpt
{
    private sealed class CategoryPool
    {
        public ThingDef[] Defs = Array.Empty<ThingDef>();
    }

    private sealed class TagPool
    {
        public ThingDef[] Defs = Array.Empty<ThingDef>();
        public float[] Weights = Array.Empty<float>();
    }

    private sealed class MiscPool
    {
        public ThingDef[] Defs = Array.Empty<ThingDef>();
        public float[] PrefixSums = Array.Empty<float>();
        public float TotalWeight;
    }

    private sealed class AnimalPool
    {
        public PawnKindDef[] Kinds = Array.Empty<PawnKindDef>();
        public bool[] InMatingPair = Array.Empty<bool>();
        public float[] BaseWeights = Array.Empty<float>();
    }

    private static readonly ConditionalWeakTable<StockGenerator_Category, CategoryPool> CategoryPools = new();
    private static readonly ConditionalWeakTable<StockGenerator_Tag, TagPool> TagPools = new();
    private static readonly ConditionalWeakTable<StockGenerator_MiscItems, MiscPool> MiscPools = new();
    private static readonly ConditionalWeakTable<StockGenerator_Animals, AnimalPool> AnimalPools = new();

    private static AccessTools.FieldRef<StockGenerator_Category, ThingCategoryDef?>? catDefRef;
    private static AccessTools.FieldRef<StockGenerator_Category, IntRange>? catCountRangeRef;
    private static AccessTools.FieldRef<StockGenerator_Category, List<ThingDef>?>? catExclDefsRef;
    private static AccessTools.FieldRef<StockGenerator_Category, List<ThingCategoryDef>?>? catExclCatsRef;
    private static Func<StockGenerator, ThingDef, int>? randomCountOfFn;

    private static AccessTools.FieldRef<StockGenerator_Tag, IntRange>? tagCountRangeRef;
    private static AccessTools.FieldRef<StockGenerator_Tag, List<ThingDef>?>? tagExclDefsRef;
    private static Func<StockGenerator_Tag, ThingDef, float>? tagWeightFn;

    private static Func<StockGenerator_MiscItems, ThingDef, Faction?, Thing>? miscMakeThingFn;
    private static Func<StockGenerator_MiscItems, ThingDef, float>? miscWeightFn;

    private static AccessTools.FieldRef<StockGenerator_Animals, List<string>?>? animTagsSellRef;
    private static AccessTools.FieldRef<StockGenerator_Animals, List<string>?>? animMatingRef;
    private static AccessTools.FieldRef<StockGenerator_Animals, IntRange>? animKindCountRef;
    private static AccessTools.FieldRef<StockGenerator_Animals, float>? animMinWildRef;
    private static AccessTools.FieldRef<StockGenerator_Animals, float>? animMaxWildRef;
    private static AccessTools.FieldRef<StockGenerator_Animals, bool>? animCheckTempRef;
    private static Func<StockGenerator_Animals, PawnKindDef, float>? animSelectionChanceFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastTraderStockGen).SubId;

        // Sub-patch A: StockGenerator_Category.GenerateThings
        catDefRef = ReflectionUtil.TryFieldRef<StockGenerator_Category, ThingCategoryDef?>("categoryDef")
            ?? throw new InvalidOperationException("StockGenerator_Category.categoryDef not found.");
        catCountRangeRef = ReflectionUtil.TryFieldRef<StockGenerator_Category, IntRange>("thingDefCountRange")
            ?? throw new InvalidOperationException("StockGenerator_Category.thingDefCountRange not found.");
        catExclDefsRef = ReflectionUtil.TryFieldRef<StockGenerator_Category, List<ThingDef>?>("excludedThingDefs")
            ?? throw new InvalidOperationException("StockGenerator_Category.excludedThingDefs not found.");
        catExclCatsRef = ReflectionUtil.TryFieldRef<StockGenerator_Category, List<ThingCategoryDef>?>("excludedCategories")
            ?? throw new InvalidOperationException("StockGenerator_Category.excludedCategories not found.");
        MethodInfo mRandomCountOf = AccessTools.DeclaredMethod(typeof(StockGenerator), "RandomCountOf", new[] { typeof(ThingDef) })
            ?? throw new InvalidOperationException("StockGenerator.RandomCountOf not found.");
        randomCountOfFn = (Func<StockGenerator, ThingDef, int>)mRandomCountOf.CreateDelegate(typeof(Func<StockGenerator, ThingDef, int>));

        MethodInfo? mCatGen = AccessTools.DeclaredMethod(typeof(StockGenerator_Category), nameof(StockGenerator_Category.GenerateThings), new[] { typeof(PlanetTile), typeof(Faction) });
        if (mCatGen != null)
        {
            var hCat = new Harmony(baseId + ".category");
            hCat.Patch(mCatGen, prefix: new HarmonyMethod(typeof(FastTraderStockGenOpt), nameof(CategoryGeneratePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastTraderStockGen, mCatGen, GuardMode.StepAsideOnConflict, subHarmony: hCat);
        }

        // Sub-patch B: StockGenerator_Tag.GenerateThings
        tagCountRangeRef = ReflectionUtil.TryFieldRef<StockGenerator_Tag, IntRange>("thingDefCountRange")
            ?? throw new InvalidOperationException("StockGenerator_Tag.thingDefCountRange not found.");
        tagExclDefsRef = ReflectionUtil.TryFieldRef<StockGenerator_Tag, List<ThingDef>?>("excludedThingDefs")
            ?? throw new InvalidOperationException("StockGenerator_Tag.excludedThingDefs not found.");
        MethodInfo? mTagWeight = AccessTools.DeclaredMethod(typeof(StockGenerator_Tag), "SelectionWeight", new[] { typeof(ThingDef) });
        MethodInfo? mTagGen = AccessTools.DeclaredMethod(typeof(StockGenerator_Tag), nameof(StockGenerator_Tag.GenerateThings), new[] { typeof(PlanetTile), typeof(Faction) });
        if (mTagWeight != null && mTagGen != null)
        {
            tagWeightFn = (Func<StockGenerator_Tag, ThingDef, float>)mTagWeight.CreateDelegate(typeof(Func<StockGenerator_Tag, ThingDef, float>));
            var hTag = new Harmony(baseId + ".tag");
            hTag.Patch(mTagGen, prefix: new HarmonyMethod(typeof(FastTraderStockGenOpt), nameof(TagGeneratePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastTraderStockGen, mTagGen, GuardMode.StepAsideOnConflict, subHarmony: hTag);
            CompatManager.RegisterGuard(FeatureId.FastTraderStockGen, AccessTools.DeclaredMethod(typeof(StockGenerator_Tag), nameof(StockGenerator_Tag.HandlesThingDef), new[] { typeof(ThingDef) }), GuardMode.ObserveCoexist, subHarmony: hTag);
        }

        // Sub-patch C: StockGenerator_MiscItems.GenerateThings (covers MarketValue & misc item subclasses)
        MethodInfo? mMiscMake = AccessTools.DeclaredMethod(typeof(StockGenerator_MiscItems), "MakeThing", new[] { typeof(ThingDef), typeof(Faction) });
        MethodInfo? mMiscWeight = AccessTools.DeclaredMethod(typeof(StockGenerator_MiscItems), "SelectionWeight", new[] { typeof(ThingDef) });
        MethodInfo? mMiscGen = AccessTools.DeclaredMethod(typeof(StockGenerator_MiscItems), nameof(StockGenerator_MiscItems.GenerateThings), new[] { typeof(PlanetTile), typeof(Faction) });
        if (mMiscMake != null && mMiscWeight != null && mMiscGen != null)
        {
            miscMakeThingFn = (Func<StockGenerator_MiscItems, ThingDef, Faction?, Thing>)mMiscMake.CreateDelegate(typeof(Func<StockGenerator_MiscItems, ThingDef, Faction?, Thing>));
            miscWeightFn = (Func<StockGenerator_MiscItems, ThingDef, float>)mMiscWeight.CreateDelegate(typeof(Func<StockGenerator_MiscItems, ThingDef, float>));
            var hMisc = new Harmony(baseId + ".misc");
            hMisc.Patch(mMiscGen, prefix: new HarmonyMethod(typeof(FastTraderStockGenOpt), nameof(MiscGeneratePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastTraderStockGen, mMiscGen, GuardMode.StepAsideOnConflict, subHarmony: hMisc);
        }

        // Sub-patch D: StockGenerator_Animals.GenerateThings
        animTagsSellRef = ReflectionUtil.TryFieldRef<StockGenerator_Animals, List<string>?>("tradeTagsSell")
            ?? throw new InvalidOperationException("StockGenerator_Animals.tradeTagsSell not found.");
        animMatingRef = ReflectionUtil.TryFieldRef<StockGenerator_Animals, List<string>?>("createMatingPair")
            ?? throw new InvalidOperationException("StockGenerator_Animals.createMatingPair not found.");
        animKindCountRef = ReflectionUtil.TryFieldRef<StockGenerator_Animals, IntRange>("kindCountRange")
            ?? throw new InvalidOperationException("StockGenerator_Animals.kindCountRange not found.");
        animMinWildRef = ReflectionUtil.TryFieldRef<StockGenerator_Animals, float>("minWildness")
            ?? throw new InvalidOperationException("StockGenerator_Animals.minWildness not found.");
        animMaxWildRef = ReflectionUtil.TryFieldRef<StockGenerator_Animals, float>("maxWildness")
            ?? throw new InvalidOperationException("StockGenerator_Animals.maxWildness not found.");
        animCheckTempRef = ReflectionUtil.TryFieldRef<StockGenerator_Animals, bool>("checkTemperature")
            ?? throw new InvalidOperationException("StockGenerator_Animals.checkTemperature not found.");
        MethodInfo? mAnimChance = AccessTools.DeclaredMethod(typeof(StockGenerator_Animals), "SelectionChance", new[] { typeof(PawnKindDef) });
        MethodInfo? mAnimGen = AccessTools.DeclaredMethod(typeof(StockGenerator_Animals), nameof(StockGenerator_Animals.GenerateThings), new[] { typeof(PlanetTile), typeof(Faction) });
        if (mAnimChance != null && mAnimGen != null)
        {
            animSelectionChanceFn = (Func<StockGenerator_Animals, PawnKindDef, float>)mAnimChance.CreateDelegate(typeof(Func<StockGenerator_Animals, PawnKindDef, float>));
            var hAnim = new Harmony(baseId + ".animals");
            hAnim.Patch(mAnimGen, prefix: new HarmonyMethod(typeof(FastTraderStockGenOpt), nameof(AnimalsGeneratePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastTraderStockGen, mAnimGen, GuardMode.StepAsideOnConflict, subHarmony: hAnim);
        }

        CompatManager.OnAuditCompleted += ClearPools;
        GameLifecycleHooks.OnSessionReset += ClearPools;
    }

    private static void ClearPools()
    {
        CategoryPools.Clear();
        TagPools.Clear();
        MiscPools.Clear();
        AnimalPools.Clear();
    }

    // --- Sub-patch A: StockGenerator_Category ---

    private static CategoryPool GetCategoryPool(StockGenerator_Category sg)
    {
        if (CategoryPools.TryGetValue(sg, out CategoryPool? existing))
        {
            return existing;
        }

        ThingCategoryDef? cat = catDefRef!(sg);
        if (cat == null)
        {
            var empty = new CategoryPool();
            CategoryPools.AddOrUpdate(sg, empty);
            return empty;
        }

        HashSet<ThingDef>? excluded = null;
        List<ThingDef>? exclDefs = catExclDefsRef!(sg);
        if (exclDefs != null && exclDefs.Count > 0)
        {
            excluded = new HashSet<ThingDef>(exclDefs);
        }
        List<ThingCategoryDef>? exclCats = catExclCatsRef!(sg);
        if (exclCats != null && exclCats.Count > 0)
        {
            excluded ??= new HashSet<ThingDef>();
            for (int i = 0; i < exclCats.Count; i++)
            {
                foreach (ThingDef dt in exclCats[i].DescendantThingDefs)
                {
                    excluded.Add(dt);
                }
            }
        }

        int maxTech = (int)sg.maxTechLevelGenerate;
        var list = new List<ThingDef>(32);
        foreach (ThingDef t in cat.DescendantThingDefs)
        {
            if (t.tradeability.TraderCanSell()
                && (int)t.techLevel <= maxTech
                && (excluded == null || !excluded.Contains(t)))
            {
                list.Add(t);
            }
        }

        var pool = new CategoryPool { Defs = list.Count > 0 ? list.ToArray() : Array.Empty<ThingDef>() };
        CategoryPools.AddOrUpdate(sg, pool);
        return pool;
    }

    private static bool CategoryGeneratePrefix(StockGenerator_Category __instance, Faction? faction, ref IEnumerable<Thing> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastTraderStockGen))
        {
            return true;
        }

        try
        {
            CategoryPool pool = GetCategoryPool(__instance);
            CompatManager.RecordHit(FeatureId.FastTraderStockGen);
            __result = GenerateCategoryThings(__instance, pool.Defs, faction);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastTraderStockGen, ex);
            return true;
        }
    }

    private static IEnumerable<Thing> GenerateCategoryThings(StockGenerator_Category sg, ThingDef[] defs, Faction? faction)
    {
        int n = defs.Length;
        int numToUse = catCountRangeRef!(sg).RandomInRange;
        if (n == 0 || numToUse <= 0)
        {
            yield break;
        }

        HashSet<int>? picked = numToUse > 1 ? new HashSet<int>(Math.Min(numToUse, n)) : null;
        for (int i = 0; i < numToUse; i++)
        {
            int chosenIdx = -1;
            if (picked == null)
            {
                chosenIdx = Rand.Range(0, n);
            }
            else
            {
                int remaining = n - picked.Count;
                if (remaining <= 0)
                {
                    break;
                }
                int pickOrdinal = Rand.Range(0, remaining);
                int seen = 0;
                for (int j = 0; j < n; j++)
                {
                    if (!picked.Contains(j))
                    {
                        if (seen == pickOrdinal)
                        {
                            chosenIdx = j;
                            break;
                        }
                        seen++;
                    }
                }
                if (chosenIdx < 0)
                {
                    break;
                }
                picked.Add(chosenIdx);
            }

            ThingDef chosen = defs[chosenIdx];
            int cnt = randomCountOfFn!(sg, chosen);
            foreach (Thing item in StockGeneratorUtility.TryMakeForStock(chosen, cnt, faction))
            {
                yield return item;
            }
        }
    }

    // --- Sub-patch B: StockGenerator_Tag ---

    private static TagPool GetTagPool(StockGenerator_Tag sg)
    {
        if (TagPools.TryGetValue(sg, out TagPool? existing))
        {
            return existing;
        }

        List<ThingDef>? excl = tagExclDefsRef!(sg);
        HashSet<ThingDef>? exclSet = excl != null && excl.Count > 0 ? new HashSet<ThingDef>(excl) : null;
        Func<StockGenerator_Tag, ThingDef, float> weightFn = tagWeightFn!;

        var defs = new List<ThingDef>(32);
        var weights = new List<float>(32);
        List<ThingDef> allDefs = DefDatabase<ThingDef>.AllDefsListForReading;
        for (int i = 0; i < allDefs.Count; i++)
        {
            ThingDef d = allDefs[i];
            if (sg.HandlesThingDef(d)
                && d.tradeability.TraderCanSell()
                && d.PlayerAcquirable
                && (exclSet == null || !exclSet.Contains(d)))
            {
                float w = weightFn(sg, d);
                if (w > 0f)
                {
                    defs.Add(d);
                    weights.Add(w);
                }
            }
        }

        var pool = new TagPool
        {
            Defs = defs.Count > 0 ? defs.ToArray() : Array.Empty<ThingDef>(),
            Weights = weights.Count > 0 ? weights.ToArray() : Array.Empty<float>()
        };
        TagPools.AddOrUpdate(sg, pool);
        return pool;
    }

    private static bool TagGeneratePrefix(StockGenerator_Tag __instance, Faction? faction, ref IEnumerable<Thing> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastTraderStockGen))
        {
            return true;
        }

        try
        {
            TagPool pool = GetTagPool(__instance);
            CompatManager.RecordHit(FeatureId.FastTraderStockGen);
            __result = GenerateTagThings(__instance, pool, faction);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastTraderStockGen, ex);
            return true;
        }
    }

    private static IEnumerable<Thing> GenerateTagThings(StockGenerator_Tag sg, TagPool pool, Faction? faction)
    {
        ThingDef[] defs = pool.Defs;
        float[] weights = pool.Weights;
        int n = defs.Length;
        int numToUse = tagCountRangeRef!(sg).RandomInRange;
        if (n == 0 || numToUse <= 0)
        {
            yield break;
        }

        bool[]? used = numToUse > 1 ? new bool[n] : null;
        for (int i = 0; i < numToUse; i++)
        {
            float totalWeight = 0f;
            for (int j = 0; j < n; j++)
            {
                if (used == null || !used[j])
                {
                    totalWeight += weights[j];
                }
            }
            if (totalWeight <= 0f)
            {
                break;
            }

            float target = Rand.Value * totalWeight;
            float acc = 0f;
            int chosenIdx = -1;
            for (int j = 0; j < n; j++)
            {
                if (used != null && used[j])
                {
                    continue;
                }
                acc += weights[j];
                chosenIdx = j;
                if (acc >= target)
                {
                    break;
                }
            }
            if (chosenIdx < 0)
            {
                break;
            }
            if (used != null)
            {
                used[chosenIdx] = true;
            }

            ThingDef chosen = defs[chosenIdx];
            int cnt = randomCountOfFn!(sg, chosen);
            foreach (Thing item in StockGeneratorUtility.TryMakeForStock(chosen, cnt, faction))
            {
                yield return item;
            }
        }
    }

    // --- Sub-patch C: StockGenerator_MiscItems ---

    private static MiscPool GetMiscPool(StockGenerator_MiscItems sg)
    {
        if (MiscPools.TryGetValue(sg, out MiscPool? existing))
        {
            return existing;
        }

        Func<StockGenerator_MiscItems, ThingDef, float> weightFn = miscWeightFn!;
        int maxTech = (int)sg.maxTechLevelGenerate;
        var defs = new List<ThingDef>(64);
        var prefix = new List<float>(64);
        float sum = 0f;

        List<ThingDef> allDefs = DefDatabase<ThingDef>.AllDefsListForReading;
        for (int i = 0; i < allDefs.Count; i++)
        {
            ThingDef t = allDefs[i];
            if (sg.HandlesThingDef(t) && t.tradeability.TraderCanSell() && (int)t.techLevel <= maxTech)
            {
                float w = weightFn(sg, t);
                if (w > 0f)
                {
                    sum += w;
                    defs.Add(t);
                    prefix.Add(sum);
                }
            }
        }

        var pool = new MiscPool
        {
            Defs = defs.Count > 0 ? defs.ToArray() : Array.Empty<ThingDef>(),
            PrefixSums = prefix.Count > 0 ? prefix.ToArray() : Array.Empty<float>(),
            TotalWeight = sum
        };
        MiscPools.AddOrUpdate(sg, pool);
        return pool;
    }

    private static bool MiscGeneratePrefix(StockGenerator_MiscItems __instance, Faction? faction, ref IEnumerable<Thing> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastTraderStockGen))
        {
            return true;
        }

        try
        {
            MiscPool pool = GetMiscPool(__instance);
            CompatManager.RecordHit(FeatureId.FastTraderStockGen);
            __result = GenerateMiscThings(__instance, pool, faction);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastTraderStockGen, ex);
            return true;
        }
    }

    private static IEnumerable<Thing> GenerateMiscThings(StockGenerator_MiscItems sg, MiscPool pool, Faction? faction)
    {
        int count = sg.countRange.RandomInRange;
        ThingDef[] defs = pool.Defs;
        float[] prefix = pool.PrefixSums;
        float total = pool.TotalWeight;
        if (defs.Length == 0 || total <= 0f || count <= 0)
        {
            yield break;
        }

        Func<StockGenerator_MiscItems, ThingDef, Faction?, Thing> makeThing = miscMakeThingFn!;
        for (int i = 0; i < count; i++)
        {
            float target = Rand.Value * total;
            int idx = Array.BinarySearch(prefix, target);
            if (idx < 0)
            {
                idx = ~idx;
            }
            if (idx >= defs.Length)
            {
                idx = defs.Length - 1;
            }
            yield return makeThing(sg, defs[idx], faction);
        }
    }

    // --- Sub-patch D: StockGenerator_Animals ---

    private static AnimalPool GetAnimalPool(StockGenerator_Animals sg)
    {
        if (AnimalPools.TryGetValue(sg, out AnimalPool? existing))
        {
            return existing;
        }

        List<string>? tagsSell = animTagsSellRef!(sg);
        List<string>? matingTags = animMatingRef!(sg);
        float minWild = animMinWildRef!(sg);
        float maxWild = animMaxWildRef!(sg);
        Func<StockGenerator_Animals, PawnKindDef, float> chanceFn = animSelectionChanceFn!;

        var kinds = new List<PawnKindDef>(32);
        var mating = new List<bool>(32);
        var weights = new List<float>(32);

        List<PawnKindDef> allKinds = DefDatabase<PawnKindDef>.AllDefsListForReading;
        for (int i = 0; i < allKinds.Count; i++)
        {
            PawnKindDef k = allKinds[i];
            if (!k.RaceProps.Animal || k.race?.tradeTags == null || !k.race.tradeability.TraderCanSell())
            {
                continue;
            }

            float wildness = k.race.GetStatValueAbstract(StatDefOf.Wildness);
            if (wildness < minWild || wildness > maxWild || wildness > 1f)
            {
                continue;
            }

            List<string> rTags = k.race.tradeTags;
            bool sellMatch = false;
            if (tagsSell != null)
            {
                for (int j = 0; j < tagsSell.Count; j++)
                {
                    if (rTags.Contains(tagsSell[j]))
                    {
                        sellMatch = true;
                        break;
                    }
                }
            }
            if (!sellMatch)
            {
                continue;
            }

            float chance = chanceFn(sg, k);
            if (chance <= 0f)
            {
                continue;
            }

            bool canMate = false;
            if (matingTags != null && matingTags.Count > 0)
            {
                for (int j = 0; j < rTags.Count; j++)
                {
                    if (matingTags.Contains(rTags[j]))
                    {
                        canMate = true;
                        break;
                    }
                }
            }

            kinds.Add(k);
            mating.Add(canMate);
            weights.Add(chance);
        }

        var pool = new AnimalPool
        {
            Kinds = kinds.Count > 0 ? kinds.ToArray() : Array.Empty<PawnKindDef>(),
            InMatingPair = mating.Count > 0 ? mating.ToArray() : Array.Empty<bool>(),
            BaseWeights = weights.Count > 0 ? weights.ToArray() : Array.Empty<float>()
        };
        AnimalPools.AddOrUpdate(sg, pool);
        return pool;
    }

    private static bool AnimalsGeneratePrefix(StockGenerator_Animals __instance, PlanetTile forTile, ref IEnumerable<Thing> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastTraderStockGen))
        {
            return true;
        }

        try
        {
            AnimalPool pool = GetAnimalPool(__instance);
            CompatManager.RecordHit(FeatureId.FastTraderStockGen);
            __result = GenerateAnimalThings(__instance, pool, forTile);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastTraderStockGen, ex);
            return true;
        }
    }

    private static IEnumerable<Thing> GenerateAnimalThings(StockGenerator_Animals sg, AnimalPool pool, PlanetTile forTile)
    {
        PawnKindDef[] poolKinds = pool.Kinds;
        int n = poolKinds.Length;
        if (n == 0)
        {
            yield break;
        }

        int numKinds = animKindCountRef!(sg).RandomInRange;
        int count = sg.countRange.RandomInRange;
        bool checkTemp = animCheckTempRef!(sg);

        PlanetTile tempTile = forTile;
        if (checkTemp && !tempTile.Valid && Find.AnyPlayerHomeMap != null)
        {
            tempTile = Find.AnyPlayerHomeMap.Tile;
        }

        bool[] allowed = new bool[n];
        int allowedCount = 0;
        for (int i = 0; i < n; i++)
        {
            bool ok = !checkTemp || !tempTile.Valid || Find.World.tileTemperatures.SeasonAndOutdoorTemperatureAcceptableFor(tempTile, poolKinds[i].race);
            allowed[i] = ok;
            if (ok)
            {
                allowedCount++;
            }
        }
        if (allowedCount == 0)
        {
            yield break;
        }

        List<string>? matingTags = animMatingRef!(sg);
        if (count > 1 && matingTags != null && matingTags.Count > 0)
        {
            float mateTotal = 0f;
            int mateCandidates = 0;
            for (int i = 0; i < n; i++)
            {
                if (allowed[i] && pool.InMatingPair[i])
                {
                    mateCandidates++;
                    float factor = PawnUtility.PlayerHasReproductivePair(poolKinds[i]) ? 0.5f : 1f;
                    mateTotal += factor * pool.BaseWeights[i];
                }
            }

            if (mateCandidates > 0 && mateTotal > 0f)
            {
                float target = Rand.Value * mateTotal;
                float acc = 0f;
                PawnKindDef? matingKind = null;
                for (int i = 0; i < n; i++)
                {
                    if (!allowed[i] || !pool.InMatingPair[i])
                    {
                        continue;
                    }
                    float factor = PawnUtility.PlayerHasReproductivePair(poolKinds[i]) ? 0.5f : 1f;
                    acc += factor * pool.BaseWeights[i];
                    matingKind = poolKinds[i];
                    if (acc >= target)
                    {
                        break;
                    }
                }

                if (matingKind != null)
                {
                    var reqFemale = new PawnGenerationRequest(matingKind, null, PawnGenerationContext.NonPlayer, forTile, fixedGender: Gender.Female);
                    yield return PawnGenerator.GeneratePawn(reqFemale);
                    var reqMale = new PawnGenerationRequest(matingKind, null, PawnGenerationContext.NonPlayer, forTile, fixedGender: Gender.Male);
                    yield return PawnGenerator.GeneratePawn(reqMale);
                    count -= 2;
                }
            }
        }

        if (count <= 0)
        {
            yield break;
        }

        var chosenKinds = new List<PawnKindDef>(Math.Min(numKinds, allowedCount));
        for (int i = 0; i < numKinds; i++)
        {
            float totalW = 0f;
            for (int j = 0; j < n; j++)
            {
                if (allowed[j])
                {
                    totalW += pool.BaseWeights[j];
                }
            }
            if (totalW <= 0f)
            {
                break;
            }

            float target = Rand.Value * totalW;
            float acc = 0f;
            int pickedIdx = -1;
            for (int j = 0; j < n; j++)
            {
                if (!allowed[j])
                {
                    continue;
                }
                acc += pool.BaseWeights[j];
                pickedIdx = j;
                if (acc >= target)
                {
                    break;
                }
            }
            if (pickedIdx < 0)
            {
                break;
            }
            allowed[pickedIdx] = false;
            chosenKinds.Add(poolKinds[pickedIdx]);
        }

        if (chosenKinds.Count == 0)
        {
            yield break;
        }

        for (int i = 0; i < count; i++)
        {
            PawnKindDef kind = chosenKinds[Rand.Range(0, chosenKinds.Count)];
            var request = new PawnGenerationRequest(kind, null, PawnGenerationContext.NonPlayer, forTile);
            yield return PawnGenerator.GeneratePawn(request);
        }
    }
}
