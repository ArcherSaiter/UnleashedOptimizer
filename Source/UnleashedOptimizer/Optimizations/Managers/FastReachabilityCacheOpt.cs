using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class FastReachabilityCacheOpt
{
    private readonly struct EntryKey : IEquatable<EntryKey>
    {
        public readonly int FirstID;
        public readonly int SecondID;
        public readonly TraverseParms Parms;

        public EntryKey(int a, int b, TraverseParms parms)
        {
            if (a < b)
            {
                FirstID = a;
                SecondID = b;
            }
            else
            {
                FirstID = b;
                SecondID = a;
            }
            Parms = parms;
        }

        public bool Equals(EntryKey other)
        {
            return FirstID == other.FirstID && SecondID == other.SecondID && Parms == other.Parms;
        }

        public override int GetHashCode()
        {
            return Gen.HashCombineStruct(Gen.HashCombineInt(FirstID, SecondID), Parms);
        }
    }

    private sealed class PartitionedState
    {
        public readonly ConcurrentDictionary<Pawn, ConcurrentDictionary<EntryKey, bool>> ByPawn = new();
        public readonly ConcurrentDictionary<EntryKey, bool> NullPawn = new();
    }

    private static ConditionalWeakTable<ReachabilityCache, PartitionedState> Caches = new();

    public static void Install(Harmony harmony)
    {
        MethodInfo cachedFor = AccessTools.DeclaredMethod(
            typeof(ReachabilityCache),
            nameof(ReachabilityCache.CachedResultFor),
            new[] { typeof(District), typeof(District), typeof(TraverseParms) })
            ?? throw new InvalidOperationException("ReachabilityCache.CachedResultFor not found.");
        MethodInfo addResult = AccessTools.DeclaredMethod(
            typeof(ReachabilityCache),
            nameof(ReachabilityCache.AddCachedResult),
            new[] { typeof(District), typeof(District), typeof(TraverseParms), typeof(bool) })
            ?? throw new InvalidOperationException("ReachabilityCache.AddCachedResult not found.");
        MethodInfo clear = AccessTools.DeclaredMethod(typeof(ReachabilityCache), nameof(ReachabilityCache.Clear))
            ?? throw new InvalidOperationException("ReachabilityCache.Clear not found.");
        MethodInfo clearFor = AccessTools.DeclaredMethod(typeof(ReachabilityCache), nameof(ReachabilityCache.ClearFor), new[] { typeof(Pawn) })
            ?? throw new InvalidOperationException("ReachabilityCache.ClearFor not found.");
        MethodInfo clearHostile = AccessTools.DeclaredMethod(typeof(ReachabilityCache), nameof(ReachabilityCache.ClearForHostile), new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("ReachabilityCache.ClearForHostile not found.");
        MethodInfo getCount = AccessTools.PropertyGetter(typeof(ReachabilityCache), nameof(ReachabilityCache.Count))
            ?? throw new InvalidOperationException("ReachabilityCache.get_Count not found.");

        harmony.Patch(cachedFor, prefix: new HarmonyMethod(typeof(FastReachabilityCacheOpt), nameof(CachedResultForPrefix)));
        harmony.Patch(addResult, prefix: new HarmonyMethod(typeof(FastReachabilityCacheOpt), nameof(AddCachedResultPrefix)));
        harmony.Patch(clear, prefix: new HarmonyMethod(typeof(FastReachabilityCacheOpt), nameof(ClearPrefix)));
        harmony.Patch(clearFor, prefix: new HarmonyMethod(typeof(FastReachabilityCacheOpt), nameof(ClearForPrefix)));
        harmony.Patch(clearHostile, prefix: new HarmonyMethod(typeof(FastReachabilityCacheOpt), nameof(ClearForHostilePrefix)));
        harmony.Patch(getCount, prefix: new HarmonyMethod(typeof(FastReachabilityCacheOpt), nameof(GetCountPrefix)));

        CompatManager.RegisterGuard(FeatureId.FastReachabilityCache, cachedFor, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.FastReachabilityCache, addResult, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.FastReachabilityCache, clear, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.FastReachabilityCache, clearFor, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.FastReachabilityCache, clearHostile, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.FastReachabilityCache, getCount, GuardMode.StepAsideOnConflict);

        GameLifecycleHooks.OnSessionReset += () => Caches = new ConditionalWeakTable<ReachabilityCache, PartitionedState>();
    }

    private static bool CachedResultForPrefix(
        ReachabilityCache __instance,
        District A,
        District B,
        TraverseParms traverseParams,
        ref BoolUnknown __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastReachabilityCache))
        {
            return true;
        }

        try
        {
            PartitionedState st = Caches.GetOrCreateValue(__instance);
            Pawn? p = traverseParams.pawn;
            ConcurrentDictionary<EntryKey, bool>? map = p == null
                ? st.NullPawn
                : (st.ByPawn.TryGetValue(p, out ConcurrentDictionary<EntryKey, bool>? pm) ? pm : null);

            if (map != null && map.TryGetValue(new EntryKey(A.ID, B.ID, traverseParams), out bool val))
            {
                CompatManager.RecordHit(FeatureId.FastReachabilityCache);
                __result = val ? BoolUnknown.True : BoolUnknown.False;
                return false;
            }

            __result = BoolUnknown.Unknown;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReachabilityCache, ex);
            return true;
        }
    }

    private static bool AddCachedResultPrefix(
        ReachabilityCache __instance,
        District A,
        District B,
        TraverseParms traverseParams,
        bool reachable)
    {
        if (!CompatManager.IsActive(FeatureId.FastReachabilityCache))
        {
            return true;
        }

        try
        {
            PartitionedState st = Caches.GetOrCreateValue(__instance);
            Pawn? p = traverseParams.pawn;
            ConcurrentDictionary<EntryKey, bool> map = p == null
                ? st.NullPawn
                : st.ByPawn.GetOrAdd(p, static _ => new ConcurrentDictionary<EntryKey, bool>());

            map.TryAdd(new EntryKey(A.ID, B.ID, traverseParams), reachable);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReachabilityCache, ex);
            return true;
        }
    }

    private static bool ClearPrefix(ReachabilityCache __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastReachabilityCache))
        {
            return true;
        }

        try
        {
            if (Caches.TryGetValue(__instance, out PartitionedState? st))
            {
                st.NullPawn.Clear();
                st.ByPawn.Clear();
                CompatManager.RecordSkip(FeatureId.FastReachabilityCache);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReachabilityCache, ex);
            return true;
        }
    }

    private static bool ClearForPrefix(ReachabilityCache __instance, Pawn? p)
    {
        if (!CompatManager.IsActive(FeatureId.FastReachabilityCache))
        {
            return true;
        }

        try
        {
            if (Caches.TryGetValue(__instance, out PartitionedState? st))
            {
                if (p == null)
                {
                    st.NullPawn.Clear();
                }
                else
                {
                    st.ByPawn.TryRemove(p, out _);
                }
                CompatManager.RecordSkip(FeatureId.FastReachabilityCache);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReachabilityCache, ex);
            return true;
        }
    }

    private static bool ClearForHostilePrefix(ReachabilityCache __instance, Thing hostileTo)
    {
        if (!CompatManager.IsActive(FeatureId.FastReachabilityCache))
        {
            return true;
        }

        try
        {
            if (Caches.TryGetValue(__instance, out PartitionedState? st))
            {
                foreach (KeyValuePair<Pawn, ConcurrentDictionary<EntryKey, bool>> kv in st.ByPawn)
                {
                    if (kv.Key.HostileTo(hostileTo))
                    {
                        st.ByPawn.TryRemove(kv.Key, out _);
                    }
                }
                CompatManager.RecordSkip(FeatureId.FastReachabilityCache);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReachabilityCache, ex);
            return true;
        }
    }

    private static bool GetCountPrefix(ReachabilityCache __instance, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastReachabilityCache))
        {
            return true;
        }

        try
        {
            if (!Caches.TryGetValue(__instance, out PartitionedState? st))
            {
                __result = 0;
                return false;
            }

            int total = st.NullPawn.Count;
            foreach (KeyValuePair<Pawn, ConcurrentDictionary<EntryKey, bool>> kv in st.ByPawn)
            {
                total += kv.Value.Count;
            }
            __result = total;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastReachabilityCache, ex);
            return true;
        }
    }
}
