using System;

namespace UnleashedOptimizer.Core;

public enum FeatureId
{
    ActiveHediffTick = 0,
    IdleStanceAndStun = 1,
    IdleEquipmentAndVerb = 2,
    IdleFlightTick = 3,
    HediffSetIndex = 4,
    DisabledWorkTagsCache = 5,
    MemoryThoughtIndex = 6,
    DangerRoomTempCache = 7,
    BillProductCountCache = 8,
    PeacefulHostilityReject = 9,
    RoomStatsAndTemp = 10,
    ApparelOptimizePreFilter = 11,
    QuestAndTaleTick = 12,
    FastColonyIndexes = 13,
    ResourceCounterCoalesce = 14,
    FastStatEvaluation = 15,
    TieredStatCache = 16,
    FastCapacityCalc = 17,
    ActiveHediffIntervalTick = 18,
    ActiveGeneIntervalTick = 19,
    FastSkillAndRecordTick = 20,
    HediffSetBodyPartIndex = 21,
    PlanetLongLatCache = 22,
    RegionHaulSourceAndStoreFusion = 23,
    FoodOptimalityMemo = 24,
    FastReachabilityCache = 25,
    DeferredInfectionVectorTick = 26,
    IdleSocialAndMentalSkip = 27,
    FastJobFinalizeTick = 28,
    FastThingFilterAllows = 29,
    RoomLevelRegionDangerCache = 30,
    FastThoughtOpinionOffset = 31,
    FastBeautyCellCalc = 32,
    FastHaulStorageIndex = 33,
    IdlePawnTrackers = 34,
    FastMemoryThoughtTick = 35,
    FastGeneLookup = 36,
    FastIdeoLookup = 37,
    FastFactionRelationLookup = 38,
    FastDirectRelationIndex = 39,
    FastRoomSizeAndNeeds = 40,
    FastBuildingAndComponent = 41,
    FastSoundEngine = 42,
    FastOverlayAndFleck = 43,
    FastMinorUIReadouts = 44,
    FastPassiveThingComps = 45,
    SafeThingTickThrottle = 46,
    FastPlantTickAndGrowth = 47,
    FastWildPlantAndVisuals = 48,
    FastWorldTick = 49,
    FastLayDownAndSleep = 50,
    FastPawnPerTickHotspots = 51,
    FastSingleTickManagers = 52,
    FastTraderStockGen = 53,
    FastPawnGeneration = 54,
    FastPawnIntervalAndThink = 55,
    FastIdleWorkSearch = 56,
    FastGameLookupCaches = 57,
    DormantStaticThingTick = 58,
    FastPawnDeepTick = 59,
    FastWorldManagers = 60,
    FusedPawnTick = 61,
    SmartPawnCadence = 62,
    FastMapPrePostTick = 63,
    FastPawnIntervalHotspots = 64,
    FastPathFinder = 65,
    FastReservationIndex = 66,
    FastGlowGrid = 67,
    FastBillIngredientSearch = 68,
    FastSituationalThoughts = 69,
    FastAttackTargetSearch = 70
}

public enum FeatureTab
{
    Stats = 0,
    PawnTicks = 1,
    Lookups = 2,
    ColonyAI = 3,
    Managers = 4,
    MediaUI = 5,
    Compat = 6
}

public sealed class FeatureMeta
{
    public FeatureId Id { get; }
    public FeatureTab Tab { get; }
    public string Key { get; }
    public string SubId { get; }
    public bool IsLossless { get; }
    public bool RequiresRestartForIL { get; }
    public bool DefaultEnabled { get; }

    public string TitleKey => $"UO_Feat_{Key}";
    public string ShortKey => $"UO_Feat_{Key}_Short";
    public string TipKey => $"UO_Feat_{Key}_Tip";

    public FeatureMeta(
        FeatureId id,
        FeatureTab tab,
        string key,
        bool isLossless = true,
        bool requiresRestartForIL = false,
        bool defaultEnabled = true)
    {
        Id = id;
        Tab = tab;
        Key = key;
        SubId = "unleashed.optimizer." + key.ToLowerInvariant();
        IsLossless = isLossless;
        RequiresRestartForIL = requiresRestartForIL;
        DefaultEnabled = defaultEnabled;
    }
}

public static class FeatureRegistry
{
    public const int Count = 71;

    public static readonly FeatureMeta[] All =
    [
        new FeatureMeta(FeatureId.ActiveHediffTick, FeatureTab.PawnTicks, "ActiveHediffTick", isLossless: true),
        new FeatureMeta(FeatureId.IdleStanceAndStun, FeatureTab.PawnTicks, "IdleStanceAndStun", isLossless: true),
        new FeatureMeta(FeatureId.IdleEquipmentAndVerb, FeatureTab.PawnTicks, "IdleEquipmentAndVerb", isLossless: true),
        new FeatureMeta(FeatureId.IdleFlightTick, FeatureTab.PawnTicks, "IdleFlightTick", isLossless: true),

        new FeatureMeta(FeatureId.HediffSetIndex, FeatureTab.Lookups, "HediffSetIndex", isLossless: true),
        new FeatureMeta(FeatureId.DisabledWorkTagsCache, FeatureTab.Lookups, "DisabledWorkTagsCache", isLossless: true),
        new FeatureMeta(FeatureId.MemoryThoughtIndex, FeatureTab.Lookups, "MemoryThoughtIndex", isLossless: true),
        new FeatureMeta(FeatureId.DangerRoomTempCache, FeatureTab.Lookups, "DangerRoomTempCache", isLossless: true),

        new FeatureMeta(FeatureId.BillProductCountCache, FeatureTab.ColonyAI, "BillProductCountCache", isLossless: false),
        new FeatureMeta(FeatureId.PeacefulHostilityReject, FeatureTab.ColonyAI, "PeacefulHostilityReject", isLossless: true),
        new FeatureMeta(FeatureId.RoomStatsAndTemp, FeatureTab.ColonyAI, "RoomStatsAndTemp", isLossless: false),
        new FeatureMeta(FeatureId.ApparelOptimizePreFilter, FeatureTab.ColonyAI, "ApparelOptimizePreFilter", isLossless: true, requiresRestartForIL: true),

        new FeatureMeta(FeatureId.QuestAndTaleTick, FeatureTab.Managers, "QuestAndTaleTick", isLossless: true),
        new FeatureMeta(FeatureId.FastColonyIndexes, FeatureTab.Managers, "FastColonyIndexes", isLossless: true, requiresRestartForIL: true),
        new FeatureMeta(FeatureId.ResourceCounterCoalesce, FeatureTab.Managers, "ResourceCounterCoalesce", isLossless: true),

        new FeatureMeta(FeatureId.FastStatEvaluation, FeatureTab.Stats, "FastStatEvaluation", isLossless: true),
        new FeatureMeta(FeatureId.TieredStatCache, FeatureTab.Stats, "TieredStatCache", isLossless: false),
        new FeatureMeta(FeatureId.FastCapacityCalc, FeatureTab.Stats, "FastCapacityCalc", isLossless: true),

        new FeatureMeta(FeatureId.ActiveHediffIntervalTick, FeatureTab.PawnTicks, "ActiveHediffIntervalTick", isLossless: true),
        new FeatureMeta(FeatureId.ActiveGeneIntervalTick, FeatureTab.PawnTicks, "ActiveGeneIntervalTick", isLossless: true),
        new FeatureMeta(FeatureId.FastSkillAndRecordTick, FeatureTab.PawnTicks, "FastSkillAndRecordTick", isLossless: true),

        new FeatureMeta(FeatureId.HediffSetBodyPartIndex, FeatureTab.Lookups, "HediffSetBodyPartIndex", isLossless: true),
        new FeatureMeta(FeatureId.PlanetLongLatCache, FeatureTab.Lookups, "PlanetLongLatCache", isLossless: true),

        new FeatureMeta(FeatureId.RegionHaulSourceAndStoreFusion, FeatureTab.ColonyAI, "RegionHaulSourceAndStoreFusion", isLossless: true),
        new FeatureMeta(FeatureId.FoodOptimalityMemo, FeatureTab.ColonyAI, "FoodOptimalityMemo", isLossless: true),

        new FeatureMeta(FeatureId.FastReachabilityCache, FeatureTab.Managers, "FastReachabilityCache", isLossless: true),

        new FeatureMeta(FeatureId.DeferredInfectionVectorTick, FeatureTab.PawnTicks, "DeferredInfectionVectorTick", isLossless: true),
        new FeatureMeta(FeatureId.IdleSocialAndMentalSkip, FeatureTab.PawnTicks, "IdleSocialAndMentalSkip", isLossless: true),
        new FeatureMeta(FeatureId.FastJobFinalizeTick, FeatureTab.PawnTicks, "FastJobFinalizeTick", isLossless: true),

        new FeatureMeta(FeatureId.FastThingFilterAllows, FeatureTab.Lookups, "FastThingFilterAllows", isLossless: true),
        new FeatureMeta(FeatureId.RoomLevelRegionDangerCache, FeatureTab.Lookups, "RoomLevelRegionDangerCache", isLossless: true),

        new FeatureMeta(FeatureId.FastThoughtOpinionOffset, FeatureTab.ColonyAI, "FastThoughtOpinionOffset", isLossless: true),
        new FeatureMeta(FeatureId.FastBeautyCellCalc, FeatureTab.ColonyAI, "FastBeautyCellCalc", isLossless: true),
        new FeatureMeta(FeatureId.FastHaulStorageIndex, FeatureTab.ColonyAI, "FastHaulStorageIndex", isLossless: true),

        new FeatureMeta(FeatureId.IdlePawnTrackers, FeatureTab.PawnTicks, "IdlePawnTrackers", isLossless: true),
        new FeatureMeta(FeatureId.FastMemoryThoughtTick, FeatureTab.PawnTicks, "FastMemoryThoughtTick", isLossless: true),

        new FeatureMeta(FeatureId.FastGeneLookup, FeatureTab.Lookups, "FastGeneLookup", isLossless: true),
        new FeatureMeta(FeatureId.FastIdeoLookup, FeatureTab.Lookups, "FastIdeoLookup", isLossless: true),
        new FeatureMeta(FeatureId.FastFactionRelationLookup, FeatureTab.Lookups, "FastFactionRelationLookup", isLossless: true),
        new FeatureMeta(FeatureId.FastDirectRelationIndex, FeatureTab.Lookups, "FastDirectRelationIndex", isLossless: true),

        new FeatureMeta(FeatureId.FastRoomSizeAndNeeds, FeatureTab.ColonyAI, "FastRoomSizeAndNeeds", isLossless: true),

        new FeatureMeta(FeatureId.FastBuildingAndComponent, FeatureTab.Managers, "FastBuildingAndComponent", isLossless: true),
        new FeatureMeta(FeatureId.FastSoundEngine, FeatureTab.MediaUI, "FastSoundEngine", isLossless: true),
        new FeatureMeta(FeatureId.FastOverlayAndFleck, FeatureTab.MediaUI, "FastOverlayAndFleck", isLossless: true),
        new FeatureMeta(FeatureId.FastMinorUIReadouts, FeatureTab.MediaUI, "FastMinorUIReadouts", isLossless: false),

        new FeatureMeta(FeatureId.FastPassiveThingComps, FeatureTab.Managers, "FastPassiveThingComps", isLossless: true),
        new FeatureMeta(FeatureId.SafeThingTickThrottle, FeatureTab.Managers, "SafeThingTickThrottle", isLossless: false),

        new FeatureMeta(FeatureId.FastPlantTickAndGrowth, FeatureTab.Managers, "FastPlantTickAndGrowth", isLossless: false),
        new FeatureMeta(FeatureId.FastWildPlantAndVisuals, FeatureTab.Managers, "FastWildPlantAndVisuals", isLossless: false),
        new FeatureMeta(FeatureId.FastWorldTick, FeatureTab.Managers, "FastWorldTick", isLossless: false),
        new FeatureMeta(FeatureId.FastLayDownAndSleep, FeatureTab.PawnTicks, "FastLayDownAndSleep", isLossless: true),
        new FeatureMeta(FeatureId.FastPawnPerTickHotspots, FeatureTab.PawnTicks, "FastPawnPerTickHotspots", isLossless: true),
        new FeatureMeta(FeatureId.FastSingleTickManagers, FeatureTab.Managers, "FastSingleTickManagers", isLossless: true),
        new FeatureMeta(FeatureId.FastTraderStockGen, FeatureTab.Managers, "FastTraderStockGen", isLossless: true),
        new FeatureMeta(FeatureId.FastPawnGeneration, FeatureTab.ColonyAI, "FastPawnGeneration", isLossless: true),
        new FeatureMeta(FeatureId.FastPawnIntervalAndThink, FeatureTab.PawnTicks, "FastPawnIntervalAndThink", isLossless: true),
        new FeatureMeta(FeatureId.FastIdleWorkSearch, FeatureTab.ColonyAI, "FastIdleWorkSearch", isLossless: false),
        new FeatureMeta(FeatureId.FastGameLookupCaches, FeatureTab.Lookups, "FastGameLookupCaches", isLossless: true),
        new FeatureMeta(FeatureId.DormantStaticThingTick, FeatureTab.Managers, "DormantStaticThingTick", isLossless: true),
        new FeatureMeta(FeatureId.FastPawnDeepTick, FeatureTab.PawnTicks, "FastPawnDeepTick", isLossless: true),
        new FeatureMeta(FeatureId.FastWorldManagers, FeatureTab.Managers, "FastWorldManagers", isLossless: true),
        new FeatureMeta(FeatureId.FusedPawnTick, FeatureTab.PawnTicks, "FusedPawnTick", isLossless: true),
        new FeatureMeta(FeatureId.SmartPawnCadence, FeatureTab.PawnTicks, "SmartPawnCadence", isLossless: false),
        new FeatureMeta(FeatureId.FastMapPrePostTick, FeatureTab.Managers, "FastMapPrePostTick", isLossless: true),
        new FeatureMeta(FeatureId.FastPawnIntervalHotspots, FeatureTab.PawnTicks, "FastPawnIntervalHotspots", isLossless: true),
        new FeatureMeta(FeatureId.FastPathFinder, FeatureTab.Managers, "FastPathFinder", isLossless: true),
        new FeatureMeta(FeatureId.FastReservationIndex, FeatureTab.Lookups, "FastReservationIndex", isLossless: true),
        new FeatureMeta(FeatureId.FastGlowGrid, FeatureTab.Managers, "FastGlowGrid", isLossless: true),
        new FeatureMeta(FeatureId.FastBillIngredientSearch, FeatureTab.ColonyAI, "FastBillIngredientSearch", isLossless: true),
        new FeatureMeta(FeatureId.FastSituationalThoughts, FeatureTab.ColonyAI, "FastSituationalThoughts", isLossless: true),
        new FeatureMeta(FeatureId.FastAttackTargetSearch, FeatureTab.ColonyAI, "FastAttackTargetSearch", isLossless: true)
    ];

    public static FeatureMeta Get(FeatureId id) => All[(int)id];
}
