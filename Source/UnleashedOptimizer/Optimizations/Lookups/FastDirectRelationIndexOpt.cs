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

internal static class FastDirectRelationIndexOpt
{
    private readonly struct PairKey : IEquatable<PairKey>
    {
        public readonly PawnRelationDef Def;
        public readonly Pawn Other;

        public PairKey(PawnRelationDef def, Pawn other)
        {
            Def = def;
            Other = other;
        }

        public bool Equals(PairKey other) => ReferenceEquals(Def, other.Def) && ReferenceEquals(Other, other.Other);

        public override bool Equals(object? obj) => obj is PairKey pk && Equals(pk);

        public override int GetHashCode()
        {
            unchecked
            {
                return (RuntimeHelpers.GetHashCode(Def) * 397) ^ RuntimeHelpers.GetHashCode(Other);
            }
        }
    }

    private sealed class DirectRelSnapshot
    {
        public List<DirectPawnRelation>? SourceList;
        public int Ver;
        public int Count;
        public Dictionary<PawnRelationDef, DirectPawnRelation[]> ByDef = null!;
        public Dictionary<PairKey, DirectPawnRelation>? ByPair;
    }

    private sealed class Holder
    {
        public DirectRelSnapshot? Current;
    }

    private static readonly ConditionalWeakTable<Pawn_RelationsTracker, Holder> Caches = new();

    private static AccessTools.FieldRef<Pawn_RelationsTracker, List<DirectPawnRelation>>? directRelationsRef;
    private static AccessTools.FieldRef<List<DirectPawnRelation>, int>? listVerRef;

    public static void Install(Harmony harmony)
    {
        directRelationsRef = ReflectionUtil.TryFieldRef<Pawn_RelationsTracker, List<DirectPawnRelation>>("directRelations")
            ?? throw new InvalidOperationException("Pawn_RelationsTracker.directRelations not found.");
        listVerRef = ReflectionUtil.TryListVersionRef<DirectPawnRelation>()
            ?? throw new InvalidOperationException("List<DirectPawnRelation>._version not found.");

        string baseId = FeatureRegistry.Get(FeatureId.FastDirectRelationIndex).SubId;

        PatchSub(
            baseId + ".exists",
            AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.DirectRelationExists), new[] { typeof(PawnRelationDef), typeof(Pawn) }),
            nameof(DirectRelationExistsPrefix));

        PatchSub(
            baseId + ".get",
            AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.GetDirectRelation), new[] { typeof(PawnRelationDef), typeof(Pawn) }),
            nameof(GetDirectRelationPrefix));

        PatchSub(
            baseId + ".first",
            AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.GetFirstDirectRelationPawn), new[] { typeof(PawnRelationDef), typeof(Predicate<Pawn>) }),
            nameof(GetFirstDirectRelationPawnPrefix));

        PatchSub(
            baseId + ".count",
            AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.GetDirectRelationsCount), new[] { typeof(PawnRelationDef), typeof(Predicate<Pawn>) }),
            nameof(GetDirectRelationsCountPrefix));
    }

    private static void PatchSub(string subId, MethodInfo? target, string prefixName)
    {
        if (target == null)
        {
            return;
        }
        var sub = new Harmony(subId);
        sub.Patch(target, prefix: new HarmonyMethod(typeof(FastDirectRelationIndexOpt), prefixName));
        CompatManager.RegisterGuard(FeatureId.FastDirectRelationIndex, target, GuardMode.StepAsideOnConflict, subHarmony: sub);
    }

    private static DirectRelSnapshot GetOrBuild(Pawn_RelationsTracker tracker, List<DirectPawnRelation> list, int ver, int count)
    {
        Holder holder = Caches.GetOrCreateValue(tracker);
        DirectRelSnapshot? existing = Volatile.Read(ref holder.Current);
        if (existing != null && ReferenceEquals(existing.SourceList, list) && existing.Ver == ver && existing.Count == count)
        {
            return existing;
        }

        var buckets = new Dictionary<PawnRelationDef, List<DirectPawnRelation>>(8);
        for (int i = 0; i < count; i++)
        {
            DirectPawnRelation rel = list[i];
            if (rel.def == null)
            {
                continue;
            }
            if (!buckets.TryGetValue(rel.def, out List<DirectPawnRelation>? b))
            {
                b = new List<DirectPawnRelation>(2);
                buckets.Add(rel.def, b);
            }
            b.Add(rel);
        }

        var byDef = new Dictionary<PawnRelationDef, DirectPawnRelation[]>(buckets.Count);
        bool buildPairMap = false;
        foreach (KeyValuePair<PawnRelationDef, List<DirectPawnRelation>> kv in buckets)
        {
            DirectPawnRelation[] arr = kv.Value.ToArray();
            byDef.Add(kv.Key, arr);
            if (arr.Length > 8)
            {
                buildPairMap = true;
            }
        }

        Dictionary<PairKey, DirectPawnRelation>? byPair = null;
        if (buildPairMap)
        {
            byPair = new Dictionary<PairKey, DirectPawnRelation>(count);
            for (int i = 0; i < count; i++)
            {
                DirectPawnRelation rel = list[i];
                if (rel.def != null && rel.otherPawn != null)
                {
                    var key = new PairKey(rel.def, rel.otherPawn);
                    if (!byPair.ContainsKey(key))
                    {
                        byPair.Add(key, rel);
                    }
                }
            }
        }

        var rebuilt = new DirectRelSnapshot
        {
            SourceList = list,
            Ver = ver,
            Count = count,
            ByDef = byDef,
            ByPair = byPair
        };

        Volatile.Write(ref holder.Current, rebuilt);
        return rebuilt;
    }

    private static bool DirectRelationExistsPrefix(
        Pawn_RelationsTracker __instance,
        PawnRelationDef? def,
        Pawn? otherPawn,
        ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastDirectRelationIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                return true;
            }
            if (def.implied)
            {
                Log.Warning(def + " is not a direct relation.");
                __result = false;
                return false;
            }

            List<DirectPawnRelation> list = directRelationsRef!(__instance);
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = false;
                return false;
            }

            if (count <= 6)
            {
                for (int i = 0; i < count; i++)
                {
                    DirectPawnRelation r = list[i];
                    if (r.def == def && r.otherPawn == otherPawn)
                    {
                        CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                        __result = true;
                        return false;
                    }
                }
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = false;
                return false;
            }

            int ver = listVerRef!(list);
            DirectRelSnapshot snap = GetOrBuild(__instance, list, ver, count);
            if (!snap.ByDef.TryGetValue(def, out DirectPawnRelation[]? arr))
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = false;
                return false;
            }

            if (snap.ByPair != null && otherPawn != null)
            {
                __result = snap.ByPair.ContainsKey(new PairKey(def, otherPawn));
                CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                return false;
            }

            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i].otherPawn == otherPawn)
                {
                    CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastDirectRelationIndex, ex);
            return true;
        }
    }

    private static bool GetDirectRelationPrefix(
        Pawn_RelationsTracker __instance,
        PawnRelationDef? def,
        Pawn? otherPawn,
        ref DirectPawnRelation? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastDirectRelationIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                return true;
            }
            if (def.implied)
            {
                Log.Warning(def + " is not a direct relation.");
                __result = null;
                return false;
            }

            List<DirectPawnRelation> list = directRelationsRef!(__instance);
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = null;
                return false;
            }

            if (count <= 6)
            {
                for (int i = 0; i < count; i++)
                {
                    DirectPawnRelation r = list[i];
                    if (r.def == def && r.otherPawn == otherPawn)
                    {
                        CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                        __result = r;
                        return false;
                    }
                }
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = null;
                return false;
            }

            int ver = listVerRef!(list);
            DirectRelSnapshot snap = GetOrBuild(__instance, list, ver, count);
            if (!snap.ByDef.TryGetValue(def, out DirectPawnRelation[]? arr))
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = null;
                return false;
            }

            if (snap.ByPair != null && otherPawn != null)
            {
                __result = snap.ByPair.TryGetValue(new PairKey(def, otherPawn), out DirectPawnRelation? found) ? found : null;
                CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                return false;
            }

            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i].otherPawn == otherPawn)
                {
                    CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                    __result = arr[i];
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
            __result = null;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastDirectRelationIndex, ex);
            return true;
        }
    }

    private static bool GetFirstDirectRelationPawnPrefix(
        Pawn_RelationsTracker __instance,
        PawnRelationDef? def,
        Predicate<Pawn>? predicate,
        ref Pawn? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastDirectRelationIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                return true;
            }
            if (def.implied)
            {
                Log.Warning(def + " is not a direct relation.");
                __result = null;
                return false;
            }

            List<DirectPawnRelation> list = directRelationsRef!(__instance);
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = null;
                return false;
            }

            if (count <= 6)
            {
                for (int i = 0; i < count; i++)
                {
                    DirectPawnRelation r = list[i];
                    if (r.def == def && (predicate == null || predicate(r.otherPawn)))
                    {
                        CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                        __result = r.otherPawn;
                        return false;
                    }
                }
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = null;
                return false;
            }

            int ver = listVerRef!(list);
            DirectRelSnapshot snap = GetOrBuild(__instance, list, ver, count);
            if (!snap.ByDef.TryGetValue(def, out DirectPawnRelation[]? arr))
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = null;
                return false;
            }

            for (int i = 0; i < arr.Length; i++)
            {
                Pawn other = arr[i].otherPawn;
                if (predicate == null || predicate(other))
                {
                    CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                    __result = other;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
            __result = null;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastDirectRelationIndex, ex);
            return true;
        }
    }

    private static bool GetDirectRelationsCountPrefix(
        Pawn_RelationsTracker __instance,
        PawnRelationDef? def,
        Predicate<Pawn>? predicate,
        ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastDirectRelationIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                return true;
            }
            if (def.implied)
            {
                Log.Warning(def + " is not a direct relation.");
                __result = 0;
                return false;
            }

            List<DirectPawnRelation> list = directRelationsRef!(__instance);
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = 0;
                return false;
            }

            if (count <= 6)
            {
                int found = 0;
                for (int i = 0; i < count; i++)
                {
                    DirectPawnRelation r = list[i];
                    if (r.def == def && (predicate == null || predicate(r.otherPawn)))
                    {
                        found++;
                    }
                }
                CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                __result = found;
                return false;
            }

            int ver = listVerRef!(list);
            DirectRelSnapshot snap = GetOrBuild(__instance, list, ver, count);
            if (!snap.ByDef.TryGetValue(def, out DirectPawnRelation[]? arr))
            {
                CompatManager.RecordSkip(FeatureId.FastDirectRelationIndex);
                __result = 0;
                return false;
            }

            if (predicate == null)
            {
                CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
                __result = arr.Length;
                return false;
            }

            int match = 0;
            for (int i = 0; i < arr.Length; i++)
            {
                if (predicate(arr[i].otherPawn))
                {
                    match++;
                }
            }

            CompatManager.RecordHit(FeatureId.FastDirectRelationIndex);
            __result = match;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastDirectRelationIndex, ex);
            return true;
        }
    }
}
