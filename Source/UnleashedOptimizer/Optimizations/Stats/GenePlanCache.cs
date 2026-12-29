using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Stats;

internal sealed class GenePlan
{
    public List<Gene>? XenoList;
    public List<Gene>? EndoList;
    public int XenoVer;
    public int XenoCount;
    public int EndoVer;
    public int EndoCount;
    public int Epoch;
    public Gene[] StatOffsetGenes = Array.Empty<Gene>();
    public Gene[] StatFactorGenes = Array.Empty<Gene>();
    public Gene[] CapModGenes = Array.Empty<Gene>();
}

internal static class GenePlanCache
{
    private sealed class Holder
    {
        public GenePlan? Current;
    }

    private static readonly ConditionalWeakTable<Pawn_GeneTracker, Holder> Cache = new();
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoRef;
    private static AccessTools.FieldRef<List<Gene>, int>? listVersionRef;

    private static int epoch = 1;
    private static bool initialized;

    public static void EnsureInitialized()
    {
        if (initialized)
        {
            return;
        }
        xenoRef ??= ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.xenogenes not found.");
        endoRef ??= ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.endogenes not found.");
        listVersionRef ??= ReflectionUtil.TryListVersionRef<Gene>()
            ?? throw new InvalidOperationException("List<Gene>._version not found.");

        initialized = true;
        GameLifecycleHooks.OnSessionReset += () => Interlocked.Increment(ref epoch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static GenePlan Get(Pawn_GeneTracker tracker)
    {
        EnsureInitialized();

        List<Gene> xeno = xenoRef!(tracker);
        List<Gene> endo = endoRef!(tracker);
        int xv = listVersionRef!(xeno);
        int xc = xeno.Count;
        int ev = listVersionRef!(endo);
        int ec = endo.Count;
        int ep = Volatile.Read(ref epoch);

        Holder holder = Cache.GetOrCreateValue(tracker);
        GenePlan? plan = Volatile.Read(ref holder.Current);
        if (plan != null
            && ReferenceEquals(plan.XenoList, xeno) && ReferenceEquals(plan.EndoList, endo)
            && plan.XenoVer == xv && plan.XenoCount == xc
            && plan.EndoVer == ev && plan.EndoCount == ec
            && plan.Epoch == ep)
        {
            return plan;
        }

        return Rebuild(holder, tracker, xeno, endo, xv, xc, ev, ec, ep);
    }

    private static GenePlan Rebuild(
        Holder holder,
        Pawn_GeneTracker tracker,
        List<Gene> xeno,
        List<Gene> endo,
        int xv,
        int xc,
        int ev,
        int ec,
        int ep)
    {
        List<Gene> all = tracker.GenesListForReading;
        List<Gene>? offsets = null;
        List<Gene>? factors = null;
        List<Gene>? capMods = null;

        for (int i = 0; i < all.Count; i++)
        {
            Gene g = all[i];
            GeneDef? def = g?.def;
            if (def == null)
            {
                continue;
            }
            bool hasCond = def.conditionalStatAffecters != null && def.conditionalStatAffecters.Count > 0;
            if (hasCond || (def.statOffsets != null && def.statOffsets.Count > 0))
            {
                (offsets ??= new List<Gene>(4)).Add(g!);
            }
            if (hasCond || (def.statFactors != null && def.statFactors.Count > 0))
            {
                (factors ??= new List<Gene>(4)).Add(g!);
            }
            if (def.capMods != null && def.capMods.Count > 0)
            {
                (capMods ??= new List<Gene>(4)).Add(g!);
            }
        }

        var built = new GenePlan
        {
            XenoList = xeno,
            EndoList = endo,
            XenoVer = xv,
            XenoCount = xc,
            EndoVer = ev,
            EndoCount = ec,
            Epoch = ep,
            StatOffsetGenes = offsets != null ? offsets.ToArray() : Array.Empty<Gene>(),
            StatFactorGenes = factors != null ? factors.ToArray() : Array.Empty<Gene>(),
            CapModGenes = capMods != null ? capMods.ToArray() : Array.Empty<Gene>()
        };
        Volatile.Write(ref holder.Current, built);
        return built;
    }
}
