using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class FastSingleTickManagersOpt
{
    private sealed class MapCompPlan
    {
        public List<MapComponent>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public int Epoch = -1;
        public MapComponent[] Active = Array.Empty<MapComponent>();
    }

    private sealed class WorldCompPlan
    {
        public List<WorldComponent>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public int Epoch = -1;
        public WorldComponent[] Active = Array.Empty<WorldComponent>();
    }

    private sealed class DateCache
    {
        public int LastMapCount = -1;
    }

    private sealed class ScenPlan
    {
        public List<ScenPart>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public int Epoch = -1;
        public ScenPart[] Active = Array.Empty<ScenPart>();
    }

    private sealed class GameEndLetterCache
    {
        public List<Letter>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public bool HasGameEndedLetter;
    }

    private static readonly ConditionalWeakTable<Map, MapCompPlan> MapCompPlans = new();
    private static readonly ConditionalWeakTable<World, WorldCompPlan> WorldCompPlans = new();
    private static readonly ConditionalWeakTable<DateNotifier, DateCache> DateCaches = new();
    private static readonly ConditionalWeakTable<Scenario, ScenPlan> ScenPlans = new();
    private static readonly ConditionalWeakTable<LetterStack, GameEndLetterCache> EndLetterCaches = new();

    private static readonly ConcurrentDictionary<Type, bool> MapCompOverridesTick = new();
    private static readonly ConcurrentDictionary<Type, bool> WorldCompOverridesTick = new();
    private static readonly ConcurrentDictionary<Type, bool> ScenPartOverridesTick = new();

    private static AccessTools.FieldRef<List<MapComponent>, int>? mapCompVerRef;
    private static AccessTools.FieldRef<List<WorldComponent>, int>? worldCompVerRef;
    private static AccessTools.FieldRef<DateNotifier, Season>? lastSeasonRef;
    private static AccessTools.FieldRef<Scenario, List<ScenPart>>? scenPartsRef;
    private static AccessTools.FieldRef<List<ScenPart>, int>? scenPartVerRef;
    private static AccessTools.FieldRef<GameEnder, bool>? gameEndingRef;
    private static AccessTools.FieldRef<LetterStack, List<Letter>>? lettersRef;
    private static AccessTools.FieldRef<LetterStack, List<Letter>>? letterQueueRef;
    private static AccessTools.FieldRef<List<Letter>, int>? letterListVerRef;

    private static int classEpoch = 1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastSingleTickManagers).SubId;

        // Sub-patch A: MapComponentUtility.MapComponentTick
        mapCompVerRef = ReflectionUtil.TryListVersionRef<MapComponent>()
            ?? throw new InvalidOperationException("List<MapComponent>._version not found.");
        MethodInfo? mMapCompTick = AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick), new[] { typeof(Map) });
        if (mMapCompTick != null)
        {
            var hMapComp = new Harmony(baseId + ".mapcomp");
            hMapComp.Patch(mMapCompTick, prefix: new HarmonyMethod(typeof(FastSingleTickManagersOpt), nameof(MapComponentTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastSingleTickManagers,
                mMapCompTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hMapComp);
            CompatManager.RegisterGuard(FeatureId.FastSingleTickManagers, AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.MapComponentTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hMapComp);
        }

        // Sub-patch B: WorldComponentUtility.WorldComponentTick
        worldCompVerRef = ReflectionUtil.TryListVersionRef<WorldComponent>()
            ?? throw new InvalidOperationException("List<WorldComponent>._version not found.");
        MethodInfo? mWorldCompTick = AccessTools.DeclaredMethod(typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentTick), new[] { typeof(World) });
        if (mWorldCompTick != null)
        {
            var hWorldComp = new Harmony(baseId + ".worldcomp");
            hWorldComp.Patch(mWorldCompTick, prefix: new HarmonyMethod(typeof(FastSingleTickManagersOpt), nameof(WorldComponentTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastSingleTickManagers,
                mWorldCompTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hWorldComp);
            CompatManager.RegisterGuard(FeatureId.FastSingleTickManagers, AccessTools.DeclaredMethod(typeof(WorldComponent), nameof(WorldComponent.WorldComponentTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWorldComp);
        }

        // Sub-patch C: DateNotifier.DateNotifierTick
        lastSeasonRef = ReflectionUtil.TryFieldRef<DateNotifier, Season>("lastSeason")
            ?? throw new InvalidOperationException("DateNotifier.lastSeason not found.");
        MethodInfo? mDateTick = AccessTools.DeclaredMethod(typeof(DateNotifier), nameof(DateNotifier.DateNotifierTick));
        if (mDateTick != null)
        {
            var hDate = new Harmony(baseId + ".datenotifier");
            hDate.Patch(mDateTick, prefix: new HarmonyMethod(typeof(FastSingleTickManagersOpt), nameof(DateNotifierTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastSingleTickManagers, mDateTick, GuardMode.StepAsideOnConflict, subHarmony: hDate);
        }

        // Sub-patch D: Scenario.TickScenario
        scenPartsRef = ReflectionUtil.TryFieldRef<Scenario, List<ScenPart>>("parts")
            ?? throw new InvalidOperationException("Scenario.parts not found.");
        scenPartVerRef = ReflectionUtil.TryListVersionRef<ScenPart>()
            ?? throw new InvalidOperationException("List<ScenPart>._version not found.");
        MethodInfo? mScenTick = AccessTools.DeclaredMethod(typeof(Scenario), nameof(Scenario.TickScenario));
        if (mScenTick != null)
        {
            var hScen = new Harmony(baseId + ".scenario");
            hScen.Patch(mScenTick, prefix: new HarmonyMethod(typeof(FastSingleTickManagersOpt), nameof(TickScenarioPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastSingleTickManagers, mScenTick, GuardMode.StepAsideOnConflict, subHarmony: hScen);
            CompatManager.RegisterGuard(FeatureId.FastSingleTickManagers, AccessTools.DeclaredMethod(typeof(ScenPart), nameof(ScenPart.Tick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hScen);
        }

        // Sub-patch E: GameEnder.GameEndTick & LetterStack.LetterStackTick
        gameEndingRef = ReflectionUtil.TryFieldRef<GameEnder, bool>("gameEnding")
            ?? throw new InvalidOperationException("GameEnder.gameEnding not found.");
        lettersRef = ReflectionUtil.TryFieldRef<LetterStack, List<Letter>>("letters")
            ?? throw new InvalidOperationException("LetterStack.letters not found.");
        letterQueueRef = ReflectionUtil.TryFieldRef<LetterStack, List<Letter>>("letterQueue")
            ?? throw new InvalidOperationException("LetterStack.letterQueue not found.");
        letterListVerRef = ReflectionUtil.TryListVersionRef<Letter>()
            ?? throw new InvalidOperationException("List<Letter>._version not found.");

        MethodInfo? mGameEnd = AccessTools.DeclaredMethod(typeof(GameEnder), nameof(GameEnder.GameEndTick));
        if (mGameEnd != null)
        {
            var hEnd = new Harmony(baseId + ".gameender");
            hEnd.Patch(mGameEnd, prefix: new HarmonyMethod(typeof(FastSingleTickManagersOpt), nameof(GameEndTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastSingleTickManagers, mGameEnd, GuardMode.StepAsideOnConflict, subHarmony: hEnd);
        }

        MethodInfo? mLetterTick = AccessTools.DeclaredMethod(typeof(LetterStack), nameof(LetterStack.LetterStackTick));
        if (mLetterTick != null)
        {
            var hLetter = new Harmony(baseId + ".letterstack");
            hLetter.Patch(mLetterTick, prefix: new HarmonyMethod(typeof(FastSingleTickManagersOpt), nameof(LetterStackTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastSingleTickManagers, mLetterTick, GuardMode.StepAsideOnConflict, subHarmony: hLetter);
        }

        CompatManager.OnAuditCompleted += ResetClassification;
        GameLifecycleHooks.OnSessionReset += ResetClassification;
    }

    private static void ResetClassification()
    {
        MapCompOverridesTick.Clear();
        WorldCompOverridesTick.Clear();
        ScenPartOverridesTick.Clear();
        MapCompPlans.Clear();
        WorldCompPlans.Clear();
        DateCaches.Clear();
        ScenPlans.Clear();
        EndLetterCaches.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static bool DoesMapCompTick(MapComponent c)
    {
        return MapCompOverridesTick.GetOrAdd(c.GetType(), static t =>
        {
            MethodInfo? m = AccessTools.Method(t, nameof(MapComponent.MapComponentTick));
            return m != null && (m.DeclaringType != typeof(MapComponent) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool MapComponentTickPrefix(Map map)
    {
        if (!CompatManager.IsActive(FeatureId.FastSingleTickManagers))
        {
            return true;
        }

        try
        {
            List<MapComponent>? comps = map?.components;
            if (comps == null || comps.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            int count = comps.Count;
            int ver = mapCompVerRef!(comps);
            int ep = Volatile.Read(ref classEpoch);
            MapCompPlan plan = MapCompPlans.GetOrCreateValue(map!);

            if (!ReferenceEquals(plan.SourceList, comps) || plan.Version != ver || plan.Count != count || plan.Epoch != ep)
            {
                var list = new List<MapComponent>(count);
                for (int i = 0; i < count; i++)
                {
                    MapComponent c = comps[i];
                    if (c != null && DoesMapCompTick(c))
                    {
                        list.Add(c);
                    }
                }
                plan.Active = list.Count > 0 ? list.ToArray() : Array.Empty<MapComponent>();
                plan.SourceList = comps;
                plan.Version = ver;
                plan.Count = count;
                plan.Epoch = ep;
            }

            MapComponent[] active = plan.Active;
            if (active.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            for (int i = 0; i < active.Length; i++)
            {
                try
                {
                    active[i].MapComponentTick();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
            }

            CompatManager.RecordHit(FeatureId.FastSingleTickManagers);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSingleTickManagers, ex);
            return true;
        }
    }

    private static bool DoesWorldCompTick(WorldComponent c)
    {
        return WorldCompOverridesTick.GetOrAdd(c.GetType(), static t =>
        {
            MethodInfo? m = AccessTools.Method(t, nameof(WorldComponent.WorldComponentTick));
            return m != null && (m.DeclaringType != typeof(WorldComponent) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool WorldComponentTickPrefix(World world)
    {
        if (!CompatManager.IsActive(FeatureId.FastSingleTickManagers))
        {
            return true;
        }

        try
        {
            List<WorldComponent>? comps = world?.components;
            if (comps == null || comps.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            int count = comps.Count;
            int ver = worldCompVerRef!(comps);
            int ep = Volatile.Read(ref classEpoch);
            WorldCompPlan plan = WorldCompPlans.GetOrCreateValue(world!);

            if (!ReferenceEquals(plan.SourceList, comps) || plan.Version != ver || plan.Count != count || plan.Epoch != ep)
            {
                var list = new List<WorldComponent>(count);
                for (int i = 0; i < count; i++)
                {
                    WorldComponent c = comps[i];
                    if (c != null && DoesWorldCompTick(c))
                    {
                        list.Add(c);
                    }
                }
                plan.Active = list.Count > 0 ? list.ToArray() : Array.Empty<WorldComponent>();
                plan.SourceList = comps;
                plan.Version = ver;
                plan.Count = count;
                plan.Epoch = ep;
            }

            WorldComponent[] active = plan.Active;
            if (active.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            for (int i = 0; i < active.Length; i++)
            {
                try
                {
                    active[i].WorldComponentTick();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
            }

            CompatManager.RecordHit(FeatureId.FastSingleTickManagers);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSingleTickManagers, ex);
            return true;
        }
    }

    private static bool DateNotifierTickPrefix(DateNotifier __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSingleTickManagers))
        {
            return true;
        }

        try
        {
            int mapCount = Find.Maps?.Count ?? 0;
            DateCache dc = DateCaches.GetOrCreateValue(__instance);

            if (lastSeasonRef!(__instance) != Season.Undefined
                && dc.LastMapCount == mapCount
                && (Find.TickManager.TicksAbs % 250 != 0))
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            dc.LastMapCount = mapCount;
            CompatManager.RecordHit(FeatureId.FastSingleTickManagers);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSingleTickManagers, ex);
            return true;
        }
    }

    private static bool DoesScenPartTick(ScenPart sp)
    {
        return ScenPartOverridesTick.GetOrAdd(sp.GetType(), static t =>
        {
            MethodInfo? m = AccessTools.Method(t, nameof(ScenPart.Tick));
            return m != null && (m.DeclaringType != typeof(ScenPart) || ReflectionUtil.HasForeignPatch(m));
        });
    }

    private static bool TickScenarioPrefix(Scenario __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSingleTickManagers))
        {
            return true;
        }

        try
        {
            List<ScenPart> parts = scenPartsRef!(__instance);
            int count = parts.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            int ver = scenPartVerRef!(parts);
            int ep = Volatile.Read(ref classEpoch);
            ScenPlan plan = ScenPlans.GetOrCreateValue(__instance);

            if (!ReferenceEquals(plan.SourceList, parts) || plan.Version != ver || plan.Count != count || plan.Epoch != ep)
            {
                var list = new List<ScenPart>(2);
                for (int i = 0; i < count; i++)
                {
                    ScenPart sp = parts[i];
                    if (sp != null && DoesScenPartTick(sp))
                    {
                        list.Add(sp);
                    }
                }
                plan.Active = list.Count > 0 ? list.ToArray() : Array.Empty<ScenPart>();
                plan.SourceList = parts;
                plan.Version = ver;
                plan.Count = count;
                plan.Epoch = ep;
            }

            ScenPart[] active = plan.Active;
            if (active.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            for (int i = 0; i < active.Length; i++)
            {
                active[i].Tick();
            }

            CompatManager.RecordHit(FeatureId.FastSingleTickManagers);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSingleTickManagers, ex);
            return true;
        }
    }

    private static bool GameEndTickPrefix(GameEnder __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSingleTickManagers))
        {
            return true;
        }

        try
        {
            if (gameEndingRef!(__instance))
            {
                CompatManager.RecordHit(FeatureId.FastSingleTickManagers);
                return true;
            }

            LetterStack? ls = Find.LetterStack;
            if (ls == null)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            List<Letter> letters = lettersRef!(ls);
            int count = letters.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            int ver = letterListVerRef!(letters);
            GameEndLetterCache cache = EndLetterCaches.GetOrCreateValue(ls);
            if (!ReferenceEquals(cache.SourceList, letters) || cache.Version != ver || cache.Count != count)
            {
                bool found = false;
                LetterDef endedDef = LetterDefOf.GameEnded;
                for (int i = 0; i < count; i++)
                {
                    if (letters[i]?.def == endedDef)
                    {
                        found = true;
                        break;
                    }
                }
                cache.HasGameEndedLetter = found;
                cache.SourceList = letters;
                cache.Version = ver;
                cache.Count = count;
            }

            if (!cache.HasGameEndedLetter)
            {
                CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
                return false;
            }

            CompatManager.RecordHit(FeatureId.FastSingleTickManagers);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSingleTickManagers, ex);
            return true;
        }
    }

    private static bool LetterStackTickPrefix(LetterStack __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSingleTickManagers))
        {
            return true;
        }

        if (lettersRef!(__instance).Count == 0 && letterQueueRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastSingleTickManagers);
            return false;
        }

        CompatManager.RecordHit(FeatureId.FastSingleTickManagers);
        return true;
    }
}
