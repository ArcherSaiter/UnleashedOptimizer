using HarmonyLib;
using UnleashedOptimizer.Core;
using UnleashedOptimizer.Optimizations.ColonyAI;
using UnleashedOptimizer.Optimizations.Lookups;
using UnleashedOptimizer.Optimizations.Managers;
using UnleashedOptimizer.Optimizations.MediaUI;
using UnleashedOptimizer.Optimizations.PawnTicks;
using UnleashedOptimizer.Optimizations.Stats;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer;

public sealed class UnleashedOptimizerMod : Mod
{
    public const string PackageId = "unleashed.optimizer";
    public static UnleashedOptimizerSettings? Settings { get; private set; }

    public UnleashedOptimizerMod(ModContentPack content)
        : base(content)
    {
        Settings = GetSettings<UnleashedOptimizerSettings>();
        CompatManager.SyncSettings(Settings);

        var lifecycleHarmony = new Harmony(PackageId + ".lifecycle");
        GameLifecycleHooks.Install(lifecycleHarmony);

        // Stats & Capacities
        CompatManager.TryApplyFeature(FeatureId.FastStatEvaluation, Settings.FastStatEvaluation, FastStatEvaluationOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.TieredStatCache, Settings.TieredStatCache, TieredStatCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastCapacityCalc, Settings.FastCapacityCalc, FastCapacityCalcOpt.Install);

        // Pawn Ticks
        CompatManager.TryApplyFeature(FeatureId.ActiveHediffTick, Settings.ActiveHediffTick, ActiveHediffTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ActiveHediffIntervalTick, Settings.ActiveHediffIntervalTick, ActiveHediffIntervalTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ActiveGeneIntervalTick, Settings.ActiveGeneIntervalTick, ActiveGeneIntervalTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastSkillAndRecordTick, Settings.FastSkillAndRecordTick, FastSkillAndRecordTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.DeferredInfectionVectorTick, Settings.DeferredInfectionVectorTick, DeferredInfectionVectorTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleSocialAndMentalSkip, Settings.IdleSocialAndMentalSkip, IdleSocialAndMentalSkipOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastJobFinalizeTick, Settings.FastJobFinalizeTick, FastJobFinalizeTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdlePawnTrackers, Settings.IdlePawnTrackers, IdlePawnTrackersOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastMemoryThoughtTick, Settings.FastMemoryThoughtTick, FastMemoryThoughtTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleStanceAndStun, Settings.IdleStanceAndStun, IdleStanceAndStunOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleEquipmentAndVerb, Settings.IdleEquipmentAndVerb, IdleEquipmentAndVerbOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleFlightTick, Settings.IdleFlightTick, IdleFlightTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastLayDownAndSleep, Settings.FastLayDownAndSleep, FastLayDownAndSleepOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnPerTickHotspots, Settings.FastPawnPerTickHotspots, FastPawnPerTickHotspotsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnIntervalAndThink, Settings.FastPawnIntervalAndThink, FastPawnIntervalAndThinkOpt.Install);

        // Lookups & Caches
        CompatManager.TryApplyFeature(FeatureId.HediffSetIndex, Settings.HediffSetIndex, HediffSetIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.HediffSetBodyPartIndex, Settings.HediffSetBodyPartIndex, HediffSetBodyPartIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.DisabledWorkTagsCache, Settings.DisabledWorkTagsCache, DisabledWorkTagsCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.MemoryThoughtIndex, Settings.MemoryThoughtIndex, MemoryThoughtIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.DangerRoomTempCache, Settings.DangerRoomTempCache, DangerRoomTempCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.PlanetLongLatCache, Settings.PlanetLongLatCache, PlanetLongLatCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastThingFilterAllows, Settings.FastThingFilterAllows, FastThingFilterAllowsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.RoomLevelRegionDangerCache, Settings.RoomLevelRegionDangerCache, RoomLevelRegionDangerCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastGeneLookup, Settings.FastGeneLookup, FastGeneLookupOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastIdeoLookup, Settings.FastIdeoLookup, FastIdeoLookupOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastFactionRelationLookup, Settings.FastFactionRelationLookup, FastFactionRelationLookupOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastDirectRelationIndex, Settings.FastDirectRelationIndex, FastDirectRelationIndexOpt.Install);

        // Colony AI, Bills & Map
        CompatManager.TryApplyFeature(FeatureId.BillProductCountCache, Settings.BillProductCountCache, BillProductCountCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.RegionHaulSourceAndStoreFusion, Settings.RegionHaulSourceAndStoreFusion, RegionHaulSourceAndStoreFusionOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FoodOptimalityMemo, Settings.FoodOptimalityMemo, FoodOptimalityMemoOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastThoughtOpinionOffset, Settings.FastThoughtOpinionOffset, FastThoughtOpinionOffsetOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastBeautyCellCalc, Settings.FastBeautyCellCalc, FastBeautyCellCalcOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastHaulStorageIndex, Settings.FastHaulStorageIndex, FastHaulStorageIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastRoomSizeAndNeeds, Settings.FastRoomSizeAndNeeds, FastRoomSizeAndNeedsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.PeacefulHostilityReject, Settings.PeacefulHostilityReject, PeacefulHostilityRejectOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.RoomStatsAndTemp, Settings.RoomStatsAndTemp, RoomStatsAndTempOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ApparelOptimizePreFilter, Settings.ApparelOptimizePreFilter, ApparelOptimizePreFilterOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnGeneration, Settings.FastPawnGeneration, FastPawnGenerationOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastIdleWorkSearch, Settings.FastIdleWorkSearch, FastIdleWorkSearchOpt.Install);

        // Managers & Lists
        CompatManager.TryApplyFeature(FeatureId.FastReachabilityCache, Settings.FastReachabilityCache, FastReachabilityCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.QuestAndTaleTick, Settings.QuestAndTaleTick, QuestAndTaleTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastColonyIndexes, Settings.FastColonyIndexes, FastColonyIndexesOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ResourceCounterCoalesce, Settings.ResourceCounterCoalesce, ResourceCounterCoalesceOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastBuildingAndComponent, Settings.FastBuildingAndComponent, FastBuildingAndComponentOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPassiveThingComps, Settings.FastPassiveThingComps, FastPassiveThingCompsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.SafeThingTickThrottle, Settings.SafeThingTickThrottle, SafeThingTickThrottleOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastSoundEngine, Settings.FastSoundEngine, FastSoundEngineOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastOverlayAndFleck, Settings.FastOverlayAndFleck, FastOverlayAndFleckOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastMinorUIReadouts, Settings.FastMinorUIReadouts, FastMinorUIReadoutsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPlantTickAndGrowth, Settings.FastPlantTickAndGrowth, FastPlantTickAndGrowthOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastWildPlantAndVisuals, Settings.FastWildPlantAndVisuals, FastWildPlantAndVisualsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastWorldTick, Settings.FastWorldTick, FastWorldTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastSingleTickManagers, Settings.FastSingleTickManagers, FastSingleTickManagersOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastTraderStockGen, Settings.FastTraderStockGen, FastTraderStockGenOpt.Install);

        CompatManager.SchedulePostStartupAudit();
        Log.Message("[UnleashedOptimizer] Initialized 57 TPS optimization modules.");
    }

    public override string SettingsCategory() => "UnleashedOptimizer";

    public override void DoSettingsWindowContents(Rect inRect)
    {
        if (Settings != null)
        {
            UnleashedOptimizerSettingsUI.Draw(inRect, Settings);
        }
    }

    public override void WriteSettings()
    {
        base.WriteSettings();
        if (Settings != null)
        {
            CompatManager.SyncSettings(Settings);
        }
    }
}
