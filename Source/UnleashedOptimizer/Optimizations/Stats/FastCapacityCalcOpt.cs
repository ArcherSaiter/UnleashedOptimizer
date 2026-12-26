using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnleashedOptimizer.Optimizations.Lookups;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Stats;

internal static class FastCapacityCalcOpt
{
    public static void Install(Harmony harmony)
    {
        HediffSetSnapshotCache.EnsureInitialized();
        GenePlanCache.EnsureInitialized();

        MethodInfo? calcCap = AccessTools.DeclaredMethod(
            typeof(PawnCapacityUtility),
            nameof(PawnCapacityUtility.CalculateCapacityLevel),
            new[] { typeof(HediffSet), typeof(PawnCapacityDef), typeof(List<PawnCapacityUtility.CapacityImpactor>), typeof(bool) });

        if (calcCap != null)
        {
            var hCap = new Harmony(FeatureRegistry.Get(FeatureId.FastCapacityCalc).SubId + ".caplevel");
            hCap.Patch(calcCap, prefix: new HarmonyMethod(typeof(FastCapacityCalcOpt), nameof(CalcCapacityPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastCapacityCalc, calcCap, GuardMode.StepAsideOnConflict, subHarmony: hCap);
        }

        MethodInfo? calcPart = AccessTools.DeclaredMethod(
            typeof(PawnCapacityUtility),
            nameof(PawnCapacityUtility.CalculatePartEfficiency),
            new[] { typeof(HediffSet), typeof(BodyPartRecord), typeof(bool), typeof(List<PawnCapacityUtility.CapacityImpactor>) });

        if (calcPart != null)
        {
            var hPart = new Harmony(FeatureRegistry.Get(FeatureId.FastCapacityCalc).SubId + ".parteff");
            hPart.Patch(calcPart, prefix: new HarmonyMethod(typeof(FastCapacityCalcOpt), nameof(CalcPartEffPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastCapacityCalc, calcPart, GuardMode.StepAsideOnConflict, subHarmony: hPart);
        }
    }

    private static bool CalcCapacityPrefix(
        HediffSet diffSet,
        PawnCapacityDef capacity,
        List<PawnCapacityUtility.CapacityImpactor>? impactors,
        bool forTradePrice,
        ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastCapacityCalc))
        {
            return true;
        }

        try
        {
            if (diffSet?.pawn == null || capacity == null)
            {
                return true;
            }

            if (capacity.zeroIfCannotBeAwake && !diffSet.pawn.health.capacities.CanBeAwake)
            {
                impactors?.Add(new PawnCapacityUtility.CapacityImpactorCapacity
                {
                    capacity = PawnCapacityDefOf.Consciousness
                });
                __result = 0f;
                return false;
            }

            float num = capacity.Worker.CalculateCapacityLevel(diffSet, impactors);
            if (num > 0f)
            {
                float maxCap = 99999f;
                float factor = 1f;

                List<Hediff> hediffs = diffSet.hediffs;
                HediffSetSnapshot snap = HediffSetSnapshotCache.Get(diffSet, hediffs, hediffs.Count);
                Hediff[] capHediffs = snap.CapModHediffs;

                for (int i = 0; i < capHediffs.Length; i++)
                {
                    Hediff hediff = capHediffs[i];
                    if (forTradePrice && !hediff.def.priceImpact)
                    {
                        continue;
                    }
                    List<PawnCapacityModifier>? capMods = hediff.CapMods;
                    if (capMods == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < capMods.Count; j++)
                    {
                        PawnCapacityModifier cm = capMods[j];
                        if (cm.capacity == capacity)
                        {
                            num += cm.offset;
                            float postFac = cm.postFactor;
                            HediffStage? stage = hediff.CurStage;
                            if (stage != null && stage.capacityFactorEffectMultiplier != null)
                            {
                                postFac = StatWorker.ScaleFactor(postFac, hediff.pawn.GetStatValue(stage.capacityFactorEffectMultiplier));
                            }
                            factor *= postFac;
                            float sm = cm.EvaluateSetMax(diffSet.pawn);
                            if (sm < maxCap)
                            {
                                maxCap = sm;
                            }
                            impactors?.Add(new PawnCapacityUtility.CapacityImpactorHediff
                            {
                                hediff = hediff
                            });
                        }
                    }
                }

                if (ModsConfig.BiotechActive && diffSet.pawn.genes != null)
                {
                    Gene[] capGenes = GenePlanCache.Get(diffSet.pawn.genes).CapModGenes;
                    for (int k = 0; k < capGenes.Length; k++)
                    {
                        Gene gene = capGenes[k];
                        if (!gene.Active)
                        {
                            continue;
                        }
                        List<PawnCapacityModifier>? capMods2 = gene.def.capMods;
                        if (capMods2 == null)
                        {
                            continue;
                        }
                        for (int l = 0; l < capMods2.Count; l++)
                        {
                            PawnCapacityModifier cm2 = capMods2[l];
                            if (cm2.capacity == capacity)
                            {
                                num += cm2.offset;
                                factor *= cm2.postFactor;
                                float sm2 = cm2.EvaluateSetMax(diffSet.pawn);
                                if (sm2 < maxCap)
                                {
                                    maxCap = sm2;
                                }
                                impactors?.Add(new PawnCapacityUtility.CapacityImpactorGene
                                {
                                    gene = gene
                                });
                            }
                        }
                    }
                }

                num *= factor;
                num = Mathf.Min(num, maxCap);
            }

            num = Mathf.Max(num, capacity.minValue);
            CompatManager.RecordHit(FeatureId.FastCapacityCalc);
            __result = GenMath.RoundedHundredth(num);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastCapacityCalc, ex);
            return true;
        }
    }

    private static bool CalcPartEffPrefix(
        HediffSet diffSet,
        BodyPartRecord part,
        bool ignoreAddedParts,
        List<PawnCapacityUtility.CapacityImpactor>? impactors,
        ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastCapacityCalc))
        {
            return true;
        }

        try
        {
            if (diffSet?.pawn == null || part == null)
            {
                return true;
            }

            List<Hediff> hediffs = diffSet.hediffs;
            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(diffSet, hediffs, hediffs.Count);

            if (snap.HasAddedParts)
            {
                Dictionary<BodyPartRecord, Hediff_AddedPart> addedMap = snap.AddedByPart!;
                for (BodyPartRecord? parent = part.parent; parent != null; parent = parent.parent)
                {
                    if (addedMap.TryGetValue(parent, out Hediff_AddedPart? ap))
                    {
                        impactors?.Add(new PawnCapacityUtility.CapacityImpactorHediff
                        {
                            hediff = ap
                        });
                        CompatManager.RecordHit(FeatureId.FastCapacityCalc);
                        __result = ap.def.addedPartProps.partEfficiency;
                        return false;
                    }
                }
            }

            if (part.parent != null && snap.HasMissingParts && snap.MissingByPart!.ContainsKey(part.parent))
            {
                CompatManager.RecordSkip(FeatureId.FastCapacityCalc);
                __result = 0f;
                return false;
            }

            Hediff[]? partHediffs = null;
            if (snap.HediffsByPart == null || !snap.HediffsByPart.TryGetValue(part, out partHediffs))
            {
                // No hediffs attached directly to this body part: avoid all scanning while matching fractional maxHp rounding.
                float maxHp = part.def.GetMaxHealth(diffSet.pawn);
                float curHp = part.def.destroyableByDamage ? maxHp : Mathf.Max(maxHp, 1f);
                curHp = Mathf.RoundToInt(Mathf.Max(curHp, 0f));
                float ratio = curHp / maxHp;
                if (ratio != 1f)
                {
                    if (DamageWorker_AddInjury.ShouldReduceDamageToPreservePart(part))
                    {
                        ratio = Mathf.InverseLerp(0.1f, 1f, ratio);
                    }
                    impactors?.Add(new PawnCapacityUtility.CapacityImpactorBodyPartHealth
                    {
                        bodyPart = part
                    });
                }
                CompatManager.RecordSkip(FeatureId.FastCapacityCalc);
                __result = Mathf.Max(ratio, 0f);
                return false;
            }

            float eff = 1f;
            if (!ignoreAddedParts)
            {
                for (int i = 0; i < partHediffs.Length; i++)
                {
                    if (partHediffs[i] is Hediff_AddedPart hap)
                    {
                        float partEff = hap.def.addedPartProps.partEfficiency;
                        eff *= partEff;
                        if (partEff != 1f)
                        {
                            impactors?.Add(new PawnCapacityUtility.CapacityImpactorHediff
                            {
                                hediff = hap
                            });
                        }
                    }
                }
            }

            float offset = 0f;
            bool ignoreMissingHp = false;
            bool anyMissing = false;
            float maxHealth = part.def.GetMaxHealth(diffSet.pawn);
            float health = maxHealth;

            for (int i = 0; i < partHediffs.Length; i++)
            {
                Hediff h = partHediffs[i];
                HediffStage? st = h.CurStage;
                if (st != null)
                {
                    offset += st.partEfficiencyOffset;
                    ignoreMissingHp |= st.partIgnoreMissingHP;
                    if (st.partEfficiencyOffset != 0f && st.becomeVisible)
                    {
                        impactors?.Add(new PawnCapacityUtility.CapacityImpactorHediff
                        {
                            hediff = h
                        });
                    }
                }

                if (!ignoreMissingHp && !anyMissing)
                {
                    if (h is Hediff_MissingPart)
                    {
                        anyMissing = true;
                        health = 0f;
                    }
                    else if (h is Hediff_Injury inj)
                    {
                        health = inj.destroysBodyParts ? (health - inj.Severity) : Mathf.Max(health - inj.Severity, 1f);
                    }
                }
            }

            if (!ignoreMissingHp)
            {
                float partHp;
                if (anyMissing)
                {
                    partHp = 0f;
                }
                else
                {
                    health = Mathf.Max(health, 0f);
                    if (!part.def.destroyableByDamage)
                    {
                        health = Mathf.Max(health, 1f);
                    }
                    partHp = Mathf.RoundToInt(health);
                }

                float hpRatio = partHp / maxHealth;
                if (hpRatio != 1f)
                {
                    if (DamageWorker_AddInjury.ShouldReduceDamageToPreservePart(part))
                    {
                        hpRatio = Mathf.InverseLerp(0.1f, 1f, hpRatio);
                    }
                    impactors?.Add(new PawnCapacityUtility.CapacityImpactorBodyPartHealth
                    {
                        bodyPart = part
                    });
                    eff *= hpRatio;
                }
            }

            eff += offset;
            if (eff > 0.0001f)
            {
                eff = Mathf.Max(eff, -1f);
            }

            CompatManager.RecordHit(FeatureId.FastCapacityCalc);
            __result = Mathf.Max(eff, 0f);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastCapacityCalc, ex);
            return true;
        }
    }
}
