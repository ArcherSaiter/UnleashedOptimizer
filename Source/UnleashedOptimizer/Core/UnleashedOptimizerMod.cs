using System.Threading;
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
    private static int installedFlag;

    public UnleashedOptimizerMod(ModContentPack content)
        : base(content)
    {
        Settings = GetSettings<UnleashedOptimizerSettings>();
        CompatManager.SyncSettings(Settings);

        // Wait until [StaticConstructorOnStartup] and Hop-1 ExecuteWhenFinished mods (e.g. Overclock, WPP) finish installing.
        LongEventHandler.ExecuteWhenFinished(() =>
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                if (Settings != null)
                {
                    InstallAllOptimizations(Settings);
                    CompatManager.SchedulePostStartupAudit();
                    if (Settings.NeedsRecommendedUpgradePrompt)
                    {
                        ScheduleRecommendedSettingsPrompt();
                    }
                }
            }));
    }

    internal static void InstallAllOptimizations(UnleashedOptimizerSettings settings)
    {
        if (Interlocked.Exchange(ref installedFlag, 1) != 0)
        {
            return;
        }

        Settings = settings;
        CompatManager.SyncSettings(settings);

        var lifecycleHarmony = new Harmony(PackageId + ".lifecycle");
        GameLifecycleHooks.Install(lifecycleHarmony);

        // Stats & Capacities
        CompatManager.TryApplyFeature(FeatureId.FastStatEvaluation, settings.FastStatEvaluation, FastStatEvaluationOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.TieredStatCache, settings.TieredStatCache, TieredStatCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastCapacityCalc, settings.FastCapacityCalc, FastCapacityCalcOpt.Install);

        // Pawn Ticks
        CompatManager.TryApplyFeature(FeatureId.ActiveHediffTick, settings.ActiveHediffTick, ActiveHediffTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ActiveHediffIntervalTick, settings.ActiveHediffIntervalTick, ActiveHediffIntervalTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ActiveGeneIntervalTick, settings.ActiveGeneIntervalTick, ActiveGeneIntervalTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastSkillAndRecordTick, settings.FastSkillAndRecordTick, FastSkillAndRecordTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.DeferredInfectionVectorTick, settings.DeferredInfectionVectorTick, DeferredInfectionVectorTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleSocialAndMentalSkip, settings.IdleSocialAndMentalSkip, IdleSocialAndMentalSkipOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastJobFinalizeTick, settings.FastJobFinalizeTick, FastJobFinalizeTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdlePawnTrackers, settings.IdlePawnTrackers, IdlePawnTrackersOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastMemoryThoughtTick, settings.FastMemoryThoughtTick, FastMemoryThoughtTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleStanceAndStun, settings.IdleStanceAndStun, IdleStanceAndStunOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleEquipmentAndVerb, settings.IdleEquipmentAndVerb, IdleEquipmentAndVerbOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.IdleFlightTick, settings.IdleFlightTick, IdleFlightTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastLayDownAndSleep, settings.FastLayDownAndSleep, FastLayDownAndSleepOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnPerTickHotspots, settings.FastPawnPerTickHotspots, FastPawnPerTickHotspotsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnIntervalAndThink, settings.FastPawnIntervalAndThink, FastPawnIntervalAndThinkOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnDeepTick, settings.FastPawnDeepTick, FastPawnDeepTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FusedPawnTick, settings.FusedPawnTick, FusedPawnTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.SmartPawnCadence, settings.SmartPawnCadence, SmartPawnCadenceOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnIntervalHotspots, settings.FastPawnIntervalHotspots, FastPawnIntervalHotspotsOpt.Install);

        // Lookups & Caches
        CompatManager.TryApplyFeature(FeatureId.HediffSetIndex, settings.HediffSetIndex, HediffSetIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.HediffSetBodyPartIndex, settings.HediffSetBodyPartIndex, HediffSetBodyPartIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.DisabledWorkTagsCache, settings.DisabledWorkTagsCache, DisabledWorkTagsCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.MemoryThoughtIndex, settings.MemoryThoughtIndex, MemoryThoughtIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.DangerRoomTempCache, settings.DangerRoomTempCache, DangerRoomTempCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.PlanetLongLatCache, settings.PlanetLongLatCache, PlanetLongLatCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastThingFilterAllows, settings.FastThingFilterAllows, FastThingFilterAllowsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.RoomLevelRegionDangerCache, settings.RoomLevelRegionDangerCache, RoomLevelRegionDangerCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastGeneLookup, settings.FastGeneLookup, FastGeneLookupOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastIdeoLookup, settings.FastIdeoLookup, FastIdeoLookupOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastFactionRelationLookup, settings.FastFactionRelationLookup, FastFactionRelationLookupOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastDirectRelationIndex, settings.FastDirectRelationIndex, FastDirectRelationIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastGameLookupCaches, settings.FastGameLookupCaches, FastGameLookupCachesOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastReservationIndex, settings.FastReservationIndex, FastReservationIndexOpt.Install);

        // Colony AI, Bills & Map
        CompatManager.TryApplyFeature(FeatureId.BillProductCountCache, settings.BillProductCountCache, BillProductCountCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.RegionHaulSourceAndStoreFusion, settings.RegionHaulSourceAndStoreFusion, RegionHaulSourceAndStoreFusionOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FoodOptimalityMemo, settings.FoodOptimalityMemo, FoodOptimalityMemoOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastThoughtOpinionOffset, settings.FastThoughtOpinionOffset, FastThoughtOpinionOffsetOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastBeautyCellCalc, settings.FastBeautyCellCalc, FastBeautyCellCalcOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastHaulStorageIndex, settings.FastHaulStorageIndex, FastHaulStorageIndexOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastRoomSizeAndNeeds, settings.FastRoomSizeAndNeeds, FastRoomSizeAndNeedsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.PeacefulHostilityReject, settings.PeacefulHostilityReject, PeacefulHostilityRejectOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.RoomStatsAndTemp, settings.RoomStatsAndTemp, RoomStatsAndTempOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ApparelOptimizePreFilter, settings.ApparelOptimizePreFilter, ApparelOptimizePreFilterOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPawnGeneration, settings.FastPawnGeneration, FastPawnGenerationOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastIdleWorkSearch, settings.FastIdleWorkSearch, FastIdleWorkSearchOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastBillIngredientSearch, settings.FastBillIngredientSearch, FastBillIngredientSearchOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastSituationalThoughts, settings.FastSituationalThoughts, FastSituationalThoughtsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastAttackTargetSearch, settings.FastAttackTargetSearch, FastAttackTargetSearchOpt.Install);

        // Managers & Lists
        CompatManager.TryApplyFeature(FeatureId.FastReachabilityCache, settings.FastReachabilityCache, FastReachabilityCacheOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.QuestAndTaleTick, settings.QuestAndTaleTick, QuestAndTaleTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastColonyIndexes, settings.FastColonyIndexes, FastColonyIndexesOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.ResourceCounterCoalesce, settings.ResourceCounterCoalesce, ResourceCounterCoalesceOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastBuildingAndComponent, settings.FastBuildingAndComponent, FastBuildingAndComponentOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPassiveThingComps, settings.FastPassiveThingComps, FastPassiveThingCompsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.SafeThingTickThrottle, settings.SafeThingTickThrottle, SafeThingTickThrottleOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastSoundEngine, settings.FastSoundEngine, FastSoundEngineOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastOverlayAndFleck, settings.FastOverlayAndFleck, FastOverlayAndFleckOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastMinorUIReadouts, settings.FastMinorUIReadouts, FastMinorUIReadoutsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPlantTickAndGrowth, settings.FastPlantTickAndGrowth, FastPlantTickAndGrowthOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastWildPlantAndVisuals, settings.FastWildPlantAndVisuals, FastWildPlantAndVisualsOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastWorldTick, settings.FastWorldTick, FastWorldTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastSingleTickManagers, settings.FastSingleTickManagers, FastSingleTickManagersOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastTraderStockGen, settings.FastTraderStockGen, FastTraderStockGenOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.DormantStaticThingTick, settings.DormantStaticThingTick, DormantStaticThingTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastWorldManagers, settings.FastWorldManagers, FastWorldManagersOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastMapPrePostTick, settings.FastMapPrePostTick, FastMapPrePostTickOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastPathFinder, settings.FastPathFinder, FastPathFinderOpt.Install);
        CompatManager.TryApplyFeature(FeatureId.FastGlowGrid, settings.FastGlowGrid, FastGlowGridOpt.Install);

        Log.Message("[UnleashedOptimizer] Initialized 71 TPS optimization modules.");
    }

    private void ScheduleRecommendedSettingsPrompt()
    {
        LongEventHandler.ExecuteWhenFinished(() =>
            LongEventHandler.ExecuteWhenFinished(() =>
                LongEventHandler.ExecuteWhenFinished(TryShowRecommendedSettingsPrompt)));
    }

    private void TryShowRecommendedSettingsPrompt()
    {
        if (Find.WindowStack == null || Settings == null || !Settings.NeedsRecommendedUpgradePrompt)
        {
            return;
        }

        void MarkUpgradePromptHandled()
        {
            if (Settings == null)
            {
                return;
            }
            Settings.SettingsSchemaVersion = UnleashedOptimizerSettings.CurrentSettingsSchemaVersion;
            Settings.NeedsRecommendedUpgradePrompt = false;
            WriteSettings();
        }

        var dialog = new Dialog_MessageBox(
            text: "UO_UpgradePrompt_Body".Translate(),
            buttonAText: "UO_UpgradePrompt_Apply".Translate().Resolve(),
            buttonAAction: () =>
            {
                Settings.ApplyPresetRecommended();
                MarkUpgradePromptHandled();
            },
            buttonBText: "UO_UpgradePrompt_Keep".Translate().Resolve(),
            buttonBAction: MarkUpgradePromptHandled,
            title: "UO_UpgradePrompt_Title".Translate().Resolve(),
            buttonADestructive: false,
            acceptAction: null,
            cancelAction: MarkUpgradePromptHandled);

        Find.WindowStack.Add(dialog);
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
        if (Settings != null)
        {
            Settings.SettingsSchemaVersion = UnleashedOptimizerSettings.CurrentSettingsSchemaVersion;
            Settings.NeedsRecommendedUpgradePrompt = false;
        }
        base.WriteSettings();
        if (Settings != null)
        {
            CompatManager.SyncSettings(Settings);
        }
    }
}
