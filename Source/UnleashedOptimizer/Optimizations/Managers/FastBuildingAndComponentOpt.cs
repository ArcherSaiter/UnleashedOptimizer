using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class FastBuildingAndComponentOpt
{
    private sealed class BuildingIndexSnapshot
    {
        public int Ver;
        public int Count;
        public bool HasResearchBench;
        public Dictionary<ThingDef, List<Building>> ByDef = null!;
        public readonly ConcurrentDictionary<ThingRequestGroup, List<Building>> ByGroup = new();
    }

    private sealed class BuildingHolder
    {
        public BuildingIndexSnapshot? Current;
    }

    private static readonly ConditionalWeakTable<ListerBuildings, BuildingHolder> BuildingCaches = new();
    private static AccessTools.FieldRef<List<Building>, int>? buildingListVerRef;
    private static AccessTools.FieldRef<List<Building>>? defResultRef;
    private static AccessTools.FieldRef<List<Building>>? groupResultRef;

    private static readonly ConcurrentDictionary<Type, bool> GameCompHasActiveTick = new();
    private static readonly ConcurrentDictionary<Type, bool> GameCompHasActiveUpdate = new();
    private static readonly ConcurrentDictionary<Type, bool> GameCompHasActiveOnGUI = new();
    private static AccessTools.FieldRef<List<GameComponent>, int>? gcListVerRef;
    private static List<GameComponent>? cachedGcListRef;
    private static int cachedGcVer = -1;
    private static int cachedGcCount = -1;
    private static int cachedGcEpoch = -1;
    private static GameComponent[] cachedActiveGameComps = Array.Empty<GameComponent>();

    private static List<GameComponent>? cachedGcUpdateListRef;
    private static int cachedGcUpdateVer = -1;
    private static int cachedGcUpdateCount = -1;
    private static int cachedGcUpdateEpoch = -1;
    private static GameComponent[] cachedActiveUpdateComps = Array.Empty<GameComponent>();

    private static List<GameComponent>? cachedGcGuiListRef;
    private static int cachedGcGuiVer = -1;
    private static int cachedGcGuiCount = -1;
    private static int cachedGcGuiEpoch = -1;
    private static GameComponent[] cachedActiveGuiComps = Array.Empty<GameComponent>();

    private static int gcPolicyEpoch = 1;

    private static AccessTools.FieldRef<KidnappedPawnsTracker, List<Pawn>>? kidnappedPawnsRef;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastBuildingAndComponent).SubId;

        // Sub-patch A: ListerBuildings O(1) def & group indexing
        buildingListVerRef = ReflectionUtil.TryListVersionRef<Building>()
            ?? throw new InvalidOperationException("List<Building>._version not found.");
        FieldInfo fDefRes = AccessTools.Field(typeof(ListerBuildings), "allBuildingsColonistOfDefResult")
            ?? throw new InvalidOperationException("ListerBuildings.allBuildingsColonistOfDefResult not found.");
        FieldInfo fGroupRes = AccessTools.Field(typeof(ListerBuildings), "allBuildingsColonistOfGroupResult")
            ?? throw new InvalidOperationException("ListerBuildings.allBuildingsColonistOfGroupResult not found.");
        defResultRef = AccessTools.StaticFieldRefAccess<List<Building>>(fDefRes);
        groupResultRef = AccessTools.StaticFieldRefAccess<List<Building>>(fGroupRes);

        var hBuildings = new Harmony(baseId + ".buildings");
        PatchBuilding(hBuildings, AccessTools.DeclaredMethod(typeof(ListerBuildings), nameof(ListerBuildings.ColonistsHaveBuilding), new[] { typeof(ThingDef) }), nameof(ColonistsHaveBuildingPrefix));
        PatchBuilding(hBuildings, AccessTools.DeclaredMethod(typeof(ListerBuildings), nameof(ListerBuildings.ColonistsHaveResearchBench)), nameof(ColonistsHaveResearchBenchPrefix));
        PatchBuilding(hBuildings, AccessTools.DeclaredMethod(typeof(ListerBuildings), nameof(ListerBuildings.AllBuildingsColonistOfDef), new[] { typeof(ThingDef) }), nameof(AllBuildingsOfDefPrefix));
        PatchBuilding(hBuildings, AccessTools.DeclaredMethod(typeof(ListerBuildings), nameof(ListerBuildings.AllBuildingsColonistOfGroup), new[] { typeof(ThingRequestGroup) }), nameof(AllBuildingsOfGroupPrefix));

        // Sub-patch B: GameComponentUtility.GameComponentTick active-only dispatch
        gcListVerRef = ReflectionUtil.TryListVersionRef<GameComponent>()
            ?? throw new InvalidOperationException("List<GameComponent>._version not found.");
        MethodInfo? mGcTick = AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentTick));
        if (mGcTick != null)
        {
            var hGc = new Harmony(baseId + ".gamecomp");
            hGc.Patch(mGcTick, prefix: new HarmonyMethod(typeof(FastBuildingAndComponentOpt), nameof(GameComponentTickPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastBuildingAndComponent,
                mGcTick,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hGc);
            CompatManager.RegisterGuard(
                FeatureId.FastBuildingAndComponent,
                AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.GameComponentTick)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hGc);
        }

        MethodInfo? mGcUpdate = AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentUpdate));
        if (mGcUpdate != null)
        {
            var hGcUpd = new Harmony(baseId + ".gamecompupdate");
            hGcUpd.Patch(mGcUpdate, prefix: new HarmonyMethod(typeof(FastBuildingAndComponentOpt), nameof(GameComponentUpdatePrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastBuildingAndComponent,
                mGcUpdate,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hGcUpd);
            CompatManager.RegisterGuard(
                FeatureId.FastBuildingAndComponent,
                AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.GameComponentUpdate)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hGcUpd);
        }

        MethodInfo? mGcGui = AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentOnGUI));
        if (mGcGui != null)
        {
            var hGcGui = new Harmony(baseId + ".gamecompgui");
            hGcGui.Patch(mGcGui, prefix: new HarmonyMethod(typeof(FastBuildingAndComponentOpt), nameof(GameComponentOnGUIPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastBuildingAndComponent,
                mGcGui,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hGcGui);
            CompatManager.RegisterGuard(
                FeatureId.FastBuildingAndComponent,
                AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.GameComponentOnGUI)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hGcGui);
        }

        // Sub-patch C: KidnappedPawnsTracker.KidnappedPawnsTrackerTick empty skip
        kidnappedPawnsRef = ReflectionUtil.TryFieldRef<KidnappedPawnsTracker, List<Pawn>>("kidnappedPawns")
            ?? throw new InvalidOperationException("KidnappedPawnsTracker.kidnappedPawns not found.");
        MethodInfo? mKidnap = AccessTools.DeclaredMethod(typeof(KidnappedPawnsTracker), nameof(KidnappedPawnsTracker.KidnappedPawnsTrackerTick));
        if (mKidnap != null)
        {
            var hKid = new Harmony(baseId + ".kidnapped");
            hKid.Patch(mKidnap, prefix: new HarmonyMethod(typeof(FastBuildingAndComponentOpt), nameof(KidnappedTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastBuildingAndComponent, mKidnap, GuardMode.StepAsideOnConflict, subHarmony: hKid);
        }

        CompatManager.OnAuditCompleted += ResetGameComponentPolicy;
        GameLifecycleHooks.OnSessionReset += ResetSessionCaches;
    }

    private static void PatchBuilding(Harmony subHarmony, MethodInfo? target, string prefixName)
    {
        if (target == null)
        {
            return;
        }
        subHarmony.Patch(target, prefix: new HarmonyMethod(typeof(FastBuildingAndComponentOpt), prefixName));
        CompatManager.RegisterGuard(FeatureId.FastBuildingAndComponent, target, GuardMode.StepAsideOnConflict, subHarmony: subHarmony);
    }

    private static void ResetGameComponentPolicy()
    {
        GameCompHasActiveTick.Clear();
        GameCompHasActiveUpdate.Clear();
        GameCompHasActiveOnGUI.Clear();
        Interlocked.Increment(ref gcPolicyEpoch);
    }

    private static void ResetSessionCaches()
    {
        cachedGcListRef = null;
        cachedGcVer = -1;
        cachedGcCount = -1;
        cachedGcEpoch = -1;
        cachedActiveGameComps = Array.Empty<GameComponent>();
        cachedGcUpdateListRef = null;
        cachedGcUpdateVer = -1;
        cachedGcUpdateCount = -1;
        cachedGcUpdateEpoch = -1;
        cachedActiveUpdateComps = Array.Empty<GameComponent>();
        cachedGcGuiListRef = null;
        cachedGcGuiVer = -1;
        cachedGcGuiCount = -1;
        cachedGcGuiEpoch = -1;
        cachedActiveGuiComps = Array.Empty<GameComponent>();
        ResetGameComponentPolicy();
    }

    private static BuildingIndexSnapshot GetOrBuildBuildingSnapshot(ListerBuildings lister)
    {
        List<Building> all = lister.allBuildingsColonist;
        int ver = buildingListVerRef!(all);
        int count = all.Count;

        BuildingHolder holder = BuildingCaches.GetOrCreateValue(lister);
        BuildingIndexSnapshot? existing = Volatile.Read(ref holder.Current);
        if (existing != null && existing.Ver == ver && existing.Count == count)
        {
            return existing;
        }

        var byDef = new Dictionary<ThingDef, List<Building>>(32);
        bool hasResearchBench = false;

        for (int i = 0; i < count; i++)
        {
            Building b = all[i];
            if (!hasResearchBench && b is Building_ResearchBench)
            {
                hasResearchBench = true;
            }

            ThingDef def = b.def;
            if (!byDef.TryGetValue(def, out List<Building>? list))
            {
                list = new List<Building>(2);
                byDef.Add(def, list);
            }
            list.Add(b);
        }

        var rebuilt = new BuildingIndexSnapshot
        {
            Ver = ver,
            Count = count,
            HasResearchBench = hasResearchBench,
            ByDef = byDef
        };

        Volatile.Write(ref holder.Current, rebuilt);
        return rebuilt;
    }

    private static bool ColonistsHaveBuildingPrefix(ListerBuildings __instance, ThingDef? def, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                CompatManager.RecordSkip(FeatureId.FastBuildingAndComponent);
                __result = false;
                return false;
            }

            BuildingIndexSnapshot snap = GetOrBuildBuildingSnapshot(__instance);
            __result = snap.ByDef.TryGetValue(def, out List<Building>? list) && list.Count > 0;
            CompatManager.RecordHit(FeatureId.FastBuildingAndComponent);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }

    private static bool ColonistsHaveResearchBenchPrefix(ListerBuildings __instance, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            __result = GetOrBuildBuildingSnapshot(__instance).HasResearchBench;
            CompatManager.RecordHit(FeatureId.FastBuildingAndComponent);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }

    private static bool AllBuildingsOfDefPrefix(ListerBuildings __instance, ThingDef? def, ref List<Building> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            List<Building> res = defResultRef!();
            res.Clear();

            if (def != null)
            {
                BuildingIndexSnapshot snap = GetOrBuildBuildingSnapshot(__instance);
                if (snap.ByDef.TryGetValue(def, out List<Building>? match))
                {
                    res.AddRange(match);
                }
            }

            CompatManager.RecordHit(FeatureId.FastBuildingAndComponent);
            __result = res;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }

    private static bool AllBuildingsOfGroupPrefix(ListerBuildings __instance, ThingRequestGroup group, ref List<Building> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            BuildingIndexSnapshot snap = GetOrBuildBuildingSnapshot(__instance);
            if (!snap.ByGroup.TryGetValue(group, out List<Building>? cached))
            {
                cached = new List<Building>();
                foreach (KeyValuePair<ThingDef, List<Building>> kv in snap.ByDef)
                {
                    if (group.Includes(kv.Key))
                    {
                        cached.AddRange(kv.Value);
                    }
                }
                snap.ByGroup[group] = cached;
            }

            List<Building> res = groupResultRef!();
            res.Clear();
            if (cached.Count > 0)
            {
                res.AddRange(cached);
            }

            CompatManager.RecordHit(FeatureId.FastBuildingAndComponent);
            __result = res;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }

    private static bool CheckGameCompActive(Type t)
    {
        if (GameCompHasActiveTick.TryGetValue(t, out bool active))
        {
            return active;
        }

        bool computed = ReflectionUtil.IsMethodOverridden(t, typeof(GameComponent), nameof(GameComponent.GameComponentTick), Type.EmptyTypes);
        if (!computed)
        {
            MethodInfo? m = AccessTools.Method(t, nameof(GameComponent.GameComponentTick), Type.EmptyTypes);
            if (m != null && ReflectionUtil.HasForeignPatch(m))
            {
                computed = true;
            }
        }

        GameCompHasActiveTick[t] = computed;
        return computed;
    }

    private static bool CheckGameCompUpdateActive(Type t)
    {
        if (GameCompHasActiveUpdate.TryGetValue(t, out bool active))
        {
            return active;
        }
        bool computed = ReflectionUtil.IsMethodOverridden(t, typeof(GameComponent), nameof(GameComponent.GameComponentUpdate), Type.EmptyTypes);
        if (!computed)
        {
            MethodInfo? m = AccessTools.Method(t, nameof(GameComponent.GameComponentUpdate), Type.EmptyTypes);
            if (m != null && ReflectionUtil.HasForeignPatch(m))
            {
                computed = true;
            }
        }
        GameCompHasActiveUpdate[t] = computed;
        return computed;
    }

    private static bool CheckGameCompOnGUIActive(Type t)
    {
        if (GameCompHasActiveOnGUI.TryGetValue(t, out bool active))
        {
            return active;
        }
        bool computed = ReflectionUtil.IsMethodOverridden(t, typeof(GameComponent), nameof(GameComponent.GameComponentOnGUI), Type.EmptyTypes);
        if (!computed)
        {
            MethodInfo? m = AccessTools.Method(t, nameof(GameComponent.GameComponentOnGUI), Type.EmptyTypes);
            if (m != null && ReflectionUtil.HasForeignPatch(m))
            {
                computed = true;
            }
        }
        GameCompHasActiveOnGUI[t] = computed;
        return computed;
    }

    private static bool GameComponentTickPrefix()
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            Game? game = Current.Game;
            if (game == null)
            {
                return true;
            }

            List<GameComponent> components = game.components;
            int ver = gcListVerRef!(components);
            int count = components.Count;
            int epoch = Volatile.Read(ref gcPolicyEpoch);

            if (!ReferenceEquals(cachedGcListRef, components)
                || cachedGcVer != ver
                || cachedGcCount != count
                || cachedGcEpoch != epoch)
            {
                var list = new List<GameComponent>(count);
                for (int i = 0; i < count; i++)
                {
                    GameComponent gc = components[i];
                    if (gc != null && CheckGameCompActive(gc.GetType()))
                    {
                        list.Add(gc);
                    }
                }
                cachedActiveGameComps = list.ToArray();
                cachedGcListRef = components;
                cachedGcVer = ver;
                cachedGcCount = count;
                cachedGcEpoch = epoch;
            }

            GameComponent[] active = cachedActiveGameComps;
            for (int i = 0; i < active.Length; i++)
            {
                try
                {
                    active[i].GameComponentTick();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
            }

            if (active.Length < count)
            {
                CompatManager.RecordSkip(FeatureId.FastBuildingAndComponent);
            }
            else
            {
                CompatManager.RecordHit(FeatureId.FastBuildingAndComponent);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }

    private static bool GameComponentUpdatePrefix()
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            Game? game = Current.Game;
            if (game == null)
            {
                return true;
            }

            List<GameComponent> components = game.components;
            int ver = gcListVerRef!(components);
            int count = components.Count;
            int epoch = Volatile.Read(ref gcPolicyEpoch);

            if (!ReferenceEquals(cachedGcUpdateListRef, components)
                || cachedGcUpdateVer != ver
                || cachedGcUpdateCount != count
                || cachedGcUpdateEpoch != epoch)
            {
                var list = new List<GameComponent>(count);
                for (int i = 0; i < count; i++)
                {
                    GameComponent gc = components[i];
                    if (gc != null && CheckGameCompUpdateActive(gc.GetType()))
                    {
                        list.Add(gc);
                    }
                }
                cachedActiveUpdateComps = list.ToArray();
                cachedGcUpdateListRef = components;
                cachedGcUpdateVer = ver;
                cachedGcUpdateCount = count;
                cachedGcUpdateEpoch = epoch;
            }

            GameComponent[] active = cachedActiveUpdateComps;
            for (int i = 0; i < active.Length; i++)
            {
                try
                {
                    active[i].GameComponentUpdate();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }

    private static bool GameComponentOnGUIPrefix()
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            Game? game = Current.Game;
            if (game == null)
            {
                return true;
            }

            List<GameComponent> components = game.components;
            int ver = gcListVerRef!(components);
            int count = components.Count;
            int epoch = Volatile.Read(ref gcPolicyEpoch);

            if (!ReferenceEquals(cachedGcGuiListRef, components)
                || cachedGcGuiVer != ver
                || cachedGcGuiCount != count
                || cachedGcGuiEpoch != epoch)
            {
                var list = new List<GameComponent>(count);
                for (int i = 0; i < count; i++)
                {
                    GameComponent gc = components[i];
                    if (gc != null && CheckGameCompOnGUIActive(gc.GetType()))
                    {
                        list.Add(gc);
                    }
                }
                cachedActiveGuiComps = list.ToArray();
                cachedGcGuiListRef = components;
                cachedGcGuiVer = ver;
                cachedGcGuiCount = count;
                cachedGcGuiEpoch = epoch;
            }

            GameComponent[] active = cachedActiveGuiComps;
            for (int i = 0; i < active.Length; i++)
            {
                try
                {
                    active[i].GameComponentOnGUI();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }

    private static bool KidnappedTickPrefix(KidnappedPawnsTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastBuildingAndComponent))
        {
            return true;
        }

        try
        {
            if (kidnappedPawnsRef!(__instance).Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastBuildingAndComponent);
                return false;
            }

            CompatManager.RecordHit(FeatureId.FastBuildingAndComponent);
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastBuildingAndComponent, ex);
            return true;
        }
    }
}
