using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class ApparelOptimizePreFilterOpt
{
    private static readonly MethodInfo? TargetGetAllThings = AccessTools.Method(
        typeof(ListerThings),
        nameof(ListerThings.GetAllThings),
        new[]
        {
            typeof(List<Thing>).MakeByRefType(),
            typeof(ThingRequestGroup),
            typeof(Predicate<Thing>),
            typeof(bool)
        });

    private static Harmony? dedupSubHarmony;

    public static void Install(Harmony harmony)
    {
        MethodInfo scoreGain = AccessTools.DeclaredMethod(
            typeof(JobGiver_OptimizeApparel),
            nameof(JobGiver_OptimizeApparel.ApparelScoreGain),
            new[] { typeof(Pawn), typeof(Apparel), typeof(List<float>) })
            ?? throw new InvalidOperationException("JobGiver_OptimizeApparel.ApparelScoreGain not found.");

        string baseId = FeatureRegistry.Get(FeatureId.ApparelOptimizePreFilter).SubId;

        var hScore = new Harmony(baseId + ".scoregain");
        hScore.Patch(scoreGain, prefix: new HarmonyMethod(typeof(ApparelOptimizePreFilterOpt), nameof(ScoreGainPreFilter)) { priority = Priority.Low });
        CompatManager.RegisterGuard(
            FeatureId.ApparelOptimizePreFilter,
            scoreGain,
            GuardMode.StepAsideOnTranspilerOrLowerPrefix,
            allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
            subHarmony: hScore);

        MethodInfo? tryGiveJob = AccessTools.DeclaredMethod(typeof(JobGiver_OptimizeApparel), "TryGiveJob", new[] { typeof(Pawn) });
        if (tryGiveJob != null && TargetGetAllThings != null && !ReflectionUtil.HasForeignPatch(tryGiveJob))
        {
            dedupSubHarmony = new Harmony(baseId + ".dedup");
            try
            {
                dedupSubHarmony.Patch(tryGiveJob, transpiler: new HarmonyMethod(typeof(ApparelOptimizePreFilterOpt), nameof(DedupHaulSourcesTranspiler)));
                CompatManager.RegisterGuard(FeatureId.ApparelOptimizePreFilter, tryGiveJob, GuardMode.StepAsideOnConflict, subHarmony: dedupSubHarmony);
            }
            catch (Exception ex)
            {
                dedupSubHarmony.UnpatchAll(dedupSubHarmony.Id);
                Log.Warning($"[UnleashedOptimizer] ApparelOptimizePreFilter haul-source dedup transpiler skipped safely: {ex.Message}");
            }
        }
    }

    private static bool ScoreGainPreFilter(Pawn pawn, Apparel ap, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.ApparelOptimizePreFilter))
        {
            return true;
        }

        try
        {
            if (ap.def == ThingDefOf.Apparel_ShieldBelt && pawn.equipment?.Primary != null && pawn.equipment.Primary.def.IsWeaponUsingProjectiles)
            {
                CompatManager.RecordSkip(FeatureId.ApparelOptimizePreFilter);
                __result = -1000f;
                return false;
            }
            if (ap.def.apparel.ignoredByNonViolent && pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                CompatManager.RecordSkip(FeatureId.ApparelOptimizePreFilter);
                __result = -1000f;
                return false;
            }

            // Perform the cheap locked/forced conflict check BEFORE vanilla computes ApparelScoreRaw().
            List<Apparel>? worn = pawn.apparel?.WornApparel;
            if (worn != null && worn.Count > 0)
            {
                BodyDef body = pawn.RaceProps.body;
                OutfitForcedHandler? forcedHandler = pawn.outfits?.forcedHandler;
                for (int i = 0; i < worn.Count; i++)
                {
                    Apparel w = worn[i];
                    if (!ApparelUtility.CanWearTogether(w.def, ap.def, body))
                    {
                        if ((forcedHandler != null && !forcedHandler.AllowedToAutomaticallyDrop(w))
                            || pawn.apparel!.IsLocked(w))
                        {
                            CompatManager.RecordSkip(FeatureId.ApparelOptimizePreFilter);
                            __result = -1000f;
                            return false;
                        }
                    }
                }
            }

            CompatManager.RecordHit(FeatureId.ApparelOptimizePreFilter);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.ApparelOptimizePreFilter, ex);
            return true;
        }
    }

    private static IEnumerable<CodeInstruction> DedupHaulSourcesTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        int matches = 0;

        for (int i = 1; i < list.Count; i++)
        {
            if (list[i].Calls(TargetGetAllThings!) && list[i - 1].opcode == OpCodes.Ldc_I4_1)
            {
                list[i - 1] = new CodeInstruction(OpCodes.Ldc_I4_0)
                    .MoveLabelsFrom(list[i - 1])
                    .MoveBlocksFrom(list[i - 1]);
                matches++;
            }
        }

        if (matches != 1)
        {
            throw new InvalidOperationException($"Expected 1 GetAllThings(lookInHaulSources: true) call in TryGiveJob, found {matches}.");
        }

        return list;
    }
}
