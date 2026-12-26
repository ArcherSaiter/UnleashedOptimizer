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

internal static class DangerRoomTempCacheOpt
{
    private sealed class Snapshot
    {
        public int Gen;
        public int Tick;
        public float[] Temps = Array.Empty<float>();
        public float MinTemp;
        public float MaxTemp;
    }

    private sealed class MapState
    {
        public int Gen = 1;
        public Snapshot? Current;
    }

    private static readonly ConditionalWeakTable<Map, MapState> States = new();

    [ThreadStatic]
    private static List<float>? tlTemps;

    public static void Install(Harmony harmony)
    {
        MethodInfo target = AccessTools.DeclaredMethod(
            typeof(GenTemperature),
            nameof(GenTemperature.FactionOwnsPassableRoomInTemperatureRange),
            new[] { typeof(Faction), typeof(FloatRange), typeof(Map) })
            ?? throw new InvalidOperationException("GenTemperature.FactionOwnsPassableRoomInTemperatureRange not found.");

        harmony.Patch(target, prefix: new HarmonyMethod(typeof(DangerRoomTempCacheOpt), nameof(Prefix)));

        MethodInfo? setTemp = AccessTools.PropertySetter(typeof(Room), nameof(Room.Temperature));
        if (setTemp != null)
        {
            harmony.Patch(setTemp, postfix: new HarmonyMethod(typeof(DangerRoomTempCacheOpt), nameof(OnRoomChanged)));
        }
        MethodInfo? shapeChanged = AccessTools.DeclaredMethod(typeof(Room), nameof(Room.Notify_RoomShapeChanged));
        if (shapeChanged != null)
        {
            harmony.Patch(shapeChanged, postfix: new HarmonyMethod(typeof(DangerRoomTempCacheOpt), nameof(OnRoomChanged)));
        }

        CompatManager.RegisterGuard(FeatureId.DangerRoomTempCache, target, GuardMode.StepAsideOnConflict);
    }

    private static void OnRoomChanged(Room __instance)
    {
        Map? m = __instance?.Map;
        if (m != null && States.TryGetValue(m, out MapState? st))
        {
            Interlocked.Increment(ref st.Gen);
        }
    }

    private static bool Prefix(Faction faction, FloatRange tempRange, Map map, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.DangerRoomTempCache))
        {
            return true;
        }

        try
        {
            if (faction != Faction.OfPlayer)
            {
                __result = false;
                return false;
            }
            if (map?.regionGrid == null)
            {
                return true;
            }

            MapState state = States.GetOrCreateValue(map);
            int gen = Volatile.Read(ref state.Gen);
            int tick = GenTicks.TicksGame;
            Snapshot? snap = Volatile.Read(ref state.Current);

            if (snap == null || snap.Gen != gen || (uint)(tick - snap.Tick) >= 30u)
            {
                snap = BuildSnapshot(map, gen, tick);
                Volatile.Write(ref state.Current, snap);
            }

            float[] temps = snap.Temps;
            if (temps.Length == 0 || tempRange.max < snap.MinTemp || tempRange.min > snap.MaxTemp)
            {
                CompatManager.RecordSkip(FeatureId.DangerRoomTempCache);
                __result = false;
                return false;
            }

            for (int i = 0; i < temps.Length; i++)
            {
                if (tempRange.Includes(temps[i]))
                {
                    CompatManager.RecordHit(FeatureId.DangerRoomTempCache);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordSkip(FeatureId.DangerRoomTempCache);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.DangerRoomTempCache, ex);
            return true;
        }
    }

    private static Snapshot BuildSnapshot(Map map, int gen, int tick)
    {
        IReadOnlyList<Room> allRooms = map.regionGrid.AllRooms;
        List<float> scratch = tlTemps ??= new List<float>(32);
        scratch.Clear();

        float min = float.MaxValue;
        float max = float.MinValue;

        for (int i = 0; i < allRooms.Count; i++)
        {
            Room room = allRooms[i];
            if (room.AnyPassable && !room.Fogged)
            {
                float t = room.Temperature;
                scratch.Add(t);
                if (t < min) min = t;
                if (t > max) max = t;
            }
        }

        float[] arr = scratch.Count > 0 ? scratch.ToArray() : Array.Empty<float>();
        scratch.Clear();

        return new Snapshot
        {
            Gen = gen,
            Tick = tick,
            Temps = arr,
            MinTemp = min,
            MaxTemp = max
        };
    }
}
