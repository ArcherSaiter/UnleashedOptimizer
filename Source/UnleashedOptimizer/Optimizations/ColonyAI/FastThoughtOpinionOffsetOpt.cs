using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class FastThoughtOpinionOffsetOpt
{
    private static readonly Comparison<ISocialThought> MemoryAgeCmp =
        static (a, b) => ((Thought_Memory)a).age.CompareTo(((Thought_Memory)b).age);

    [ThreadStatic]
    private static List<ISocialThought>? tlAll;

    [ThreadStatic]
    private static List<ISocialThought>? tlGroup;

    [ThreadStatic]
    private static List<bool>? tlUsed;

    public static void Install(Harmony harmony)
    {
        MethodInfo totalOp = AccessTools.DeclaredMethod(typeof(ThoughtHandler), nameof(ThoughtHandler.TotalOpinionOffset), new[] { typeof(Pawn) })
            ?? throw new InvalidOperationException("ThoughtHandler.TotalOpinionOffset not found.");

        harmony.Patch(
            totalOp,
            prefix: new HarmonyMethod(typeof(FastThoughtOpinionOffsetOpt), nameof(TotalOpinionOffsetPrefix)) { priority = Priority.Normal });

        CompatManager.RegisterGuard(FeatureId.FastThoughtOpinionOffset, totalOp, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(
            FeatureId.FastThoughtOpinionOffset,
            AccessTools.DeclaredMethod(typeof(ThoughtHandler), nameof(ThoughtHandler.OpinionOffsetOfGroup), new[] { typeof(ISocialThought), typeof(Pawn) }),
            GuardMode.StepAsideOnConflict);
    }

    private static bool TotalOpinionOffsetPrefix(ThoughtHandler __instance, Pawn otherPawn, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastThoughtOpinionOffset))
        {
            return true;
        }

        List<ISocialThought> all = tlAll ??= new List<ISocialThought>(32);
        List<ISocialThought> group = tlGroup ??= new List<ISocialThought>(8);
        List<bool> used = tlUsed ??= new List<bool>(32);

        try
        {
            if (otherPawn == null)
            {
                __result = 0;
                return false;
            }

            __instance.GetSocialThoughts(otherPawn, all);
            int n = all.Count;
            if (n == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastThoughtOpinionOffset);
                __result = 0;
                return false;
            }

            used.Clear();
            for (int i = 0; i < n; i++)
            {
                used.Add(false);
            }

            int total = 0;
            for (int i = 0; i < n; i++)
            {
                if (used[i])
                {
                    continue;
                }

                ISocialThought anchor = all[i];
                Thought anchorThought = (Thought)anchor;
                group.Clear();

                float firstOp = anchor.OpinionOffset();
                used[i] = true;
                if (firstOp != 0f)
                {
                    group.Add(anchor);
                }

                for (int j = i + 1; j < n; j++)
                {
                    if (used[j])
                    {
                        continue;
                    }
                    ISocialThought cand = all[j];
                    if (((Thought)cand).GroupsWith(anchorThought))
                    {
                        used[j] = true;
                        if (cand.OpinionOffset() != 0f)
                        {
                            group.Add(cand);
                        }
                    }
                }

                int gCount = group.Count;
                if (gCount == 0)
                {
                    continue;
                }

                ThoughtDef def = anchorThought.def;
                if (gCount > 1 && def.IsMemory && def.stackedEffectMultiplier != 1f)
                {
                    group.Sort(MemoryAgeCmp);
                }

                float sum = 0f;
                float mult = 1f;
                float stackMult = def.stackedEffectMultiplier;
                for (int k = 0; k < gCount; k++)
                {
                    sum += group[k].OpinionOffset() * mult;
                    mult *= stackMult;
                }

                if (sum > 0f)
                {
                    total += Mathf.Max(Mathf.RoundToInt(sum), 1);
                }
                else if (sum < 0f)
                {
                    total += Mathf.Min(Mathf.RoundToInt(sum), -1);
                }
            }

            CompatManager.RecordHit(FeatureId.FastThoughtOpinionOffset);
            __result = total;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastThoughtOpinionOffset, ex);
            return true;
        }
        finally
        {
            all.Clear();
            group.Clear();
            used.Clear();
        }
    }
}
