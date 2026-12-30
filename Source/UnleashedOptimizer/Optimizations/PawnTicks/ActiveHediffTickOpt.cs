using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class ActiveHediffTickOpt
{
    private readonly struct HediffTypeFlags
    {
        public readonly bool OverridesTick;
        public readonly bool OverridesPostTick;
        public readonly bool OverridesShouldRemove;

        public HediffTypeFlags(bool tick, bool postTick, bool shouldRemove)
        {
            OverridesTick = tick;
            OverridesPostTick = postTick;
            OverridesShouldRemove = shouldRemove;
        }
    }

    private readonly struct CompTypeFlags
    {
        public readonly bool OverridesCompPostTick;
        public readonly bool OverridesCompShouldRemove;

        public CompTypeFlags(bool postTick, bool shouldRemove)
        {
            OverridesCompPostTick = postTick;
            OverridesCompShouldRemove = shouldRemove;
        }
    }

    private sealed class Plan
    {
        public List<Hediff>? SourceList;
        public int Version;
        public int Count;
        public int Epoch;
        public Hediff[] ActiveTick = Array.Empty<Hediff>();
        public Hediff[] DynamicRemove = Array.Empty<Hediff>();
        public Hediff[] Passive = Array.Empty<Hediff>();
    }

    private sealed class HediffSetState
    {
        public Plan? CurrentPlan;
        public int DirtyGen;
        public int LastCleanSweepGen = -1;
    }

    private static readonly ConditionalWeakTable<HediffSet, HediffSetState> States = new();
    private static readonly ConcurrentDictionary<Type, HediffTypeFlags> HediffFlagsCache = new();
    private static readonly ConcurrentDictionary<Type, CompTypeFlags> CompFlagsCache = new();

    private static AccessTools.FieldRef<Pawn_HealthTracker, Pawn>? pawnRef;
    private static AccessTools.FieldRef<List<Hediff>, int>? listVersionRef;
    private static HashSet<Hediff>? vanillaRemovedHediffs;
    private static MethodInfo? mHediffShouldRemove;
    private static MethodInfo? mHediffWithCompsShouldRemove;
    private static volatile bool foreignShouldRemove;

    private static int classificationEpoch = 1;

    [ThreadStatic]
    private static HashSet<Hediff>? tlRemovedHediffs;

    public static void Install(Harmony harmony)
    {
        pawnRef = ReflectionUtil.TryFieldRef<Pawn_HealthTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_HealthTracker.pawn not found.");
        listVersionRef = ReflectionUtil.TryListVersionRef<Hediff>()
            ?? throw new InvalidOperationException("List<Hediff>._version not found.");
        vanillaRemovedHediffs = AccessTools.Field(typeof(Pawn_HealthTracker), "tmpRemovedHediffs")?.GetValue(null) as HashSet<Hediff>
            ?? throw new InvalidOperationException("Pawn_HealthTracker.tmpRemovedHediffs not found.");

        MethodInfo healthTick = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick))
            ?? throw new InvalidOperationException("Pawn_HealthTracker.HealthTick not found.");

        harmony.Patch(
            healthTick,
            prefix: new HarmonyMethod(typeof(ActiveHediffTickOpt), nameof(HealthTickPrefix)) { priority = Priority.Low });

        // Track dirty events & zero-severity assignments so passive removal sweeps are exact.
        MethodInfo? dirtyCache = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.DirtyCache));
        if (dirtyCache != null)
        {
            harmony.Patch(dirtyCache, postfix: new HarmonyMethod(typeof(ActiveHediffTickOpt), nameof(OnHediffSetDirty)));
        }
        MethodInfo? notifyChanged = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_HediffChanged));
        if (notifyChanged != null)
        {
            harmony.Patch(notifyChanged, postfix: new HarmonyMethod(typeof(ActiveHediffTickOpt), nameof(OnHealthTrackerNotify)));
        }
        MethodInfo? setSeverity = AccessTools.PropertySetter(typeof(Hediff), nameof(Hediff.Severity));
        if (setSeverity != null)
        {
            harmony.Patch(setSeverity, postfix: new HarmonyMethod(typeof(ActiveHediffTickOpt), nameof(OnSeveritySet)));
        }

        // Allowlist WOWGAG's priority-800 parallel pawn tick gate and run at Priority.Low so higher-priority foreign prefixes execute first.
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, healthTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        mHediffShouldRemove = AccessTools.DeclaredMethod(typeof(Hediff), "get_" + nameof(Hediff.ShouldRemove));
        mHediffWithCompsShouldRemove = AccessTools.DeclaredMethod(typeof(HediffWithComps), "get_" + nameof(HediffWithComps.ShouldRemove));

        // Step aside if any non-profiler mod patches the base Hediff/HediffComp per-tick methods; observe ShouldRemove postfixes (e.g. VTE) and dispatch sweeps safely.
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.Tick)), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.PostTick)), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, AccessTools.DeclaredMethod(typeof(HediffWithComps), nameof(HediffWithComps.PostTick)), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, mHediffShouldRemove, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, mHediffWithCompsShouldRemove, GuardMode.ObserveCoexist);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, AccessTools.DeclaredMethod(typeof(HediffComp), nameof(HediffComp.CompPostTick)), GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.ActiveHediffTick, AccessTools.DeclaredMethod(typeof(HediffComp), "get_" + nameof(HediffComp.CompShouldRemove)), GuardMode.StepAsideOnAnyForeignPatch);

        RefreshForeignShouldRemove();
        WppResumeBridge.EnsureInitialized();
        CompatManager.OnAuditCompleted += () =>
        {
            RefreshForeignShouldRemove();
            HediffFlagsCache.Clear();
            CompFlagsCache.Clear();
            Interlocked.Increment(ref classificationEpoch);
        };
    }

    private static void RefreshForeignShouldRemove()
    {
        foreignShouldRemove = ReflectionUtil.HasForeignPatch(mHediffShouldRemove)
            || ReflectionUtil.HasForeignPatch(mHediffWithCompsShouldRemove);
    }

    private static void OnHediffSetDirty(HediffSet __instance)
    {
        if (__instance != null && States.TryGetValue(__instance, out HediffSetState? st))
        {
            Interlocked.Increment(ref st.DirtyGen);
        }
    }

    private static void OnHealthTrackerNotify(Pawn_HealthTracker __instance)
    {
        HediffSet? hs = __instance?.hediffSet;
        if (hs != null && States.TryGetValue(hs, out HediffSetState? st))
        {
            Interlocked.Increment(ref st.DirtyGen);
        }
    }

    private static void OnSeveritySet(Hediff __instance, float value)
    {
        if (value <= 0f && __instance.pawn?.health?.hediffSet is { } hs && States.TryGetValue(hs, out HediffSetState? st))
        {
            Interlocked.Increment(ref st.DirtyGen);
        }
    }

    private static HediffTypeFlags GetHediffFlags(Type t)
    {
        return HediffFlagsCache.GetOrAdd(t, static type =>
        {
            MethodInfo? mTick = AccessTools.Method(type, nameof(Hediff.Tick));
            bool tick = mTick != null && (mTick.DeclaringType != typeof(Hediff) || ReflectionUtil.HasForeignPatch(mTick));

            MethodInfo? mPost = AccessTools.Method(type, nameof(Hediff.PostTick));
            bool post = mPost != null
                && ((mPost.DeclaringType != typeof(Hediff) && mPost.DeclaringType != typeof(HediffWithComps))
                    || ReflectionUtil.HasForeignPatch(mPost));

            MethodInfo? mRemove = AccessTools.PropertyGetter(type, nameof(Hediff.ShouldRemove));
            bool remove = mRemove != null
                && ((mRemove.DeclaringType != typeof(Hediff)
                        && mRemove.DeclaringType != typeof(HediffWithComps)
                        && mRemove.DeclaringType != typeof(Hediff_MissingPart))
                    || (mRemove.DeclaringType == typeof(Hediff_MissingPart) && ReflectionUtil.HasForeignPatch(mRemove)));

            return new HediffTypeFlags(tick, post, remove);
        });
    }

    private static CompTypeFlags GetCompFlags(Type t)
    {
        return CompFlagsCache.GetOrAdd(t, static type =>
        {
            MethodInfo? mPost = AccessTools.Method(type, nameof(HediffComp.CompPostTick));
            bool post = mPost != null && (mPost.DeclaringType != typeof(HediffComp) || ReflectionUtil.HasForeignPatch(mPost));

            MethodInfo? mRemove = AccessTools.PropertyGetter(type, nameof(HediffComp.CompShouldRemove));
            bool remove = mRemove != null && (mRemove.DeclaringType != typeof(HediffComp) || ReflectionUtil.HasForeignPatch(mRemove));

            return new CompTypeFlags(post, remove);
        });
    }

    private static void ClassifyHediff(Hediff h, out bool needsTick, out bool dynamicRemove)
    {
        HediffTypeFlags hf = GetHediffFlags(h.GetType());
        needsTick = hf.OverridesTick || hf.OverridesPostTick;
        dynamicRemove = hf.OverridesShouldRemove;

        if (h is HediffWithComps hwc && hwc.comps != null && (!needsTick || !dynamicRemove))
        {
            List<HediffComp> comps = hwc.comps;
            for (int i = 0; i < comps.Count; i++)
            {
                HediffComp c = comps[i];
                if (c == null)
                {
                    continue;
                }

                if (c is HediffComp_TendDuration td)
                {
                    if (!td.TProps.TendIsPermanent)
                    {
                        needsTick = true;
                    }
                    if (td.TProps.disappearsAtTotalTendQuality >= 0)
                    {
                        dynamicRemove = true;
                    }
                    continue;
                }

                CompTypeFlags cf = GetCompFlags(c.GetType());
                if (cf.OverridesCompPostTick)
                {
                    needsTick = true;
                }
                if (cf.OverridesCompShouldRemove)
                {
                    dynamicRemove = true;
                }

                if (needsTick && dynamicRemove)
                {
                    break;
                }
            }
        }
    }

    private static Plan BuildPlan(List<Hediff> hediffs, int ver, int epoch)
    {
        int count = hediffs.Count;
        if (count == 0)
        {
            return new Plan { Version = ver, Count = 0, Epoch = epoch };
        }

        List<Hediff>? active = null;
        List<Hediff>? dynRemove = null;
        List<Hediff>? passive = null;

        for (int i = 0; i < count; i++)
        {
            Hediff h = hediffs[i];
            if (h == null)
            {
                continue;
            }
            ClassifyHediff(h, out bool needsTick, out bool dynamicRemove);
            if (needsTick)
            {
                (active ??= new List<Hediff>(4)).Add(h);
            }
            else if (dynamicRemove)
            {
                (dynRemove ??= new List<Hediff>(2)).Add(h);
            }
            else if (foreignShouldRemove || !(h is Hediff_MissingPart))
            {
                (passive ??= new List<Hediff>(count)).Add(h);
            }
        }

        return new Plan
        {
            SourceList = hediffs,
            Version = ver,
            Count = count,
            Epoch = epoch,
            ActiveTick = active != null ? active.ToArray() : Array.Empty<Hediff>(),
            DynamicRemove = dynRemove != null ? dynRemove.ToArray() : Array.Empty<Hediff>(),
            Passive = passive != null ? passive.ToArray() : Array.Empty<Hediff>()
        };
    }

    private static bool HealthTickPrefix(Pawn_HealthTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.ActiveHediffTick))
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

            List<Hediff> hediffs = hs.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.ActiveHediffTick);
                return false;
            }

            HediffSetState state = States.GetOrCreateValue(hs);
            int ver = listVersionRef!(hediffs);
            int epoch = Volatile.Read(ref classificationEpoch);
            Plan? plan = Volatile.Read(ref state.CurrentPlan);

            if (plan == null || !ReferenceEquals(plan.SourceList, hediffs) || plan.Version != ver || plan.Count != count || plan.Epoch != epoch)
            {
                plan = BuildPlan(hediffs, ver, epoch);
                Volatile.Write(ref state.CurrentPlan, plan);
            }

            Pawn pawn = pawnRef!(__instance);
            int dirtyGen = Volatile.Read(ref state.DirtyGen);
            bool extShouldRemove = foreignShouldRemove;
            int sweepMask = extShouldRemove ? 15 : 63;
            bool needPassiveSweep = plan.Passive.Length > 0
                && (dirtyGen != Volatile.Read(ref state.LastCleanSweepGen)
                    || ((GenTicks.TicksGame + pawn.thingIDNumber) & sweepMask) == 0);

            Hediff[] active = plan.ActiveTick;
            Hediff[] dynRemove = plan.DynamicRemove;

            if (active.Length == 0 && dynRemove.Length == 0)
            {
                if (needPassiveSweep)
                {
                    Hediff[] passive = plan.Passive;
                    if (extShouldRemove)
                    {
                        for (int i = passive.Length - 1; i >= 0; i--)
                        {
                            Hediff ph = passive[i];
                            if (WppResumeBridge.CheckShouldRemove(ph) && hediffs.Contains(ph))
                            {
                                __instance.RemoveHediff(ph);
                            }
                        }
                    }
                    else
                    {
                        for (int i = passive.Length - 1; i >= 0; i--)
                        {
                            Hediff ph = passive[i];
                            if (ph.Severity <= 0f)
                            {
                                __instance.RemoveHediff(ph);
                            }
                        }
                    }
                    Volatile.Write(ref state.LastCleanSweepGen, dirtyGen);
                }

                CompatManager.RecordSkip(FeatureId.ActiveHediffTick);
                return false;
            }

            CompatManager.RecordHit(FeatureId.ActiveHediffTick);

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
                    WppResumeBridge.HTick(h);
                    WppResumeBridge.HPostTick(h);
                }
                catch (Exception ex)
                {
                    if (ReflectionUtil.IsWppMainOnlyException(ex))
                    {
                        localRemoved?.Clear();
                        throw;
                    }
                    Log.Error($"Exception ticking hediff {h.ToStringSafe()} for pawn {pawn.ToStringSafe()}. Removing hediff... Exception: {ex}");
                    try
                    {
                        __instance.RemoveHediff(h);
                        (localRemoved ??= tlRemovedHediffs ??= new HashSet<Hediff>()).Add(h);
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

            // Check removals on active, dynamic-remove, and (when due) passive hediffs.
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

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.ActiveHediffTick, ex);
            return true;
        }
    }
}
