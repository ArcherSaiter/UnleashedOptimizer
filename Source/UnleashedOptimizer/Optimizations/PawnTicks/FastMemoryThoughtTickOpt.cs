using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class FastMemoryThoughtTickOpt
{
    private const byte FlagCustomInterval = 1 << 0;
    private const byte FlagCustomShouldDiscard = 1 << 1;
    private const byte FlagCustomDuration = 1 << 2;

    private static AccessTools.FieldRef<MemoryThoughtHandler, List<Thought_Memory>>? memoriesRef;
    private static readonly ConcurrentDictionary<Type, byte> TypeFlags = new();

    public static void Install(Harmony harmony)
    {
        memoriesRef = ReflectionUtil.TryFieldRef<MemoryThoughtHandler, List<Thought_Memory>>("memories")
            ?? throw new InvalidOperationException("MemoryThoughtHandler.memories not found.");

        MethodInfo interval = AccessTools.DeclaredMethod(
            typeof(MemoryThoughtHandler),
            nameof(MemoryThoughtHandler.MemoryThoughtInterval))
            ?? throw new InvalidOperationException("MemoryThoughtHandler.MemoryThoughtInterval not found.");

        harmony.Patch(interval, prefix: new HarmonyMethod(typeof(FastMemoryThoughtTickOpt), nameof(IntervalPrefix)));

        CompatManager.RegisterGuard(FeatureId.FastMemoryThoughtTick, interval, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(
            FeatureId.FastMemoryThoughtTick,
            AccessTools.DeclaredMethod(typeof(Thought_Memory), nameof(Thought_Memory.ThoughtInterval)),
            GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(
            FeatureId.FastMemoryThoughtTick,
            AccessTools.PropertyGetter(typeof(Thought_Memory), nameof(Thought_Memory.ShouldDiscard)),
            GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(
            FeatureId.FastMemoryThoughtTick,
            AccessTools.DeclaredMethod(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.RemoveMemory), new[] { typeof(Thought_Memory) }),
            GuardMode.StepAsideOnAnyForeignPatch);
    }

    private static byte GetTypeFlags(Type t)
    {
        if (TypeFlags.TryGetValue(t, out byte flags))
        {
            return flags;
        }

        byte computed = 0;
        if (ReflectionUtil.IsMethodOverridden(t, typeof(Thought_Memory), nameof(Thought_Memory.ThoughtInterval), Type.EmptyTypes))
        {
            computed |= FlagCustomInterval;
        }
        MethodInfo? sd = AccessTools.PropertyGetter(t, nameof(Thought_Memory.ShouldDiscard));
        if (sd != null && sd.DeclaringType != typeof(Thought_Memory))
        {
            computed |= FlagCustomShouldDiscard;
        }
        MethodInfo? dur = AccessTools.PropertyGetter(t, nameof(Thought_Memory.DurationTicks));
        if (dur != null && dur.DeclaringType != typeof(Thought_Memory))
        {
            computed |= FlagCustomDuration;
        }

        TypeFlags[t] = computed;
        return computed;
    }

    private static bool IntervalPrefix(MemoryThoughtHandler __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMemoryThoughtTick))
        {
            return true;
        }

        try
        {
            List<Thought_Memory> memories = memoriesRef!(__instance);
            int initialCount = memories.Count;
            if (initialCount == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastMemoryThoughtTick);
                return false;
            }

            bool anyExpired = false;
            for (int i = 0; i < memories.Count; i++)
            {
                Thought_Memory m = memories[i];
                byte flags = GetTypeFlags(m.GetType());

                if (flags == 0)
                {
                    m.age += 150;
                    if (!m.permanent)
                    {
                        int dur = m.durationTicksOverride < 0 ? m.def.DurationTicks : m.durationTicksOverride;
                        if (m.age > dur)
                        {
                            anyExpired = true;
                        }
                    }
                }
                else
                {
                    if ((flags & FlagCustomInterval) != 0)
                    {
                        m.ThoughtInterval();
                    }
                    else
                    {
                        m.age += 150;
                    }

                    if (m.ShouldDiscard)
                    {
                        anyExpired = true;
                    }
                }
            }

            if (!anyExpired && memories.Count == initialCount)
            {
                CompatManager.RecordSkip(FeatureId.FastMemoryThoughtTick);
                return false;
            }

            for (int i = memories.Count - 1; i >= 0; i--)
            {
                Thought_Memory m = memories[i];
                if (m.ShouldDiscard)
                {
                    memories.RemoveAt(i);
                    if (m.def.nextThought != null)
                    {
                        __instance.TryGainMemory(m.def.nextThought);
                    }
                }
            }

            CompatManager.RecordHit(FeatureId.FastMemoryThoughtTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastMemoryThoughtTick, ex);
            return true;
        }
    }
}
