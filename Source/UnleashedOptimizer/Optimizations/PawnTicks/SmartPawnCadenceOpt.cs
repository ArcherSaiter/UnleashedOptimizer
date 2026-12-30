using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

/// <summary>
/// Eliminates the 1-4 tick zoomed-in TickInterval cadence amplification on calm, sleeping,
/// wild-animal, and world pawns via Priority.Last postfixes (coexisting cleanly with WPP
/// and SlowerPawnTickRate) while keeping drafted, downed, combat, bleeding, burning, and
/// medical pawns at full vanilla 1-tick responsiveness.
/// </summary>
internal static class SmartPawnCadenceOpt
{
    private const int TableSize = 8192;
    private const int TableMask = TableSize - 1;

    private sealed class PawnCadenceSlot
    {
        public Pawn Pawn = null!;
        public long Packed;
    }

    private static readonly PawnCadenceSlot?[] DirectTable = new PawnCadenceSlot?[TableSize];

    public static void Install(Harmony harmony)
    {
        MethodInfo? mUpdateRate = AccessTools.DeclaredPropertyGetter(typeof(Pawn), nameof(Pawn.UpdateRateTicks));
        MethodInfo? mMaxRate = AccessTools.DeclaredPropertyGetter(typeof(Thing), "MaxTickIntervalRate");

        if (mUpdateRate != null)
        {
            harmony.Patch(
                mUpdateRate,
                postfix: new HarmonyMethod(typeof(SmartPawnCadenceOpt), nameof(UpdateRateTicksPostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(FeatureId.SmartPawnCadence, mUpdateRate, GuardMode.ObserveCoexist);
        }

        if (mMaxRate != null)
        {
            harmony.Patch(
                mMaxRate,
                postfix: new HarmonyMethod(typeof(SmartPawnCadenceOpt), nameof(MaxTickIntervalRatePostfix)) { priority = Priority.Last });
            CompatManager.RegisterGuard(FeatureId.SmartPawnCadence, mMaxRate, GuardMode.ObserveCoexist);
        }

        GameLifecycleHooks.OnSessionReset += () => Array.Clear(DirectTable, 0, DirectTable.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUrgentOrCombatPawn(Pawn p)
    {
        if (p.Dead || p.Destroyed || p.Downed || p.Drafted || p.InMentalState || p.IsBurning()
            || p.IsMutant || p.showNamePromptOnTick != -1)
        {
            return true;
        }

        HediffSet? hs = p.health?.hediffSet;
        if (hs != null && hs.BleedRateTotal > 0f)
        {
            return true;
        }

        if (!p.Spawned)
        {
            return false;
        }

        if (p.HostileTo(Faction.OfPlayer) || p.MentalStateDef != null)
        {
            return true;
        }

        Stance? curStance = p.stances?.curStance;
        if (curStance != null && curStance.StanceBusy)
        {
            return true;
        }

        JobDef? jd = p.CurJobDef;
        if (jd != null && (jd == JobDefOf.AttackMelee
            || jd == JobDefOf.AttackStatic
            || jd == JobDefOf.Wait_Combat
            || jd == JobDefOf.Flee
            || jd == JobDefOf.FleeAndCower
            || jd == JobDefOf.Rescue
            || jd == JobDefOf.TendPatient
            || jd == JobDefOf.ExtinguishSelf
            || jd == JobDefOf.BeatFire
            || jd == JobDefOf.Hunt
            || jd == JobDefOf.PredatorHunt))
        {
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeTargetRate(Pawn p, UnleashedOptimizerSettings s)
    {
        if (IsUrgentOrCombatPawn(p))
        {
            return 0;
        }

        // World pawns (unspawned, off-map)
        if (!p.Spawned && p.MapHeld == null)
        {
            int wr = s.WorldPawnIntervalRate;
            return wr > 15 ? wr : 0;
        }

        if (!p.Spawned)
        {
            return 0;
        }

        // Wild animals (non-faction, non-hostile, not designated for hunting)
        if (p.RaceProps.Animal && p.Faction == null)
        {
            int ar = s.WildAnimalTickRate;
            if (ar <= 15)
            {
                return 0;
            }
            Map? map = p.Map;
            if (map != null
                && map.designationManager.AnySpawnedDesignationOfDef(DesignationDefOf.Hunt)
                && map.designationManager.DesignationOn(p, DesignationDefOf.Hunt) != null)
            {
                return 0;
            }
            return ar;
        }

        // Sleeping / resting pawns
        if (!p.Awake())
        {
            int sr = s.SleepingPawnTickRate;
            return sr > 1 ? sr : 0;
        }

        // Calm colonists, slaves, prisoners, mechs, tamed animals
        int calm = s.CalmPawnTickRate;
        if (p.RaceProps.Animal)
        {
            return calm > 15 ? calm : 0;
        }
        return calm > 1 ? calm : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Pack(int tick, int rate)
    {
        return ((long)tick << 32) | (long)(uint)rate;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetCachedOrComputeRate(Pawn p, UnleashedOptimizerSettings s)
    {
        int slotIdx = p.thingIDNumber & TableMask;
        PawnCadenceSlot? slot = Volatile.Read(ref DirectTable[slotIdx]);

        if (p.Destroyed)
        {
            if (slot != null && ReferenceEquals(slot.Pawn, p))
            {
                Volatile.Write(ref DirectTable[slotIdx], null);
            }
            return 0;
        }

        int now = GenTicks.TicksGame;
        if (slot != null && ReferenceEquals(slot.Pawn, p))
        {
            long packed = Volatile.Read(ref slot.Packed);
            int cachedTick = (int)(packed >> 32);
            int cachedRate = (int)(uint)packed;

            if (cachedTick == now
                || (cachedRate >= 15
                    && (uint)(now - cachedTick) < 4u
                    && !p.Drafted
                    && !p.Dead
                    && !p.Downed
                    && !p.IsMutant
                    && p.showNamePromptOnTick == -1))
            {
                return cachedRate;
            }
        }

        int rate = ComputeTargetRate(p, s);
        long nextPacked = Pack(now, rate);
        if (slot != null && ReferenceEquals(slot.Pawn, p))
        {
            Volatile.Write(ref slot.Packed, nextPacked);
        }
        else
        {
            Volatile.Write(ref DirectTable[slotIdx], new PawnCadenceSlot
            {
                Pawn = p,
                Packed = nextPacked
            });
        }
        return rate;
    }

    private static void UpdateRateTicksPostfix(Pawn __instance, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.SmartPawnCadence))
        {
            return;
        }

        UnleashedOptimizerSettings? s = UnleashedOptimizerMod.Settings;
        if (s == null)
        {
            return;
        }

        try
        {
            int targetRate = GetCachedOrComputeRate(__instance, s);
            if (targetRate > __result)
            {
                __result = targetRate;
                CompatManager.RecordSkip(FeatureId.SmartPawnCadence);
            }
            else
            {
                CompatManager.RecordHit(FeatureId.SmartPawnCadence);
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.SmartPawnCadence, ex);
        }
    }

    private static void MaxTickIntervalRatePostfix(Thing __instance, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.SmartPawnCadence) || __instance is not Pawn p)
        {
            return;
        }

        UnleashedOptimizerSettings? s = UnleashedOptimizerMod.Settings;
        if (s == null
            || (s.CalmPawnTickRate <= __result
                && s.SleepingPawnTickRate <= __result
                && s.WildAnimalTickRate <= __result
                && s.WorldPawnIntervalRate <= __result))
        {
            return;
        }

        try
        {
            int targetRate = GetCachedOrComputeRate(p, s);
            if (targetRate > __result)
            {
                __result = targetRate;
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.SmartPawnCadence, ex);
        }
    }
}
