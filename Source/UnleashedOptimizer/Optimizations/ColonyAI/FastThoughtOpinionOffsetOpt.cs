using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class FastThoughtOpinionOffsetOpt
{
    private struct OpinionMemoSlot
    {
        public ThoughtHandler? Handler;
        public Pawn? OtherPawn;
        public int Tick;
        public int MutGen;
        public int Result;
    }

    private static readonly Comparison<(ISocialThought Thought, float Offset)> MemoryAgeCmp =
        static (a, b) => ((Thought_Memory)a.Thought).age.CompareTo(((Thought_Memory)b.Thought).age);

    private static int opinionMutationGen = 1;

    [ThreadStatic]
    private static List<ISocialThought>? tlAll;

    [ThreadStatic]
    private static List<(ISocialThought Thought, float Offset)>? tlGroup;

    [ThreadStatic]
    private static List<bool>? tlUsed;

    [ThreadStatic]
    private static OpinionMemoSlot[]? tlMemo;

    public static void Install(Harmony harmony)
    {
        MethodInfo totalOp = AccessTools.DeclaredMethod(typeof(ThoughtHandler), nameof(ThoughtHandler.TotalOpinionOffset), new[] { typeof(Pawn) })
            ?? throw new InvalidOperationException("ThoughtHandler.TotalOpinionOffset not found.");

        harmony.Patch(
            totalOp,
            prefix: new HarmonyMethod(typeof(FastThoughtOpinionOffsetOpt), nameof(TotalOpinionOffsetPrefix)) { priority = Priority.Normal });

        PatchInvalidatePostfix(harmony, AccessTools.DeclaredMethod(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.TryGainMemory), new[] { typeof(Thought_Memory), typeof(Pawn) }));
        PatchInvalidatePostfix(harmony, AccessTools.DeclaredMethod(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.RemoveMemory), new[] { typeof(Thought_Memory) }));
        PatchInvalidatePostfix(harmony, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.DirtyCache)));
        PatchInvalidatePostfix(harmony, AccessTools.DeclaredMethod(typeof(TraitSet), nameof(TraitSet.GainTrait), new[] { typeof(Trait), typeof(bool) }));
        PatchInvalidatePostfix(harmony, AccessTools.DeclaredMethod(typeof(TraitSet), nameof(TraitSet.RemoveTrait), new[] { typeof(Trait), typeof(bool) }));
        PatchInvalidatePostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.SetIdeo), new[] { typeof(Ideo) }));

        GameLifecycleHooks.OnSessionReset += InvalidateOpinions;

        CompatManager.RegisterGuard(FeatureId.FastThoughtOpinionOffset, totalOp, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(
            FeatureId.FastThoughtOpinionOffset,
            AccessTools.DeclaredMethod(typeof(ThoughtHandler), nameof(ThoughtHandler.OpinionOffsetOfGroup), new[] { typeof(ISocialThought), typeof(Pawn) }),
            GuardMode.StepAsideOnConflict);
    }

    private static void PatchInvalidatePostfix(Harmony harmony, MethodInfo? m)
    {
        if (m != null)
        {
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(FastThoughtOpinionOffsetOpt), nameof(InvalidateOpinions)));
        }
    }

    private static void InvalidateOpinions()
    {
        Interlocked.Increment(ref opinionMutationGen);
    }

    private static bool TotalOpinionOffsetPrefix(ThoughtHandler __instance, Pawn otherPawn, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastThoughtOpinionOffset))
        {
            return true;
        }

        if (otherPawn == null)
        {
            __result = 0;
            return false;
        }

        int now = GenTicks.TicksGame;
        int mutGen = Volatile.Read(ref opinionMutationGen);
        OpinionMemoSlot[]? memo = tlMemo;
        int slotIdx = (RuntimeHelpers.GetHashCode(__instance) ^ otherPawn.thingIDNumber) & 7;
        if (memo != null)
        {
            ref OpinionMemoSlot slot = ref memo[slotIdx];
            if (ReferenceEquals(slot.Handler, __instance)
                && ReferenceEquals(slot.OtherPawn, otherPawn)
                && slot.Tick == now
                && slot.MutGen == mutGen)
            {
                CompatManager.RecordSkip(FeatureId.FastThoughtOpinionOffset);
                __result = slot.Result;
                return false;
            }
        }

        List<ISocialThought> all = tlAll ??= new List<ISocialThought>(32);
        List<(ISocialThought Thought, float Offset)> group = tlGroup ??= new List<(ISocialThought, float)>(8);
        List<bool> used = tlUsed ??= new List<bool>(32);

        try
        {
            __instance.GetSocialThoughts(otherPawn, all);
            int n = all.Count;
            if (n == 0)
            {
                memo ??= (tlMemo = new OpinionMemoSlot[8]);
                memo[slotIdx] = new OpinionMemoSlot
                {
                    Handler = __instance,
                    OtherPawn = otherPawn,
                    Tick = now,
                    MutGen = mutGen,
                    Result = 0
                };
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
                    group.Add((anchor, firstOp));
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
                        float candOp = cand.OpinionOffset();
                        if (candOp != 0f)
                        {
                            group.Add((cand, candOp));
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
                    sum += group[k].Offset * mult;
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

            memo ??= (tlMemo = new OpinionMemoSlot[8]);
            memo[slotIdx] = new OpinionMemoSlot
            {
                Handler = __instance,
                OtherPawn = otherPawn,
                Tick = now,
                MutGen = mutGen,
                Result = total
            };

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
