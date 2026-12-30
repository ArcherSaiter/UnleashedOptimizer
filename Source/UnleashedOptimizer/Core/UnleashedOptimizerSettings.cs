using System;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer;

public sealed class UnleashedOptimizerSettings : ModSettings
{
    public const int CurrentSettingsSchemaVersion = 5;

    public int SettingsSchemaVersion = CurrentSettingsSchemaVersion;

    [Unsaved]
    public bool NeedsRecommendedUpgradePrompt;

    // Stats & Capacities
    public bool FastStatEvaluation = true;
    public bool TieredStatCache = true;
    public int StatCacheShortTicks = 30;
    public int StatCacheEventTicks = 120;
    public bool CacheModdedStatParts = true;
    public bool FastCapacityCalc = true;

    // Pawn Ticks
    public bool ActiveHediffTick = true;
    public bool ActiveHediffIntervalTick = true;
    public bool ActiveGeneIntervalTick = true;
    public bool FastSkillAndRecordTick = true;
    public bool DeferredInfectionVectorTick = true;
    public bool IdleSocialAndMentalSkip = true;
    public bool FastJobFinalizeTick = true;
    public bool IdlePawnTrackers = true;
    public bool FastMemoryThoughtTick = true;
    public bool IdleStanceAndStun = true;
    public bool IdleEquipmentAndVerb = true;
    public bool IdleFlightTick = true;
    public bool FastLayDownAndSleep = true;
    public bool FastPawnPerTickHotspots = true;
    public bool FastPawnIntervalAndThink = true;
    public bool FastPawnDeepTick = true;
    public bool FusedPawnTick = true;
    public bool SmartPawnCadence = true;
    public int CalmPawnTickRate = 15;
    public int SleepingPawnTickRate = 15;
    public int WildAnimalTickRate = 45;
    public int WorldPawnIntervalRate = 60;
    public bool FastPawnIntervalHotspots = true;

    // Lookups & Caches
    public bool HediffSetIndex = true;
    public bool HediffSetBodyPartIndex = true;
    public bool DisabledWorkTagsCache = true;
    public bool MemoryThoughtIndex = true;
    public bool DangerRoomTempCache = true;
    public bool PlanetLongLatCache = true;
    public bool FastThingFilterAllows = true;
    public bool RoomLevelRegionDangerCache = true;
    public bool FastGeneLookup = true;
    public bool FastIdeoLookup = true;
    public bool FastFactionRelationLookup = true;
    public bool FastDirectRelationIndex = true;
    public bool FastGameLookupCaches = true;
    public bool FastReservationIndex = true;

    // Colony AI, Bills & Map
    public bool BillProductCountCache = true;
    public int BillCountCacheTicks = 60;
    public bool CacheCustomBillCounters = false;
    public bool RegionHaulSourceAndStoreFusion = true;
    public bool FoodOptimalityMemo = true;
    public bool FastThoughtOpinionOffset = true;
    public int OpinionCacheTicks = 90;
    public bool FastBeautyCellCalc = true;
    public bool FastHaulStorageIndex = true;
    public bool FastRoomSizeAndNeeds = true;
    public bool PeacefulHostilityReject = true;
    public bool RoomStatsAndTemp = true;
    public int RoomStatCooldownTicks = 60;
    public bool ApparelOptimizePreFilter = true;
    public bool FastPawnGeneration = true;
    public bool FastIdleWorkSearch = true;
    public int IdleWorkSearchCooldownTicks = 180;
    public bool FastBillIngredientSearch = true;
    public bool FastSituationalThoughts = true;
    public bool FastAttackTargetSearch = true;

    // Managers & Lists
    public bool FastReachabilityCache = true;
    public bool QuestAndTaleTick = true;
    public bool FastColonyIndexes = true;
    public bool ResourceCounterCoalesce = true;
    public bool FastBuildingAndComponent = true;
    public bool FastPassiveThingComps = true;
    public bool SafeThingTickThrottle = true;
    public int FrozenRottableThrottleFactor = 4;
    public int ClimateBuildingThrottleFactor = 2;
    public bool FastPlantTickAndGrowth = true;
    public int WildPlantTickMultiplier = 10;
    public bool DisableLeafMotes = true;
    public bool FastWildPlantAndVisuals = true;
    public int WildPlantSpawnerThrottleFactor = 5;
    public bool FastWorldTick = true;
    public int WorldObjectTickInterval = 180;
    public bool FastSingleTickManagers = true;
    public bool FastTraderStockGen = true;
    public bool DormantStaticThingTick = true;
    public bool FastWorldManagers = true;
    public bool FastMapPrePostTick = true;
    public bool FastPathFinder = true;
    public bool FastGlowGrid = true;

    // Media, Graphics & Readouts
    public bool FastSoundEngine = true;
    public bool FastOverlayAndFleck = true;
    public bool FastMinorUIReadouts = true;
    public int MinorReadoutRefreshTicks = 30;

    // Compatibility & Diagnostics
    public bool EnableDebugLogging = false;
    public bool DebugPeriodicTelemetry = true;
    public bool DebugVerboseErrors = true;
    public int DebugLogIntervalSeconds = 30;
    public bool EnableCircuitBreaker = true;

    public bool IsFeatureEnabled(FeatureId id) => id switch
    {
        FeatureId.ActiveHediffTick => ActiveHediffTick,
        FeatureId.IdleStanceAndStun => IdleStanceAndStun,
        FeatureId.IdleEquipmentAndVerb => IdleEquipmentAndVerb,
        FeatureId.IdleFlightTick => IdleFlightTick,
        FeatureId.HediffSetIndex => HediffSetIndex,
        FeatureId.DisabledWorkTagsCache => DisabledWorkTagsCache,
        FeatureId.MemoryThoughtIndex => MemoryThoughtIndex,
        FeatureId.DangerRoomTempCache => DangerRoomTempCache,
        FeatureId.BillProductCountCache => BillProductCountCache,
        FeatureId.PeacefulHostilityReject => PeacefulHostilityReject,
        FeatureId.RoomStatsAndTemp => RoomStatsAndTemp,
        FeatureId.ApparelOptimizePreFilter => ApparelOptimizePreFilter,
        FeatureId.QuestAndTaleTick => QuestAndTaleTick,
        FeatureId.FastColonyIndexes => FastColonyIndexes,
        FeatureId.ResourceCounterCoalesce => ResourceCounterCoalesce,
        FeatureId.FastStatEvaluation => FastStatEvaluation,
        FeatureId.TieredStatCache => TieredStatCache,
        FeatureId.FastCapacityCalc => FastCapacityCalc,
        FeatureId.ActiveHediffIntervalTick => ActiveHediffIntervalTick,
        FeatureId.ActiveGeneIntervalTick => ActiveGeneIntervalTick,
        FeatureId.FastSkillAndRecordTick => FastSkillAndRecordTick,
        FeatureId.HediffSetBodyPartIndex => HediffSetBodyPartIndex,
        FeatureId.PlanetLongLatCache => PlanetLongLatCache,
        FeatureId.RegionHaulSourceAndStoreFusion => RegionHaulSourceAndStoreFusion,
        FeatureId.FoodOptimalityMemo => FoodOptimalityMemo,
        FeatureId.FastReachabilityCache => FastReachabilityCache,
        FeatureId.DeferredInfectionVectorTick => DeferredInfectionVectorTick,
        FeatureId.IdleSocialAndMentalSkip => IdleSocialAndMentalSkip,
        FeatureId.FastJobFinalizeTick => FastJobFinalizeTick,
        FeatureId.FastThingFilterAllows => FastThingFilterAllows,
        FeatureId.RoomLevelRegionDangerCache => RoomLevelRegionDangerCache,
        FeatureId.FastThoughtOpinionOffset => FastThoughtOpinionOffset,
        FeatureId.FastBeautyCellCalc => FastBeautyCellCalc,
        FeatureId.FastHaulStorageIndex => FastHaulStorageIndex,
        FeatureId.IdlePawnTrackers => IdlePawnTrackers,
        FeatureId.FastMemoryThoughtTick => FastMemoryThoughtTick,
        FeatureId.FastGeneLookup => FastGeneLookup,
        FeatureId.FastIdeoLookup => FastIdeoLookup,
        FeatureId.FastFactionRelationLookup => FastFactionRelationLookup,
        FeatureId.FastDirectRelationIndex => FastDirectRelationIndex,
        FeatureId.FastRoomSizeAndNeeds => FastRoomSizeAndNeeds,
        FeatureId.FastBuildingAndComponent => FastBuildingAndComponent,
        FeatureId.FastSoundEngine => FastSoundEngine,
        FeatureId.FastOverlayAndFleck => FastOverlayAndFleck,
        FeatureId.FastMinorUIReadouts => FastMinorUIReadouts,
        FeatureId.FastPassiveThingComps => FastPassiveThingComps,
        FeatureId.SafeThingTickThrottle => SafeThingTickThrottle,
        FeatureId.FastPlantTickAndGrowth => FastPlantTickAndGrowth,
        FeatureId.FastWildPlantAndVisuals => FastWildPlantAndVisuals,
        FeatureId.FastWorldTick => FastWorldTick,
        FeatureId.FastLayDownAndSleep => FastLayDownAndSleep,
        FeatureId.FastPawnPerTickHotspots => FastPawnPerTickHotspots,
        FeatureId.FastSingleTickManagers => FastSingleTickManagers,
        FeatureId.FastTraderStockGen => FastTraderStockGen,
        FeatureId.FastPawnGeneration => FastPawnGeneration,
        FeatureId.FastPawnIntervalAndThink => FastPawnIntervalAndThink,
        FeatureId.FastIdleWorkSearch => FastIdleWorkSearch,
        FeatureId.FastGameLookupCaches => FastGameLookupCaches,
        FeatureId.DormantStaticThingTick => DormantStaticThingTick,
        FeatureId.FastPawnDeepTick => FastPawnDeepTick,
        FeatureId.FastWorldManagers => FastWorldManagers,
        FeatureId.FusedPawnTick => FusedPawnTick,
        FeatureId.SmartPawnCadence => SmartPawnCadence,
        FeatureId.FastMapPrePostTick => FastMapPrePostTick,
        FeatureId.FastPawnIntervalHotspots => FastPawnIntervalHotspots,
        FeatureId.FastPathFinder => FastPathFinder,
        FeatureId.FastReservationIndex => FastReservationIndex,
        FeatureId.FastGlowGrid => FastGlowGrid,
        FeatureId.FastBillIngredientSearch => FastBillIngredientSearch,
        FeatureId.FastSituationalThoughts => FastSituationalThoughts,
        FeatureId.FastAttackTargetSearch => FastAttackTargetSearch,
        _ => false
    };

    public void SetFeatureEnabled(FeatureId id, bool value)
    {
        switch (id)
        {
            case FeatureId.ActiveHediffTick: ActiveHediffTick = value; break;
            case FeatureId.IdleStanceAndStun: IdleStanceAndStun = value; break;
            case FeatureId.IdleEquipmentAndVerb: IdleEquipmentAndVerb = value; break;
            case FeatureId.IdleFlightTick: IdleFlightTick = value; break;
            case FeatureId.HediffSetIndex: HediffSetIndex = value; break;
            case FeatureId.DisabledWorkTagsCache: DisabledWorkTagsCache = value; break;
            case FeatureId.MemoryThoughtIndex: MemoryThoughtIndex = value; break;
            case FeatureId.DangerRoomTempCache: DangerRoomTempCache = value; break;
            case FeatureId.BillProductCountCache: BillProductCountCache = value; break;
            case FeatureId.PeacefulHostilityReject: PeacefulHostilityReject = value; break;
            case FeatureId.RoomStatsAndTemp: RoomStatsAndTemp = value; break;
            case FeatureId.ApparelOptimizePreFilter: ApparelOptimizePreFilter = value; break;
            case FeatureId.QuestAndTaleTick: QuestAndTaleTick = value; break;
            case FeatureId.FastColonyIndexes: FastColonyIndexes = value; break;
            case FeatureId.ResourceCounterCoalesce: ResourceCounterCoalesce = value; break;
            case FeatureId.FastStatEvaluation: FastStatEvaluation = value; break;
            case FeatureId.TieredStatCache: TieredStatCache = value; break;
            case FeatureId.FastCapacityCalc: FastCapacityCalc = value; break;
            case FeatureId.ActiveHediffIntervalTick: ActiveHediffIntervalTick = value; break;
            case FeatureId.ActiveGeneIntervalTick: ActiveGeneIntervalTick = value; break;
            case FeatureId.FastSkillAndRecordTick: FastSkillAndRecordTick = value; break;
            case FeatureId.HediffSetBodyPartIndex: HediffSetBodyPartIndex = value; break;
            case FeatureId.PlanetLongLatCache: PlanetLongLatCache = value; break;
            case FeatureId.RegionHaulSourceAndStoreFusion: RegionHaulSourceAndStoreFusion = value; break;
            case FeatureId.FoodOptimalityMemo: FoodOptimalityMemo = value; break;
            case FeatureId.FastReachabilityCache: FastReachabilityCache = value; break;
            case FeatureId.DeferredInfectionVectorTick: DeferredInfectionVectorTick = value; break;
            case FeatureId.IdleSocialAndMentalSkip: IdleSocialAndMentalSkip = value; break;
            case FeatureId.FastJobFinalizeTick: FastJobFinalizeTick = value; break;
            case FeatureId.FastThingFilterAllows: FastThingFilterAllows = value; break;
            case FeatureId.RoomLevelRegionDangerCache: RoomLevelRegionDangerCache = value; break;
            case FeatureId.FastThoughtOpinionOffset: FastThoughtOpinionOffset = value; break;
            case FeatureId.FastBeautyCellCalc: FastBeautyCellCalc = value; break;
            case FeatureId.FastHaulStorageIndex: FastHaulStorageIndex = value; break;
            case FeatureId.IdlePawnTrackers: IdlePawnTrackers = value; break;
            case FeatureId.FastMemoryThoughtTick: FastMemoryThoughtTick = value; break;
            case FeatureId.FastGeneLookup: FastGeneLookup = value; break;
            case FeatureId.FastIdeoLookup: FastIdeoLookup = value; break;
            case FeatureId.FastFactionRelationLookup: FastFactionRelationLookup = value; break;
            case FeatureId.FastDirectRelationIndex: FastDirectRelationIndex = value; break;
            case FeatureId.FastRoomSizeAndNeeds: FastRoomSizeAndNeeds = value; break;
            case FeatureId.FastBuildingAndComponent: FastBuildingAndComponent = value; break;
            case FeatureId.FastSoundEngine: FastSoundEngine = value; break;
            case FeatureId.FastOverlayAndFleck: FastOverlayAndFleck = value; break;
            case FeatureId.FastMinorUIReadouts: FastMinorUIReadouts = value; break;
            case FeatureId.FastPassiveThingComps: FastPassiveThingComps = value; break;
            case FeatureId.SafeThingTickThrottle: SafeThingTickThrottle = value; break;
            case FeatureId.FastPlantTickAndGrowth: FastPlantTickAndGrowth = value; break;
            case FeatureId.FastWildPlantAndVisuals: FastWildPlantAndVisuals = value; break;
            case FeatureId.FastWorldTick: FastWorldTick = value; break;
            case FeatureId.FastLayDownAndSleep: FastLayDownAndSleep = value; break;
            case FeatureId.FastPawnPerTickHotspots: FastPawnPerTickHotspots = value; break;
            case FeatureId.FastSingleTickManagers: FastSingleTickManagers = value; break;
            case FeatureId.FastTraderStockGen: FastTraderStockGen = value; break;
            case FeatureId.FastPawnGeneration: FastPawnGeneration = value; break;
            case FeatureId.FastPawnIntervalAndThink: FastPawnIntervalAndThink = value; break;
            case FeatureId.FastIdleWorkSearch: FastIdleWorkSearch = value; break;
            case FeatureId.FastGameLookupCaches: FastGameLookupCaches = value; break;
            case FeatureId.DormantStaticThingTick: DormantStaticThingTick = value; break;
            case FeatureId.FastPawnDeepTick: FastPawnDeepTick = value; break;
            case FeatureId.FastWorldManagers: FastWorldManagers = value; break;
            case FeatureId.FusedPawnTick: FusedPawnTick = value; break;
            case FeatureId.SmartPawnCadence: SmartPawnCadence = value; break;
            case FeatureId.FastMapPrePostTick: FastMapPrePostTick = value; break;
            case FeatureId.FastPawnIntervalHotspots: FastPawnIntervalHotspots = value; break;
            case FeatureId.FastPathFinder: FastPathFinder = value; break;
            case FeatureId.FastReservationIndex: FastReservationIndex = value; break;
            case FeatureId.FastGlowGrid: FastGlowGrid = value; break;
            case FeatureId.FastBillIngredientSearch: FastBillIngredientSearch = value; break;
            case FeatureId.FastSituationalThoughts: FastSituationalThoughts = value; break;
            case FeatureId.FastAttackTargetSearch: FastAttackTargetSearch = value; break;
        }
    }

    public void ApplyPresetRecommended()
    {
        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureMeta meta = FeatureRegistry.All[i];
            SetFeatureEnabled(meta.Id, meta.DefaultEnabled);
        }
        StatCacheShortTicks = 30;
        StatCacheEventTicks = 120;
        CacheModdedStatParts = true;
        BillCountCacheTicks = 60;
        CacheCustomBillCounters = false;
        RoomStatCooldownTicks = 60;
        OpinionCacheTicks = 90;
        CalmPawnTickRate = 15;
        SleepingPawnTickRate = 15;
        WildAnimalTickRate = 45;
        WorldPawnIntervalRate = 60;
        MinorReadoutRefreshTicks = 30;
        FrozenRottableThrottleFactor = 4;
        ClimateBuildingThrottleFactor = 2;
        WildPlantTickMultiplier = 10;
        DisableLeafMotes = true;
        WildPlantSpawnerThrottleFactor = 5;
        WorldObjectTickInterval = 180;
        IdleWorkSearchCooldownTicks = 180;
        CompatManager.SyncSettings(this);
    }

    public void ApplyPresetLosslessOnly()
    {
        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureMeta meta = FeatureRegistry.All[i];
            SetFeatureEnabled(meta.Id, true);
        }
        SetFeatureEnabled(FeatureId.FastIdleWorkSearch, false);
        SetFeatureEnabled(FeatureId.SmartPawnCadence, false);
        StatCacheShortTicks = 1;
        StatCacheEventTicks = 1;
        CacheModdedStatParts = false;
        BillCountCacheTicks = 1;
        CacheCustomBillCounters = false;
        RoomStatCooldownTicks = 0;
        OpinionCacheTicks = 1;
        CalmPawnTickRate = 1;
        SleepingPawnTickRate = 1;
        WildAnimalTickRate = 15;
        WorldPawnIntervalRate = 15;
        MinorReadoutRefreshTicks = 1;
        FrozenRottableThrottleFactor = 1;
        ClimateBuildingThrottleFactor = 1;
        WildPlantTickMultiplier = 1;
        DisableLeafMotes = false;
        WildPlantSpawnerThrottleFactor = 1;
        WorldObjectTickInterval = 15;
        IdleWorkSearchCooldownTicks = 0;
        CompatManager.SyncSettings(this);
    }

    public void ApplyPresetAll(bool enabled)
    {
        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            SetFeatureEnabled((FeatureId)i, enabled);
        }
        CompatManager.SyncSettings(this);
    }

    public override void ExposeData()
    {
        Scribe_Values.Look(ref SettingsSchemaVersion, "settingsSchemaVersion", 0);
        if (Scribe.mode == LoadSaveMode.LoadingVars && SettingsSchemaVersion < CurrentSettingsSchemaVersion)
        {
            NeedsRecommendedUpgradePrompt = true;
        }

        Scribe_Values.Look(ref FastStatEvaluation, "fastStatEvaluation", true);
        Scribe_Values.Look(ref TieredStatCache, "tieredStatCache", true);
        Scribe_Values.Look(ref StatCacheShortTicks, "statCacheShortTicks", 30);
        Scribe_Values.Look(ref StatCacheEventTicks, "statCacheEventTicks", 120);
        Scribe_Values.Look(ref CacheModdedStatParts, "cacheModdedStatParts", true);
        Scribe_Values.Look(ref FastCapacityCalc, "fastCapacityCalc", true);

        Scribe_Values.Look(ref ActiveHediffTick, "activeHediffTick", true);
        Scribe_Values.Look(ref ActiveHediffIntervalTick, "activeHediffIntervalTick", true);
        Scribe_Values.Look(ref ActiveGeneIntervalTick, "activeGeneIntervalTick", true);
        Scribe_Values.Look(ref FastSkillAndRecordTick, "fastSkillAndRecordTick", true);
        Scribe_Values.Look(ref DeferredInfectionVectorTick, "deferredInfectionVectorTick", true);
        Scribe_Values.Look(ref IdleSocialAndMentalSkip, "idleSocialAndMentalSkip", true);
        Scribe_Values.Look(ref FastJobFinalizeTick, "fastJobFinalizeTick", true);
        Scribe_Values.Look(ref IdlePawnTrackers, "idlePawnTrackers", true);
        Scribe_Values.Look(ref FastMemoryThoughtTick, "fastMemoryThoughtTick", true);
        Scribe_Values.Look(ref IdleStanceAndStun, "idleStanceAndStun", true);
        Scribe_Values.Look(ref IdleEquipmentAndVerb, "idleEquipmentAndVerb", true);
        Scribe_Values.Look(ref IdleFlightTick, "idleFlightTick", true);
        Scribe_Values.Look(ref FastLayDownAndSleep, "fastLayDownAndSleep", true);
        Scribe_Values.Look(ref FastPawnPerTickHotspots, "fastPawnPerTickHotspots", true);
        Scribe_Values.Look(ref FastPawnIntervalAndThink, "fastPawnIntervalAndThink", true);
        Scribe_Values.Look(ref FastPawnDeepTick, "fastPawnDeepTick", true);
        Scribe_Values.Look(ref FusedPawnTick, "fusedPawnTick", true);
        Scribe_Values.Look(ref SmartPawnCadence, "smartPawnCadence", true);
        Scribe_Values.Look(ref CalmPawnTickRate, "calmPawnTickRate", 15);
        Scribe_Values.Look(ref SleepingPawnTickRate, "sleepingPawnTickRate", 15);
        Scribe_Values.Look(ref WildAnimalTickRate, "wildAnimalTickRate", 45);
        Scribe_Values.Look(ref WorldPawnIntervalRate, "worldPawnIntervalRate", 60);
        Scribe_Values.Look(ref FastPawnIntervalHotspots, "fastPawnIntervalHotspots", true);

        Scribe_Values.Look(ref HediffSetIndex, "hediffSetIndex", true);
        Scribe_Values.Look(ref HediffSetBodyPartIndex, "hediffSetBodyPartIndex", true);
        Scribe_Values.Look(ref DisabledWorkTagsCache, "disabledWorkTagsCache", true);
        Scribe_Values.Look(ref MemoryThoughtIndex, "memoryThoughtIndex", true);
        Scribe_Values.Look(ref DangerRoomTempCache, "dangerRoomTempCache", true);
        Scribe_Values.Look(ref PlanetLongLatCache, "planetLongLatCache", true);
        Scribe_Values.Look(ref FastThingFilterAllows, "fastThingFilterAllows", true);
        Scribe_Values.Look(ref RoomLevelRegionDangerCache, "roomLevelRegionDangerCache", true);
        Scribe_Values.Look(ref FastGeneLookup, "fastGeneLookup", true);
        Scribe_Values.Look(ref FastIdeoLookup, "fastIdeoLookup", true);
        Scribe_Values.Look(ref FastFactionRelationLookup, "fastFactionRelationLookup", true);
        Scribe_Values.Look(ref FastDirectRelationIndex, "fastDirectRelationIndex", true);
        Scribe_Values.Look(ref FastGameLookupCaches, "fastGameLookupCaches", true);
        Scribe_Values.Look(ref FastReservationIndex, "fastReservationIndex", true);

        Scribe_Values.Look(ref BillProductCountCache, "billProductCountCache", true);
        Scribe_Values.Look(ref BillCountCacheTicks, "billCountCacheTicks", 60);
        Scribe_Values.Look(ref CacheCustomBillCounters, "cacheCustomBillCounters", false);
        Scribe_Values.Look(ref RegionHaulSourceAndStoreFusion, "regionHaulSourceAndStoreFusion", true);
        Scribe_Values.Look(ref FoodOptimalityMemo, "foodOptimalityMemo", true);
        Scribe_Values.Look(ref FastThoughtOpinionOffset, "fastThoughtOpinionOffset", true);
        Scribe_Values.Look(ref OpinionCacheTicks, "opinionCacheTicks", 90);
        Scribe_Values.Look(ref FastBeautyCellCalc, "fastBeautyCellCalc", true);
        Scribe_Values.Look(ref FastHaulStorageIndex, "fastHaulStorageIndex", true);
        Scribe_Values.Look(ref FastRoomSizeAndNeeds, "fastRoomSizeAndNeeds", true);
        Scribe_Values.Look(ref PeacefulHostilityReject, "peacefulHostilityReject", true);
        Scribe_Values.Look(ref RoomStatsAndTemp, "roomStatsAndTemp", true);
        Scribe_Values.Look(ref RoomStatCooldownTicks, "roomStatCooldownTicks", 60);
        Scribe_Values.Look(ref ApparelOptimizePreFilter, "apparelOptimizePreFilter", true);
        Scribe_Values.Look(ref FastPawnGeneration, "fastPawnGeneration", true);
        Scribe_Values.Look(ref FastIdleWorkSearch, "fastIdleWorkSearch", true);
        Scribe_Values.Look(ref IdleWorkSearchCooldownTicks, "idleWorkSearchCooldownTicks", 180);
        Scribe_Values.Look(ref FastBillIngredientSearch, "fastBillIngredientSearch", true);
        Scribe_Values.Look(ref FastSituationalThoughts, "fastSituationalThoughts", true);
        Scribe_Values.Look(ref FastAttackTargetSearch, "fastAttackTargetSearch", true);

        Scribe_Values.Look(ref FastReachabilityCache, "fastReachabilityCache", true);
        Scribe_Values.Look(ref QuestAndTaleTick, "questAndTaleTick", true);
        Scribe_Values.Look(ref FastColonyIndexes, "fastColonyIndexes", true);
        Scribe_Values.Look(ref ResourceCounterCoalesce, "resourceCounterCoalesce", true);
        Scribe_Values.Look(ref FastBuildingAndComponent, "fastBuildingAndComponent", true);
        Scribe_Values.Look(ref FastPassiveThingComps, "fastPassiveThingComps", true);
        Scribe_Values.Look(ref SafeThingTickThrottle, "safeThingTickThrottle", true);
        Scribe_Values.Look(ref FrozenRottableThrottleFactor, "frozenRottableThrottleFactor", 4);
        Scribe_Values.Look(ref ClimateBuildingThrottleFactor, "climateBuildingThrottleFactor", 2);
        Scribe_Values.Look(ref FastPlantTickAndGrowth, "fastPlantTickAndGrowth", true);
        Scribe_Values.Look(ref WildPlantTickMultiplier, "wildPlantTickMultiplier", 10);
        Scribe_Values.Look(ref DisableLeafMotes, "disableLeafMotes", true);
        Scribe_Values.Look(ref FastWildPlantAndVisuals, "fastWildPlantAndVisuals", true);
        Scribe_Values.Look(ref WildPlantSpawnerThrottleFactor, "wildPlantSpawnerThrottleFactor", 5);
        Scribe_Values.Look(ref FastWorldTick, "fastWorldTick", true);
        Scribe_Values.Look(ref WorldObjectTickInterval, "worldObjectTickInterval", 180);
        Scribe_Values.Look(ref FastSingleTickManagers, "fastSingleTickManagers", true);
        Scribe_Values.Look(ref FastTraderStockGen, "fastTraderStockGen", true);
        Scribe_Values.Look(ref DormantStaticThingTick, "dormantStaticThingTick", true);
        Scribe_Values.Look(ref FastWorldManagers, "fastWorldManagers", true);
        Scribe_Values.Look(ref FastMapPrePostTick, "fastMapPrePostTick", true);
        Scribe_Values.Look(ref FastPathFinder, "fastPathFinder", true);
        Scribe_Values.Look(ref FastGlowGrid, "fastGlowGrid", true);

        Scribe_Values.Look(ref FastSoundEngine, "fastSoundEngine", true);
        Scribe_Values.Look(ref FastOverlayAndFleck, "fastOverlayAndFleck", true);
        Scribe_Values.Look(ref FastMinorUIReadouts, "fastMinorUIReadouts", true);
        Scribe_Values.Look(ref MinorReadoutRefreshTicks, "minorReadoutRefreshTicks", 30);

        Scribe_Values.Look(ref EnableDebugLogging, "debugCompatLogging", false);
        Scribe_Values.Look(ref DebugPeriodicTelemetry, "debugPeriodicTelemetry", true);
        Scribe_Values.Look(ref DebugVerboseErrors, "debugVerboseErrors", true);
        Scribe_Values.Look(ref DebugLogIntervalSeconds, "debugLogIntervalSeconds", 30);
        Scribe_Values.Look(ref EnableCircuitBreaker, "enableCircuitBreaker", true);

        StatCacheShortTicks = Math.Clamp(StatCacheShortTicks, 1, 60);
        StatCacheEventTicks = Math.Clamp(StatCacheEventTicks, 1, 240);
        BillCountCacheTicks = Math.Clamp(BillCountCacheTicks, 1, 300);
        RoomStatCooldownTicks = Math.Clamp(RoomStatCooldownTicks, 0, 120);
        OpinionCacheTicks = Math.Clamp(OpinionCacheTicks, 1, 180);
        CalmPawnTickRate = Math.Clamp(CalmPawnTickRate, 1, 30);
        SleepingPawnTickRate = Math.Clamp(SleepingPawnTickRate, 1, 60);
        WildAnimalTickRate = Math.Clamp(WildAnimalTickRate, 15, 90);
        WorldPawnIntervalRate = Math.Clamp(WorldPawnIntervalRate, 15, 120);
        MinorReadoutRefreshTicks = Math.Clamp(MinorReadoutRefreshTicks, 1, 30);
        FrozenRottableThrottleFactor = Math.Clamp(FrozenRottableThrottleFactor, 1, 8);
        ClimateBuildingThrottleFactor = Math.Clamp(ClimateBuildingThrottleFactor, 1, 6);
        WildPlantTickMultiplier = Math.Clamp(WildPlantTickMultiplier, 1, 20);
        WildPlantSpawnerThrottleFactor = Math.Clamp(WildPlantSpawnerThrottleFactor, 1, 10);
        WorldObjectTickInterval = Math.Clamp(WorldObjectTickInterval, 1, 250);
        IdleWorkSearchCooldownTicks = Math.Clamp(IdleWorkSearchCooldownTicks, 0, 480);
        DebugLogIntervalSeconds = Math.Clamp(DebugLogIntervalSeconds, 5, 300);
        base.ExposeData();
    }
}
