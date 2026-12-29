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
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class FastWorldTickOpt
{
    private enum WorldObjTier : byte
    {
        AlwaysActive = 0,
        IntervalOnly = 1,
        PassiveIdle = 2
    }

    private sealed class HolderPlan
    {
        public List<WorldObject>? SourceList;
        public int Version = -1;
        public int Count = -1;
        public int Epoch = -1;
        public WorldObject[] AlwaysActive = Array.Empty<WorldObject>();
        public WorldObject[] IntervalOnly = Array.Empty<WorldObject>();
        public int[] IntervalLastTick = Array.Empty<int>();
        public WorldObject[] Passive = Array.Empty<WorldObject>();
        public int[] PassiveLastTick = Array.Empty<int>();
        public HashSet<WorldObject> ManagedSet = new();
    }

    private static readonly ConditionalWeakTable<WorldObjectsHolder, HolderPlan> HolderPlans = new();
    private static readonly ConcurrentDictionary<Type, byte> TypeTierCache = new();
    private static readonly ConcurrentDictionary<Type, byte> CompTierCache = new();
    private static readonly ConcurrentDictionary<Type, bool> EmptySitePartWorkerCache = new();

    private static AccessTools.FieldRef<WorldObjectsHolder, List<WorldObject>>? worldObjectsRef;
    private static AccessTools.FieldRef<List<WorldObject>, int>? worldObjectsVerRef;
    private static AccessTools.FieldRef<WorldObject, int>? worldObjectTickDeltaRef;
    private static AccessTools.FieldRef<WorldObject, List<WorldObjectComp>>? worldObjectCompsRef;

    private static AccessTools.FieldRef<WorldPawns, HashSet<Pawn>>? pawnsAliveRef;
    private static AccessTools.FieldRef<WorldPawns, HashSet<Pawn>>? pawnsDeadRef;
    private static AccessTools.FieldRef<List<Pawn>>? tmpPawnsToTickRef;
    private static AccessTools.FieldRef<List<Pawn>>? tmpPawnsToRemoveRef;
    private static Func<WorldPawns, Pawn, bool>? shouldAutoTendFn;
    private static Action<WorldPawns>? doMothballFn;

    private static AccessTools.FieldRef<Faction, int>? naturalGoodwillTimerRef;

    private static readonly HashSet<WorldObject> TickedMapOrSelected = new(8);
    private static int classEpoch = 1;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastWorldTick).SubId;

        // Sub-patch A: WorldObjectsHolder.WorldObjectsHolderTick (coexists cleanly with WOWGAG GppWorldIdle)
        worldObjectsRef = ReflectionUtil.TryFieldRef<WorldObjectsHolder, List<WorldObject>>("worldObjects")
            ?? throw new InvalidOperationException("WorldObjectsHolder.worldObjects not found.");
        worldObjectsVerRef = ReflectionUtil.TryListVersionRef<WorldObject>()
            ?? throw new InvalidOperationException("List<WorldObject>._version not found.");
        worldObjectTickDeltaRef = ReflectionUtil.TryFieldRef<WorldObject, int>("tickDelta")
            ?? throw new InvalidOperationException("WorldObject.tickDelta not found.");
        worldObjectCompsRef = ReflectionUtil.TryFieldRef<WorldObject, List<WorldObjectComp>>("comps")
            ?? throw new InvalidOperationException("WorldObject.comps not found.");

        MethodInfo? mHolderTick = AccessTools.DeclaredMethod(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick));
        if (mHolderTick != null)
        {
            var hWo = new Harmony(baseId + ".worldobjects");
            hWo.Patch(mHolderTick, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(WorldObjectsHolderTickPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mHolderTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: "wowgag.guiperformancepatch", subHarmony: hWo);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, AccessTools.DeclaredMethod(typeof(WorldObject), nameof(WorldObject.DoTick)), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWo);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, AccessTools.DeclaredMethod(typeof(WorldObject), "Tick"), GuardMode.StepAsideOnAnyForeignPatch, allowOwnerPrefix: "wowgag.guiperformancepatch", subHarmony: hWo);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, AccessTools.DeclaredMethod(typeof(WorldObject), "TickInterval", new[] { typeof(int) }), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWo);
        }

        // Sub-patch B: WorldPawns.WorldPawnsTick
        pawnsAliveRef = ReflectionUtil.TryFieldRef<WorldPawns, HashSet<Pawn>>("pawnsAlive")
            ?? throw new InvalidOperationException("WorldPawns.pawnsAlive not found.");
        pawnsDeadRef = ReflectionUtil.TryFieldRef<WorldPawns, HashSet<Pawn>>("pawnsDead")
            ?? throw new InvalidOperationException("WorldPawns.pawnsDead not found.");

        FieldInfo? fTmpTick = AccessTools.Field(typeof(WorldPawns), "tmpPawnsToTick");
        FieldInfo? fTmpRemove = AccessTools.Field(typeof(WorldPawns), "tmpPawnsToRemove");
        MethodInfo? mAutoTend = AccessTools.DeclaredMethod(typeof(WorldPawns), "ShouldAutoTendTo", new[] { typeof(Pawn) });
        MethodInfo? mMothball = AccessTools.DeclaredMethod(typeof(WorldPawns), "DoMothballProcessing");
        MethodInfo? mWpTick = AccessTools.DeclaredMethod(typeof(WorldPawns), nameof(WorldPawns.WorldPawnsTick));

        if (fTmpTick != null && fTmpRemove != null && mAutoTend != null && mMothball != null && mWpTick != null)
        {
            tmpPawnsToTickRef = AccessTools.StaticFieldRefAccess<List<Pawn>>(fTmpTick);
            tmpPawnsToRemoveRef = AccessTools.StaticFieldRefAccess<List<Pawn>>(fTmpRemove);
            shouldAutoTendFn = (Func<WorldPawns, Pawn, bool>)mAutoTend.CreateDelegate(typeof(Func<WorldPawns, Pawn, bool>));
            doMothballFn = (Action<WorldPawns>)mMothball.CreateDelegate(typeof(Action<WorldPawns>));

            var hWp = new Harmony(baseId + ".worldpawns");
            hWp.Patch(mWpTick, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(WorldPawnsTickPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mWpTick, GuardMode.StepAsideOnConflict, subHarmony: hWp);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mAutoTend, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWp);
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mMothball, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hWp);
        }

        // Sub-patch C: Faction.CheckReachNaturalGoodwill
        naturalGoodwillTimerRef = ReflectionUtil.TryFieldRef<Faction, int>("naturalGoodwillTimer")
            ?? throw new InvalidOperationException("Faction.naturalGoodwillTimer not found.");

        MethodInfo? mGoodwill = AccessTools.DeclaredMethod(typeof(Faction), "CheckReachNaturalGoodwill");
        if (mGoodwill != null)
        {
            var hFac = new Harmony(baseId + ".faction");
            hFac.Patch(mGoodwill, prefix: new HarmonyMethod(typeof(FastWorldTickOpt), nameof(CheckReachNaturalGoodwillPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastWorldTick, mGoodwill, GuardMode.StepAsideOnConflict, subHarmony: hFac);
        }

        CompatManager.OnAuditCompleted += ResetClassification;
        GameLifecycleHooks.OnSessionReset += ResetClassification;
    }

    private static void ResetClassification()
    {
        TypeTierCache.Clear();
        CompTierCache.Clear();
        EmptySitePartWorkerCache.Clear();
        TickedMapOrSelected.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static bool IsKnownSafeVanillaWorldObjectType(Type type)
    {
        return type == typeof(Settlement)
            || type == typeof(DestroyedSettlement)
            || type == typeof(PeaceTalks)
            || type == typeof(MapParent)
            || type == typeof(Site)
            || type == typeof(WorldObject);
    }

    private static bool IsEmptySitePartWorker(Type workerType)
    {
        return EmptySitePartWorkerCache.GetOrAdd(workerType, static t =>
        {
            MethodInfo? m = AccessTools.Method(t, nameof(SitePartWorker.SitePartWorkerTick), new[] { typeof(SitePart) });
            return m != null && m.DeclaringType == typeof(SitePartWorker) && !ReflectionUtil.HasForeignPatch(m);
        });
    }

    private static WorldObjTier GetTypeTier(Type objType)
    {
        return (WorldObjTier)TypeTierCache.GetOrAdd(objType, static type =>
        {
            // Non-MapParent IThingHolders may tick held things directly via WorldObject.DoTick().
            if (typeof(IThingHolder).IsAssignableFrom(type) && !typeof(MapParent).IsAssignableFrom(type))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            // Any custom UpdateRateTicks (e.g., Caravan, TravellingTransporters, gravship) stays in AlwaysActive.
            MethodInfo? mRate = AccessTools.PropertyGetter(type, "UpdateRateTicks");
            if (mRate == null || mRate.DeclaringType != typeof(WorldObject) || ReflectionUtil.HasForeignPatch(mRate))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            // Custom Tick() overrides must run every tick (except vanilla Site whose empty part workers are checked per-instance).
            MethodInfo? mTick = AccessTools.Method(type, "Tick", Type.EmptyTypes);
            if (mTick == null || ReflectionUtil.HasForeignPatch(mTick, allowOwnerPrefix: "wowgag.guiperformancepatch"))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }
            if (mTick.DeclaringType != typeof(WorldObject) && type != typeof(Site))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            if (IsKnownSafeVanillaWorldObjectType(type))
            {
                return (byte)WorldObjTier.PassiveIdle;
            }

            // Modded WorldObject subclasses that only use TickInterval(int) cleanly fit the lossless 15-tick IntervalOnly tier.
            return (byte)WorldObjTier.IntervalOnly;
        });
    }

    private static WorldObjTier GetCompTier(Type compType)
    {
        return (WorldObjTier)CompTierCache.GetOrAdd(compType, static t =>
        {
            MethodInfo? mTick = AccessTools.Method(t, nameof(WorldObjectComp.CompTick));
            if (mTick == null || mTick.DeclaringType != typeof(WorldObjectComp) || ReflectionUtil.HasForeignPatch(mTick))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            MethodInfo? mInt = AccessTools.Method(t, nameof(WorldObjectComp.CompTickInterval), new[] { typeof(int) });
            if (mInt == null || ReflectionUtil.HasForeignPatch(mInt))
            {
                return (byte)WorldObjTier.AlwaysActive;
            }

            if (mInt.DeclaringType == typeof(WorldObjectComp))
            {
                return (byte)WorldObjTier.PassiveIdle;
            }

#pragma warning disable CS0612
            if (t == typeof(TimeoutComp)
                || t == typeof(TimedDetectionRaids)
                || t == typeof(FormCaravanComp)
                || t == typeof(TimedForcedExit)
                || t == typeof(TimedMakeFactionHostile)
                || t == typeof(DefeatAllEnemiesQuestComp))
            {
                return (byte)WorldObjTier.PassiveIdle;
            }
#pragma warning restore CS0612

            return (byte)WorldObjTier.IntervalOnly;
        });
    }

    private static WorldObjTier ClassifyWorldObject(WorldObject wo)
    {
        if (wo == null || wo.Destroyed)
        {
            return WorldObjTier.AlwaysActive;
        }

        WorldObjTier tier = GetTypeTier(wo.GetType());
        if (tier == WorldObjTier.AlwaysActive)
        {
            return WorldObjTier.AlwaysActive;
        }

        if (wo is Site site)
        {
            List<SitePart>? parts = site.parts;
            if (parts != null)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    SitePart? part = parts[i];
                    SitePartWorker? worker = part?.def?.Worker;
                    if (worker == null || !IsEmptySitePartWorker(worker.GetType()))
                    {
                        return WorldObjTier.AlwaysActive;
                    }
                }
            }
        }

        List<WorldObjectComp>? comps = worldObjectCompsRef!(wo);
        if (comps != null)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                WorldObjectComp? comp = comps[i];
                if (comp == null)
                {
                    continue;
                }
                WorldObjTier compTier = GetCompTier(comp.GetType());
                if (compTier == WorldObjTier.AlwaysActive)
                {
                    return WorldObjTier.AlwaysActive;
                }
                if (compTier == WorldObjTier.IntervalOnly && tier == WorldObjTier.PassiveIdle)
                {
                    tier = WorldObjTier.IntervalOnly;
                }
            }
        }

        return tier;
    }

    private static HolderPlan RebuildPlan(HolderPlan plan, List<WorldObject> all, int ver, int count, int ep, int now)
    {
        var always = new List<WorldObject>(16);
        var intervalList = new List<WorldObject>(16);
        var passive = new List<WorldObject>(count);

        for (int i = 0; i < count; i++)
        {
            WorldObject wo = all[i];
            if (wo == null)
            {
                continue;
            }
            WorldObjTier tier = ClassifyWorldObject(wo);
            if (tier == WorldObjTier.PassiveIdle)
            {
                passive.Add(wo);
            }
            else if (tier == WorldObjTier.IntervalOnly)
            {
                intervalList.Add(wo);
            }
            else
            {
                always.Add(wo);
            }
        }

        var oldLast = new Dictionary<WorldObject, int>(plan.IntervalLastTick.Length + plan.PassiveLastTick.Length);
        for (int i = 0; i < plan.IntervalOnly.Length; i++)
        {
            if (plan.IntervalOnly[i] != null)
            {
                oldLast[plan.IntervalOnly[i]] = plan.IntervalLastTick[i];
            }
        }
        for (int i = 0; i < plan.Passive.Length; i++)
        {
            if (plan.Passive[i] != null)
            {
                oldLast[plan.Passive[i]] = plan.PassiveLastTick[i];
            }
        }

        plan.SourceList = all;
        plan.Version = ver;
        plan.Count = count;
        plan.Epoch = ep;
        plan.AlwaysActive = always.Count > 0 ? always.ToArray() : Array.Empty<WorldObject>();
        plan.IntervalOnly = intervalList.Count > 0 ? intervalList.ToArray() : Array.Empty<WorldObject>();
        plan.Passive = passive.Count > 0 ? passive.ToArray() : Array.Empty<WorldObject>();
        plan.IntervalLastTick = new int[plan.IntervalOnly.Length];
        plan.PassiveLastTick = new int[plan.Passive.Length];
        plan.ManagedSet.Clear();

        for (int i = 0; i < plan.IntervalOnly.Length; i++)
        {
            WorldObject wo = plan.IntervalOnly[i];
            plan.ManagedSet.Add(wo);
            plan.IntervalLastTick[i] = oldLast.TryGetValue(wo, out int prevTick) ? prevTick : now;
        }
        for (int i = 0; i < plan.Passive.Length; i++)
        {
            WorldObject wo = plan.Passive[i];
            plan.ManagedSet.Add(wo);
            plan.PassiveLastTick[i] = oldLast.TryGetValue(wo, out int prevTick) ? prevTick : now;
        }

        return plan;
    }

    private static void TickStaggeredSlice(
        WorldObject[] items,
        int[] lastTicks,
        int now,
        int interval,
        bool forceAllEveryTick)
    {
        int len = items.Length;
        if (len == 0)
        {
            return;
        }

        if (forceAllEveryTick || interval <= 1)
        {
            for (int i = 0; i < len; i++)
            {
                WorldObject wo = items[i];
                if (wo.Destroyed || TickedMapOrSelected.Contains(wo))
                {
                    lastTicks[i] = now;
                    continue;
                }
                int prev = lastTicks[i];
                int elapsed = (prev > 0 && now > prev) ? Math.Min(now - prev, 250) : 1;
                lastTicks[i] = now;
                if (elapsed > 1)
                {
                    ref int td = ref worldObjectTickDeltaRef!(wo);
                    if (td < elapsed - 1)
                    {
                        td = elapsed - 1;
                    }
                }
                wo.DoTick();
            }
            return;
        }

        int slot = now % interval;
        if (slot < 0)
        {
            slot += interval;
        }

        for (int i = slot; i < len; i += interval)
        {
            WorldObject wo = items[i];
            if (wo.Destroyed || TickedMapOrSelected.Contains(wo))
            {
                lastTicks[i] = now;
                continue;
            }

            int prev = lastTicks[i];
            int elapsed = (prev > 0 && now > prev) ? Math.Min(now - prev, interval * 2) : interval;
            lastTicks[i] = now;

            if (elapsed > 1)
            {
                ref int td = ref worldObjectTickDeltaRef!(wo);
                if (td < elapsed - 1)
                {
                    td = elapsed - 1;
                }
            }
            wo.DoTick();
        }
    }

    private static bool WorldObjectsHolderTickPrefix(WorldObjectsHolder __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            List<WorldObject> list = worldObjectsRef!(__instance);
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            int ver = worldObjectsVerRef!(list);
            int ep = Volatile.Read(ref classEpoch);
            int now = GenTicks.TicksGame;

            HolderPlan plan = HolderPlans.GetOrCreateValue(__instance);
            if (!ReferenceEquals(plan.SourceList, list) || plan.Version != ver || plan.Count != count || plan.Epoch != ep)
            {
                RebuildPlan(plan, list, ver, count, ep, now);
            }

            WorldObject[] always = plan.AlwaysActive;
            for (int i = 0; i < always.Length; i++)
            {
                WorldObject wo = always[i];
                if (!wo.Destroyed)
                {
                    wo.DoTick();
                }
            }

            TickedMapOrSelected.Clear();

            List<Map>? maps = Find.Maps;
            if (maps != null)
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    MapParent? parent = maps[i]?.Parent;
                    if (parent != null && !parent.Destroyed && plan.ManagedSet.Contains(parent))
                    {
                        TickedMapOrSelected.Add(parent);
                        parent.DoTick();
                    }
                }
            }

            bool worldSelected = WorldRendererUtility.WorldSelected;
            if (worldSelected)
            {
                WorldObject? sel = Find.WorldSelector?.SingleSelectedObject;
                if (sel != null && !sel.Destroyed && plan.ManagedSet.Contains(sel) && TickedMapOrSelected.Add(sel))
                {
                    sel.DoTick();
                }
            }

            // Tier 2 (IntervalOnly): 100% lossless 15-tick off-screen / every-tick world-selected cadence.
            TickStaggeredSlice(plan.IntervalOnly, plan.IntervalLastTick, now, 15, forceAllEveryTick: worldSelected);

            // Tier 3 (PassiveIdle): configurable interval (default 60, lossless 15).
            int passiveInterval = Math.Clamp(UnleashedOptimizerMod.Settings?.WorldObjectTickInterval ?? 60, 1, 250);
            TickStaggeredSlice(plan.Passive, plan.PassiveLastTick, now, passiveInterval, forceAllEveryTick: false);

            if (plan.Passive.Length > 0 || (plan.IntervalOnly.Length > 0 && !worldSelected))
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
            }
            else
            {
                CompatManager.RecordHit(FeatureId.FastWorldTick);
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }

    private static bool WorldPawnsTickPrefix(WorldPawns __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            HashSet<Pawn> alive = pawnsAliveRef!(__instance);
            if (alive.Count > 0)
            {
                List<Pawn> tmpTick = tmpPawnsToTickRef!();
                tmpTick.Clear();
                tmpTick.AddRange(alive);
                Func<WorldPawns, Pawn, bool> autoTend = shouldAutoTendFn!;

                for (int i = 0; i < tmpTick.Count; i++)
                {
                    Pawn p = tmpTick[i];
                    try
                    {
                        p.DoTick();
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorOnce($"Exception ticking world pawn {p.ToStringSafe()}. Suppressing further errors. {ex}", p.thingIDNumber ^ 0x4475CF1F);
                    }

                    try
                    {
                        if (!p.Dead && !p.Destroyed && p.IsHashIntervalTick(7500) && autoTend(__instance, p))
                        {
                            TendUtility.DoTend(null, p, null);
                            GeneUtility.SatisfyChemicalGenes(p);
                        }
                    }
                    catch (Exception ex2)
                    {
                        Log.ErrorOnce($"Exception tending to a world pawn {p.ToStringSafe()}. Suppressing further errors. {ex2}", p.thingIDNumber ^ 0x85C154);
                    }
                }
                tmpTick.Clear();
            }

            int ticksGame = Find.TickManager.TicksGame;
            if (ticksGame % 15000 == 0)
            {
                doMothballFn!(__instance);
            }

            // Dead world pawn null/discarded sanity sweep only needs periodic execution instead of scanning the full HashSet every tick.
            if (ticksGame % 250 == 0)
            {
                HashSet<Pawn> dead = pawnsDeadRef!(__instance);
                if (dead.Count > 0)
                {
                    List<Pawn> tmpRem = tmpPawnsToRemoveRef!();
                    tmpRem.Clear();
                    foreach (Pawn item in dead)
                    {
                        if (item == null)
                        {
                            Log.ErrorOnce("Dead null world pawn detected, discarding.", 94424128);
                            tmpRem.Add(item!);
                        }
                        else if (item.Discarded)
                        {
                            Log.Error($"World pawn {item} has been discarded while still being a world pawn. This should never happen, because discard destroy mode means that the pawn is no longer managed by anything. Pawn should have been removed from the world first.");
                            tmpRem.Add(item);
                        }
                    }
                    for (int j = 0; j < tmpRem.Count; j++)
                    {
                        dead.Remove(tmpRem[j]);
                    }
                    tmpRem.Clear();
                }
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
            }

            try
            {
                __instance.gc.WorldPawnGCTick();
            }
            catch (Exception ex3)
            {
                Log.Error("Error in WorldPawnGCTick(): " + ex3);
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }

    private static bool CheckReachNaturalGoodwillPrefix(Faction __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastWorldTick))
        {
            return true;
        }

        try
        {
            if (__instance.IsPlayer || !__instance.HasGoodwill || __instance.def.permanentEnemy)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            if (((GenTicks.TicksGame + __instance.loadID) & 63) != 0)
            {
                CompatManager.RecordSkip(FeatureId.FastWorldTick);
                return false;
            }

            Faction? player = Faction.OfPlayerSilentFail;
            if (player == null)
            {
                return false;
            }

            int baseGoodwill = __instance.BaseGoodwillWith(player);
            int nat = __instance.NaturalGoodwill;
            int min = nat - 50;
            int max = nat + 50;

            ref int timer = ref naturalGoodwillTimerRef!(__instance);
            if (baseGoodwill >= min && baseGoodwill <= max)
            {
                timer = 0;
                CompatManager.RecordHit(FeatureId.FastWorldTick);
                return false;
            }

            timer += 64;
            if (baseGoodwill < min)
            {
                if (timer >= 3000000)
                {
                    __instance.TryAffectGoodwillWith(
                        player,
                        Mathf.Min(10, min - baseGoodwill),
                        canSendMessage: true,
                        canSendHostilityLetter: !__instance.temporary,
                        reason: HistoryEventDefOf.ReachNaturalGoodwill);
                    timer = 0;
                }
            }
            else if (timer >= 3000000)
            {
                __instance.TryAffectGoodwillWith(
                    player,
                    -Mathf.Min(10, baseGoodwill - max),
                    canSendMessage: true,
                    canSendHostilityLetter: !__instance.temporary,
                    reason: HistoryEventDefOf.ReachNaturalGoodwill);
                timer = 0;
            }

            CompatManager.RecordHit(FeatureId.FastWorldTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastWorldTick, ex);
            return true;
        }
    }
}
