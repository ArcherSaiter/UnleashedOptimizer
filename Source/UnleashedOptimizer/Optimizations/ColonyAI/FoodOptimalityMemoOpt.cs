using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class FoodOptimalityMemoOpt
{
    private readonly struct FoodMoodKey : IEquatable<FoodMoodKey>
    {
        public readonly int EaterId;
        public readonly ushort FoodDefIdx;
        public readonly ushort SourceDefIdx;
        public readonly ushort StuffIdx;
        public readonly bool IsNotFresh;
        public readonly byte RotStageVal;
        public readonly byte QualityVal;
        public readonly ushort CorpseRaceIdx;
        public readonly int IngCount;
        public readonly int Ing0;
        public readonly int Ing1;
        public readonly int Ing2;
        public readonly long IngHash;

        public FoodMoodKey(
            int eaterId,
            ushort foodDefIdx,
            ushort sourceDefIdx,
            ushort stuffIdx,
            bool isNotFresh,
            byte rotStageVal,
            byte qualityVal,
            ushort corpseRaceIdx,
            int ingCount,
            int ing0,
            int ing1,
            int ing2,
            long ingHash)
        {
            EaterId = eaterId;
            FoodDefIdx = foodDefIdx;
            SourceDefIdx = sourceDefIdx;
            StuffIdx = stuffIdx;
            IsNotFresh = isNotFresh;
            RotStageVal = rotStageVal;
            QualityVal = qualityVal;
            CorpseRaceIdx = corpseRaceIdx;
            IngCount = ingCount;
            Ing0 = ing0;
            Ing1 = ing1;
            Ing2 = ing2;
            IngHash = ingHash;
        }

        public bool Equals(FoodMoodKey other)
        {
            return EaterId == other.EaterId
                && FoodDefIdx == other.FoodDefIdx
                && SourceDefIdx == other.SourceDefIdx
                && StuffIdx == other.StuffIdx
                && IsNotFresh == other.IsNotFresh
                && RotStageVal == other.RotStageVal
                && QualityVal == other.QualityVal
                && CorpseRaceIdx == other.CorpseRaceIdx
                && IngCount == other.IngCount
                && Ing0 == other.Ing0
                && Ing1 == other.Ing1
                && Ing2 == other.Ing2
                && IngHash == other.IngHash;
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int h = EaterId;
                h = (h * 397) ^ FoodDefIdx;
                h = (h * 397) ^ SourceDefIdx;
                h = (h * 397) ^ StuffIdx;
                h = (h * 397) ^ (IsNotFresh ? 1 : 0);
                h = (h * 397) ^ RotStageVal;
                h = (h * 397) ^ QualityVal;
                h = (h * 397) ^ CorpseRaceIdx;
                h = (h * 397) ^ IngCount;
                h = (h * 397) ^ IngHash.GetHashCode();
                return h;
            }
        }
    }

    private static AccessTools.FieldRef<SimpleCurve>? moodCurveRef;

    [ThreadStatic]
    private static int tlCachedTick = -1;

    [ThreadStatic]
    private static Dictionary<FoodMoodKey, float>? tlMemo;

    public static void Install(Harmony harmony)
    {
        FieldInfo curveField = AccessTools.Field(typeof(FoodUtility), "FoodOptimalityEffectFromMoodCurve")
            ?? throw new InvalidOperationException("FoodUtility.FoodOptimalityEffectFromMoodCurve not found.");
        moodCurveRef = AccessTools.StaticFieldRefAccess<SimpleCurve>(curveField);

        MethodInfo foodOpt = AccessTools.DeclaredMethod(
            typeof(FoodUtility),
            nameof(FoodUtility.FoodOptimality),
            new[] { typeof(Pawn), typeof(Thing), typeof(ThingDef), typeof(float), typeof(bool) })
            ?? throw new InvalidOperationException("FoodUtility.FoodOptimality not found.");

        harmony.Patch(foodOpt, prefix: new HarmonyMethod(typeof(FoodOptimalityMemoOpt), nameof(FoodOptimalityPrefix)));

        CompatManager.RegisterGuard(FeatureId.FoodOptimalityMemo, foodOpt, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(
            FeatureId.FoodOptimalityMemo,
            AccessTools.DeclaredMethod(typeof(FoodUtility), nameof(FoodUtility.ThoughtsFromIngesting), new[] { typeof(Pawn), typeof(Thing), typeof(ThingDef) }),
            GuardMode.ObserveCoexist);
    }

    private static FoodMoodKey BuildMoodKey(Pawn eater, Thing foodSource, ThingDef foodDef, CompRottable? compRottable)
    {
        ushort corpseRaceIdx = 0;
        if (foodSource is Corpse corpse && corpse.InnerPawn?.def != null)
        {
            corpseRaceIdx = corpse.InnerPawn.def.index;
        }

        byte rotVal = compRottable != null ? (byte)compRottable.Stage : (byte)255;
        byte qualVal = foodSource.TryGetQuality(out QualityCategory qc) ? (byte)qc : (byte)255;
        ushort stuffIdx = foodSource.Stuff != null ? foodSource.Stuff.index : (ushort)0;

        int ingCount = 0;
        int i0 = -1, i1 = -1, i2 = -1;
        long fnv = unchecked((long)14695981039346656037UL);
        CompIngredients? compIng = foodSource.TryGetComp<CompIngredients>();
        if (compIng != null && compIng.ingredients != null)
        {
            List<ThingDef> ings = compIng.ingredients;
            ingCount = ings.Count;
            if (ingCount > 0) i0 = ings[0]?.index ?? -1;
            if (ingCount > 1) i1 = ings[1]?.index ?? -1;
            if (ingCount > 2) i2 = ings[2]?.index ?? -1;
            for (int i = 0; i < ingCount; i++)
            {
                int idx = ings[i]?.index ?? -1;
                fnv ^= (uint)idx;
                fnv = unchecked(fnv * 1099511628211L);
            }
        }

        return new FoodMoodKey(
            eater.thingIDNumber,
            foodDef.index,
            foodSource.def.index,
            stuffIdx,
            foodSource.IsNotFresh(),
            rotVal,
            qualVal,
            corpseRaceIdx,
            ingCount,
            i0,
            i1,
            i2,
            fnv);
    }

    private static float GetMoodOptimalityOffset(Pawn eater, Thing foodSource, ThingDef foodDef, SimpleCurve curve, CompRottable? compRottable)
    {
        if (foodSource is Building_NutrientPasteDispenser || foodSource is Pawn)
        {
            List<FoodUtility.ThoughtFromIngesting> raw = FoodUtility.ThoughtsFromIngesting(eater, foodSource, foodDef);
            float sum = 0f;
            for (int i = 0; i < raw.Count; i++)
            {
                sum += curve.Evaluate(raw[i].thought.stages[0].baseMoodEffect);
            }
            return sum;
        }

        int now = GenTicks.TicksGame;
        Dictionary<FoodMoodKey, float> memo = tlMemo ??= new Dictionary<FoodMoodKey, float>(64);
        if (tlCachedTick != now)
        {
            memo.Clear();
            tlCachedTick = now;
        }

        FoodMoodKey key = BuildMoodKey(eater, foodSource, foodDef, compRottable);
        if (memo.TryGetValue(key, out float cached))
        {
            CompatManager.RecordHit(FeatureId.FoodOptimalityMemo);
            return cached;
        }

        List<FoodUtility.ThoughtFromIngesting> list = FoodUtility.ThoughtsFromIngesting(eater, foodSource, foodDef);
        float offset = 0f;
        for (int i = 0; i < list.Count; i++)
        {
            offset += curve.Evaluate(list[i].thought.stages[0].baseMoodEffect);
        }

        if (memo.Count >= 256)
        {
            memo.Clear();
        }
        memo[key] = offset;
        return offset;
    }

    private static bool FoodOptimalityPrefix(
        Pawn eater,
        Thing foodSource,
        ThingDef foodDef,
        float dist,
        bool takingToInventory,
        ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FoodOptimalityMemo))
        {
            return true;
        }

        try
        {
            if (eater == null || foodSource == null || foodDef?.ingestible == null)
            {
                return true;
            }

            float num = 300f - dist;
            switch (foodDef.ingestible.preferability)
            {
                case FoodPreferability.NeverForNutrition:
                    __result = -9999999f;
                    return false;
                case FoodPreferability.DesperateOnly:
                    num -= 150f;
                    break;
                case FoodPreferability.DesperateOnlyForHumanlikes:
                    if (eater.RaceProps.Humanlike)
                    {
                        num -= 150f;
                    }
                    break;
            }

            CompRottable? compRottable = foodSource.TryGetComp<CompRottable>();
            if (compRottable != null)
            {
                if (compRottable.Stage == RotStage.Dessicated)
                {
                    __result = -9999999f;
                    return false;
                }
                if (!takingToInventory && compRottable.Stage == RotStage.Fresh && compRottable.TicksUntilRotAtCurrentTemp < 30000)
                {
                    num += 12f;
                }
            }

            if (eater.needs != null && eater.needs.mood != null)
            {
                num += GetMoodOptimalityOffset(eater, foodSource, foodDef, moodCurveRef!(), compRottable);
            }

            if (foodDef.ingestible != null)
            {
                if (eater.RaceProps.Humanlike)
                {
                    num += foodDef.ingestible.optimalityOffsetHumanlikes;
                    if (eater.genes != null && foodDef.IsRawHumanFood() && eater.genes.DontMindRawFood)
                    {
                        num += ThingDefOf.MealSimple.ingestible.optimalityOffsetHumanlikes;
                    }
                }
                else if (eater.IsAnimal)
                {
                    num += foodDef.ingestible.optimalityOffsetFeedingAnimals;
                }
            }

            if (eater.story != null && eater.story.traits.AnyTraitHasIngestibleOverrides)
            {
                List<Trait> allTraits = eater.story.traits.allTraits;
                for (int i = 0; i < allTraits.Count; i++)
                {
                    Trait tr = allTraits[i];
                    if (tr.Suppressed)
                    {
                        continue;
                    }
                    List<IngestibleModifiers>? mods = tr.CurrentData.ingestibleModifiers;
                    if (mods == null || mods.Count == 0)
                    {
                        continue;
                    }
                    for (int j = 0; j < mods.Count; j++)
                    {
                        if (mods[j].ingestible == foodDef)
                        {
                            num += mods[j].optimalityOffset;
                        }
                    }
                }
            }

            __result = num;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FoodOptimalityMemo, ex);
            return true;
        }
    }
}
