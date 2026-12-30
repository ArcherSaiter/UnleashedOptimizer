using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Stats;

internal static class TieredStatCacheOpt
{
    private const byte TierBypass = 0;
    private const byte TierShort = 1;
    private const byte TierEvent = 2;
    private const byte TierSlowEvent = 3;
    private const byte TierDeterioration = 4;

    private const int SlotCount = 64;
    private const int SlotMask = SlotCount - 1;

    private struct CacheSlot
    {
        public int Seq;
        public int StatIndex;
        public int Tick;
        public int Epoch;
        public int IdeoCacheId;
        public int GlobalGen;
        public float Value;
    }

    private sealed class ThingStatTable
    {
        public int Epoch = 1;
        public readonly CacheSlot[] Slots = new CacheSlot[SlotCount];
    }

    private struct CallState
    {
        public bool ShouldStore;
        public bool DepthEntered;
        public bool BypassEntered;
        public StatDef Stat;
        public Thing Thing;
        public int CapturedEpoch;
        public int CapturedIdeoId;
        public int CapturedGlobalGen;
    }

    private static readonly HashSet<Type> BypassStatParts = new()
    {
        typeof(StatPart_GearAndInventoryMass),
        typeof(StatPart_UnfinishedThingIngredientsMass),
        typeof(StatPart_TerrainMoveSpeed),
        typeof(StatPart_Health),
        typeof(StatPart_ReloadMarketValue),
        typeof(StatPart_ContentsBeauty),
        typeof(StatPart_CorpseCasket),
        typeof(StatPart_IsCorpseFresh),
        typeof(StatPart_MaxChanceIfRotting),
        typeof(StatPart_PlantGrowthNutritionFactor),
        typeof(StatPart_WorkTableUnpowered),
        typeof(StatPart_WorkTableOutdoors),
        typeof(StatPart_WorkTableTemperature),
        typeof(StatPart_WorkTableRoomRole),
        typeof(StatPart_BedStat),
        typeof(StatPart_NearHarbingerTree),
        typeof(StatPart_ArtificialBuildingsNearbyOffset)
    };

    private static readonly HashSet<Type> ShortTtlStatParts = new()
    {
        typeof(StatPart_Mood),
        typeof(StatPart_Food),
        typeof(StatPart_Rest),
        typeof(StatPart_Resting),
        typeof(StatPart_Pain),
        typeof(StatPart_Glow),
        typeof(StatPart_Outdoors),
        typeof(StatPart_Pollution),
        typeof(StatPart_ToxicFallout),
        typeof(StatPart_NoxiousHaze),
        typeof(StatPart_EnvironmentalEffects),
        typeof(StatPart_RoomStat),
        typeof(StatPart_Deathresting),
        typeof(StatPart_Terror),
        typeof(StatPart_Malnutrition),
        typeof(StatPart_Age),
        typeof(StatPart_AgeOffset),
        typeof(StatPart_FertilityByGenderAge),
        typeof(StatPart_FertilityByHediffs),
        typeof(StatPart_OverseerStatOffset),
        typeof(StatPart_RevenantSpeed),
        typeof(StatPart_ShamblerCrawling),
        typeof(StatPart_ShamblerCorpse),
        typeof(StatPart_BiosculptingSpeedFactor),
        typeof(StatPart_GrowthVatSpeedFactor),
#pragma warning disable CS0612
        typeof(StatPart_Difficulty),
#pragma warning restore CS0612
        typeof(StatPart_Difficulty_ButcherYield),
        typeof(StatPart_Difficulty_FishingYield),
        typeof(StatPart_Difficulty_MiningYield),
        typeof(StatPart_NotCarefullySlaughtered),
        typeof(StatPart_Curve)
    };

    private static readonly HashSet<Type> EventTtlStatParts = new()
    {
        typeof(StatPart_Quality),
        typeof(StatPart_Quality_Offset),
        typeof(StatPart_Stuff),
        typeof(StatPart_BodySize),
        typeof(StatPart_Genes),
        typeof(StatPart_Slave),
        typeof(StatPart_WildManOffset),
        typeof(StatPart_WornByCorpse),
        typeof(StatPart_Biocoded),
        typeof(StatPart_IsFlesh),
        typeof(StatPart_AddedBodyPartsMass),
        typeof(StatPart_NaturalNotMissingBodyPartsCoverage),
        typeof(StatPart_BlindPsychicSensitivityOffset),
        typeof(StatPart_SightPsychicSensitivityOffset),
        typeof(StatPart_PlayerFactionLeader),
        typeof(StatPart_HasRelic),
        typeof(StatPart_RoleConversionPower),
        typeof(StatPart_Trainable),
        typeof(StatPart_LifeStageMaxFood),
        typeof(StatPart_BiostatTotal),
        typeof(StatPart_MetabolismTotal),
        typeof(StatPart_GearStatOffset),
        typeof(StatPart_GearStatFactor),
        typeof(StatPart_WeaponTraitsMarketValueOffset),
        typeof(StatPart_Hyperlinks)
    };

    private static readonly HashSet<Type> SafeStatWorkerSubclasses = new()
    {
        typeof(StatWorker_ShootingAccuracy),
        typeof(StatWorker_MeleeDPS),
        typeof(StatWorker_MeleeAverageDPS),
        typeof(StatWorker_MeleeAverageArmorPenetration),
        typeof(StatWorker_MeleeDamageAmount),
        typeof(StatWorker_MeleeArmorPenetration),
        typeof(StatWorker_CaravanRidingSpeedFactor),
        typeof(StatWorker_SuppressionFallRate),
        typeof(StatWorker_VacuumResistance),
        typeof(StatWorker_Mechanitor),
        typeof(StatWorker_MinimumHandlingSkill),
        typeof(StatWorker_PsyfocusCost),
        typeof(StatWorker_SurgerySuccessChanceFactor),
        typeof(StatWorker_MeatAmount),
        typeof(StatWorker_LeatherAmount),
        typeof(StatWorker_ForagedNutritionPerDay),
        typeof(StatWorker_Wildness),
        typeof(StatWorker_MechEnergyLossPerHP)
    };

    private static readonly HashSet<string> SlowEventStatDefNames = new(StringComparer.Ordinal)
    {
        "ComfyTemperatureMin",
        "ComfyTemperatureMax",
        "MaxNutrition",
        "MentalBreakThreshold",
        "DoorOpenSpeed",
        "FilthRate",
        "CarryWeight",
        "VacuumResistance",
        "MaxHitPoints",
        "PsychicSensitivity"
    };

    private static readonly ConditionalWeakTable<Thing, ThingStatTable> Tables = new();
    private static byte[]? tierByStatIndex;
    private static bool cachedForModdedParts;
    private static readonly object TierLock = new();

    private static AccessTools.FieldRef<StatWorker, StatDef>? statFieldRef;
    private static AccessTools.FieldRef<TraitSet, Pawn>? traitPawnRef;
    private static AccessTools.FieldRef<Pawn_IdeoTracker, Pawn>? ideoPawnRef;
    private static AccessTools.FieldRef<Pawn_AgeTracker, Pawn>? agePawnRef;
    private static AccessTools.FieldRef<Pawn_GuestTracker, Pawn>? guestPawnRef;
    private static AccessTools.FieldRef<PawnCapacitiesHandler, Pawn>? capPawnRef;

    private static int globalStatGen = 1;
    private static int sessionGen = 1;

    [ThreadStatic]
    private static int tlDepth;

    [ThreadStatic]
    private static int tlBypassDepth;

    [ThreadStatic]
    private static Thing? tlLastThing;

    [ThreadStatic]
    private static ThingStatTable? tlLastTable;

    [ThreadStatic]
    private static int tlLastSessionGen;

    public static void Install(Harmony harmony)
    {
        statFieldRef = ReflectionUtil.TryFieldRef<StatWorker, StatDef>("stat")
            ?? throw new InvalidOperationException("StatWorker.stat not found.");
        traitPawnRef = ReflectionUtil.TryFieldRef<TraitSet, Pawn>("pawn");
        ideoPawnRef = ReflectionUtil.TryFieldRef<Pawn_IdeoTracker, Pawn>("pawn");
        agePawnRef = ReflectionUtil.TryFieldRef<Pawn_AgeTracker, Pawn>("pawn");
        guestPawnRef = ReflectionUtil.TryFieldRef<Pawn_GuestTracker, Pawn>("pawn");
        capPawnRef = ReflectionUtil.TryFieldRef<PawnCapacitiesHandler, Pawn>("pawn");

        MethodInfo getValue = AccessTools.DeclaredMethod(
            typeof(StatWorker),
            nameof(StatWorker.GetValue),
            new[] { typeof(Thing), typeof(bool), typeof(int) })
            ?? throw new InvalidOperationException("StatWorker.GetValue(Thing, bool, int) not found.");

        harmony.Patch(
            getValue,
            prefix: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(GetValuePrefix)) { priority = Priority.Low },
            postfix: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(GetValuePostfix)) { priority = Priority.High },
            finalizer: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(GetValueFinalizer)));

        // Guard GetValue(Thing, bool, int) allowing WOWGAG's GppStatCache.
        CompatManager.RegisterGuard(FeatureId.TieredStatCache, getValue, GuardMode.StepAsideOnConflict, allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix);

        MethodInfo? getValueReq = AccessTools.DeclaredMethod(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(StatRequest), typeof(bool) });
        if (getValueReq != null)
        {
            var hReq = new Harmony(FeatureRegistry.Get(FeatureId.TieredStatCache).SubId + ".statreq");
            hReq.Patch(
                getValueReq,
                prefix: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(GetValueReqPrefix)) { priority = Priority.Low },
                postfix: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(GetValuePostfix)) { priority = Priority.High },
                finalizer: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(GetValueFinalizer)));
            CompatManager.RegisterGuard(
                FeatureId.TieredStatCache,
                getValueReq,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hReq);
        }

        // Event-driven invalidators (pure postfixes).
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.DirtyCache)), nameof(OnHediffSetDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_HediffChanged)), nameof(OnHealthDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty)), nameof(OnCapacitiesDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelChanged)), nameof(OnApparelDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded), new[] { typeof(ThingWithComps) }), nameof(OnEquipDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Remove), new[] { typeof(ThingWithComps) }), nameof(OnEquipDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(TraitSet), nameof(TraitSet.GainTrait), new[] { typeof(Trait), typeof(bool) }), nameof(OnTraitDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(TraitSet), nameof(TraitSet.RemoveTrait), new[] { typeof(Trait), typeof(bool) }), nameof(OnTraitDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), "Notify_GenesChanged", new[] { typeof(GeneDef) }), nameof(OnGenesDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.SetIdeo), new[] { typeof(Ideo) }), nameof(OnIdeoDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(SkillRecord), nameof(SkillRecord.DirtyAptitudes)), nameof(OnSkillDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), "RecalculateLifeStageIndex"), nameof(OnAgeDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(InspirationHandler), nameof(InspirationHandler.TryStartInspiration), new[] { typeof(InspirationDef), typeof(string), typeof(bool) }), nameof(OnInspirationDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(InspirationHandler), nameof(InspirationHandler.EndInspiration), new[] { typeof(Inspiration) }), nameof(OnInspirationDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetGuestStatus), new[] { typeof(Faction), typeof(GuestStatus) }), nameof(OnGuestDirty));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(StatWorker), nameof(StatWorker.ClearCacheForThing), new[] { typeof(Thing) }), nameof(OnClearThing));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(StatWorker), nameof(StatWorker.TryClearCache)), nameof(OnClearAll));

        MethodInfo? learn = AccessTools.DeclaredMethod(typeof(SkillRecord), nameof(SkillRecord.Learn), new[] { typeof(float), typeof(bool), typeof(bool) });
        if (learn != null)
        {
            harmony.Patch(
                learn,
                prefix: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(SkillLearnPrefix)),
                postfix: new HarmonyMethod(typeof(TieredStatCacheOpt), nameof(SkillLearnPostfix)));
        }

        GameLifecycleHooks.OnSessionReset += () =>
        {
            Interlocked.Increment(ref globalStatGen);
            Interlocked.Increment(ref sessionGen);
            Volatile.Write(ref tierByStatIndex, null);
        };
        CompatManager.OnAuditCompleted += () =>
        {
            Volatile.Write(ref tierByStatIndex, null);
        };
    }

    private static void PatchPostfix(Harmony harmony, MethodInfo? target, string handler)
    {
        if (target != null)
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(TieredStatCacheOpt), handler));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BumpThing(Thing? t)
    {
        if (t != null && Tables.TryGetValue(t, out ThingStatTable? tbl))
        {
            Interlocked.Increment(ref tbl.Epoch);
        }
    }

    private static void OnHediffSetDirty(HediffSet __instance) => BumpThing(__instance?.pawn);
    private static void OnHealthDirty(Pawn_HealthTracker __instance) => BumpThing(__instance?.hediffSet?.pawn);
    private static void OnCapacitiesDirty(PawnCapacitiesHandler __instance)
    {
        if (__instance != null && capPawnRef != null) BumpThing(capPawnRef(__instance));
    }
    private static void OnApparelDirty(Pawn_ApparelTracker __instance) => BumpThing(__instance?.pawn);
    private static void OnEquipDirty(Pawn_EquipmentTracker __instance) => BumpThing(__instance?.pawn);
    private static void OnTraitDirty(TraitSet __instance)
    {
        if (__instance != null && traitPawnRef != null) BumpThing(traitPawnRef(__instance));
    }
    private static void OnGenesDirty(Pawn_GeneTracker __instance) => BumpThing(__instance?.pawn);
    private static void OnIdeoDirty(Pawn_IdeoTracker __instance)
    {
        if (__instance != null && ideoPawnRef != null) BumpThing(ideoPawnRef(__instance));
    }
    private static void OnSkillDirty(SkillRecord __instance) => BumpThing(__instance?.Pawn);
    private static void OnAgeDirty(Pawn_AgeTracker __instance)
    {
        if (__instance != null && agePawnRef != null) BumpThing(agePawnRef(__instance));
    }
    private static void OnInspirationDirty(InspirationHandler __instance) => BumpThing(__instance?.pawn);
    private static void OnGuestDirty(Pawn_GuestTracker __instance)
    {
        if (__instance != null && guestPawnRef != null) BumpThing(guestPawnRef(__instance));
    }
    private static void OnClearThing(Thing thing) => BumpThing(thing);
    private static void OnClearAll() => Interlocked.Increment(ref globalStatGen);

    private static void SkillLearnPrefix(SkillRecord __instance, out int __state)
    {
        __state = __instance.levelInt;
    }

    private static void SkillLearnPostfix(SkillRecord __instance, int __state)
    {
        if (__instance.levelInt != __state)
        {
            BumpThing(__instance.Pawn);
        }
    }

    private static byte[] EnsureTierTable(bool cacheModdedParts)
    {
        byte[]? arr = Volatile.Read(ref tierByStatIndex);
        if (arr != null && cachedForModdedParts == cacheModdedParts)
        {
            return arr;
        }

        lock (TierLock)
        {
            arr = tierByStatIndex;
            if (arr != null && cachedForModdedParts == cacheModdedParts)
            {
                return arr;
            }

            List<StatDef> all = DefDatabase<StatDef>.AllDefsListForReading;
            int maxIdx = 0;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].index > maxIdx)
                {
                    maxIdx = all[i].index;
                }
            }

            var table = new byte[maxIdx + 16];
            for (int i = 0; i < all.Count; i++)
            {
                StatDef s = all[i];
                table[s.index] = ClassifyStat(s, cacheModdedParts);
            }

            cachedForModdedParts = cacheModdedParts;
            Volatile.Write(ref tierByStatIndex, table);
            return table;
        }
    }

    internal static bool IsSlowEventSafe(StatDef? stat)
    {
        if (stat == null || stat.immutable)
        {
            return false;
        }
        bool cacheModded = UnleashedOptimizerMod.Settings?.CacheModdedStatParts ?? false;
        byte[] tiers = EnsureTierTable(cacheModded);
        ushort idx = stat.index;
        return idx < tiers.Length && tiers[idx] == TierSlowEvent;
    }

    private static byte ClassifyStat(StatDef stat, bool cacheModdedParts)
    {
        if (stat.immutable || stat == StatDefOf.Mass)
        {
            return TierBypass;
        }

        byte tier = TierEvent;
        if (stat.workerClass != typeof(StatWorker))
        {
            if (stat.workerClass == typeof(StatWorker_VacuumResistance))
            {
                tier = TierEvent;
            }
            else if (SafeStatWorkerSubclasses.Contains(stat.workerClass))
            {
                tier = TierShort;
            }
            else
            {
                return TierBypass;
            }
        }

        List<StatPart>? parts = stat.parts;
        if (parts != null && parts.Count > 0)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                StatPart? part = parts[i];
                if (part == null)
                {
                    return TierBypass;
                }
                Type t = part.GetType();
                if (BypassStatParts.Contains(t))
                {
                    return TierBypass;
                }
                if (ShortTtlStatParts.Contains(t))
                {
                    tier = TierShort;
                    continue;
                }
                if (!EventTtlStatParts.Contains(t))
                {
                    if (!cacheModdedParts)
                    {
                        return TierBypass;
                    }
                    tier = TierShort;
                }
            }
        }

        if (stat == StatDefOf.DeteriorationRate && tier != TierBypass)
        {
            return TierDeterioration;
        }

        if (tier == TierEvent && stat.defName != null && SlowEventStatDefNames.Contains(stat.defName))
        {
            return TierSlowEvent;
        }

        return tier;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetIdeoId(Thing thing)
    {
        return thing is Pawn { Ideo: { } ideo } ? ideo.currentCacheId : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetDeteriorationEnvSig(Thing thing)
    {
        unchecked
        {
            if (!thing.Spawned)
            {
                int holderHash = thing.ParentHolder != null ? RuntimeHelpers.GetHashCode(thing.ParentHolder) : 0;
                return (holderHash & 0x7FFFFFF) | (1 << 28);
            }

            Map? map = thing.Map;
            if (map == null)
            {
                return 0;
            }

            IntVec3 pos = thing.Position;
            int sig = (map.uniqueID * 397) ^ (pos.x * 73856093) ^ (pos.z * 19349663);
            if (pos.InBounds(map))
            {
                if (map.roofGrid != null && map.roofGrid.Roofed(pos))
                {
                    sig ^= 1 << 20;
                }
                if (ModsConfig.BiotechActive && map.pollutionGrid != null && map.pollutionGrid.IsPolluted(pos))
                {
                    sig ^= 1 << 21;
                }
            }
            if (map.weatherManager != null && map.weatherManager.RainRate > 0f)
            {
                sig ^= 1 << 22;
            }
            GameConditionManager? gcm = map.gameConditionManager;
            if (gcm != null)
            {
                List<GameCondition>? conds = gcm.ActiveConditions;
                if (conds != null)
                {
                    sig ^= (conds.Count & 0x3F) << 23;
                }
            }
            return sig;
        }
    }

    private static bool GetValueReqPrefix(
        StatWorker __instance,
        StatRequest req,
        bool applyPostProcess,
        ref float __result,
        out CallState __state)
    {
        __state = default;
        if (!CompatManager.IsActive(FeatureId.TieredStatCache))
        {
            return true;
        }
        if (tlDepth != 0
            || tlBypassDepth != 0
            || !req.HasThing
            || req.Thing == null
            || req.Pawn != null
            || req.Faction != null
            || !applyPostProcess)
        {
            return true;
        }
        return GetValuePrefix(__instance, req.Thing, applyPostProcess: true, cacheStaleAfterTicks: -1, ref __result, out __state);
    }

    private static bool GetValuePrefix(
        StatWorker __instance,
        Thing thing,
        bool applyPostProcess,
        int cacheStaleAfterTicks,
        ref float __result,
        out CallState __state)
    {
        __state = default;
        if (!CompatManager.IsActive(FeatureId.TieredStatCache))
        {
            return true;
        }

        try
        {
            if (thing == null
                || !applyPostProcess
                || Current.ProgramState != ProgramState.Playing
                || Scribe.mode != LoadSaveMode.Inactive
                || Find.TickManager == null
                || tlDepth > 8)
            {
                return true;
            }

            // If WOWGAG/caller already requested short caching on a non-pawn, let vanilla/WOWGAG handle it without interfering.
            if (!(thing is Pawn) && cacheStaleAfterTicks > 0)
            {
                return true;
            }

            StatDef? stat = statFieldRef!(__instance);
            if (stat == null || stat.immutable)
            {
                return true;
            }

            UnleashedOptimizerSettings? settings = UnleashedOptimizerMod.Settings;
            bool cacheModded = settings?.CacheModdedStatParts ?? false;
            byte[] tiers = EnsureTierTable(cacheModded);
            ushort statIdx = stat.index;
            if (statIdx >= tiers.Length)
            {
                return true;
            }

            byte tier = tiers[statIdx];
            if (tier == TierBypass)
            {
                tlBypassDepth++;
                __state.BypassEntered = true;
                return true;
            }

            int eventTtl = settings?.StatCacheEventTicks ?? 60;
            int ttl = tier switch
            {
                TierShort => settings?.StatCacheShortTicks ?? 15,
                TierSlowEvent => Math.Max(eventTtl * 10, 600),
                TierDeterioration => Math.Max(eventTtl * 10, 1200),
                _ => eventTtl
            };
            // Only let vanilla's tiny cacheStaleAfterTicks clamp volatile TierShort stats;
            // TierEvent / TierSlowEvent / TierDeterioration already have instant event/env invalidation.
            if (tier == TierShort && cacheStaleAfterTicks > 0 && cacheStaleAfterTicks < ttl)
            {
                ttl = cacheStaleAfterTicks;
            }
            if (ttl <= 0)
            {
                return true;
            }

            int curSess = Volatile.Read(ref sessionGen);
            ThingStatTable tbl;
            if (tlLastSessionGen == curSess && ReferenceEquals(tlLastThing, thing) && tlLastTable != null)
            {
                tbl = tlLastTable;
            }
            else
            {
                tbl = Tables.GetOrCreateValue(thing);
                tlLastSessionGen = curSess;
                tlLastThing = thing;
                tlLastTable = tbl;
            }
            int now = GenTicks.TicksGame;
            int epoch = Volatile.Read(ref tbl.Epoch);
            int ideoId = tier == TierDeterioration ? GetDeteriorationEnvSig(thing) : GetIdeoId(thing);
            int gGen = Volatile.Read(ref globalStatGen);

            int slotIdx = statIdx & SlotMask;
            ref CacheSlot slot = ref tbl.Slots[slotIdx];

            // Lock-free seqlock read.
            int s1 = Volatile.Read(ref slot.Seq);
            if ((s1 & 1) == 0 && s1 != 0)
            {
                int cStat = slot.StatIndex;
                int cTick = slot.Tick;
                int cEpoch = slot.Epoch;
                int cIdeo = slot.IdeoCacheId;
                int cGlobal = slot.GlobalGen;
                float cVal = slot.Value;
                Thread.MemoryBarrier();
                int s2 = Volatile.Read(ref slot.Seq);

                if (s1 == s2
                    && cStat == statIdx
                    && cEpoch == epoch
                    && cIdeo == ideoId
                    && cGlobal == gGen
                    && (uint)(now - cTick) < (uint)ttl)
                {
                    CompatManager.RecordHit(FeatureId.TieredStatCache);
                    __result = cVal;
                    return false;
                }
            }

            tlDepth++;
            __state = new CallState
            {
                ShouldStore = true,
                DepthEntered = true,
                Stat = stat,
                Thing = thing,
                CapturedEpoch = epoch,
                CapturedIdeoId = ideoId,
                CapturedGlobalGen = gGen
            };
            return true;
        }
        catch (Exception ex)
        {
            if (__state.DepthEntered)
            {
                tlDepth = Math.Max(0, tlDepth - 1);
                __state.ShouldStore = false;
                __state.DepthEntered = false;
            }
            CompatManager.ReportRuntimeError(FeatureId.TieredStatCache, ex);
            return true;
        }
    }

    private static void GetValuePostfix(float __result, ref CallState __state)
    {
        if (__state.BypassEntered)
        {
            tlBypassDepth = Math.Max(0, tlBypassDepth - 1);
            __state.BypassEntered = false;
        }
        if (__state.DepthEntered)
        {
            tlDepth = Math.Max(0, tlDepth - 1);
            __state.DepthEntered = false;
        }
        if (!__state.ShouldStore || float.IsNaN(__result))
        {
            return;
        }

        try
        {
            ThingStatTable tbl = Tables.GetOrCreateValue(__state.Thing);
            if (Volatile.Read(ref tbl.Epoch) != __state.CapturedEpoch
                || Volatile.Read(ref globalStatGen) != __state.CapturedGlobalGen)
            {
                return;
            }

            int statIdx = __state.Stat.index;
            ref CacheSlot slot = ref tbl.Slots[statIdx & SlotMask];

            int s0 = Volatile.Read(ref slot.Seq);
            if ((s0 & 1) != 0 || Interlocked.CompareExchange(ref slot.Seq, s0 + 1, s0) != s0)
            {
                return;
            }

            slot.StatIndex = statIdx;
            slot.Tick = GenTicks.TicksGame;
            slot.Epoch = __state.CapturedEpoch;
            slot.IdeoCacheId = __state.CapturedIdeoId;
            slot.GlobalGen = __state.CapturedGlobalGen;
            slot.Value = __result;
            Thread.MemoryBarrier();
            Volatile.Write(ref slot.Seq, s0 + 2);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.TieredStatCache, ex);
        }
    }

    private static Exception? GetValueFinalizer(Exception? __exception, ref CallState __state)
    {
        if (__state.BypassEntered)
        {
            tlBypassDepth = Math.Max(0, tlBypassDepth - 1);
            __state.BypassEntered = false;
        }
        if (__state.DepthEntered)
        {
            tlDepth = Math.Max(0, tlDepth - 1);
            __state.DepthEntered = false;
            __state.ShouldStore = false;
        }
        return __exception;
    }
}
