using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class IdleSocialAndMentalSkipOpt
{
    private static AccessTools.FieldRef<Pawn_InteractionsTracker, Pawn>? interactPawnRef;
    private static AccessTools.FieldRef<Pawn_InteractionsTracker, bool>? wantsInteractRef;
    private static AccessTools.FieldRef<Pawn_InteractionsTracker, int>? lastInteractTimeRef;

    private static AccessTools.FieldRef<MentalBreaker, Pawn>? breakerPawnRef;
    private static AccessTools.FieldRef<MentalBreaker, int>? breakerCooldownRef;

    private static AccessTools.FieldRef<Pawn_RelationsTracker, Pawn>? relationsPawnRef;
    private static AccessTools.FieldRef<Pawn_RelationsTracker, List<DirectPawnRelation>>? relationsDirectRef;
    private static Action<Pawn_RelationsTracker, int>? tickMarriageFn;
    private static Action<Pawn_RelationsTracker, int>? tickBondFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.IdleSocialAndMentalSkip).SubId;

        // Sub-patch A: Pawn_InteractionsTracker
        interactPawnRef = ReflectionUtil.TryFieldRef<Pawn_InteractionsTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_InteractionsTracker.pawn not found.");
        wantsInteractRef = ReflectionUtil.TryFieldRef<Pawn_InteractionsTracker, bool>("wantsRandomInteract")
            ?? throw new InvalidOperationException("Pawn_InteractionsTracker.wantsRandomInteract not found.");
        lastInteractTimeRef = ReflectionUtil.TryFieldRef<Pawn_InteractionsTracker, int>("lastInteractionTime")
            ?? throw new InvalidOperationException("Pawn_InteractionsTracker.lastInteractionTime not found.");

        MethodInfo? interactTick = AccessTools.DeclaredMethod(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.InteractionsTrackerTickInterval), new[] { typeof(int) });
        if (interactTick != null)
        {
            var hInt = new Harmony(baseId + ".interactions");
            hInt.Patch(interactTick, prefix: new HarmonyMethod(typeof(IdleSocialAndMentalSkipOpt), nameof(InteractionsPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(FeatureId.IdleSocialAndMentalSkip, interactTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hInt);
        }

        // Sub-patch B: MentalBreaker
        breakerPawnRef = ReflectionUtil.TryFieldRef<MentalBreaker, Pawn>("pawn")
            ?? throw new InvalidOperationException("MentalBreaker.pawn not found.");
        breakerCooldownRef = ReflectionUtil.TryFieldRef<MentalBreaker, int>("ticksUntilCanDoMentalBreak")
            ?? throw new InvalidOperationException("MentalBreaker.ticksUntilCanDoMentalBreak not found.");

        MethodInfo? breakerTick = AccessTools.DeclaredMethod(typeof(MentalBreaker), nameof(MentalBreaker.MentalBreakerTickInterval), new[] { typeof(int) });
        if (breakerTick != null)
        {
            var hMb = new Harmony(baseId + ".mentalbreaker");
            hMb.Patch(breakerTick, prefix: new HarmonyMethod(typeof(IdleSocialAndMentalSkipOpt), nameof(MentalBreakerPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(FeatureId.IdleSocialAndMentalSkip, breakerTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hMb);
        }

        // Sub-patch C: Pawn_RelationsTracker
        relationsPawnRef = ReflectionUtil.TryFieldRef<Pawn_RelationsTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_RelationsTracker.pawn not found.");
        relationsDirectRef = ReflectionUtil.TryFieldRef<Pawn_RelationsTracker, List<DirectPawnRelation>>("directRelations");
        MethodInfo? mMarriage = AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), "Tick_CheckStartMarriageCeremony", new[] { typeof(int) });
        MethodInfo? mBond = AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), "Tick_CheckDevelopBondRelation", new[] { typeof(int) });
        MethodInfo? relTick = AccessTools.DeclaredMethod(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.RelationsTrackerTickInterval), new[] { typeof(int) });

        if (relTick != null && mMarriage != null && mBond != null)
        {
            tickMarriageFn = (Action<Pawn_RelationsTracker, int>)mMarriage.CreateDelegate(typeof(Action<Pawn_RelationsTracker, int>));
            tickBondFn = (Action<Pawn_RelationsTracker, int>)mBond.CreateDelegate(typeof(Action<Pawn_RelationsTracker, int>));

            var hRel = new Harmony(baseId + ".relationsbond");
            hRel.Patch(relTick, prefix: new HarmonyMethod(typeof(IdleSocialAndMentalSkipOpt), nameof(RelationsPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(FeatureId.IdleSocialAndMentalSkip, relTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix, subHarmony: hRel);
        }
    }

    private static bool InteractionsPrefix(Pawn_InteractionsTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdleSocialAndMentalSkip))
        {
            return true;
        }

        try
        {
            if (!wantsInteractRef!(__instance))
            {
                Pawn pawn = interactPawnRef!(__instance);
                if (Find.TickManager.TicksGame <= lastInteractTimeRef!(__instance) + 320 || !pawn.IsHashIntervalTick(60, delta))
                {
                    CompatManager.RecordSkip(FeatureId.IdleSocialAndMentalSkip);
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleSocialAndMentalSkip, ex);
            return true;
        }
    }

    private static bool MentalBreakerPrefix(MentalBreaker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdleSocialAndMentalSkip))
        {
            return true;
        }

        try
        {
            Pawn pawn = breakerPawnRef!(__instance);
            if (pawn.IsHashIntervalTick(150, delta))
            {
                // Run vanilla full check (handles cooldown decrement + mental break evaluation).
                return true;
            }

            ref int cooldown = ref breakerCooldownRef!(__instance);
            if (cooldown > 0 && pawn.Awake())
            {
                cooldown -= delta;
            }

            CompatManager.RecordSkip(FeatureId.IdleSocialAndMentalSkip);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleSocialAndMentalSkip, ex);
            return true;
        }
    }

    private static bool RelationsPrefix(Pawn_RelationsTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdleSocialAndMentalSkip))
        {
            return true;
        }

        try
        {
            Pawn pawn = relationsPawnRef!(__instance);
            if (pawn.Dead || !pawn.Spawned)
            {
                CompatManager.RecordSkip(FeatureId.IdleSocialAndMentalSkip);
                return false;
            }

            if (!pawn.RaceProps.Animal)
            {
                if (pawn.IsHashIntervalTick(1017, delta)
                    && (relationsDirectRef == null || relationsDirectRef(__instance).Count > 0))
                {
                    CompatManager.RecordHit(FeatureId.IdleSocialAndMentalSkip);
                    tickMarriageFn!(__instance, delta);
                }
                else
                {
                    CompatManager.RecordSkip(FeatureId.IdleSocialAndMentalSkip);
                }
            }
            else
            {
                if (pawn.Faction == Faction.OfPlayer
                    && pawn.playerSettings?.RespectedMaster != null
                    && pawn.IsHashIntervalTick(2500, delta))
                {
                    CompatManager.RecordHit(FeatureId.IdleSocialAndMentalSkip);
                    tickBondFn!(__instance, delta);
                }
                else
                {
                    CompatManager.RecordSkip(FeatureId.IdleSocialAndMentalSkip);
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleSocialAndMentalSkip, ex);
            return true;
        }
    }
}
