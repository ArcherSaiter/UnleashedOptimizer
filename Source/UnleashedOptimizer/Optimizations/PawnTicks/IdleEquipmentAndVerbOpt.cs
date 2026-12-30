using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class IdleEquipmentAndVerbOpt
{
    private sealed class EquippableHolder
    {
        public List<ThingComp>? CompsList;
        public int CompsVersion = -1;
        public CompEquippable? Comp;
    }

    private static readonly ConditionalWeakTable<ThingWithComps, EquippableHolder> EquippableCache = new();

    private static AccessTools.FieldRef<VerbTracker, List<Verb>>? verbsRef;
    private static AccessTools.FieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>? effectersRef;
    private static AccessTools.FieldRef<ThingWithComps, List<ThingComp>>? compsRef;
    private static AccessTools.FieldRef<List<ThingComp>, int>? compsVersionRef;

    private static MethodInfo? mVerbsTick;
    private static MethodInfo? mVerbTick;
    private static volatile bool verbsFastPathSafe = true;

    public static void Install(Harmony harmony)
    {
        verbsRef = ReflectionUtil.TryFieldRef<VerbTracker, List<Verb>>("verbs")
            ?? throw new InvalidOperationException("VerbTracker.verbs not found.");
        effectersRef = ReflectionUtil.TryFieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters")
            ?? throw new InvalidOperationException("Verb.maintainedEffecters not found.");
        compsRef = ReflectionUtil.TryFieldRef<ThingWithComps, List<ThingComp>>("comps")
            ?? throw new InvalidOperationException("ThingWithComps.comps not found.");
        compsVersionRef = ReflectionUtil.TryListVersionRef<ThingComp>()
            ?? throw new InvalidOperationException("List<ThingComp>._version not found.");

        MethodInfo equipTick = AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.EquipmentTrackerTick))
            ?? throw new InvalidOperationException("Pawn_EquipmentTracker.EquipmentTrackerTick not found.");
        mVerbsTick = AccessTools.DeclaredMethod(typeof(VerbTracker), nameof(VerbTracker.VerbsTick))
            ?? throw new InvalidOperationException("VerbTracker.VerbsTick not found.");
        mVerbTick = AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.VerbTick))
            ?? throw new InvalidOperationException("Verb.VerbTick not found.");

        string baseId = FeatureRegistry.Get(FeatureId.IdleEquipmentAndVerb).SubId;

        var hEquip = new Harmony(baseId + ".equip");
        hEquip.Patch(equipTick, prefix: new HarmonyMethod(typeof(IdleEquipmentAndVerbOpt), nameof(EquipmentTrackerTickPrefix)) { priority = Priority.Low });
        CompatManager.RegisterGuard(
            FeatureId.IdleEquipmentAndVerb,
            equipTick,
            GuardMode.StepAsideOnTranspilerOrLowerPrefix,
            allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
            subHarmony: hEquip);

        var hVerbs = new Harmony(baseId + ".verbs");
        hVerbs.Patch(mVerbsTick, prefix: new HarmonyMethod(typeof(IdleEquipmentAndVerbOpt), nameof(VerbsTickPrefix)));
        CompatManager.RegisterGuard(FeatureId.IdleEquipmentAndVerb, mVerbsTick, GuardMode.StepAsideOnConflict, subHarmony: hVerbs);
        CompatManager.RegisterGuard(FeatureId.IdleEquipmentAndVerb, mVerbTick, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hVerbs);

        RefreshVerbCompat();
        CompatManager.OnAuditCompleted += RefreshVerbCompat;
    }

    private static void RefreshVerbCompat()
    {
        verbsFastPathSafe = !ReflectionUtil.HasForeignPatch(mVerbsTick) && !ReflectionUtil.HasForeignPatch(mVerbTick);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CompEquippable? GetCachedEquippable(ThingWithComps eq)
    {
        List<ThingComp>? comps = compsRef!(eq);
        if (comps == null)
        {
            return null;
        }

        EquippableHolder holder = EquippableCache.GetOrCreateValue(eq);
        int ver = compsVersionRef!(comps);
        if (ReferenceEquals(Volatile.Read(ref holder.CompsList), comps) && Volatile.Read(ref holder.CompsVersion) == ver)
        {
            return Volatile.Read(ref holder.Comp);
        }

        CompEquippable? found = null;
        for (int i = 0; i < comps.Count; i++)
        {
            if (comps[i] is CompEquippable ce)
            {
                found = ce;
                break;
            }
        }
        Volatile.Write(ref holder.Comp, found);
        Volatile.Write(ref holder.CompsList, comps);
        Volatile.Write(ref holder.CompsVersion, ver);
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TickTrackerIfActive(VerbTracker tracker)
    {
        List<Verb>? verbs = verbsRef!(tracker);
        if (verbs == null || verbs.Count == 0)
        {
            return false;
        }

        bool anyActive = false;
        for (int i = 0; i < verbs.Count; i++)
        {
            Verb v = verbs[i];
            if (v.state == VerbState.Bursting || effectersRef!(v).Count > 0)
            {
                v.VerbTick();
                anyActive = true;
            }
        }
        return anyActive;
    }

    private static bool EquipmentTrackerTickPrefix(Pawn_EquipmentTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.IdleEquipmentAndVerb))
        {
            return true;
        }

        try
        {
            List<ThingWithComps> list = __instance.AllEquipmentListForReading;
            int count = list.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.IdleEquipmentAndVerb);
                return false;
            }

            bool anyActive = false;
            bool fastVerbs = verbsFastPathSafe;
            for (int i = 0; i < count; i++)
            {
                ThingWithComps eq = list[i];
                if (eq.def.tickerType == TickerType.Normal)
                {
                    continue;
                }
                CompEquippable? ce = GetCachedEquippable(eq);
                if (ce != null)
                {
                    if (fastVerbs)
                    {
                        if (TickTrackerIfActive(ce.verbTracker))
                        {
                            anyActive = true;
                        }
                    }
                    else
                    {
                        ce.verbTracker.VerbsTick();
                        anyActive = true;
                    }
                }
            }

            if (anyActive)
            {
                CompatManager.RecordHit(FeatureId.IdleEquipmentAndVerb);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.IdleEquipmentAndVerb);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleEquipmentAndVerb, ex);
            return true;
        }
    }

    private static bool VerbsTickPrefix(VerbTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.IdleEquipmentAndVerb))
        {
            return true;
        }

        try
        {
            if (TickTrackerIfActive(__instance))
            {
                CompatManager.RecordHit(FeatureId.IdleEquipmentAndVerb);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.IdleEquipmentAndVerb);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleEquipmentAndVerb, ex);
            return true;
        }
    }
}
