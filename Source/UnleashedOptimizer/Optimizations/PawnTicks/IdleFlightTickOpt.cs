using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class IdleFlightTickOpt
{
    private static AccessTools.FieldRef<Pawn_FlightTracker, Pawn>? pawnRef;
    private static AccessTools.FieldRef<Pawn_FlightTracker, int>? flightCooldownRef;
    private static AccessTools.FieldRef<Pawn_FlightTracker, AnimationDef?>? playingRef;
    private static Func<Pawn_FlightTracker, int>? getFlightStateInt;

    public static void Install(Harmony harmony)
    {
        pawnRef = ReflectionUtil.TryFieldRef<Pawn_FlightTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_FlightTracker.pawn not found.");
        flightCooldownRef = ReflectionUtil.TryFieldRef<Pawn_FlightTracker, int>("flightCooldownTicks")
            ?? throw new InvalidOperationException("Pawn_FlightTracker.flightCooldownTicks not found.");
        playingRef = ReflectionUtil.TryFieldRef<Pawn_FlightTracker, AnimationDef?>("playing")
            ?? throw new InvalidOperationException("Pawn_FlightTracker.playing not found.");

        FieldInfo flightStateField = AccessTools.Field(typeof(Pawn_FlightTracker), "flightState")
            ?? throw new InvalidOperationException("Pawn_FlightTracker.flightState not found.");
        if (flightStateField.FieldType.GetEnumUnderlyingType() != typeof(int))
        {
            throw new InvalidOperationException("Pawn_FlightTracker.flightState underlying type is not Int32.");
        }

        // Emit a zero-boxing getter for the private nested enum FlightState.
        var dm = new DynamicMethod(
            "UO_GetFlightStateInt",
            typeof(int),
            new[] { typeof(Pawn_FlightTracker) },
            typeof(Pawn_FlightTracker),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, flightStateField);
        il.Emit(OpCodes.Ret);
        getFlightStateInt = (Func<Pawn_FlightTracker, int>)dm.CreateDelegate(typeof(Func<Pawn_FlightTracker, int>));

        MethodInfo flightTick = AccessTools.DeclaredMethod(typeof(Pawn_FlightTracker), nameof(Pawn_FlightTracker.FlightTick))
            ?? throw new InvalidOperationException("Pawn_FlightTracker.FlightTick not found.");
        MethodInfo? checkAnim = AccessTools.DeclaredMethod(typeof(Pawn_FlightTracker), "CheckFlyAnimation");

        harmony.Patch(flightTick, prefix: new HarmonyMethod(typeof(IdleFlightTickOpt), nameof(FlightTickPrefix)));

        CompatManager.RegisterGuard(FeatureId.IdleFlightTick, flightTick, GuardMode.StepAsideOnConflict);
        if (checkAnim != null)
        {
            CompatManager.RegisterGuard(FeatureId.IdleFlightTick, checkAnim, GuardMode.StepAsideOnAnyForeignPatch);
        }
    }

    private static bool FlightTickPrefix(Pawn_FlightTracker __instance)
    {
        if (!CompatManager.IsActive(FeatureId.IdleFlightTick))
        {
            return true;
        }

        try
        {
            if (getFlightStateInt!(__instance) != 0
                || playingRef!(__instance) != null
                || flightCooldownRef!(__instance) > 0)
            {
                CompatManager.RecordHit(FeatureId.IdleFlightTick);
                return true;
            }

            Pawn p = pawnRef!(__instance);
            if (p.CurJob != null && p.CurJob.flying)
            {
                CompatManager.RecordHit(FeatureId.IdleFlightTick);
                return true;
            }

            CompatManager.RecordSkip(FeatureId.IdleFlightTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdleFlightTick, ex);
            return true;
        }
    }
}
