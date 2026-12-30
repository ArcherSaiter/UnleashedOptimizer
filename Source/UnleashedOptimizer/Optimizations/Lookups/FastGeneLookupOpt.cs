using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal static class FastGeneLookupOpt
{
    private sealed class Snapshot
    {
        public List<Gene> GenesListRef = null!;
        public int XenoVer;
        public int EndoVer;
        public int TotalCount;
        public int Epoch;
        public int AgeYears;
        public bool IsMutant;
        public bool IsGhoul;
        public ulong BloomLo;
        public ulong BloomHi;
        public HashSet<GeneDef> ActiveDefs = null!;
        public Dictionary<GeneDef, Gene> FirstByDef = null!;
    }

    private sealed class Holder
    {
        public Snapshot? Current;
    }

    private static readonly ConditionalWeakTable<Pawn_GeneTracker, Holder> Cache = new();
    private static int geneOverrideEpoch = 1;

    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenogenesRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endogenesRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>?>? cachedGenesRef;
    private static AccessTools.FieldRef<List<Gene>, int>? listVerRef;

    public static void Install(Harmony harmony)
    {
        xenogenesRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.xenogenes not found.");
        endogenesRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.endogenes not found.");
        cachedGenesRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>?>("cachedGenes")
            ?? throw new InvalidOperationException("Pawn_GeneTracker.cachedGenes not found.");
        listVerRef = ReflectionUtil.TryListVersionRef<Gene>()
            ?? throw new InvalidOperationException("List<Gene>._version not found.");

        string baseId = FeatureRegistry.Get(FeatureId.FastGeneLookup).SubId;

        MethodInfo? mHasActive = AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.HasActiveGene), new[] { typeof(GeneDef) });
        if (mHasActive != null)
        {
            var hHas = new Harmony(baseId + ".hasactivegene");
            hHas.Patch(mHasActive, prefix: new HarmonyMethod(typeof(FastGeneLookupOpt), nameof(HasActiveGenePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastGeneLookup, mHasActive, GuardMode.StepAsideOnConflict, subHarmony: hHas);
        }

        MethodInfo? mGetGene = AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GetGene), new[] { typeof(GeneDef) });
        if (mGetGene != null)
        {
            var hGet = new Harmony(baseId + ".getgene");
            hGet.Patch(mGetGene, prefix: new HarmonyMethod(typeof(FastGeneLookupOpt), nameof(GetGenePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastGeneLookup, mGetGene, GuardMode.StepAsideOnConflict, subHarmony: hGet);
        }

        MethodInfo? bumpPostfix = new HarmonyMethod(typeof(FastGeneLookupOpt), nameof(BumpOverrideEpoch)).method;
        PatchEpochPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), "CheckForOverrides"));
        PatchEpochPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), "Notify_GenesChanged", new[] { typeof(GeneDef) }));
        PatchEpochPostfix(harmony, AccessTools.DeclaredMethod(typeof(Gene), nameof(Gene.OverrideBy), new[] { typeof(Gene) }));

        GameLifecycleHooks.OnSessionReset += () => Interlocked.Increment(ref geneOverrideEpoch);
        _ = bumpPostfix;
    }

    private static void PatchEpochPostfix(Harmony harmony, MethodInfo? target)
    {
        if (target != null)
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(FastGeneLookupOpt), nameof(BumpOverrideEpoch)));
        }
    }

    private static void BumpOverrideEpoch()
    {
        Interlocked.Increment(ref geneOverrideEpoch);
    }

    private static Snapshot GetOrBuildSnapshot(Pawn_GeneTracker tracker, List<Gene> list)
    {
        List<Gene> xeno = xenogenesRef!(tracker);
        List<Gene> endo = endogenesRef!(tracker);
        int xenoVer = listVerRef!(xeno);
        int endoVer = listVerRef!(endo);
        int totalCount = list.Count;
        int epoch = Volatile.Read(ref geneOverrideEpoch);
        Pawn? pawn = tracker.pawn;
        int ageYears = pawn?.ageTracker?.AgeBiologicalYears ?? 0;
        bool isMutant = pawn != null && pawn.IsMutant;
        bool isGhoul = pawn != null && pawn.IsGhoul;

        Holder holder = Cache.GetOrCreateValue(tracker);
        Snapshot? snap = Volatile.Read(ref holder.Current);
        if (snap != null
            && ReferenceEquals(snap.GenesListRef, list)
            && snap.XenoVer == xenoVer
            && snap.EndoVer == endoVer
            && snap.TotalCount == totalCount
            && snap.Epoch == epoch
            && snap.AgeYears == ageYears
            && snap.IsMutant == isMutant
            && snap.IsGhoul == isGhoul)
        {
            return snap;
        }

        ulong lo = 0;
        ulong hi = 0;
        var active = new HashSet<GeneDef>();
        var first = new Dictionary<GeneDef, Gene>(totalCount);

        for (int i = 0; i < totalCount; i++)
        {
            Gene g = list[i];
            GeneDef? def = g.def;
            if (def == null)
            {
                continue;
            }

            int bit = def.shortHash & 127;
            if (bit < 64)
            {
                lo |= 1UL << bit;
            }
            else
            {
                hi |= 1UL << (bit - 64);
            }

            if (g.Active)
            {
                active.Add(def);
            }

            if (!first.ContainsKey(def))
            {
                first.Add(def, g);
            }
        }

        var rebuilt = new Snapshot
        {
            GenesListRef = list,
            XenoVer = xenoVer,
            EndoVer = endoVer,
            TotalCount = totalCount,
            Epoch = epoch,
            AgeYears = ageYears,
            IsMutant = isMutant,
            IsGhoul = isGhoul,
            BloomLo = lo,
            BloomHi = hi,
            ActiveDefs = active,
            FirstByDef = first
        };

        Volatile.Write(ref holder.Current, rebuilt);
        return rebuilt;
    }

    private static bool MayContain(Snapshot snap, GeneDef def)
    {
        int bit = def.shortHash & 127;
        ulong mask = bit < 64 ? snap.BloomLo : snap.BloomHi;
        return (mask & (1UL << (bit & 63))) != 0;
    }

    private static bool HasActiveGenePrefix(Pawn_GeneTracker __instance, GeneDef? geneDef, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastGeneLookup))
        {
            return true;
        }

        try
        {
            if (geneDef == null)
            {
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = false;
                return false;
            }

            List<Gene> list = __instance.GenesListForReading;
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = false;
                return false;
            }

            if (count <= 6)
            {
                for (int i = 0; i < count; i++)
                {
                    Gene g = list[i];
                    if (g.def == geneDef && g.Active)
                    {
                        CompatManager.RecordHit(FeatureId.FastGeneLookup);
                        __result = true;
                        return false;
                    }
                }
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = false;
                return false;
            }

            Snapshot snap = GetOrBuildSnapshot(__instance, list);
            if (!MayContain(snap, geneDef))
            {
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = false;
                return false;
            }

            __result = snap.ActiveDefs.Contains(geneDef);
            CompatManager.RecordHit(FeatureId.FastGeneLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGeneLookup, ex);
            return true;
        }
    }

    private static bool GetGenePrefix(Pawn_GeneTracker __instance, GeneDef? geneDef, ref Gene? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastGeneLookup))
        {
            return true;
        }

        try
        {
            if (geneDef == null)
            {
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = null;
                return false;
            }

            List<Gene> list = __instance.GenesListForReading;
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = null;
                return false;
            }

            if (count <= 6)
            {
                for (int i = 0; i < count; i++)
                {
                    Gene g = list[i];
                    if (g.def == geneDef)
                    {
                        CompatManager.RecordHit(FeatureId.FastGeneLookup);
                        __result = g;
                        return false;
                    }
                }
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = null;
                return false;
            }

            Snapshot snap = GetOrBuildSnapshot(__instance, list);
            if (!MayContain(snap, geneDef))
            {
                CompatManager.RecordSkip(FeatureId.FastGeneLookup);
                __result = null;
                return false;
            }

            __result = snap.FirstByDef.TryGetValue(geneDef, out Gene? found) ? found : null;
            CompatManager.RecordHit(FeatureId.FastGeneLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastGeneLookup, ex);
            return true;
        }
    }
}
