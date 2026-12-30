using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using UnityEngine;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal static class PlanetLongLatCacheOpt
{
    private const int FastSlotCount = 8;
    private const int FastSlotMask = FastSlotCount - 1;

    private struct Slot
    {
        public int Seq;
        public int TileId;
        public Vector2 Value;
    }

    private sealed class LayerCache
    {
        public readonly Slot[] Slots = new Slot[FastSlotCount];
        public readonly ConcurrentDictionary<int, Vector2> Map = new();
    }

    private struct CallState
    {
        public bool ShouldStore;
        public bool Reentered;
        public int TileId;
    }

    private static ConditionalWeakTable<PlanetLayer, LayerCache> Layers = new();

    [ThreadStatic]
    private static bool tlComputing;

    public static void Install(Harmony harmony)
    {
        MethodInfo longLatInt = AccessTools.DeclaredMethod(typeof(PlanetLayer), nameof(PlanetLayer.LongLatOf), new[] { typeof(int) })
            ?? throw new InvalidOperationException("PlanetLayer.LongLatOf(int) not found.");

        harmony.Patch(
            longLatInt,
            prefix: new HarmonyMethod(typeof(PlanetLongLatCacheOpt), nameof(LongLatPrefix)),
            postfix: new HarmonyMethod(typeof(PlanetLongLatCacheOpt), nameof(LongLatPostfix)),
            finalizer: new HarmonyMethod(typeof(PlanetLongLatCacheOpt), nameof(LongLatFinalizer)));

        GameLifecycleHooks.OnSessionReset += () => Layers = new ConditionalWeakTable<PlanetLayer, LayerCache>();
        CompatManager.RegisterGuard(FeatureId.PlanetLongLatCache, longLatInt, GuardMode.StepAsideOnConflict);
    }

    private static bool LongLatPrefix(PlanetLayer __instance, int tileID, ref Vector2 __result, out CallState __state)
    {
        __state = default;
        if (!CompatManager.IsActive(FeatureId.PlanetLongLatCache) || tlComputing || tileID < 0)
        {
            return true;
        }

        try
        {
            LayerCache lc = Layers.GetOrCreateValue(__instance);
            ref Slot slot = ref lc.Slots[tileID & FastSlotMask];

            int s1 = Volatile.Read(ref slot.Seq);
            if ((s1 & 1) == 0 && s1 != 0)
            {
                int tid = slot.TileId;
                Vector2 val = slot.Value;
                Thread.MemoryBarrier();
                if (Volatile.Read(ref slot.Seq) == s1 && tid == tileID)
                {
                    CompatManager.RecordHit(FeatureId.PlanetLongLatCache);
                    __result = val;
                    return false;
                }
            }

            if (lc.Map.TryGetValue(tileID, out Vector2 dictVal))
            {
                WriteSlot(ref slot, tileID, dictVal);
                CompatManager.RecordHit(FeatureId.PlanetLongLatCache);
                __result = dictVal;
                return false;
            }

            tlComputing = true;
            __state = new CallState
            {
                ShouldStore = true,
                Reentered = true,
                TileId = tileID
            };
            return true;
        }
        catch (Exception ex)
        {
            if (__state.Reentered)
            {
                tlComputing = false;
                __state.Reentered = false;
                __state.ShouldStore = false;
            }
            CompatManager.ReportRuntimeError(FeatureId.PlanetLongLatCache, ex);
            return true;
        }
    }

    private static void LongLatPostfix(PlanetLayer __instance, Vector2 __result, ref CallState __state)
    {
        if (__state.Reentered)
        {
            tlComputing = false;
            __state.Reentered = false;
        }
        if (!__state.ShouldStore || __instance == null)
        {
            return;
        }

        try
        {
            LayerCache lc = Layers.GetOrCreateValue(__instance);
            if (lc.Map.Count > 4096)
            {
                lc.Map.Clear();
            }
            lc.Map[__state.TileId] = __result;
            WriteSlot(ref lc.Slots[__state.TileId & FastSlotMask], __state.TileId, __result);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.PlanetLongLatCache, ex);
        }
    }

    private static Exception? LongLatFinalizer(Exception? __exception, ref CallState __state)
    {
        if (__state.Reentered)
        {
            tlComputing = false;
            __state.Reentered = false;
            __state.ShouldStore = false;
        }
        return __exception;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSlot(ref Slot slot, int tileID, Vector2 value)
    {
        int s0 = Volatile.Read(ref slot.Seq);
        if ((s0 & 1) != 0 || Interlocked.CompareExchange(ref slot.Seq, s0 + 1, s0) != s0)
        {
            return;
        }
        slot.TileId = tileID;
        slot.Value = value;
        Thread.MemoryBarrier();
        Volatile.Write(ref slot.Seq, s0 + 2);
    }
}
