using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class ActiveHediffIntervalTickOpt
{
    private readonly struct HediffIntervalFlags
    {
        public readonly bool OverridesTickInterval;
        public readonly bool IsInjuryType;
        public readonly bool OverridesPostTickInterval;
        public readonly bool OverridesShouldRemove;

        public HediffIntervalFlags(bool tickInt, bool isInj, bool postTickInt, bool shouldRemove)
        {
            OverridesTickInterval = tickInt;
            IsInjuryType = isInj;
            OverridesPostTickInterval = postTickInt;
            OverridesShouldRemove = shouldRemove;
        }
    }

    private readonly struct CompIntervalFlags
    {
        public readonly bool OverridesCompPostTickInterval;
        public readonly bool OverridesCompShouldRemove;

        public CompIntervalFlags(bool postTickInt, bool shouldRemove)
        {
            OverridesCompPostTickInterval = postTickInt;
            OverridesCompShouldRemove = shouldRemove;
        }
    }

    private sealed class Plan
    {
        public List<Hediff>? SourceList;
        public int Version;
        public int Count;
        public int DirtyGen;
        public int Epoch;
        public bool HasAnyInjury;
        public Hediff[] ActiveInterval = Array.Empty<Hediff>();
        public Hediff[] DynamicRemove = Array.Empty<Hediff>();
        public Hediff[] PassiveAgeOnly = Array.Empty<Hediff>();
        public Hediff[] PassiveZeroSeverity = Array.Empty<Hediff>();
    }

    private sealed class HediffSetState
    {
        public Plan? CurrentPlan;
        public int DirtyGen;
        public int LastCleanSweepGen = -1;
        public int NextPassiveSweepTick;
        public int PendingAgeDelta;
    }

    private static readonly ConditionalWeakTable<HediffSet, HediffSetState> States = new();
    private static readonly ConcurrentDictionary<Type, HediffIntervalFlags> HediffFlagsCache = new();
    private static readonly ConcurrentDictionary<Type, CompIntervalFlags> CompFlagsCache = new();
    private static readonly ConcurrentDictionary<HediffDef, bool> DefIntervalActiveCache = new();

    private static AccessTools.FieldRef<Pawn_HealthTracker, Pawn>? pawnRef;
    private static AccessTools.FieldRef<Pawn_HealthTracker, Vector3?>? lastSmearDropPosRef;
    private static AccessTools.FieldRef<FloatRange>? smearDropRangeRef;
    private static AccessTools.FieldRef<Hediff, bool>? hediffVisibleRef;
    private static AccessTools.FieldRef<Hediff, bool>? hediffRecordedTaleRef;
    private static AccessTools.FieldRef<List<Hediff>, int>? listVersionRef;
    private static HashSet<Hediff>? vanillaRemovedHediffs;
    private static Action<ImmunityHandler, int>? immunityTickIntervalFn;
    private static MethodInfo? mHediffShouldRemove;
    private static MethodInfo? mHediffWithCompsShouldRemove;
    private static volatile bool foreignShouldRemove;

    private static int classEpoch = 1;

    [ThreadStatic]
    private static HashSet<Hediff>? tlRemoved;

    [ThreadStatic]
    private static List<Hediff_Injury>? tlInjuries;

    [ThreadStatic]
    private static List<Hediff_MissingPart>? tlMissing;

    public static void Install(Harmony harmony)
    {
        pawnRef = ReflectionUtil.TryFieldRef<Pawn_HealthTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_HealthTracker.pawn not found.");
        lastSmearDropPosRef = ReflectionUtil.TryFieldRef<Pawn_HealthTracker, Vector3?>("lastSmearDropPos")
            ?? throw new InvalidOperationException("Pawn_HealthTracker.lastSmearDropPos not found.");
        smearDropRangeRef = AccessTools.StaticFieldRefAccess<FloatRange>(
            AccessTools.Field(typeof(Pawn_HealthTracker), "BloodFilthDropDistanceRangeFromBleedRate")
            ?? throw new InvalidOperationException("Pawn_HealthTracker.BloodFilthDropDistanceRangeFromBleedRate not found."));
        hediffVisibleRef = ReflectionUtil.TryFieldRef<Hediff, bool>("visible")
            ?? throw new InvalidOperationException("Hediff.visible not found.");
        hediffRecordedTaleRef = ReflectionUtil.TryFieldRef<Hediff, bool>("recordedTale")
            ?? throw new InvalidOperationException("Hediff.recordedTale not found.");
        listVersionRef = ReflectionUtil.TryListVersionRef<Hediff>()
            ?? throw new InvalidOperationException("List<Hediff>._version not found.");
        vanillaRemovedHediffs = AccessTools.Field(typeof(Pawn_HealthTracker), "tmpRemovedHediffs")?.GetValue(null) as HashSet<Hediff>
            ?? throw new InvalidOperationException("Pawn_HealthTracker.tmpRemovedHediffs not found.");
        MethodInfo mImmunity = AccessTools.DeclaredMethod(typeof(ImmunityHandler), "ImmunityHandlerTickInterval", new[] { typeof(int) })
            ?? throw new InvalidOperationException("ImmunityHandler.ImmunityHandlerTickInterval not found.");
        immunityTickIntervalFn = (Action<ImmunityHandler, int>)mImmunity.CreateDelegate(typeof(Action<ImmunityHandler, int>));

        MethodInfo healthTickInterval = AccessTools.DeclaredMethod(
            typeof(Pawn_HealthTracker),
            nameof(Pawn_HealthTracker.HealthTickInterval),
            new[] { typeof(int) })
            ?? throw new InvalidOperationException("Pawn_HealthTracker.HealthTickInterval not found.");

        harmony.Patch(
            healthTickInterval,
            prefix: new HarmonyMethod(typeof(ActiveHediffIntervalTickOpt), nameof(HealthTickIntervalPrefix)) { priority = Priority.Low });

        // Mutation & save observers for exact ageTicks flushing and clean sweep tracking.
        PatchPrefix(harmony, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.DirtyCache)), nameof(OnDirtyCachePrefix));
        PatchPrefix(harmony, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.Notify_PawnDied), new[] { typeof(DamageInfo?), typeof(Hediff) }), nameof(OnFlushHediffSetPrefix));
        PatchPrefix(harmony, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.ExposeData)), nameof(OnExposeDataPrefix));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_HediffChanged)), nameof(OnHealthNotifyPostfix));
        PatchPostfix(harmony, AccessTools.PropertySetter(typeof(Hediff), nameof(Hediff.Severity)), nameof(OnSeveritySetPostfix));

        // Allowlist WOWGAG's priority-800 parallel pawn tick gate and run at Priority.Low so higher-priority foreign prefixes execute first.
        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, healthTickInterval, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        mHediffShouldRemove = AccessTools.DeclaredMethod(typeof(Hediff), "get_" + nameof(Hediff.ShouldRemove));
        mHediffWithCompsShouldRemove = AccessTools.DeclaredMethod(typeof(HediffWithComps), "get_" + nameof(HediffWithComps.ShouldRemove));

        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.TickInterval), new[] { typeof(int) }), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.PostTickInterval), new[] { typeof(int) }), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, AccessTools.DeclaredMethod(typeof(HediffWithComps), nameof(HediffWithComps.PostTickInterval), new[] { typeof(int) }), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, mHediffShouldRemove, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, mHediffWithCompsShouldRemove, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, AccessTools.DeclaredMethod(typeof(HediffComp), nameof(HediffComp.CompPostTickInterval)), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffIntervalTick, AccessTools.DeclaredMethod(typeof(HediffComp), "get_" + nameof(HediffComp.CompShouldRemove)), GuardMode.StepAsideOnAnyForeignPatch);

        RefreshForeignShouldRemove();
        WppResumeBridge.EnsureInitialized();
        CompatManager.OnAuditCompleted += ResetClassification;
        GameLifecycleHooks.OnSessionReset += ResetClassification;
    }

    private static void RefreshForeignShouldRemove()
    {
        foreignShouldRemove = ReflectionUtil.HasForeignPatch(mHediffShouldRemove)
            || ReflectionUtil.HasForeignPatch(mHediffWithCompsShouldRemove);
    }

    private static void PatchPrefix(Harmony h, MethodInfo? m, string handler)
    {
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(ActiveHediffIntervalTickOpt), handler));
    }

    private static void PatchPostfix(Harmony h, MethodInfo? m, string handler)
    {
        if (m != null) h.Patch(m, postfix: new HarmonyMethod(typeof(ActiveHediffIntervalTickOpt), handler));
    }

    private static void ResetClassification()
    {
        RefreshForeignShouldRemove();
        HediffFlagsCache.Clear();
        CompFlagsCache.Clear();
        DefIntervalActiveCache.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static void FlushPendingAge(HediffSetState st)
    {
        int pending = Interlocked.Exchange(ref st.PendingAgeDelta, 0);
        if (pending <= 0)
        {
            return;
        }
        Plan? plan = Volatile.Read(ref st.CurrentPlan);
        if (plan == null)
        {
            return;
        }
        Hediff[] passive = plan.PassiveAgeOnly;
        for (int i = 0; i < passive.Length; i++)
        {
            passive[i].ageTicks += pending;
        }
    }

    private static void OnDirtyCachePrefix(HediffSet __instance)
    {
        if (__instance != null && States.TryGetValue(__instance, out HediffSetState? st))
        {
            FlushPendingAge(st);
            Interlocked.Increment(ref st.DirtyGen);
        }
    }

    private static void OnFlushHediffSetPrefix(HediffSet __instance)
    {
        if (__instance != null && States.TryGetValue(__instance, out HediffSetState? st))
        {
            FlushPendingAge(st);
        }
    }

    private static void OnExposeDataPrefix(HediffSet __instance)
    {
        if (Scribe.mode == LoadSaveMode.Saving && __instance != null && States.TryGetValue(__instance, out HediffSetState? st))
        {
            FlushPendingAge(st);
        }
    }

    private static void OnHealthNotifyPostfix(Pawn_HealthTracker __instance)
    {
        HediffSet? hs = __instance?.hediffSet;
        if (hs != null && States.TryGetValue(hs, out HediffSetState? st))
        {
            Interlocked.Increment(ref st.DirtyGen);
        }
    }

    private static void OnSeveritySetPostfix(Hediff __instance, float value)
    {
        if (value <= 0f && __instance.pawn?.health?.hediffSet is { } hs && States.TryGetValue(hs, out HediffSetState? st))
        {
            Interlocked.Increment(ref st.DirtyGen);
        }
    }

    private static HediffIntervalFlags GetHediffFlags(Type t)
    {
        return HediffFlagsCache.GetOrAdd(t, static type =>
        {
            MethodInfo? mTickInt = AccessTools.Method(type, nameof(Hediff.TickInterval), new[] { typeof(int) });
            bool isInj = type == typeof(Hediff_Injury);
            bool tickInt = mTickInt != null && (mTickInt.DeclaringType != typeof(Hediff) || ReflectionUtil.HasForeignPatch(mTickInt));

            MethodInfo? mPostInt = AccessTools.Method(type, nameof(Hediff.PostTickInterval), new[] { typeof(int) });
            bool postInt = mPostInt != null
                && ((mPostInt.DeclaringType != typeof(Hediff) && mPostInt.DeclaringType != typeof(HediffWithComps))
                    || ReflectionUtil.HasForeignPatch(mPostInt));

            MethodInfo? mRemove = AccessTools.PropertyGetter(type, nameof(Hediff.ShouldRemove));
            bool remove = mRemove != null
                && ((mRemove.DeclaringType != typeof(Hediff)
                        && mRemove.DeclaringType != typeof(HediffWithComps)
                        && mRemove.DeclaringType != typeof(Hediff_MissingPart))
                    || (mRemove.DeclaringType == typeof(Hediff_MissingPart) && ReflectionUtil.HasForeignPatch(mRemove)));

            return new HediffIntervalFlags(tickInt, isInj, postInt, remove);
        });
    }

    private static CompIntervalFlags GetCompFlags(Type t)
    {
        return CompFlagsCache.GetOrAdd(t, static type =>
        {
            MethodInfo? mPostInt = AccessTools.Method(type, nameof(HediffComp.CompPostTickInterval), new[] { typeof(float).MakeByRefType(), typeof(int) });
            bool postInt = mPostInt != null && (mPostInt.DeclaringType != typeof(HediffComp) || ReflectionUtil.HasForeignPatch(mPostInt));

            MethodInfo? mRemove = AccessTools.PropertyGetter(type, nameof(HediffComp.CompShouldRemove));
            bool remove = mRemove != null && (mRemove.DeclaringType != typeof(HediffComp) || ReflectionUtil.HasForeignPatch(mRemove));

            return new CompIntervalFlags(postInt, remove);
        });
    }

    private static bool DefHasActiveIntervalBehavior(HediffDef def)
    {
        return DefIntervalActiveCache.GetOrAdd(def, static d =>
        {
            if (d.hediffGivers != null && d.hediffGivers.Count > 0)
            {
                return true;
            }
            List<HediffStage>? stages = d.stages;
            if (stages != null)
            {
                for (int i = 0; i < stages.Count; i++)
                {
                    HediffStage? st = stages[i];
                    if (st == null)
                    {
                        continue;
                    }
                    if (st.hediffGivers != null
                        || st.mentalStateGivers != null
                        || st.mentalBreakMtbDays > 0f
                        || st.vomitMtbDays > 0f
                        || st.forgetMemoryThoughtMtbDays > 0f
                        || st.tale != null
                        || st.destroyPart
                        || st.deathMtbDays > 0f)
                    {
                        return true;
                    }
                }
            }
            return false;
        });
    }

    private static void ClassifyHediff(Hediff h, out bool needsIntervalTick, out bool dynamicRemove)
    {
        HediffIntervalFlags hf = GetHediffFlags(h.GetType());
        needsIntervalTick = hf.OverridesPostTickInterval;
        dynamicRemove = hf.OverridesShouldRemove;

        if (hf.OverridesTickInterval)
        {
            // Hediff_Injury only overrides TickInterval to notify once when BleedingStoppedDueToAge transitions (always ageTicks <= 180000).
            if (!hf.IsInjuryType || h.ageTicks <= 180000)
            {
                needsIntervalTick = true;
            }
        }

        if (!needsIntervalTick)
        {
            if (!hediffVisibleRef!(h) && h.Visible)
            {
                needsIntervalTick = true;
            }
            else if (h.def != null && DefHasActiveIntervalBehavior(h.def))
            {
                needsIntervalTick = true;
            }
        }

        if (h is HediffWithComps hwc && hwc.comps != null && (!needsIntervalTick || !dynamicRemove))
        {
            List<HediffComp> comps = hwc.comps;
            for (int i = 0; i < comps.Count; i++)
            {
                HediffComp c = comps[i];
                if (c == null)
                {
                    continue;
                }
                CompIntervalFlags cf = GetCompFlags(c.GetType());
                if (cf.OverridesCompPostTickInterval)
                {
                    needsIntervalTick = true;
                }
                if (cf.OverridesCompShouldRemove)
                {
                    dynamicRemove = true;
                }
                if (needsIntervalTick && dynamicRemove)
                {
                    break;
                }
            }
        }
    }

    private static Plan BuildPlan(List<Hediff> hediffs, int ver, int dirtyGen, int epoch)
    {
        int count = hediffs.Count;
        if (count == 0)
        {
            return new Plan { Version = ver, Count = 0, DirtyGen = dirtyGen, Epoch = epoch };
        }

        bool anyInj = false;
        List<Hediff>? active = null;
        List<Hediff>? dynRemove = null;
        List<Hediff>? passiveAge = null;
        List<Hediff>? passiveZero = null;

        for (int i = 0; i < count; i++)
        {
            Hediff h = hediffs[i];
            if (h == null)
            {
                continue;
            }
            if (h is Hediff_Injury)
            {
                anyInj = true;
            }

            ClassifyHediff(h, out bool needsTick, out bool dynamicRemove);
            if (needsTick)
            {
                (active ??= new List<Hediff>(4)).Add(h);
            }
            else
            {
                (passiveAge ??= new List<Hediff>(count)).Add(h);
                if (dynamicRemove)
                {
                    (dynRemove ??= new List<Hediff>(2)).Add(h);
                }
                else if (!(h is Hediff_MissingPart))
                {
                    (passiveZero ??= new List<Hediff>(count)).Add(h);
                }
            }
        }

        return new Plan
        {
            SourceList = hediffs,
            Version = ver,
            Count = count,
            DirtyGen = dirtyGen,
            Epoch = epoch,
            HasAnyInjury = anyInj,
            ActiveInterval = active != null ? active.ToArray() : Array.Empty<Hediff>(),
            DynamicRemove = dynRemove != null ? dynRemove.ToArray() : Array.Empty<Hediff>(),
            PassiveAgeOnly = passiveAge != null ? passiveAge.ToArray() : Array.Empty<Hediff>(),
            PassiveZeroSeverity = passiveZero != null ? passiveZero.ToArray() : Array.Empty<Hediff>()
        };
    }

    private static bool HealthTickIntervalPrefix(Pawn_HealthTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.ActiveHediffIntervalTick))
        {
            return true;
        }

        try
        {
            if (__instance.Dead)
            {
                return false;
            }

            HediffSet? hs = __instance.hediffSet;
            if (hs == null)
            {
                return true;
            }

            Pawn pawn = pawnRef!(__instance);
            List<Hediff> hediffs = hs.hediffs;
            int count = hediffs.Count;
            bool hasInjury = false;

            if (count > 0)
            {
                HediffSetState state = States.GetOrCreateValue(hs);
                int ver = listVersionRef!(hediffs);
                int dirtyGen = Volatile.Read(ref state.DirtyGen);
                int epoch = Volatile.Read(ref classEpoch);
                Plan? plan = Volatile.Read(ref state.CurrentPlan);

                if (plan == null
                    || !ReferenceEquals(plan.SourceList, hediffs)
                    || plan.Version != ver
                    || plan.Count != count
                    || plan.DirtyGen != dirtyGen
                    || plan.Epoch != epoch)
                {
                    FlushPendingAge(state);
                    plan = BuildPlan(hediffs, ver, dirtyGen, epoch);
                    Volatile.Write(ref state.CurrentPlan, plan);
                }

                hasInjury = plan.HasAnyInjury;

                if (plan.PassiveAgeOnly.Length > 0 && !WppResumeBridge.IsResumingPawn(pawn))
                {
                    int newPending = Interlocked.Add(ref state.PendingAgeDelta, delta);
                    if (newPending >= 250)
                    {
                        FlushPendingAge(state);
                    }
                }

                Hediff[] active = plan.ActiveInterval;
                Hediff[] dynRemove = plan.DynamicRemove;

                if (active.Length > 0)
                {
                    CompatManager.RecordHit(FeatureId.ActiveHediffIntervalTick);

                    bool onMainThread = UnityData.IsInMainThread;
                    if (onMainThread)
                    {
                        vanillaRemovedHediffs!.Clear();
                    }

                    HashSet<Hediff>? localRemoved = null;
                    for (int i = 0; i < active.Length; i++)
                    {
                        Hediff h = active[i];
                        if (onMainThread && vanillaRemovedHediffs!.Contains(h))
                        {
                            continue;
                        }
                        if (localRemoved != null && localRemoved.Contains(h))
                        {
                            continue;
                        }

                        try
                        {
                            WppResumeBridge.HTickInt(h, delta);
                            WppResumeBridge.HPostTickInt(h, delta);
                        }
                        catch (Exception ex)
                        {
                            if (ReflectionUtil.IsWppMainOnlyException(ex))
                            {
                                localRemoved?.Clear();
                                throw;
                            }
                            Log.Error($"Exception interval ticking hediff {h.ToStringSafe()} for pawn {pawn.ToStringSafe()}. Removing hediff... Exception: {ex}");
                            try
                            {
                                __instance.RemoveHediff(h);
                                (localRemoved ??= tlRemoved ??= new HashSet<Hediff>()).Add(h);
                            }
                            catch (Exception ex2)
                            {
                                if (ReflectionUtil.IsWppMainOnlyException(ex2))
                                {
                                    localRemoved?.Clear();
                                    throw;
                                }
                                Log.Error($"Error while removing hediff: {ex2}");
                            }
                        }

                        if (__instance.Dead)
                        {
                            localRemoved?.Clear();
                            return false;
                        }
                    }

                    localRemoved?.Clear();
                }
                else
                {
                    CompatManager.RecordSkip(FeatureId.ActiveHediffIntervalTick);
                }

                int nowTick = GenTicks.TicksGame;
                bool extShouldRemove = foreignShouldRemove;
                bool needPassiveSweep = dirtyGen != Volatile.Read(ref state.LastCleanSweepGen)
                    || nowTick >= Volatile.Read(ref state.NextPassiveSweepTick);

                if (needPassiveSweep)
                {
                    for (int i = hediffs.Count - 1; i >= 0; i--)
                    {
                        Hediff h = hediffs[i];
                        if (WppResumeBridge.CheckShouldRemove(h))
                        {
                            __instance.RemoveHediff(h);
                        }
                    }
                    Volatile.Write(ref state.LastCleanSweepGen, dirtyGen);
                    Volatile.Write(ref state.NextPassiveSweepTick, nowTick + (extShouldRemove ? 30 : 120));
                }
                else
                {
                    for (int i = active.Length - 1; i >= 0; i--)
                    {
                        Hediff h = active[i];
                        if (WppResumeBridge.CheckShouldRemove(h) && hediffs.Contains(h))
                        {
                            __instance.RemoveHediff(h);
                        }
                    }
                    for (int i = dynRemove.Length - 1; i >= 0; i--)
                    {
                        Hediff h = dynRemove[i];
                        if (WppResumeBridge.CheckShouldRemove(h) && hediffs.Contains(h))
                        {
                            __instance.RemoveHediff(h);
                        }
                    }
                }
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.ActiveHediffIntervalTick);
            }

            if (__instance.Dead)
            {
                return false;
            }

            WppResumeBridge.Immunity(__instance.immunity, delta, immunityTickIntervalFn!);

            if (pawn.Spawned && pawn.Crawling && pawn.MapHeld.reservationManager.IsReservedAndRespected(pawn, pawn))
            {
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
            }

            // Natural & tended injury healing every 600 ticks (skipped cleanly if pawn has 0 injuries).
            if (hasInjury && (pawn.RaceProps.IsFlesh || pawn.RaceProps.IsAnomalyEntity) && pawn.IsHashIntervalTick(600, delta)
                && (pawn.needs?.food == null || !pawn.needs.food.Starving))
            {
                bool healed = false;
                if (hs.HasNaturallyHealingInjury())
                {
                    float healPerDay = 8f;
                    if (pawn.GetPosture() != PawnPosture.Standing)
                    {
                        healPerDay += 4f;
                        Building_Bed? bed = pawn.CurrentBed();
                        if (bed != null)
                        {
                            healPerDay += bed.def.building.bed_healPerDay;
                        }
                    }

                    for (int i = 0; i < hediffs.Count; i++)
                    {
                        HediffStage? curStage = hediffs[i].CurStage;
                        if (curStage != null && curStage.naturalHealingFactor != -1f)
                        {
                            healPerDay *= curStage.naturalHealingFactor;
                        }
                    }

                    List<Hediff_Injury> injuries = tlInjuries ??= new List<Hediff_Injury>(8);
                    try
                    {
                        hs.GetHediffs(ref injuries, static h => h.CanHealNaturally());
                        if (injuries.Count > 0)
                        {
                            WppResumeBridge.Heal1(injuries.RandomElement(), healPerDay * pawn.HealthScale * 0.01f * pawn.GetStatValue(StatDefOf.InjuryHealingFactor));
                            healed = true;
                        }
                    }
                    finally
                    {
                        injuries.Clear();
                    }
                }

                if (hs.HasTendedAndHealingInjury())
                {
                    Need_Food? food = pawn.needs?.food;
                    if (food == null || !food.Starving)
                    {
                        List<Hediff_Injury> injuries = tlInjuries ??= new List<Hediff_Injury>(8);
                        try
                        {
                            hs.GetHediffs(ref injuries, static h => h.CanHealFromTending());
                            if (injuries.Count > 0)
                            {
                                Hediff_Injury inj = injuries.RandomElement();
                                float tendQual = inj.TryGetComp<HediffComp_TendDuration>().tendQuality;
                                float mult = GenMath.LerpDouble(0f, 1f, 0.5f, 1.5f, Mathf.Clamp01(tendQual));
                                WppResumeBridge.Heal2(inj, 8f * mult * pawn.HealthScale * 0.01f * pawn.GetStatValue(StatDefOf.InjuryHealingFactor));
                                healed = true;
                            }
                        }
                        finally
                        {
                            injuries.Clear();
                        }
                    }
                }

                if (healed && !__instance.HasHediffsNeedingTendByPlayer() && !HealthAIUtility.ShouldSeekMedicalRest(pawn) && PawnUtility.ShouldSendNotificationAbout(pawn))
                {
                    Messages.Message("MessageFullyHealed".Translate(pawn.LabelCap, pawn), pawn, MessageTypeDefOf.PositiveEvent);
                }
            }

            // Anomaly regeneration every 15 ticks.
            if (ModsConfig.AnomalyActive && (pawn.RaceProps.IsFlesh || pawn.RaceProps.IsAnomalyEntity) && pawn.IsHashIntervalTick(15, delta) && WppResumeBridge.HasRegen(hs))
            {
                float regen = 0f;
                for (int i = 0; i < hediffs.Count; i++)
                {
                    HediffStage? curStage = hediffs[i].CurStage;
                    if (curStage != null)
                    {
                        regen += curStage.regeneration;
                    }
                }
                regen *= 0.00025f;
                if (regen > 0f)
                {
                    List<Hediff_Injury> injuries = tlInjuries ??= new List<Hediff_Injury>(8);
                    try
                    {
                        hs.GetHediffs(ref injuries, static _ => true);
                        for (int i = 0; i < injuries.Count; i++)
                        {
                            Hediff_Injury inj = injuries[i];
                            float take = Mathf.Min(regen, inj.Severity);
                            regen -= take;
                            inj.Heal(take);
                            hs.Notify_Regenerated(take);
                            if (regen <= 0f)
                            {
                                break;
                            }
                        }

                        if (regen > 0f)
                        {
                            List<Hediff_MissingPart> missing = tlMissing ??= new List<Hediff_MissingPart>(4);
                            try
                            {
                                hs.GetHediffs(ref missing, h =>
                                {
                                    if (h.Part?.parent == null) return false;
                                    for (int k = 0; k < injuries.Count; k++)
                                    {
                                        if (injuries[k].Part == h.Part.parent) return false;
                                    }
                                    return hs.GetFirstHediffMatchingPart<Hediff_MissingPart>(h.Part.parent) == null
                                        && hs.GetFirstHediffMatchingPart<Hediff_AddedPart>(h.Part.parent) == null;
                                });

                                if (missing.Count > 0)
                                {
                                    Hediff_MissingPart first = missing[0];
                                    BodyPartRecord part = first.Part;
                                    __instance.RemoveHediff(first);
                                    Hediff added = __instance.AddHediff(HediffDefOf.Misc, part);
                                    float partHp = hs.GetPartHealth(part);
                                    added.Severity = Mathf.Max(partHp - 1f, partHp * 0.9f);
                                    hs.Notify_Regenerated(partHp - added.Severity);
                                }
                            }
                            finally
                            {
                                missing.Clear();
                            }
                        }
                    }
                    finally
                    {
                        injuries.Clear();
                    }
                }
            }

            // Bleeding blood drop / smear.
            if (__instance.CanBleed && hs.BleedRateTotal >= 0.1f && (pawn.Spawned || pawn.ParentHolder is Pawn_CarryTracker) && pawn.SpawnedOrAnyParentSpawned)
            {
                if (pawn.Crawling && pawn.Spawned)
                {
                    Vector3? lastPos = lastSmearDropPosRef!(__instance);
                    if (!lastPos.HasValue || Vector3.Distance(pawn.DrawPos, lastPos.Value) > smearDropRangeRef!().LerpThroughRange(hs.BleedRateTotal))
                    {
                        __instance.DropBloodSmear();
                    }
                }
                else
                {
                    lastSmearDropPosRef!(__instance) = null;
                    float chance = hs.BleedRateTotal * pawn.BodySize;
                    chance = (pawn.GetPosture() != PawnPosture.Standing) ? (chance * 0.0004f) : (chance * 0.004f);
                    if (Rand.Chance(chance * delta))
                    {
                        __instance.DropBloodFilth();
                    }
                }
            }

            if (!pawn.IsHashIntervalTick(60, delta))
            {
                return false;
            }

            // HediffGiverSets & trait random disease checks every 60 ticks.
            List<HediffGiverSetDef>? giverSets = pawn.RaceProps.hediffGiverSets;
            if (giverSets != null)
            {
                for (int i = 0; i < giverSets.Count; i++)
                {
                    List<HediffGiver> givers = giverSets[i].hediffGivers;
                    for (int j = 0; j < givers.Count; j++)
                    {
                        WppResumeBridge.Giver(givers[j], pawn, null);
                        if (pawn.Dead)
                        {
                            return false;
                        }
                    }
                }
            }

            if (pawn.story?.traits == null || pawn.IsWorldPawn())
            {
                return false;
            }

            List<Trait> traits = pawn.story.traits.allTraits;
            for (int i = 0; i < traits.Count; i++)
            {
                if (traits[i].Suppressed)
                {
                    continue;
                }
                TraitDegreeData cur = traits[i].CurrentData;
                if (!(cur.randomDiseaseMtbDays > 0f) || !Rand.MTBEventOccurs(cur.randomDiseaseMtbDays, 60000f, 60f))
                {
                    continue;
                }

                BiomeDef biome = pawn.Tile.Valid ? Find.WorldGrid[pawn.Tile].PrimaryBiome : DefDatabase<BiomeDef>.GetRandom();
                IncidentDef? inc = null;
                List<IncidentDef> allInc = DefDatabase<IncidentDef>.AllDefsListForReading;
                // Preserve weighted random element semantics cleanly.
                float totalW = 0f;
                for (int k = 0; k < allInc.Count; k++)
                {
                    if (allInc[k].category == IncidentCategoryDefOf.DiseaseHuman)
                    {
                        totalW += biome.CommonalityOfDisease(allInc[k]);
                    }
                }
                if (totalW > 0f)
                {
                    float pick = Rand.Range(0f, totalW);
                    float acc = 0f;
                    for (int k = 0; k < allInc.Count; k++)
                    {
                        if (allInc[k].category == IncidentCategoryDefOf.DiseaseHuman)
                        {
                            acc += biome.CommonalityOfDisease(allInc[k]);
                            if (acc >= pick)
                            {
                                inc = allInc[k];
                                break;
                            }
                        }
                    }
                }
                else
                {
                    for (int k = 0; k < allInc.Count; k++)
                    {
                        if (allInc[k].category == IncidentCategoryDefOf.DiseaseHuman)
                        {
                            inc = allInc[k];
                            break;
                        }
                    }
                }

                if (inc == null)
                {
                    continue;
                }
                List<Pawn> infected = ((IncidentWorker_Disease)inc.Worker).ApplyToPawns(Gen.YieldSingle(pawn), out string blockedInfo);
                if (PawnUtility.ShouldSendNotificationAbout(pawn))
                {
                    if (infected.Contains(pawn))
                    {
                        Find.LetterStack.ReceiveLetter(
                            "LetterLabelTraitDisease".Translate(inc.diseaseIncident.label),
                            "LetterTraitDisease".Translate(pawn.LabelCap, inc.diseaseIncident.label, pawn.Named("PAWN")).AdjustedFor(pawn),
                            LetterDefOf.NegativeEvent,
                            pawn);
                    }
                    else if (!blockedInfo.NullOrEmpty())
                    {
                        Messages.Message(blockedInfo, pawn, MessageTypeDefOf.NeutralEvent);
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.ActiveHediffIntervalTick, ex);
            return true;
        }
    }
}
