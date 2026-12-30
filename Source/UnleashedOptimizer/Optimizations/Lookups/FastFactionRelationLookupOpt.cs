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

internal static class FastFactionRelationLookupOpt
{
    private const int MaxFlatLoadId = 511;

    private sealed class RelationIndex
    {
        public List<FactionRelation>? SourceList;
        public int ListVer;
        public int ListCount;
        public FactionRelation?[] ByLoadId = Array.Empty<FactionRelation?>();
        public Dictionary<Faction, FactionRelation>? Overflow;
    }

    private sealed class Holder
    {
        public RelationIndex? Current;
    }

    private static readonly ConditionalWeakTable<Faction, Holder> Caches = new();

    private static AccessTools.FieldRef<Faction, List<FactionRelation>>? relationsRef;
    private static AccessTools.FieldRef<List<FactionRelation>, int>? listVerRef;

    public static void Install(Harmony harmony)
    {
        relationsRef = ReflectionUtil.TryFieldRef<Faction, List<FactionRelation>>("relations")
            ?? throw new InvalidOperationException("Faction.relations not found.");
        listVerRef = ReflectionUtil.TryListVersionRef<FactionRelation>()
            ?? throw new InvalidOperationException("List<FactionRelation>._version not found.");

        MethodInfo target = AccessTools.DeclaredMethod(
            typeof(Faction),
            nameof(Faction.RelationWith),
            new[] { typeof(Faction), typeof(bool) })
            ?? throw new InvalidOperationException("Faction.RelationWith not found.");

        harmony.Patch(target, prefix: new HarmonyMethod(typeof(FastFactionRelationLookupOpt), nameof(RelationWithPrefix)) { priority = Priority.Low });
        CompatManager.RegisterGuard(FeatureId.FastFactionRelationLookup, target, GuardMode.StepAsideOnTranspilerOrLowerPrefix);
    }

    private static RelationIndex GetOrBuild(Faction faction, List<FactionRelation> list, int ver, int count)
    {
        Holder holder = Caches.GetOrCreateValue(faction);
        RelationIndex? existing = Volatile.Read(ref holder.Current);
        if (existing != null && ReferenceEquals(existing.SourceList, list) && existing.ListVer == ver && existing.ListCount == count)
        {
            return existing;
        }

        int maxSmallId = -1;
        for (int i = 0; i < count; i++)
        {
            Faction? other = list[i].other;
            if (other != null && other.loadID >= 0 && other.loadID <= MaxFlatLoadId && other.loadID > maxSmallId)
            {
                maxSmallId = other.loadID;
            }
        }

        FactionRelation?[] byLoadId = maxSmallId >= 0 ? new FactionRelation?[maxSmallId + 1] : Array.Empty<FactionRelation?>();
        Dictionary<Faction, FactionRelation>? overflow = null;

        for (int i = 0; i < count; i++)
        {
            FactionRelation rel = list[i];
            Faction? other = rel.other;
            if (other == null)
            {
                continue;
            }

            int lid = other.loadID;
            if ((uint)lid < (uint)byLoadId.Length)
            {
                if (byLoadId[lid] == null)
                {
                    byLoadId[lid] = rel;
                }
            }
            else
            {
                overflow ??= new Dictionary<Faction, FactionRelation>(4);
                if (!overflow.ContainsKey(other))
                {
                    overflow.Add(other, rel);
                }
            }
        }

        var rebuilt = new RelationIndex
        {
            SourceList = list,
            ListVer = ver,
            ListCount = count,
            ByLoadId = byLoadId,
            Overflow = overflow
        };

        Volatile.Write(ref holder.Current, rebuilt);
        return rebuilt;
    }

    private static bool RelationWithPrefix(Faction __instance, Faction? other, bool allowNull, ref FactionRelation? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastFactionRelationLookup))
        {
            return true;
        }

        try
        {
            if (other == __instance)
            {
                Log.Error("Tried to get relation between faction " + __instance + " and itself.");
                __result = new FactionRelation();
                return false;
            }

            List<FactionRelation> list = relationsRef!(__instance);
            int count = list.Count;

            if (count <= 4)
            {
                for (int i = 0; i < count; i++)
                {
                    FactionRelation rel = list[i];
                    if (rel.other == other)
                    {
                        CompatManager.RecordHit(FeatureId.FastFactionRelationLookup);
                        __result = rel;
                        return false;
                    }
                }
            }
            else
            {
                int ver = listVerRef!(list);
                RelationIndex idx = GetOrBuild(__instance, list, ver, count);

                if (other != null)
                {
                    int lid = other.loadID;
                    FactionRelation?[] arr = idx.ByLoadId;
                    if ((uint)lid < (uint)arr.Length)
                    {
                        FactionRelation? found = arr[lid];
                        if (found != null && found.other == other)
                        {
                            CompatManager.RecordHit(FeatureId.FastFactionRelationLookup);
                            __result = found;
                            return false;
                        }
                    }
                    else if (idx.Overflow != null && idx.Overflow.TryGetValue(other, out FactionRelation? found))
                    {
                        CompatManager.RecordHit(FeatureId.FastFactionRelationLookup);
                        __result = found;
                        return false;
                    }
                }
            }

            if (!allowNull)
            {
                Log.Error("Faction " + __instance.Name + " has null relation with " + other?.ToString() + ". Returning dummy relation.");
                __result = new FactionRelation();
                return false;
            }

            CompatManager.RecordSkip(FeatureId.FastFactionRelationLookup);
            __result = null;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastFactionRelationLookup, ex);
            return true;
        }
    }
}
