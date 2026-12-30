using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class IdleStanceAndStunOpt
{
    private static AccessTools.FieldRef<StunHandler, int>? stunTicksLeftRef;
    private static AccessTools.FieldRef<StunHandler, Effecter>? empEffecterRef;
    private static AccessTools.FieldRef<StunHandler, Dictionary<DamageDef, int>>? adaptationDictRef;
    private static AccessTools.FieldRef<StunHandler, bool>? disableRotationRef;

    private static AccessTools.FieldRef<StaggerHandler, int>? staggerTicksLeftRef;
    private static AccessTools.FieldRef<StaggerHandler, int>? staggerEffectTicksLeftRef;
    private static AccessTools.FieldRef<StaggerHandler, Effecter>? staggerEffecterRef;

    [ThreadStatic]
    private static List<DamageDef>? tlPruneKeys;

    public static void Install(Harmony harmony)
    {
        stunTicksLeftRef = ReflectionUtil.TryFieldRef<StunHandler, int>("stunTicksLeft")
            ?? throw new InvalidOperationException("StunHandler.stunTicksLeft not found.");
        empEffecterRef = ReflectionUtil.TryFieldRef<StunHandler, Effecter>("empEffecter")
            ?? throw new InvalidOperationException("StunHandler.empEffecter not found.");
        adaptationDictRef = ReflectionUtil.TryFieldRef<StunHandler, Dictionary<DamageDef, int>>("adaptationTicksLeft")
            ?? throw new InvalidOperationException("StunHandler.adaptationTicksLeft not found.");
        disableRotationRef = ReflectionUtil.TryFieldRef<StunHandler, bool>("disableRotation")
            ?? throw new InvalidOperationException("StunHandler.disableRotation not found.");

        staggerTicksLeftRef = ReflectionUtil.TryFieldRef<StaggerHandler, int>("staggerTicksLeft")
            ?? throw new InvalidOperationException("StaggerHandler.staggerTicksLeft not found.");
        staggerEffectTicksLeftRef = ReflectionUtil.TryFieldRef<StaggerHandler, int>("staggerEffectTicksLeft")
            ?? throw new InvalidOperationException("StaggerHandler.staggerEffectTicksLeft not found.");
        staggerEffecterRef = ReflectionUtil.TryFieldRef<StaggerHandler, Effecter>("effecter")
            ?? throw new InvalidOperationException("StaggerHandler.effecter not found.");

        MethodInfo stanceTick = AccessTools.DeclaredMethod(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.StanceTrackerTick))
            ?? throw new InvalidOperationException("Pawn_StanceTracker.StanceTrackerTick not found.");
        MethodInfo stunTick = AccessTools.DeclaredMethod(typeof(StunHandler), nameof(StunHandler.StunHandlerTick))
            ?? throw new InvalidOperationException("StunHandler.StunHandlerTick not found.");
        MethodInfo staggerTick = AccessTools.DeclaredMethod(typeof(StaggerHandler), nameof(StaggerHandler.StaggerHandlerTick))
            ?? throw new InvalidOperationException("StaggerHandler.StaggerHandlerTick not found.");
        MethodInfo? mobileTick = AccessTools.DeclaredMethod(typeof(Stance), nameof(Stance.StanceTick));
        MethodInfo? stanceBusy = AccessTools.PropertyGetter(typeof(Stance), nameof(Stance.StanceBusy));

        harmony.Patch(stanceTick, prefix: new HarmonyMethod(typeof(IdleStanceAndStunOpt), nameof(StanceTrackerTickPrefix)) { priority = Priority.Low });
        harmony.Patch(stunTick, postfix: new HarmonyMethod(typeof(IdleStanceAndStunOpt), nameof(StunHandlerTickPostfix)));

        CompatManager.RegisterGuard(FeatureId.IdleStanceAndStun, stanceTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);
        CompatManager.RegisterGuard(FeatureId.IdleStanceAndStun, stunTick, GuardMode.StepAsideOnAnyForeignPatch);
        CompatManager.RegisterGuard(FeatureId.IdleStanceAndStun, staggerTick, GuardMode.StepAsideOnAnyForeignPatch);
        if (mobileTick != null)
        {
            CompatManager.RegisterGuard(FeatureId.IdleStanceAndStun, mobileTick, GuardMode.StepAsideOnAnyForeignPatch);
        }
        if (stanceBusy != null)
        {
            CompatManager.RegisterGuard(FeatureId.IdleStanceAndStun, stanceBusy, GuardMode.StepAsideOnAnyForeignPatch);
        }
    }

    private static void StunHandlerTickPostfix(StunHandler __instance)
    {
        if (!CompatManager.IsActive(FeatureId.IdleStanceAndStun))
        {
            return;
        }

        try
        {
            Dictionary<DamageDef, int>? dict = adaptationDictRef!(__instance);
            if (dict == null || dict.Count == 0)
            {
                return;
            }

            List<DamageDef>? toRemove = null;
            foreach (KeyValuePair<DamageDef, int> kv in dict)
            {
                if (kv.Value <= 0)
                {
                    (toRemove ??= tlPruneKeys ??= new List<DamageDef>(4)).Add(kv.Key);
                }
            }

            if (toRemove != null && toRemove.Count > 0)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    dict.Remove(toRemove[i]);
                }
                toRemove.Clear();
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleStanceAndStun, ex);
        }
    }

    private static bool StanceTrackerTickPrefix(Pawn_StanceTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.IdleStanceAndStun))
        {
            return true;
        }

        try
        {
            Stance? cur = __instance.curStance;
            if (cur == null || cur.GetType() != typeof(Stance_Mobile))
            {
                CompatManager.RecordHit(FeatureId.IdleStanceAndStun);
                return true;
            }

            StunHandler stunner = __instance.stunner;
            if (stunTicksLeftRef!(stunner) > 0
                || empEffecterRef!(stunner) != null
                || disableRotationRef!(stunner)
                || (adaptationDictRef!(stunner) is { Count: > 0 }))
            {
                CompatManager.RecordHit(FeatureId.IdleStanceAndStun);
                return true;
            }

            StaggerHandler stagger = __instance.stagger;
            if (staggerTicksLeftRef!(stagger) > 0
                || staggerEffectTicksLeftRef!(stagger) > 0
                || staggerEffecterRef!(stagger) != null)
            {
                CompatManager.RecordHit(FeatureId.IdleStanceAndStun);
                return true;
            }

            // Only remaining condition for FullBodyBusy when stunTicksLeft <= 0 and Stance_Mobile is Hypnotized.
            if (ModsConfig.AnomalyActive && stunner.Hypnotized)
            {
                __instance.lastTickFullBodyBusy = GenTicks.TicksGame;
            }

            CompatManager.RecordSkip(FeatureId.IdleStanceAndStun);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleStanceAndStun, ex);
            return true;
        }
    }
}
