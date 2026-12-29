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

internal static class MemoryThoughtIndexOpt
{
    private readonly struct DefEntry
    {
        public readonly Thought_Memory First;
        public readonly int Count;

        public DefEntry(Thought_Memory first, int count)
        {
            First = first;
            Count = count;
        }
    }

    private sealed class Snapshot
    {
        public List<Thought_Memory>? SourceList;
        public int Version;
        public int Count;
        public ulong Bloom0;
        public ulong Bloom1;
        public Dictionary<ThoughtDef, DefEntry> ByDef = null!;
    }

    private sealed class Holder
    {
        public Snapshot? Current;
    }

    private static readonly ConditionalWeakTable<MemoryThoughtHandler, Holder> Cache = new();
    private static AccessTools.FieldRef<MemoryThoughtHandler, List<Thought_Memory>>? memoriesRef;
    private static AccessTools.FieldRef<List<Thought_Memory>, int>? listVersionRef;

    public static void Install(Harmony harmony)
    {
        memoriesRef = ReflectionUtil.TryFieldRef<MemoryThoughtHandler, List<Thought_Memory>>("memories")
            ?? throw new InvalidOperationException("MemoryThoughtHandler.memories not found.");
        listVersionRef = ReflectionUtil.TryListVersionRef<Thought_Memory>()
            ?? throw new InvalidOperationException("List<Thought_Memory>._version not found.");

        MethodInfo getFirst = AccessTools.DeclaredMethod(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.GetFirstMemoryOfDef), new[] { typeof(ThoughtDef) })
            ?? throw new InvalidOperationException("MemoryThoughtHandler.GetFirstMemoryOfDef not found.");
        MethodInfo numMemories = AccessTools.DeclaredMethod(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.NumMemoriesOfDef), new[] { typeof(ThoughtDef) })
            ?? throw new InvalidOperationException("MemoryThoughtHandler.NumMemoriesOfDef not found.");

        harmony.Patch(getFirst, prefix: new HarmonyMethod(typeof(MemoryThoughtIndexOpt), nameof(GetFirstPrefix)));
        harmony.Patch(numMemories, prefix: new HarmonyMethod(typeof(MemoryThoughtIndexOpt), nameof(NumMemoriesPrefix)));

        CompatManager.RegisterGuard(FeatureId.MemoryThoughtIndex, getFirst, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.MemoryThoughtIndex, numMemories, GuardMode.StepAsideOnConflict);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BloomContains(Snapshot snap, ushort index)
    {
        int bit = index & 127;
        return bit < 64
            ? (snap.Bloom0 & (1UL << bit)) != 0
            : (snap.Bloom1 & (1UL << (bit - 64))) != 0;
    }

    private static Snapshot GetOrBuildSnapshot(MemoryThoughtHandler handler, List<Thought_Memory> memories, int count)
    {
        Holder holder = Cache.GetOrCreateValue(handler);
        int ver = listVersionRef!(memories);
        Snapshot? snap = Volatile.Read(ref holder.Current);
        if (snap != null && ReferenceEquals(snap.SourceList, memories) && snap.Version == ver && snap.Count == count)
        {
            return snap;
        }

        ulong b0 = 0;
        ulong b1 = 0;
        var dict = new Dictionary<ThoughtDef, DefEntry>(count);

        for (int i = 0; i < count; i++)
        {
            Thought_Memory m = memories[i];
            ThoughtDef? def = m?.def;
            if (def == null)
            {
                continue;
            }
            int bit = def.index & 127;
            if (bit < 64)
            {
                b0 |= 1UL << bit;
            }
            else
            {
                b1 |= 1UL << (bit - 64);
            }

            if (dict.TryGetValue(def, out DefEntry existing))
            {
                dict[def] = new DefEntry(existing.First, existing.Count + 1);
            }
            else
            {
                dict.Add(def, new DefEntry(m!, 1));
            }
        }

        var built = new Snapshot
        {
            SourceList = memories,
            Version = ver,
            Count = count,
            Bloom0 = b0,
            Bloom1 = b1,
            ByDef = dict
        };
        Volatile.Write(ref holder.Current, built);
        return built;
    }

    private static bool GetFirstPrefix(MemoryThoughtHandler __instance, ThoughtDef def, ref Thought_Memory? __result)
    {
        if (!CompatManager.IsActive(FeatureId.MemoryThoughtIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                __result = null;
                return false;
            }

            List<Thought_Memory> memories = memoriesRef!(__instance);
            int count = memories.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.MemoryThoughtIndex);
                __result = null;
                return false;
            }
            if (count <= 2)
            {
                for (int i = 0; i < count; i++)
                {
                    if (memories[i].def == def)
                    {
                        CompatManager.RecordHit(FeatureId.MemoryThoughtIndex);
                        __result = memories[i];
                        return false;
                    }
                }
                CompatManager.RecordHit(FeatureId.MemoryThoughtIndex);
                __result = null;
                return false;
            }

            Snapshot snap = GetOrBuildSnapshot(__instance, memories, count);
            if (!BloomContains(snap, def.index) || !snap.ByDef.TryGetValue(def, out DefEntry entry))
            {
                CompatManager.RecordSkip(FeatureId.MemoryThoughtIndex);
                __result = null;
                return false;
            }

            CompatManager.RecordHit(FeatureId.MemoryThoughtIndex);
            __result = entry.First;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.MemoryThoughtIndex, ex);
            return true;
        }
    }

    private static bool NumMemoriesPrefix(MemoryThoughtHandler __instance, ThoughtDef def, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.MemoryThoughtIndex))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                __result = 0;
                return false;
            }

            List<Thought_Memory> memories = memoriesRef!(__instance);
            int count = memories.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.MemoryThoughtIndex);
                __result = 0;
                return false;
            }
            if (count <= 2)
            {
                int found = 0;
                for (int i = 0; i < count; i++)
                {
                    if (memories[i].def == def)
                    {
                        found++;
                    }
                }
                CompatManager.RecordHit(FeatureId.MemoryThoughtIndex);
                __result = found;
                return false;
            }

            Snapshot snap = GetOrBuildSnapshot(__instance, memories, count);
            if (!BloomContains(snap, def.index) || !snap.ByDef.TryGetValue(def, out DefEntry entry))
            {
                CompatManager.RecordSkip(FeatureId.MemoryThoughtIndex);
                __result = 0;
                return false;
            }

            CompatManager.RecordHit(FeatureId.MemoryThoughtIndex);
            __result = entry.Count;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.MemoryThoughtIndex, ex);
            return true;
        }
    }
}
