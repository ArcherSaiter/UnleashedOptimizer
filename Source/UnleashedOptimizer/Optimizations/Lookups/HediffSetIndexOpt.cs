using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal static class HediffSetIndexOpt
{
    public static void Install(Harmony harmony)
    {
        HediffSetSnapshotCache.EnsureInitialized();

        MethodInfo hasHediff2 = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.HasHediff), new[] { typeof(HediffDef), typeof(bool) })
            ?? throw new InvalidOperationException("HediffSet.HasHediff(HediffDef, bool) not found.");
        MethodInfo getFirst = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.GetFirstHediffOfDef), new[] { typeof(HediffDef), typeof(bool) })
            ?? throw new InvalidOperationException("HediffSet.GetFirstHediffOfDef(HediffDef, bool) not found.");
        MethodInfo hasHediff3 = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.HasHediff), new[] { typeof(HediffDef), typeof(BodyPartRecord), typeof(bool) })
            ?? throw new InvalidOperationException("HediffSet.HasHediff(HediffDef, BodyPartRecord, bool) not found.");
        MethodInfo hasTempInjury = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.HasTemperatureInjury), new[] { typeof(TemperatureInjuryStage) })
            ?? throw new InvalidOperationException("HediffSet.HasTemperatureInjury not found.");

        harmony.Patch(hasHediff2, prefix: new HarmonyMethod(typeof(HediffSetIndexOpt), nameof(HasHediffPrefix)));
        harmony.Patch(getFirst, prefix: new HarmonyMethod(typeof(HediffSetIndexOpt), nameof(GetFirstPrefix)));
        harmony.Patch(hasHediff3, prefix: new HarmonyMethod(typeof(HediffSetIndexOpt), nameof(HasHediffPartPrefix)));
        harmony.Patch(hasTempInjury, prefix: new HarmonyMethod(typeof(HediffSetIndexOpt), nameof(HasTempInjuryPrefix)));

        CompatManager.RegisterGuard(FeatureId.HediffSetIndex, hasHediff2, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.HediffSetIndex, getFirst, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.HediffSetIndex, hasHediff3, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.HediffSetIndex, hasTempInjury, GuardMode.StepAsideOnConflict);
    }

    private static bool HasHediffPrefix(HediffSet __instance, HediffDef def, bool mustBeVisible, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                __result = false;
                return false;
            }

            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = false;
                return false;
            }
            if (count <= 2)
            {
                for (int i = 0; i < count; i++)
                {
                    Hediff h = hediffs[i];
                    if (h.def == def && (!mustBeVisible || h.Visible))
                    {
                        CompatManager.RecordHit(FeatureId.HediffSetIndex);
                        __result = true;
                        return false;
                    }
                }
                CompatManager.RecordHit(FeatureId.HediffSetIndex);
                __result = false;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            if (!snap.BloomContains(def.index) || !snap.FirstByDef.TryGetValue(def, out Hediff? first))
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = false;
                return false;
            }

            if (!mustBeVisible || first.Visible)
            {
                CompatManager.RecordHit(FeatureId.HediffSetIndex);
                __result = true;
                return false;
            }

            // Rare multi-hediff case where the first instance is invisible: fall back to vanilla scan.
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetIndex, ex);
            return true;
        }
    }

    private static bool GetFirstPrefix(HediffSet __instance, HediffDef def, bool mustBeVisible, ref Hediff? __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                __result = null;
                return false;
            }

            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = null;
                return false;
            }
            if (count <= 2)
            {
                for (int i = 0; i < count; i++)
                {
                    Hediff h = hediffs[i];
                    if (h.def == def && (!mustBeVisible || h.Visible))
                    {
                        CompatManager.RecordHit(FeatureId.HediffSetIndex);
                        __result = h;
                        return false;
                    }
                }
                CompatManager.RecordHit(FeatureId.HediffSetIndex);
                __result = null;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            if (!snap.BloomContains(def.index) || !snap.FirstByDef.TryGetValue(def, out Hediff? first))
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = null;
                return false;
            }

            if (!mustBeVisible || first.Visible)
            {
                CompatManager.RecordHit(FeatureId.HediffSetIndex);
                __result = first;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetIndex, ex);
            return true;
        }
    }

    private static bool HasHediffPartPrefix(HediffSet __instance, HediffDef def, BodyPartRecord bodyPart, bool mustBeVisible, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                __result = false;
                return false;
            }

            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = false;
                return false;
            }
            if (count <= 2)
            {
                return true;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            if (!snap.BloomContains(def.index) || !snap.FirstByDef.TryGetValue(def, out Hediff? first))
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = false;
                return false;
            }

            if (first.Part == bodyPart && (!mustBeVisible || first.Visible))
            {
                CompatManager.RecordHit(FeatureId.HediffSetIndex);
                __result = true;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetIndex, ex);
            return true;
        }
    }

    private static bool HasTempInjuryPrefix(HediffSet __instance, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetIndex))
        {
            return true;
        }

        try
        {
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = false;
                return false;
            }
            if (count <= 2)
            {
                return true;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            if (!snap.HasTempInjury)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetIndex);
                __result = false;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetIndex, ex);
            return true;
        }
    }
}
