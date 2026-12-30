using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class DeferredInfectionVectorTickOpt
{
    private sealed class TrackerState
    {
        public int PendingDelta;
    }

    private static readonly ConditionalWeakTable<Pawn_InfectionVectorTracker, TrackerState> States = new();

    private static AccessTools.FieldRef<Pawn_InfectionVectorTracker, Pawn>? pawnRef;
    private static AccessTools.FieldRef<Pawn_InfectionVectorTracker, Dictionary<InfectionPathwayDef, InfectionPathway>>? pathwaysRef;
    private static AccessTools.FieldRef<InfectionPathway, int>? pathwayAgeRef;

    [ThreadStatic]
    private static List<InfectionPathwayDef>? tlExpired;

    public static void Install(Harmony harmony)
    {
        pawnRef = ReflectionUtil.TryFieldRef<Pawn_InfectionVectorTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_InfectionVectorTracker.pawn not found.");
        pathwaysRef = ReflectionUtil.TryFieldRef<Pawn_InfectionVectorTracker, Dictionary<InfectionPathwayDef, InfectionPathway>>("pathways")
            ?? throw new InvalidOperationException("Pawn_InfectionVectorTracker.pathways not found.");
        pathwayAgeRef = ReflectionUtil.TryFieldRef<InfectionPathway, int>("ageTicks")
            ?? throw new InvalidOperationException("InfectionPathway.ageTicks not found.");

        MethodInfo infTick = AccessTools.DeclaredMethod(
            typeof(Pawn_InfectionVectorTracker),
            nameof(Pawn_InfectionVectorTracker.InfectionTickInterval),
            new[] { typeof(int) })
            ?? throw new InvalidOperationException("Pawn_InfectionVectorTracker.InfectionTickInterval not found.");

        harmony.Patch(
            infTick,
            prefix: new HarmonyMethod(typeof(DeferredInfectionVectorTickOpt), nameof(InfectionTickIntervalPrefix)) { priority = Priority.Normal });

        // Flush accumulated delta on any external inspection, addition, or save.
        PatchFlushPrefix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_InfectionVectorTracker), nameof(Pawn_InfectionVectorTracker.AddInfectionVector), new[] { typeof(InfectionPathway) }), nameof(FlushPrefix));
        PatchFlushPrefix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_InfectionVectorTracker), nameof(Pawn_InfectionVectorTracker.TryGetPathway), new[] { typeof(InfectionPathwayDef), typeof(InfectionPathway).MakeByRefType() }), nameof(FlushPrefix));
        PatchFlushPrefix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_InfectionVectorTracker), nameof(Pawn_InfectionVectorTracker.GetPathwaysForHediff), new[] { typeof(HediffDef) }), nameof(FlushPrefix));
        PatchFlushPrefix(harmony, AccessTools.PropertyGetter(typeof(Pawn_InfectionVectorTracker), nameof(Pawn_InfectionVectorTracker.Pathways)), nameof(FlushPrefix));
        PatchFlushPrefix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_InfectionVectorTracker), nameof(Pawn_InfectionVectorTracker.ExposeData)), nameof(FlushOnSavePrefix));

        CompatManager.RegisterGuard(FeatureId.DeferredInfectionVectorTick, infTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(
            FeatureId.DeferredInfectionVectorTick,
            AccessTools.DeclaredMethod(typeof(InfectionPathway), nameof(InfectionPathway.TickInterval), new[] { typeof(int) }),
            GuardMode.StepAsideOnAnyForeignPatch);
    }

    private static void PatchFlushPrefix(Harmony harmony, MethodInfo? m, string handler)
    {
        if (m != null)
        {
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(DeferredInfectionVectorTickOpt), handler));
        }
    }

    private static void Flush(Pawn_InfectionVectorTracker? tracker)
    {
        if (tracker == null || !States.TryGetValue(tracker, out TrackerState? st))
        {
            return;
        }
        int pending = Interlocked.Exchange(ref st.PendingDelta, 0);
        if (pending <= 0)
        {
            return;
        }
        Dictionary<InfectionPathwayDef, InfectionPathway> dict = pathwaysRef!(tracker);
        if (dict == null || dict.Count == 0)
        {
            return;
        }
        foreach (KeyValuePair<InfectionPathwayDef, InfectionPathway> kv in dict)
        {
            pathwayAgeRef!(kv.Value) += pending;
        }
    }

    private static void FlushPrefix(Pawn_InfectionVectorTracker __instance) => Flush(__instance);

    private static void FlushOnSavePrefix(Pawn_InfectionVectorTracker __instance)
    {
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            Flush(__instance);
        }
    }

    private static bool InfectionTickIntervalPrefix(Pawn_InfectionVectorTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.DeferredInfectionVectorTick))
        {
            return true;
        }

        try
        {
            Dictionary<InfectionPathwayDef, InfectionPathway> dict = pathwaysRef!(__instance);
            if (dict == null || dict.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.DeferredInfectionVectorTick);
                return false;
            }

            TrackerState st = States.GetOrCreateValue(__instance);
            int totalPending = Interlocked.Add(ref st.PendingDelta, delta);

            Pawn pawn = pawnRef!(__instance);
            if (!pawn.IsHashIntervalTick(600, delta))
            {
                CompatManager.RecordSkip(FeatureId.DeferredInfectionVectorTick);
                return false;
            }

            int flushDelta = Interlocked.Exchange(ref st.PendingDelta, 0);
            if (flushDelta <= 0 && totalPending <= 0)
            {
                flushDelta = 0;
            }

            List<InfectionPathwayDef>? expired = null;
            foreach (KeyValuePair<InfectionPathwayDef, InfectionPathway> kv in dict)
            {
                InfectionPathway pw = kv.Value;
                if (flushDelta > 0)
                {
                    pathwayAgeRef!(pw) += flushDelta;
                }
                if (pw.Expired)
                {
                    (expired ??= tlExpired ??= new List<InfectionPathwayDef>(4)).Add(kv.Key);
                }
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    dict.Remove(expired[i]);
                }
                expired.Clear();
            }

            CompatManager.RecordHit(FeatureId.DeferredInfectionVectorTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.DeferredInfectionVectorTick, ex);
            return true;
        }
    }
}
