using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

/// <summary>
/// Eliminates redundant ThoughtUtility.CanGetThought checks and duplicate Worker.CurrentState /
/// CurrentSocialState evaluations inside SituationalThoughtHandler.TryCreateThought &amp;
/// TryCreateSocialThought WITHOUT touching UpdateAllMoodThoughts (100% coexisting with WPP
/// WppMoodDefIndex17 and Overclock):
/// 1. Per-pawn version-validated CanGetThought eligibility bitset (automatically falls back when
///    any foreign mod patches ThoughtUtility.CanGetThought).
/// 2. Applies the already-evaluated ThoughtState directly to curStageIndex/reason + Notify_BecameActive()
///    instead of calling RecalculateState() (which runs def.Worker.CurrentState(pawn) a second time!).
/// 3. In TryCreateSocialThought, short-circuits cheap socialTargetDevelopmentalStageFilter and
///    ignoreSubhumans checks BEFORE invoking def.Worker.CurrentSocialState(pawn, otherPawn).
/// </summary>
internal static class FastSituationalThoughtsOpt
{
    private sealed class EligibilitySnap
    {
        public int Tick;
        public int SessionGen;
        public DevelopmentalStage DevStage;
        public Gender Gender;
        public bool Spawned;
        public bool IsColonist;
        public int MapHeldId;
        public int ExpectationOrder;
        public int HediffVer;
        public int TraitVer;
        public int XenoVer;
        public int EndoVer;
        public ulong[] KnownBits = Array.Empty<ulong>();
        public ulong[] AllowedBits = Array.Empty<ulong>();
    }

    private sealed class EligibilityHolder
    {
        public EligibilitySnap? Current;
    }

    private static readonly ConditionalWeakTable<Pawn, EligibilityHolder> EligibilityCaches = new();

    private static AccessTools.FieldRef<Thought_Situational, int>? curStageIndexRef;
    private static AccessTools.FieldRef<Thought_Situational, string?>? reasonRef;
    private static Action<Thought_Situational>? notifyBecameActiveFn;

    private static AccessTools.FieldRef<List<Hediff>, int>? hediffVerRef;
    private static AccessTools.FieldRef<List<Trait>, int>? traitVerRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoRef;
    private static AccessTools.FieldRef<List<Gene>, int>? geneVerRef;

    private static MethodInfo? mCanGetThought;
    private static MethodInfo? mRecalcState;
    private static volatile bool foreignCanGetThought;
    private static volatile bool foreignRecalcState;
    private static int sessionGen = 1;

    public static void Install(Harmony harmony)
    {
        curStageIndexRef = ReflectionUtil.TryFieldRef<Thought_Situational, int>("curStageIndex");
        reasonRef = ReflectionUtil.TryFieldRef<Thought_Situational, string?>("reason");
        MethodInfo? mNotifyActive = AccessTools.DeclaredMethod(typeof(Thought_Situational), "Notify_BecameActive", Type.EmptyTypes);
        if (mNotifyActive != null)
        {
            notifyBecameActiveFn = (Action<Thought_Situational>)mNotifyActive.CreateDelegate(typeof(Action<Thought_Situational>));
        }

        hediffVerRef = ReflectionUtil.TryListVersionRef<Hediff>();
        traitVerRef = ReflectionUtil.TryListVersionRef<Trait>();
        xenoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes");
        endoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes");
        geneVerRef = ReflectionUtil.TryListVersionRef<Gene>();

        mCanGetThought = AccessTools.DeclaredMethod(
            typeof(ThoughtUtility),
            nameof(ThoughtUtility.CanGetThought),
            new[] { typeof(Pawn), typeof(ThoughtDef), typeof(bool) });
        mRecalcState = AccessTools.DeclaredMethod(typeof(Thought_Situational), nameof(Thought_Situational.RecalculateState), Type.EmptyTypes);

        string baseId = FeatureRegistry.Get(FeatureId.FastSituationalThoughts).SubId;

        MethodInfo? mTryCreate = AccessTools.DeclaredMethod(
            typeof(SituationalThoughtHandler),
            "TryCreateThought",
            new[] { typeof(ThoughtDef) });
        if (mTryCreate != null && curStageIndexRef != null && reasonRef != null && notifyBecameActiveFn != null)
        {
            var hMood = new Harmony(baseId + ".mood");
            hMood.Patch(mTryCreate, prefix: new HarmonyMethod(typeof(FastSituationalThoughtsOpt), nameof(TryCreateThoughtPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastSituationalThoughts,
                mTryCreate,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hMood);
        }

        MethodInfo? mTryCreateSocial = AccessTools.DeclaredMethod(
            typeof(SituationalThoughtHandler),
            "TryCreateSocialThought",
            new[] { typeof(ThoughtDef), typeof(Pawn) });
        if (mTryCreateSocial != null && curStageIndexRef != null && reasonRef != null && notifyBecameActiveFn != null)
        {
            var hSocial = new Harmony(baseId + ".social");
            hSocial.Patch(mTryCreateSocial, prefix: new HarmonyMethod(typeof(FastSituationalThoughtsOpt), nameof(TryCreateSocialThoughtPrefix)));
            CompatManager.RegisterGuard(
                FeatureId.FastSituationalThoughts,
                mTryCreateSocial,
                GuardMode.StepAsideOnConflict,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hSocial);
        }

        RefreshCompat();
        CompatManager.OnAuditCompleted += OnResetOrAudit;
        GameLifecycleHooks.OnSessionReset += OnResetOrAudit;
    }

    private static void RefreshCompat()
    {
        foreignCanGetThought = ReflectionUtil.HasForeignPatch(mCanGetThought);
        foreignRecalcState = ReflectionUtil.HasForeignPatch(mRecalcState);
    }

    private static void OnResetOrAudit()
    {
        RefreshCompat();
        Interlocked.Increment(ref sessionGen);
        EligibilityCaches.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanGetThoughtCached(Pawn pawn, ThoughtDef def)
    {
        if (foreignCanGetThought || Current.ProgramState != ProgramState.Playing)
        {
            return ThoughtUtility.CanGetThought(pawn, def);
        }

        ushort defIdx = def.index;
        int now = GenTicks.TicksGame;
        int sess = Volatile.Read(ref sessionGen);
        DevelopmentalStage devStage = pawn.DevelopmentalStage;
        Gender gender = pawn.gender;
        bool spawned = pawn.Spawned;
        bool isColonist = pawn.IsColonist;
        Map? mapHeld = pawn.MapHeld;
        int mapHeldId = mapHeld?.uniqueID ?? -1;
        int expOrder = (spawned && mapHeld != null)
            ? (ExpectationsUtility.CurrentExpectationFor(mapHeld)?.order ?? -1)
            : -1;

        List<Hediff>? hediffs = pawn.health?.hediffSet?.hediffs;
        List<Trait>? traits = pawn.story?.traits?.allTraits;
        int hv = hediffs != null && hediffVerRef != null ? hediffVerRef(hediffs) : 0;
        int tv = traits != null && traitVerRef != null ? traitVerRef(traits) : 0;

        int xv = 0;
        int ev = 0;
        if (ModsConfig.BiotechActive && pawn.genes is { } genes && xenoRef != null && endoRef != null && geneVerRef != null)
        {
            List<Gene>? x = xenoRef(genes);
            List<Gene>? e = endoRef(genes);
            if (x != null) xv = geneVerRef(x);
            if (e != null) ev = geneVerRef(e);
        }

        EligibilityHolder holder = EligibilityCaches.GetOrCreateValue(pawn);
        EligibilitySnap? snap = Volatile.Read(ref holder.Current);
        int word = defIdx >> 6;
        ulong mask = 1UL << (defIdx & 63);

        if (snap == null
            || snap.SessionGen != sess
            || (uint)(now - snap.Tick) >= 60u
            || snap.DevStage != devStage
            || snap.Gender != gender
            || snap.Spawned != spawned
            || snap.IsColonist != isColonist
            || snap.MapHeldId != mapHeldId
            || snap.ExpectationOrder != expOrder
            || snap.HediffVer != hv
            || snap.TraitVer != tv
            || snap.XenoVer != xv
            || snap.EndoVer != ev
            || word >= snap.KnownBits.Length)
        {
            int maxDefs = Math.Max(DefDatabase<ThoughtDef>.DefCount + 32, defIdx + 32);
            int words = (maxDefs >> 6) + 1;
            snap = new EligibilitySnap
            {
                Tick = now,
                SessionGen = sess,
                DevStage = devStage,
                Gender = gender,
                Spawned = spawned,
                IsColonist = isColonist,
                MapHeldId = mapHeldId,
                ExpectationOrder = expOrder,
                HediffVer = hv,
                TraitVer = tv,
                XenoVer = xv,
                EndoVer = ev,
                KnownBits = new ulong[words],
                AllowedBits = new ulong[words]
            };
            Volatile.Write(ref holder.Current, snap);
        }

        ulong known = Volatile.Read(ref snap.KnownBits[word]);
        if ((known & mask) != 0)
        {
            return (Volatile.Read(ref snap.AllowedBits[word]) & mask) != 0;
        }

        bool allowed = ThoughtUtility.CanGetThought(pawn, def);
        if (allowed)
        {
            Interlocked.Or(ref snap.AllowedBits[word], mask);
        }
        Interlocked.Or(ref snap.KnownBits[word], mask);
        return allowed;
    }

    private static bool TryCreateThoughtPrefix(
        SituationalThoughtHandler __instance,
        ThoughtDef def,
        ref Thought_Situational? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastSituationalThoughts))
        {
            return true;
        }

        Pawn pawn = __instance.pawn;
        Thought_Situational? thought = null;
        try
        {
            if (!CanGetThoughtCached(pawn, def))
            {
                CompatManager.RecordSkip(FeatureId.FastSituationalThoughts);
                __result = null;
                return false;
            }

            ThoughtState state = def.Worker.CurrentState(pawn);
            if (!state.ActiveFor(def))
            {
                CompatManager.RecordSkip(FeatureId.FastSituationalThoughts);
                __result = null;
                return false;
            }

            thought = (Thought_Situational)ThoughtMaker.MakeThought(def);
            thought.pawn = pawn;
            if (def.Worker is ThoughtWorker_Precept)
            {
                thought.sourcePrecept = pawn.Ideo.GetFirstPreceptAllowingSituationalThought(def);
            }

            if (!foreignRecalcState && thought.GetType() == typeof(Thought_Situational))
            {
                int stageIdx = state.StageIndexFor(def);
                curStageIndexRef!(thought) = stageIdx;
                reasonRef!(thought) = state.Reason;
                if (stageIdx >= 0)
                {
                    notifyBecameActiveFn!(thought);
                }
            }
            else
            {
                thought.RecalculateState();
            }

            CompatManager.RecordHit(FeatureId.FastSituationalThoughts);
        }
        catch (Exception ex)
        {
            Log.Error($"Exception while recalculating {def?.ToString()} thought state for pawn {pawn?.ToString()}: {ex}");
        }

        __result = thought;
        return false;
    }

    private static bool TryCreateSocialThoughtPrefix(
        SituationalThoughtHandler __instance,
        ThoughtDef def,
        Pawn otherPawn,
        ref Thought_SituationalSocial? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastSituationalThoughts))
        {
            return true;
        }

        Pawn pawn = __instance.pawn;
        Thought_SituationalSocial? thought = null;
        try
        {
            // Cheap target filters FIRST before CanGetThought / CurrentSocialState!
            if (!def.socialTargetDevelopmentalStageFilter.HasAny(otherPawn.DevelopmentalStage))
            {
                CompatManager.RecordSkip(FeatureId.FastSituationalThoughts);
                __result = null;
                return false;
            }

            if (def.ignoreSubhumans && otherPawn.IsSubhuman)
            {
                CompatManager.RecordSkip(FeatureId.FastSituationalThoughts);
                __result = null;
                return false;
            }

            if (!CanGetThoughtCached(pawn, def))
            {
                CompatManager.RecordSkip(FeatureId.FastSituationalThoughts);
                __result = null;
                return false;
            }

            ThoughtState state = def.Worker.CurrentSocialState(pawn, otherPawn);
            if (!state.ActiveFor(def))
            {
                CompatManager.RecordSkip(FeatureId.FastSituationalThoughts);
                __result = null;
                return false;
            }

            thought = (Thought_SituationalSocial)ThoughtMaker.MakeThought(def);
            thought.pawn = pawn;
            thought.otherPawn = otherPawn;
            if (def.Worker is ThoughtWorker_Precept_Social)
            {
                thought.sourcePrecept = pawn.Ideo.GetFirstPreceptAllowingSituationalThought(def);
            }

            if (!foreignRecalcState && thought.GetType() == typeof(Thought_SituationalSocial))
            {
                int stageIdx = state.StageIndexFor(def);
                curStageIndexRef!(thought) = stageIdx;
                reasonRef!(thought) = state.Reason;
                if (stageIdx >= 0)
                {
                    notifyBecameActiveFn!(thought);
                }
            }
            else
            {
                thought.RecalculateState();
            }

            CompatManager.RecordHit(FeatureId.FastSituationalThoughts);
        }
        catch (Exception ex)
        {
            Log.Error($"Exception while recalculating {def?.ToString()} thought state for pawn {pawn?.ToString()}: {ex}");
        }

        __result = thought;
        return false;
    }
}
