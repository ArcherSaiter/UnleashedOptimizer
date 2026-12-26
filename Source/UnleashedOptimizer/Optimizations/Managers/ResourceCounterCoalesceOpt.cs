using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class ResourceCounterCoalesceOpt
{
    private sealed class CounterState
    {
        public int Dirty;
        public int Reentering;
    }

    private static readonly ConditionalWeakTable<ResourceCounter, CounterState> States = new();
    private static Func<ResourceCounter, Thing, bool>? shouldCountDelegate;

    public static void Install(Harmony harmony)
    {
        MethodInfo shouldCount = AccessTools.DeclaredMethod(typeof(ResourceCounter), "ShouldCount", new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("ResourceCounter.ShouldCount not found.");
        shouldCountDelegate = AccessTools.MethodDelegate<Func<ResourceCounter, Thing, bool>>(shouldCount);

        MethodInfo checkUpdate = AccessTools.DeclaredMethod(typeof(ResourceCounter), nameof(ResourceCounter.CheckUpdateResource), new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("ResourceCounter.CheckUpdateResource not found.");
        MethodInfo updateCounts = AccessTools.DeclaredMethod(typeof(ResourceCounter), nameof(ResourceCounter.UpdateResourceCounts))
            ?? throw new InvalidOperationException("ResourceCounter.UpdateResourceCounts not found.");
        MethodInfo rcTick = AccessTools.DeclaredMethod(typeof(ResourceCounter), nameof(ResourceCounter.ResourceCounterTick))
            ?? throw new InvalidOperationException("ResourceCounter.ResourceCounterTick not found.");

        harmony.Patch(checkUpdate, prefix: new HarmonyMethod(typeof(ResourceCounterCoalesceOpt), nameof(CheckUpdatePrefix)));
        harmony.Patch(updateCounts, postfix: new HarmonyMethod(typeof(ResourceCounterCoalesceOpt), nameof(UpdateCountsPostfix)));
        harmony.Patch(rcTick, prefix: new HarmonyMethod(typeof(ResourceCounterCoalesceOpt), nameof(TickFlushPrefix)));

        PatchReaderFlush(harmony, AccessTools.DeclaredMethod(typeof(ResourceCounter), nameof(ResourceCounter.GetCount), new[] { typeof(ThingDef) }));
        PatchReaderFlush(harmony, AccessTools.DeclaredMethod(typeof(ResourceCounter), nameof(ResourceCounter.GetCountIn), new[] { typeof(ThingRequestGroup) }));
        PatchReaderFlush(harmony, AccessTools.DeclaredMethod(typeof(ResourceCounter), nameof(ResourceCounter.GetCountIn), new[] { typeof(ThingCategoryDef) }));
        PatchReaderFlush(harmony, AccessTools.PropertyGetter(typeof(ResourceCounter), nameof(ResourceCounter.TotalHumanEdibleNutrition)));
        PatchReaderFlush(harmony, AccessTools.PropertyGetter(typeof(ResourceCounter), nameof(ResourceCounter.TotalHumanBabyEdibleNutrition)));
        PatchReaderFlush(harmony, AccessTools.PropertyGetter(typeof(ResourceCounter), nameof(ResourceCounter.AllCountedAmounts)));

        CompatManager.RegisterGuard(FeatureId.ResourceCounterCoalesce, checkUpdate, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.ResourceCounterCoalesce, updateCounts, GuardMode.ObserveCoexist);
    }

    private static void PatchReaderFlush(Harmony harmony, MethodInfo? m)
    {
        if (m != null)
        {
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(ResourceCounterCoalesceOpt), nameof(FlushIfDirtyPrefix)));
        }
    }

    private static bool CheckUpdatePrefix(ResourceCounter __instance, Thing t)
    {
        if (!CompatManager.IsActive(FeatureId.ResourceCounterCoalesce))
        {
            return true;
        }

        try
        {
            if (t == null)
            {
                return false;
            }

            Thing inner = t.GetInnerIfMinified();
            if (inner.def.CountAsResource && shouldCountDelegate!(__instance, inner))
            {
                CounterState st = States.GetOrCreateValue(__instance);
                Volatile.Write(ref st.Dirty, 1);
                CompatManager.RecordSkip(FeatureId.ResourceCounterCoalesce);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.ResourceCounterCoalesce, ex);
            return true;
        }
    }

    private static void UpdateCountsPostfix(ResourceCounter __instance)
    {
        if (__instance != null && States.TryGetValue(__instance, out CounterState? st))
        {
            Volatile.Write(ref st.Dirty, 0);
        }
    }

    private static void FlushIfDirtyPrefix(ResourceCounter __instance)
    {
        if (!CompatManager.IsActive(FeatureId.ResourceCounterCoalesce) || __instance == null)
        {
            return;
        }

        if (!States.TryGetValue(__instance, out CounterState? st) || Volatile.Read(ref st.Dirty) == 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref st.Reentering, 1) != 0)
        {
            return;
        }

        try
        {
            Volatile.Write(ref st.Dirty, 0);
            __instance.UpdateResourceCounts();
            CompatManager.RecordHit(FeatureId.ResourceCounterCoalesce);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.ResourceCounterCoalesce, ex);
        }
        finally
        {
            Volatile.Write(ref st.Reentering, 0);
        }
    }

    private static void TickFlushPrefix(ResourceCounter __instance)
    {
        if (!CompatManager.IsActive(FeatureId.ResourceCounterCoalesce) || __instance == null)
        {
            return;
        }

        // If the 204-tick vanilla update runs this tick anyway, UpdateResourceCounts will clear Dirty.
        if (Find.TickManager.TicksGame % 204 == 0)
        {
            return;
        }

        FlushIfDirtyPrefix(__instance);
    }
}
