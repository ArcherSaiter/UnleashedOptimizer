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

internal static class ActiveGeneIntervalTickOpt
{
    private sealed class Plan
    {
        public List<Gene>? XenoList;
        public List<Gene>? EndoList;
        public int XenoVer;
        public int XenoCount;
        public int EndoVer;
        public int EndoCount;
        public int Epoch;
        public Gene[] ActiveIntervalGenes = Array.Empty<Gene>();
    }

    private sealed class Holder
    {
        public Plan? Current;
    }

    private static readonly ConditionalWeakTable<Pawn_GeneTracker, Holder> Cache = new();
    private static readonly ConcurrentDictionary<Type, bool> OverridesTickIntervalCache = new();

    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoRef;
    private static AccessTools.FieldRef<List<Gene>, int>? listVersionRef;

    private static int classEpoch = 1;

    public static void Install(Harmony harmony)
    {
        xenoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.xenogenes not found.");
        endoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.endogenes not found.");
        listVersionRef = ReflectionUtil.TryListVersionRef<Gene>()
            ?? throw new InvalidOperationException("List<Gene>._version not found.");

        MethodInfo geneTickInt = AccessTools.DeclaredMethod(
            typeof(Pawn_GeneTracker),
            nameof(Pawn_GeneTracker.GeneTrackerTickInterval),
            new[] { typeof(int) })
            ?? throw new InvalidOperationException("Pawn_GeneTracker.GeneTrackerTickInterval not found.");

        harmony.Patch(
            geneTickInt,
            prefix: new HarmonyMethod(typeof(ActiveGeneIntervalTickOpt), nameof(GeneTrackerTickIntervalPrefix)) { priority = Priority.Normal });

        CompatManager.RegisterGuard(FeatureId.ActiveGeneIntervalTick, geneTickInt, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(FeatureId.ActiveGeneIntervalTick, AccessTools.DeclaredMethod(typeof(Gene), nameof(Gene.TickInterval), new[] { typeof(int) }), GuardMode.StepAsideOnAnyForeignPatch);

        CompatManager.OnAuditCompleted += ResetClassification;
        GameLifecycleHooks.OnSessionReset += ResetClassification;
    }

    private static void ResetClassification()
    {
        OverridesTickIntervalCache.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static bool GeneNeedsIntervalTick(Gene g)
    {
        Type t = g.GetType();
        bool overrides = OverridesTickIntervalCache.GetOrAdd(t, static type =>
        {
            MethodInfo? m = AccessTools.Method(type, nameof(Gene.TickInterval), new[] { typeof(int) });
            return m != null && (m.DeclaringType != typeof(Gene) || ReflectionUtil.HasForeignPatch(m));
        });
        if (overrides)
        {
            return true;
        }
        GeneDef? d = g.def;
        return d != null && d.mentalBreakMtbDays > 0f && d.mentalBreakDef != null;
    }

    private static Plan BuildPlan(List<Gene> xeno, List<Gene> endo, int xv, int xc, int ev, int ec, int ep)
    {
        List<Gene>? active = null;
        for (int i = xc - 1; i >= 0; i--)
        {
            Gene g = xeno[i];
            if (g != null && GeneNeedsIntervalTick(g))
            {
                (active ??= new List<Gene>(4)).Add(g);
            }
        }
        for (int i = ec - 1; i >= 0; i--)
        {
            Gene g = endo[i];
            if (g != null && GeneNeedsIntervalTick(g))
            {
                (active ??= new List<Gene>(4)).Add(g);
            }
        }

        return new Plan
        {
            XenoList = xeno,
            EndoList = endo,
            XenoVer = xv,
            XenoCount = xc,
            EndoVer = ev,
            EndoCount = ec,
            Epoch = ep,
            ActiveIntervalGenes = active != null ? active.ToArray() : Array.Empty<Gene>()
        };
    }

    private static bool GeneTrackerTickIntervalPrefix(Pawn_GeneTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.ActiveGeneIntervalTick))
        {
            return true;
        }

        try
        {
            if (!ModLister.BiotechInstalled)
            {
                return false;
            }

            List<Gene> xeno = xenoRef!(__instance);
            List<Gene> endo = endoRef!(__instance);
            int xv = listVersionRef!(xeno);
            int xc = xeno.Count;
            int ev = listVersionRef!(endo);
            int ec = endo.Count;
            int ep = Volatile.Read(ref classEpoch);

            Holder holder = Cache.GetOrCreateValue(__instance);
            Plan? plan = Volatile.Read(ref holder.Current);
            if (plan == null
                || !ReferenceEquals(plan.XenoList, xeno) || !ReferenceEquals(plan.EndoList, endo)
                || plan.XenoVer != xv || plan.XenoCount != xc
                || plan.EndoVer != ev || plan.EndoCount != ec
                || plan.Epoch != ep)
            {
                plan = BuildPlan(xeno, endo, xv, xc, ev, ec, ep);
                Volatile.Write(ref holder.Current, plan);
            }

            Gene[] activeGenes = plan.ActiveIntervalGenes;
            if (activeGenes.Length > 0)
            {
                for (int i = 0; i < activeGenes.Length; i++)
                {
                    Gene g = activeGenes[i];
                    if (g.Active)
                    {
                        g.TickInterval(delta);
                    }
                }
                CompatManager.RecordHit(FeatureId.ActiveGeneIntervalTick);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.ActiveGeneIntervalTick);
            }

            Pawn pawn = __instance.pawn;
            if (pawn.Spawned && __instance.Xenotype != XenotypeDefOf.Baseliner && pawn.IsHashIntervalTick(300, delta))
            {
                LessonAutoActivator.TeachOpportunity(ConceptDefOf.GenesAndXenotypes, OpportunityType.Important);
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.ActiveGeneIntervalTick, ex);
            return true;
        }
    }
}
