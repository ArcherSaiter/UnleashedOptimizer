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
    private const int TableSlots = 16;
    private const int TableMask = TableSlots - 1;
    private const int PawnGenSlots = 8192;
    private const int PawnGenMask = PawnGenSlots - 1;

    private struct OpinionSlot
    {
        public int Seq;
        public int OtherPawnId;
        public int Tick;
        public int ObsGen;
        public int TargetGen;
        public int SessionGen;
        public int Result;
    }

    private sealed class OpinionTable
    {
        public readonly OpinionSlot[] Slots = new OpinionSlot[TableSlots];
    }

    private static readonly ConditionalWeakTable<ThoughtHandler, OpinionTable> OpinionTables = new();
    private static readonly int[] PawnGenBySlot = new int[PawnGenSlots];

    private static readonly Comparison<(ISocialThought Thought, float Offset)> MemoryAgeCmp =
        static (a, b) => ((Thought_Memory)a.Thought).age.CompareTo(((Thought_Memory)b.Thought).age);

    private static AccessTools.FieldRef<TraitSet, Pawn>? traitPawnRef;
    private static AccessTools.FieldRef<Pawn_IdeoTracker, Pawn>? ideoPawnRef;
    private static AccessTools.FieldRef<Pawn_RelationsTracker, Pawn>? relPawnRef;

    private static int globalSessionGen = 1;

    [ThreadStatic]
    private static List<ISocialThought>? tlAll;

    [ThreadStatic]
    private static List<(ISocialThought Thought, float Offset)>? tlGroup;

    [ThreadStatic]
    private static List<bool>? tlUsed;

    public static void Install(Harmony harmony)
    {
        MethodInfo totalOp = AccessTools.DeclaredMethod(typeof(ThoughtHandler), nameof(ThoughtHandler.TotalOpinionOffset), new[] { typeof(Pawn) })
            ?? throw new InvalidOperationException("ThoughtHandler.TotalOpinionOffset not found.");

        traitPawnRef = ReflectionUtil.TryFieldRef<TraitSet, Pawn>("pawn");
        ideoPawnRef = ReflectionUtil.TryFieldRef<Pawn_IdeoTracker, Pawn>("pawn");
        relPawnRef = ReflectionUtil.TryFieldRef<Pawn_RelationsTracker, Pawn>("pawn");

        harmony.Patch(
            totalOp,
            prefix: new HarmonyMethod(typeof(FastThoughtOpinionOffsetOpt), nameof(TotalOpinionOffsetPrefix)) { priority = Priority.Low });

        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.TryGainMemory), new[] { typeof(Thought_Memory), typeof(Pawn) }), nameof(OnMemoryGained));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.RemoveMemory), new[] { typeof(Thought_Memory) }), nameof(OnMemoryRemoved));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.DirtyCache)), nameof(OnHediffSetDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty)), nameof(OnSituationalDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(TraitSet), nameof(TraitSet.GainTrait), new[] { typeof(Trait), typeof(bool) }), nameof(OnTraitMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(TraitSet), nameof(TraitSet.RemoveTrait), new[] { typeof(Trait), typeof(bool) }), nameof(OnTraitMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.SetIdeo), new[] { typeof(Ideo) }), nameof(OnIdeoSet));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.AddDirectRelation), new[] { typeof(PawnRelationDef), typeof(Pawn) }), nameof(OnDirectRelationAdded));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.RemoveDirectRelation), new[] { typeof(DirectPawnRelation) }), nameof(OnDirectRelationRemoved));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.RemoveDirectRelation), new[] { typeof(PawnRelationDef), typeof(Pawn) }), nameof(OnDirectRelationRemovedPair));

        GameLifecycleHooks.OnSessionReset += InvalidateSessionOpinions;

        CompatManager.RegisterGuard(FeatureId.FastThoughtOpinionOffset, totalOp, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(
            FeatureId.FastThoughtOpinionOffset,
            AccessTools.DeclaredMethod(typeof(ThoughtHandler), nameof(ThoughtHandler.OpinionOffsetOfGroup), new[] { typeof(ISocialThought), typeof(Pawn) }),
            GuardMode.StepAsideOnConflict,
            allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
    }

    private static void PatchPostfix(Harmony harmony, MethodInfo? m, string handler)
    {
        if (m != null)
        {
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(FastThoughtOpinionOffsetOpt), handler));
        }
    }

    private static void InvalidateSessionOpinions()
    {
        Interlocked.Increment(ref globalSessionGen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BumpPawn(Pawn? p)
    {
        if (p != null)
        {
            Interlocked.Increment(ref PawnGenBySlot[p.thingIDNumber & PawnGenMask]);
        }
    }

    private static void OnMemoryGained(MemoryThoughtHandler __instance, Thought_Memory newThought)
    {
        if (newThought is ISocialThought)
        {
            BumpPawn(__instance?.pawn);
        }
    }

    private static void OnMemoryRemoved(MemoryThoughtHandler __instance, Thought_Memory th)
    {
        if (th is ISocialThought)
        {
            BumpPawn(__instance?.pawn);
        }
    }

    private static void OnHediffSetDirty(HediffSet __instance)
    {
        if (__instance?.pawn is { } p && p.RaceProps.Humanlike)
        {
            BumpPawn(p);
        }
    }

    private static void OnSituationalDirty(SituationalThoughtHandler __instance)
    {
        BumpPawn(__instance?.pawn);
    }

    private static void OnTraitMutated(TraitSet __instance)
    {
        if (__instance != null && traitPawnRef != null)
        {
            BumpPawn(traitPawnRef(__instance));
        }
    }

    private static void OnIdeoSet(Pawn_IdeoTracker __instance)
    {
        if (__instance != null && ideoPawnRef != null)
        {
            BumpPawn(ideoPawnRef(__instance));
        }
    }

    private static void OnDirectRelationAdded(Pawn_RelationsTracker __instance, Pawn otherPawn)
    {
        if (__instance != null && relPawnRef != null)
        {
            BumpPawn(relPawnRef(__instance));
        }
        BumpPawn(otherPawn);
    }

    private static void OnDirectRelationRemoved(Pawn_RelationsTracker __instance, DirectPawnRelation relation)
    {
        if (__instance != null && relPawnRef != null)
        {
            BumpPawn(relPawnRef(__instance));
        }
        BumpPawn(relation?.otherPawn);
    }

    private static void OnDirectRelationRemovedPair(Pawn_RelationsTracker __instance, Pawn otherPawn)
    {
        if (__instance != null && relPawnRef != null)
        {
            BumpPawn(relPawnRef(__instance));
        }
        BumpPawn(otherPawn);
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
        int sessGen = Volatile.Read(ref globalSessionGen);
        int obsId = __instance.pawn?.thingIDNumber ?? 0;
        int otherId = otherPawn.thingIDNumber;
        int obsGen = Volatile.Read(ref PawnGenBySlot[obsId & PawnGenMask]);
        int tgtGen = Volatile.Read(ref PawnGenBySlot[otherId & PawnGenMask]);
        int ttl = UnleashedOptimizerMod.Settings?.OpinionCacheTicks ?? 90;
        if (ttl < 1) ttl = 1;

        OpinionTable tbl = OpinionTables.GetOrCreateValue(__instance);
        ref OpinionSlot slot = ref tbl.Slots[otherId & TableMask];
        int s1 = Volatile.Read(ref slot.Seq);
        if ((s1 & 1) == 0 && s1 != 0)
        {
            int cOther = slot.OtherPawnId;
            int cTick = slot.Tick;
            int cObsGen = slot.ObsGen;
            int cTgtGen = slot.TargetGen;
            int cSessGen = slot.SessionGen;
            int cRes = slot.Result;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == s1
                && cOther == otherId
                && cObsGen == obsGen
                && cTgtGen == tgtGen
                && cSessGen == sessGen
                && (uint)(now - cTick) < (uint)ttl)
            {
                CompatManager.RecordSkip(FeatureId.FastThoughtOpinionOffset);
                __result = cRes;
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
                StoreOpinionSlot(ref slot, otherId, now, obsGen, tgtGen, sessGen, 0);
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

            StoreOpinionSlot(ref slot, otherId, now, obsGen, tgtGen, sessGen, total);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreOpinionSlot(
        ref OpinionSlot slot,
        int otherId,
        int now,
        int obsGen,
        int tgtGen,
        int sessGen,
        int result)
    {
        int s0 = Volatile.Read(ref slot.Seq);
        if ((s0 & 1) != 0 || Interlocked.CompareExchange(ref slot.Seq, s0 + 1, s0) != s0)
        {
            return;
        }
        slot.OtherPawnId = otherId;
        slot.Tick = now;
        slot.ObsGen = obsGen;
        slot.TargetGen = tgtGen;
        slot.SessionGen = sessGen;
        slot.Result = result;
        Thread.MemoryBarrier();
        Volatile.Write(ref slot.Seq, s0 + 2);
    }
}
