using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class FastJobFinalizeTickOpt
{
    private static AccessTools.FieldRef<Pawn_JobTracker, int>? jobsGivenRef;
    private static AccessTools.FieldRef<Pawn_JobTracker, int>? lastFinalizedRef;
    private static AccessTools.FieldRef<Pawn_JobTracker, List<int>>? recentTicksRef;
    private static AccessTools.FieldRef<Pawn_JobTracker, List<string>>? recentTextRef;

    public static void Install(Harmony harmony)
    {
        jobsGivenRef = ReflectionUtil.TryFieldRef<Pawn_JobTracker, int>("jobsGivenThisTick")
            ?? throw new InvalidOperationException("Pawn_JobTracker.jobsGivenThisTick not found.");
        lastFinalizedRef = ReflectionUtil.TryFieldRef<Pawn_JobTracker, int>("lastTickFinalized")
            ?? throw new InvalidOperationException("Pawn_JobTracker.lastTickFinalized not found.");
        recentTicksRef = ReflectionUtil.TryFieldRef<Pawn_JobTracker, List<int>>("jobsGivenRecentTicks")
            ?? throw new InvalidOperationException("Pawn_JobTracker.jobsGivenRecentTicks not found.");
        recentTextRef = ReflectionUtil.TryFieldRef<Pawn_JobTracker, List<string>>("jobsGivenRecentTicksTextual")
            ?? throw new InvalidOperationException("Pawn_JobTracker.jobsGivenRecentTicksTextual not found.");

        MethodInfo finalizeTick = AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), "FinalizeTick")
            ?? throw new InvalidOperationException("Pawn_JobTracker.FinalizeTick not found.");

        harmony.Patch(
            finalizeTick,
            prefix: new HarmonyMethod(typeof(FastJobFinalizeTickOpt), nameof(FinalizeTickPrefix)) { priority = Priority.Normal });

        CompatManager.RegisterGuard(FeatureId.FastJobFinalizeTick, finalizeTick, GuardMode.StepAsideOnSkippingPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
    }

    private static bool FinalizeTickPrefix(Pawn_JobTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastJobFinalizeTick))
        {
            return true;
        }

        try
        {
            if (jobsGivenRef!(__instance) != 0)
            {
                return true;
            }

            List<int> ticksList = recentTicksRef!(__instance);
            int now = GenTicks.TicksGame;
            int last = lastFinalizedRef!(__instance);
            int count = ticksList.Count;

            if (count == 0)
            {
                if (now != last)
                {
                    lastFinalizedRef(__instance) = now;
                    CompatManager.RecordSkip(FeatureId.FastJobFinalizeTick);
                    return false;
                }
                // Edge case: FinalizeTick called twice in same tick -> list gains one 0.
                return true;
            }

            int diff = now - last;
            if (diff > count)
            {
                ticksList.Clear();
                recentTextRef!(__instance).Clear();
                lastFinalizedRef(__instance) = now;
                CompatManager.RecordSkip(FeatureId.FastJobFinalizeTick);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastJobFinalizeTick, ex);
            return true;
        }
    }
}
