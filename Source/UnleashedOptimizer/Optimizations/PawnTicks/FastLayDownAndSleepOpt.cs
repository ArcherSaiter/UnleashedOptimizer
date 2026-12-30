using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class FastLayDownAndSleepOpt
{
    private sealed class BedUsableCache
    {
        public Building_Bed? Bed;
        public Map? Map;
        public IntVec3 Pos;
        public Faction? BedFaction;
        public Faction? ActorFaction;
        public GuestStatus? GuestStatus;
        public bool WasInBed;
        public bool Forbidden;
        public bool HasFreeSlot;
        public int OwnerCount;
        public bool Medical;
        public bool ForPrisoners;
        public bool ForSlaves;
        public bool HumanlikeBed;
        public bool ForcePrisoner;
        public int ExpireTick;
    }

    private static readonly ConditionalWeakTable<Pawn, BedUsableCache> BedCache = new();
    private static readonly ConcurrentDictionary<ThingDef, bool> BedHasRestStatCache = new();

    private static AccessTools.FieldRef<List<Hediff>, int>? hediffListVerRef;
    private static Action<Pawn, Building_Bed?>? applyBedThoughtsFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastLayDownAndSleep).SubId;

        hediffListVerRef = ReflectionUtil.TryListVersionRef<Hediff>()
            ?? throw new InvalidOperationException("List<Hediff>._version not found.");

        // Sub-patch A: Toils_LayDown.LayDown fast tickAction
        MethodInfo? mApplyBedThoughts = AccessTools.DeclaredMethod(typeof(Toils_LayDown), "ApplyBedThoughts", new[] { typeof(Pawn), typeof(Building_Bed) });
        MethodInfo? mLayDown = AccessTools.DeclaredMethod(
            typeof(Toils_LayDown),
            nameof(Toils_LayDown.LayDown),
            new[] { typeof(TargetIndex), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(PawnPosture), typeof(bool) });

        if (mApplyBedThoughts != null && mLayDown != null)
        {
            applyBedThoughtsFn = (Action<Pawn, Building_Bed?>)mApplyBedThoughts.CreateDelegate(typeof(Action<Pawn, Building_Bed?>));

            var hLay = new Harmony(baseId + ".laydown");
            hLay.Patch(mLayDown, postfix: new HarmonyMethod(typeof(FastLayDownAndSleepOpt), nameof(LayDownPostfix)));
            CompatManager.RegisterGuard(FeatureId.FastLayDownAndSleep, mLayDown, GuardMode.StepAsideOnConflict, subHarmony: hLay);
            CompatManager.RegisterGuard(FeatureId.FastLayDownAndSleep, AccessTools.DeclaredMethod(typeof(Toils_LayDown), "ApplyBedRelatedEffects"), GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hLay);
            CompatManager.RegisterGuard(FeatureId.FastLayDownAndSleep, AccessTools.DeclaredMethod(typeof(RestUtility), nameof(RestUtility.CanFallAsleep)), GuardMode.ObserveCoexist, subHarmony: hLay);
            CompatManager.RegisterGuard(FeatureId.FastLayDownAndSleep, AccessTools.DeclaredMethod(typeof(RestUtility), nameof(RestUtility.ShouldWakeUp)), GuardMode.ObserveCoexist, subHarmony: hLay);
        }

        // Sub-patch B: Toils_Bed.BedNoLongerUsable 15-tick state-validated cache
        MethodInfo? mBedUsable = AccessTools.DeclaredMethod(
            typeof(Toils_Bed),
            nameof(Toils_Bed.BedNoLongerUsable),
            new[] { typeof(Pawn), typeof(Thing), typeof(bool) });
        if (mBedUsable != null)
        {
            var hBed = new Harmony(baseId + ".bedusable");
            hBed.Patch(mBedUsable, prefix: new HarmonyMethod(typeof(FastLayDownAndSleepOpt), nameof(BedNoLongerUsablePrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastLayDownAndSleep,
                mBedUsable,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hBed);
            CompatManager.RegisterGuard(
                FeatureId.FastLayDownAndSleep,
                AccessTools.DeclaredMethod(typeof(RestUtility), nameof(RestUtility.CanUseBedNow)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hBed);
        }

        // Sub-patch C: Zero-comfort-need early exit on GainComfortFromCell/Thing (split sub-harmonies)
        MethodInfo? mComfCell = AccessTools.DeclaredMethod(typeof(PawnUtility), nameof(PawnUtility.GainComfortFromCellIfPossible), new[] { typeof(Pawn), typeof(int), typeof(bool) });
        MethodInfo? mComfThing = AccessTools.DeclaredMethod(typeof(PawnUtility), nameof(PawnUtility.GainComfortFromThingIfPossible), new[] { typeof(Pawn), typeof(Thing), typeof(int) });
        if (mComfCell != null)
        {
            var hComfCell = new Harmony(baseId + ".comfortcell");
            hComfCell.Patch(mComfCell, prefix: new HarmonyMethod(typeof(FastLayDownAndSleepOpt), nameof(GainComfortPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastLayDownAndSleep,
                mComfCell,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hComfCell);
        }
        if (mComfThing != null)
        {
            var hComfThing = new Harmony(baseId + ".comfortthing");
            hComfThing.Patch(mComfThing, prefix: new HarmonyMethod(typeof(FastLayDownAndSleepOpt), nameof(GainComfortPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastLayDownAndSleep,
                mComfThing,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hComfThing);
        }

        CompatManager.OnAuditCompleted += BedHasRestStatCache.Clear;
        GameLifecycleHooks.OnSessionReset += BedHasRestStatCache.Clear;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BedDefHasRestStat(ThingDef def)
    {
        return BedHasRestStatCache.GetOrAdd(def, static d => d.statBases.StatListContains(StatDefOf.BedRestEffectiveness));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyNaturallyHealingInjury(Pawn pawn)
    {
        HediffSet? hs = pawn.health?.hediffSet;
        if (hs == null)
        {
            return false;
        }
        List<Hediff> hediffs = hs.hediffs;
        bool anyInjury = false;
        for (int i = 0; i < hediffs.Count; i++)
        {
            if (hediffs[i] is Hediff_Injury)
            {
                anyInjury = true;
                break;
            }
        }
        if (!anyInjury)
        {
            return false;
        }
        foreach (BodyPartRecord _ in hs.GetNaturallyHealingInjuredParts())
        {
            return true;
        }
        return false;
    }

    private static void LayDownPostfix(
        Toil? __result,
        TargetIndex bedOrRestSpotIndex,
        bool lookForOtherJobs,
        bool canSleep,
        bool gainRestAndHealth)
    {
        if (__result == null || !CompatManager.IsActive(FeatureId.FastLayDownAndSleep))
        {
            return;
        }

        Action? origTick = __result.tickAction;
        if (origTick == null)
        {
            return;
        }

        Thing? cachedTarget = null;
        Building_Bed? cachedBed = null;
        float cachedRestEff = -1f;
        int nextRestEffTick = -1;
        int nextSleepCheckTick = -1;
        int lastHediffVer = -1;

        __result.tickAction = () =>
        {
            if (!CompatManager.IsActive(FeatureId.FastLayDownAndSleep))
            {
                origTick();
                return;
            }

            try
            {
                Pawn actor = __result.actor;
                Job? curJob = actor.CurJob;
                JobDriver? curDriver = actor.jobs?.curDriver;
                if (curJob == null || curDriver == null)
                {
                    origTick();
                    return;
                }

                int now = GenTicks.TicksGame;
                Thing? targetThing = curJob.GetTarget(bedOrRestSpotIndex).Thing;
                if (!ReferenceEquals(targetThing, cachedTarget))
                {
                    cachedTarget = targetThing;
                    cachedBed = targetThing as Building_Bed;
                    nextRestEffTick = -1;
                }
                Building_Bed? bed = cachedBed;

                List<Hediff>? hediffs = actor.health?.hediffSet?.hediffs;
                int hVer = hediffs != null ? hediffListVerRef!(hediffs) : 0;
                bool needSleepCheck = now >= nextSleepCheckTick || hVer != lastHediffVer;

                if (!curDriver.asleep)
                {
                    if (canSleep && (needSleepCheck || curJob.forceSleep))
                    {
                        lastHediffVer = hVer;
                        nextSleepCheckTick = now + 10;
                        if ((curJob.forceSleep || RestUtility.CanFallAsleep(actor))
                            && (actor.ageTracker.CurLifeStage.canVoluntarilySleep || curJob.startInvoluntarySleep))
                        {
                            curDriver.asleep = true;
                            curJob.startInvoluntarySleep = false;
                        }
                    }
                }
                else if (!canSleep)
                {
                    curDriver.asleep = false;
                }
                else if (!curJob.forceSleep && (needSleepCheck || (actor.needs?.rest != null && actor.needs.rest.CurLevel >= 0.99f)))
                {
                    lastHediffVer = hVer;
                    nextSleepCheckTick = now + 10;
                    if (RestUtility.ShouldWakeUp(actor))
                    {
                        curDriver.asleep = false;
                    }
                }

                if (actor.needs?.comfort != null && actor.Spawned && actor.IsHashIntervalTick(15))
                {
                    actor.GainComfortFromCellIfPossible(1);
                }

                if (curDriver.asleep && gainRestAndHealth && actor.needs?.rest != null)
                {
                    if (now >= nextRestEffTick || cachedRestEff < 0f)
                    {
                        cachedRestEff = (bed == null || !BedDefHasRestStat(bed.def))
                            ? StatDefOf.BedRestEffectiveness.valueIfMissing
                            : bed.GetStatValue(StatDefOf.BedRestEffectiveness, applyPostProcess: true, 15);
                        nextRestEffTick = now + 30;
                    }
                    actor.needs.rest.TickResting(cachedRestEff);
                }

                if (actor.IsHashIntervalTick(100))
                {
                    Thing spawnedParentOrMe = actor.SpawnedParentOrMe;
                    if (spawnedParentOrMe != null && !spawnedParentOrMe.Position.Fogged(spawnedParentOrMe.Map))
                    {
                        if (curDriver.asleep && !actor.RaceProps.IsMechanoid)
                        {
                            FleckDef fleckDef = FleckDefOf.SleepZ;
                            float velocitySpeed = 0.42f;
                            DevelopmentalStage stage = actor.ageTracker.CurLifeStage.developmentalStage;
                            if (stage == DevelopmentalStage.Baby || stage == DevelopmentalStage.Newborn)
                            {
                                fleckDef = FleckDefOf.SleepZ_Tiny;
                                velocitySpeed = 0.25f;
                            }
                            else if (stage == DevelopmentalStage.Child)
                            {
                                fleckDef = FleckDefOf.SleepZ_Small;
                                velocitySpeed = 0.33f;
                            }
                            FleckMaker.ThrowMetaIcon(spawnedParentOrMe.Position, spawnedParentOrMe.Map, fleckDef, velocitySpeed);
                        }
                        if (gainRestAndHealth && HasAnyNaturallyHealingInjury(actor))
                        {
                            FleckMaker.ThrowMetaIcon(spawnedParentOrMe.Position, spawnedParentOrMe.Map, FleckDefOf.HealingCross);
                        }
                    }
                }

                if (actor.mindState != null
                    && actor.mindState.applyBedThoughtsTick != 0
                    && actor.mindState.applyBedThoughtsTick <= now)
                {
                    applyBedThoughtsFn!(actor, bed);
                    actor.mindState.applyBedThoughtsTick += 60000;
                    actor.mindState.applyBedThoughtsOnLeave = true;
                }

                if (ModsConfig.IdeologyActive
                    && bed != null
                    && actor.IsHashIntervalTick(2500)
                    && !actor.Awake()
                    && (actor.IsFreeColonist || actor.IsPrisonerOfColony)
                    && !actor.IsSlaveOfColony
                    && actor.needs?.mood?.thoughts?.memories != null)
                {
                    Room? room = bed.GetRoom();
                    if (room != null && !room.PsychologicallyOutdoors)
                    {
                        bool foundSlave = false;
                        foreach (Building_Bed bedItem in room.ContainedBeds)
                        {
                            foreach (Pawn occupant in bedItem.CurOccupants)
                            {
                                if (occupant != actor && !occupant.Awake() && occupant.IsSlave && !LovePartnerRelationUtility.LovePartnerRelationExists(actor, occupant))
                                {
                                    actor.needs.mood.thoughts.memories.TryGainMemory(ThoughtDefOf.SleptInRoomWithSlave);
                                    foundSlave = true;
                                    break;
                                }
                            }
                            if (foundSlave)
                            {
                                break;
                            }
                        }
                    }
                }

                if (lookForOtherJobs && actor.IsHashIntervalTick(211))
                {
                    actor.jobs!.CheckForJobOverride();
                }

                CompatManager.RecordSkip(FeatureId.FastLayDownAndSleep);
            }
            catch (Exception ex)
            {
                CompatManager.ReportRuntimeError(FeatureId.FastLayDownAndSleep, ex);
                origTick();
            }
        };
    }

    private static bool BedNoLongerUsablePrefix(Pawn actor, Thing bedThing, bool forcePrisoner, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastLayDownAndSleep))
        {
            return true;
        }

        try
        {
            if (actor == null)
            {
                return true;
            }
            if (actor.BeingTransportedOnGravship)
            {
                CompatManager.RecordSkip(FeatureId.FastLayDownAndSleep);
                __result = false;
                return false;
            }
            if (bedThing is not Building_Bed bed)
            {
                return true;
            }
            if (!actor.Spawned || actor.Dead || actor.Destroyed || !bed.Spawned || bed.Destroyed)
            {
                return true;
            }

            Map? map = actor.Map;
            if (map == null || !ReferenceEquals(bed.Map, map))
            {
                return true;
            }
            if (ModsConfig.OdysseyActive && actor.HarmedByVacuum && map.Biome != null && map.Biome.inVacuum)
            {
                return true;
            }

            int now = GenTicks.TicksGame;
            bool inBed = actor.CurrentBed() == bed;
            int ownerCount = bed.OwnersForReading?.Count ?? 0;
            bool forbidden = actor.IsColonist && !bed.ForPrisoners && bed.IsForbidden(actor);
            bool hasFreeSlot = bed.AnyUnoccupiedSleepingSlot;

            BedUsableCache c = BedCache.GetOrCreateValue(actor);
            if (now < c.ExpireTick
                && ReferenceEquals(c.Bed, bed)
                && ReferenceEquals(c.Map, map)
                && (actor.Position == c.Pos || (!inBed && !c.WasInBed && !bed.OccupiedRect().Contains(actor.Position)))
                && inBed == c.WasInBed
                && hasFreeSlot == c.HasFreeSlot
                && ownerCount == c.OwnerCount
                && forbidden == c.Forbidden
                && !bed.IsBurning()
                && bed.Medical == c.Medical
                && bed.ForPrisoners == c.ForPrisoners
                && bed.ForSlaves == c.ForSlaves
                && bed.def.building.bed_humanlike == c.HumanlikeBed
                && ReferenceEquals(bed.Faction, c.BedFaction)
                && ReferenceEquals(actor.Faction, c.ActorFaction)
                && actor.GuestStatus == c.GuestStatus
                && forcePrisoner == c.ForcePrisoner)
            {
                CompatManager.RecordSkip(FeatureId.FastLayDownAndSleep);
                __result = false;
                return false;
            }

            GuestStatus? guestOverride = forcePrisoner ? GuestStatus.Prisoner : null;
            bool unusable = !RestUtility.CanUseBedNow(
                bed,
                actor,
                checkSocialProperness: false,
                allowMedBedEvenIfSetToNoCare: false,
                guestStatusOverride: guestOverride);

            if (!unusable && actor.Spawned && bed.Spawned && ReferenceEquals(bed.Map, map) && !bed.IsBurning())
            {
                c.Bed = bed;
                c.Map = map;
                c.Pos = actor.Position;
                c.BedFaction = bed.Faction;
                c.ActorFaction = actor.Faction;
                c.GuestStatus = actor.GuestStatus;
                c.WasInBed = inBed;
                c.HasFreeSlot = hasFreeSlot;
                c.Forbidden = forbidden;
                c.OwnerCount = ownerCount;
                c.Medical = bed.Medical;
                c.ForPrisoners = bed.ForPrisoners;
                c.ForSlaves = bed.ForSlaves;
                c.HumanlikeBed = bed.def.building.bed_humanlike;
                c.ForcePrisoner = forcePrisoner;
                c.ExpireTick = now + (bed.Medical ? 15 : 45);
            }

            CompatManager.RecordHit(FeatureId.FastLayDownAndSleep);
            __result = unusable;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastLayDownAndSleep, ex);
            return true;
        }
    }

    private static bool GainComfortPrefix(Pawn p)
    {
        if (!CompatManager.IsActive(FeatureId.FastLayDownAndSleep))
        {
            return true;
        }

        if (p?.needs?.comfort == null)
        {
            CompatManager.RecordSkip(FeatureId.FastLayDownAndSleep);
            return false;
        }
        return true;
    }
}
