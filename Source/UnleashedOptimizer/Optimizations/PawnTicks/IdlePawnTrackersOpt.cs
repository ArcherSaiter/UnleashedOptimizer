using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class IdlePawnTrackersOpt
{
    private static AccessTools.FieldRef<Pawn_ApparelTracker, List<Apparel>?>? lockedApparelRef;

    private static AccessTools.FieldRef<Pawn_PsychicEntropyTracker, Pawn>? entropyPawnRef;
    private static AccessTools.FieldRef<Pawn_PsychicEntropyTracker, float>? currentEntropyRef;
    private static AccessTools.FieldRef<Pawn_PsychicEntropyTracker, int>? ticksSinceLastMoteRef;
    private static AccessTools.FieldRef<Pawn_PsychicEntropyTracker, float>? currentPsyfocusRef;
    private static AccessTools.FieldRef<int[]>? ticksBetweenMotesRef;
    private static Func<Pawn_PsychicEntropyTracker, float>? psyfocusFallPerDayFn;

    private static AccessTools.FieldRef<Pawn_GuestTracker, Pawn>? guestPawnRef;

    private static AccessTools.FieldRef<Pawn_RoyaltyTracker, List<RoyalTitle>>? titlesRef;
    private static AccessTools.FieldRef<Pawn_RoyaltyTracker, Dictionary<Faction, Pawn>>? heirsRef;
    private static AccessTools.FieldRef<Pawn_RoyaltyTracker, List<FactionPermit>>? factionPermitsRef;
    private static AccessTools.FieldRef<Pawn_RoyaltyTracker, List<Faction>>? factionHeirsToClearTmpRef;

    private static AccessTools.FieldRef<Pawn_IdeoTracker, Pawn>? ideoPawnRef;
    private static AccessTools.FieldRef<Pawn_IdeoTracker, Ideo?>? ideoRef;
    private static AccessTools.FieldRef<Pawn_IdeoTracker, float>? certaintyIntRef;
    private static AccessTools.FieldRef<Pawn_IdeoTracker, int>? lastCacheIdRef;
    private static Func<Pawn_IdeoTracker, float, float>? applyCertaintyChangeFactorFn;
    private static Action<Pawn_IdeoTracker>? recacheIdeoComponentsFn;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.IdlePawnTrackers).SubId;

        // Sub-patch A: Pawn_ApparelTracker.ApparelTrackerTickInterval
        lockedApparelRef = ReflectionUtil.TryFieldRef<Pawn_ApparelTracker, List<Apparel>?>("lockedApparel")
            ?? throw new InvalidOperationException("Pawn_ApparelTracker.lockedApparel not found.");
        MethodInfo? mApparel = AccessTools.DeclaredMethod(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.ApparelTrackerTickInterval), new[] { typeof(int) });
        if (mApparel != null)
        {
            var hApp = new Harmony(baseId + ".apparel");
            hApp.Patch(mApparel, prefix: new HarmonyMethod(typeof(IdlePawnTrackersOpt), nameof(ApparelTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.IdlePawnTrackers, mApparel, GuardMode.StepAsideOnConflict, allowOwnerPrefix: "wowgag.guiperformancepatch", subHarmony: hApp);
        }

        // Sub-patch B: Pawn_PsychicEntropyTracker.PsychicEntropyTrackerTickInterval
        entropyPawnRef = ReflectionUtil.TryFieldRef<Pawn_PsychicEntropyTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_PsychicEntropyTracker.pawn not found.");
        currentEntropyRef = ReflectionUtil.TryFieldRef<Pawn_PsychicEntropyTracker, float>("currentEntropy")
            ?? throw new InvalidOperationException("Pawn_PsychicEntropyTracker.currentEntropy not found.");
        ticksSinceLastMoteRef = ReflectionUtil.TryFieldRef<Pawn_PsychicEntropyTracker, int>("ticksSinceLastMote")
            ?? throw new InvalidOperationException("Pawn_PsychicEntropyTracker.ticksSinceLastMote not found.");
        currentPsyfocusRef = ReflectionUtil.TryFieldRef<Pawn_PsychicEntropyTracker, float>("currentPsyfocus")
            ?? throw new InvalidOperationException("Pawn_PsychicEntropyTracker.currentPsyfocus not found.");
        FieldInfo? fTicksBetweenMotes = AccessTools.Field(typeof(Pawn_PsychicEntropyTracker), "TicksBetweenMotes");
        MethodInfo? mPsyFall = AccessTools.PropertyGetter(typeof(Pawn_PsychicEntropyTracker), "PsyfocusFallPerDay");
        MethodInfo? mPsyTick = AccessTools.DeclaredMethod(typeof(Pawn_PsychicEntropyTracker), nameof(Pawn_PsychicEntropyTracker.PsychicEntropyTrackerTickInterval), new[] { typeof(int) });
        if (fTicksBetweenMotes != null && mPsyFall != null && mPsyTick != null)
        {
            ticksBetweenMotesRef = AccessTools.StaticFieldRefAccess<int[]>(fTicksBetweenMotes);
            psyfocusFallPerDayFn = (Func<Pawn_PsychicEntropyTracker, float>)mPsyFall.CreateDelegate(typeof(Func<Pawn_PsychicEntropyTracker, float>));
            var hPsy = new Harmony(baseId + ".psychic");
            hPsy.Patch(mPsyTick, prefix: new HarmonyMethod(typeof(IdlePawnTrackersOpt), nameof(PsychicTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.IdlePawnTrackers, mPsyTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: "wowgag.guiperformancepatch", subHarmony: hPsy);
        }

        // Sub-patch C: Pawn_GuestTracker.GuestTrackerTickInterval
        guestPawnRef = ReflectionUtil.TryFieldRef<Pawn_GuestTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_GuestTracker.pawn not found.");
        MethodInfo? mGuest = AccessTools.DeclaredMethod(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.GuestTrackerTickInterval), new[] { typeof(int) });
        if (mGuest != null)
        {
            var hGuest = new Harmony(baseId + ".guest");
            hGuest.Patch(mGuest, prefix: new HarmonyMethod(typeof(IdlePawnTrackersOpt), nameof(GuestTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.IdlePawnTrackers, mGuest, GuardMode.StepAsideOnConflict, allowOwnerPrefix: "wowgag.guiperformancepatch", subHarmony: hGuest);
            CompatManager.RegisterGuard(FeatureId.IdlePawnTrackers, AccessTools.Method(typeof(PrisonBreakUtility), nameof(PrisonBreakUtility.InitiatePrisonBreakMtbDays)), GuardMode.StepAsideOnConflict, subHarmony: hGuest);
            CompatManager.RegisterGuard(FeatureId.IdlePawnTrackers, AccessTools.Method(typeof(SlaveRebellionUtility), nameof(SlaveRebellionUtility.InitiateSlaveRebellionMtbDays)), GuardMode.StepAsideOnConflict, subHarmony: hGuest);
        }

        // Sub-patch D: Pawn_RoyaltyTracker.RoyaltyTrackerTickInterval
        titlesRef = ReflectionUtil.TryFieldRef<Pawn_RoyaltyTracker, List<RoyalTitle>>("titles")
            ?? throw new InvalidOperationException("Pawn_RoyaltyTracker.titles not found.");
        heirsRef = ReflectionUtil.TryFieldRef<Pawn_RoyaltyTracker, Dictionary<Faction, Pawn>>("heirs")
            ?? throw new InvalidOperationException("Pawn_RoyaltyTracker.heirs not found.");
        factionPermitsRef = ReflectionUtil.TryFieldRef<Pawn_RoyaltyTracker, List<FactionPermit>>("factionPermits")
            ?? throw new InvalidOperationException("Pawn_RoyaltyTracker.factionPermits not found.");
        factionHeirsToClearTmpRef = ReflectionUtil.TryFieldRef<Pawn_RoyaltyTracker, List<Faction>>("factionHeirsToClearTmp")
            ?? throw new InvalidOperationException("Pawn_RoyaltyTracker.factionHeirsToClearTmp not found.");
        MethodInfo? mRoyalty = AccessTools.DeclaredMethod(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.RoyaltyTrackerTickInterval), new[] { typeof(int) });
        if (mRoyalty != null)
        {
            var hRoy = new Harmony(baseId + ".royalty");
            hRoy.Patch(mRoyalty, prefix: new HarmonyMethod(typeof(IdlePawnTrackersOpt), nameof(RoyaltyTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.IdlePawnTrackers, mRoyalty, GuardMode.StepAsideOnConflict, allowOwnerPrefix: "wowgag.guiperformancepatch", subHarmony: hRoy);
        }

        // Sub-patch E: Pawn_IdeoTracker.IdeoTrackerTickInterval
        ideoPawnRef = ReflectionUtil.TryFieldRef<Pawn_IdeoTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_IdeoTracker.pawn not found.");
        ideoRef = ReflectionUtil.TryFieldRef<Pawn_IdeoTracker, Ideo?>("ideo")
            ?? throw new InvalidOperationException("Pawn_IdeoTracker.ideo not found.");
        certaintyIntRef = ReflectionUtil.TryFieldRef<Pawn_IdeoTracker, float>("certaintyInt")
            ?? throw new InvalidOperationException("Pawn_IdeoTracker.certaintyInt not found.");
        lastCacheIdRef = ReflectionUtil.TryFieldRef<Pawn_IdeoTracker, int>("lastCacheId")
            ?? throw new InvalidOperationException("Pawn_IdeoTracker.lastCacheId not found.");
        MethodInfo? mApplyFactor = AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), "ApplyCertaintyChangeFactor", new[] { typeof(float) });
        MethodInfo? mRecacheIdeo = AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), "RecacheIdeoComponents");
        MethodInfo? mIdeoTick = AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.IdeoTrackerTickInterval), new[] { typeof(int) });
        if (mApplyFactor != null && mRecacheIdeo != null && mIdeoTick != null)
        {
            applyCertaintyChangeFactorFn = (Func<Pawn_IdeoTracker, float, float>)mApplyFactor.CreateDelegate(typeof(Func<Pawn_IdeoTracker, float, float>));
            recacheIdeoComponentsFn = (Action<Pawn_IdeoTracker>)mRecacheIdeo.CreateDelegate(typeof(Action<Pawn_IdeoTracker>));
            var hIdeo = new Harmony(baseId + ".ideo");
            hIdeo.Patch(mIdeoTick, prefix: new HarmonyMethod(typeof(IdlePawnTrackersOpt), nameof(IdeoTickPrefix)));
            CompatManager.RegisterGuard(FeatureId.IdlePawnTrackers, mIdeoTick, GuardMode.StepAsideOnConflict, allowOwnerPrefix: "wowgag.guiperformancepatch", subHarmony: hIdeo);
        }
    }

    private static bool ApparelTickPrefix(Pawn_ApparelTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdlePawnTrackers))
        {
            return true;
        }

        try
        {
            Pawn pawn = __instance.pawn;
            if (pawn.IsHashIntervalTick(60000, delta)
                && pawn.IsColonist
                && pawn.Spawned
                && !pawn.Dead
                && __instance.PsychologicallyNude)
            {
                TaleRecorder.RecordTale(TaleDefOf.WalkedNaked, pawn);
            }

            List<Apparel>? locked = lockedApparelRef!(__instance);
            if (locked == null || locked.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.IdlePawnTrackers);
                return false;
            }

            for (int i = locked.Count - 1; i >= 0; i--)
            {
                Apparel item = locked[i];
                if (item.def.useHitPoints && (float)item.HitPoints / (float)item.MaxHitPoints < 0.5f)
                {
                    __instance.Unlock(item);
                }
            }

            CompatManager.RecordHit(FeatureId.IdlePawnTrackers);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdlePawnTrackers, ex);
            return true;
        }
    }

    private static bool PsychicTickPrefix(Pawn_PsychicEntropyTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdlePawnTrackers))
        {
            return true;
        }

        try
        {
            ref float ent = ref currentEntropyRef!(__instance);
            Pawn pawn = entropyPawnRef!(__instance);
            bool activeWork = false;

            if (ent > float.Epsilon)
            {
                activeWork = true;
                ent = Mathf.Max(ent - 1.TicksToSeconds() * __instance.RecoveryRate * delta, 0f);
                if (ent > float.Epsilon)
                {
                    if (!pawn.health.hediffSet.HasHediff(HediffDefOf.PsychicEntropy))
                    {
                        pawn.health.AddHediff(HediffDefOf.PsychicEntropy);
                    }

                    int[] motes = ticksBetweenMotesRef!();
                    int sev = (int)__instance.Severity;
                    ref int since = ref ticksSinceLastMoteRef!(__instance);
                    if (since >= motes[sev])
                    {
                        if (pawn.Spawned)
                        {
                            FleckMaker.AttachedOverlay(pawn, FleckDefOf.EntropyPulse, Vector3.zero);
                        }
                        since = 0;
                    }
                    else
                    {
                        since += delta;
                    }
                }
                else
                {
                    ticksSinceLastMoteRef!(__instance) = 0;
                }
            }
            else
            {
                ticksSinceLastMoteRef!(__instance) = 0;
            }

            if (pawn.IsHashIntervalTick(150, delta) && __instance.NeedsPsyfocus)
            {
                activeWork = true;
                if (!__instance.IsCurrentlyMeditating)
                {
                    ref float psyfocus = ref currentPsyfocusRef!(__instance);
                    psyfocus = Mathf.Clamp(psyfocus - psyfocusFallPerDayFn!(__instance) / 400f, 0f, 1f);
                }
                MeditationUtility.CheckMeditationScheduleTeachOpportunity(pawn);
            }

            if (activeWork)
            {
                CompatManager.RecordHit(FeatureId.IdlePawnTrackers);
            }
            else
            {
                CompatManager.RecordSkip(FeatureId.IdlePawnTrackers);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdlePawnTrackers, ex);
            return true;
        }
    }

    private static bool GuestTickPrefix(Pawn_GuestTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdlePawnTrackers))
        {
            return true;
        }

        try
        {
            GuestStatus status = __instance.guestStatusInt;
            if (status != GuestStatus.Prisoner && status != GuestStatus.Slave)
            {
                CompatManager.RecordSkip(FeatureId.IdlePawnTrackers);
                return false;
            }

            Pawn pawn = guestPawnRef!(__instance);
            if (status == GuestStatus.Prisoner)
            {
                if (ModsConfig.BiotechActive
                    && pawn.IsHashIntervalTick(15000, delta)
                    && SanguophageUtility.CanSafelyBeQueuedForHemogenExtraction(pawn)
                    && __instance.IsInteractionEnabled(PrisonerInteractionModeDefOf.HemogenFarm))
                {
                    HealthCardUtility.CreateSurgeryBill(pawn, RecipeDefOf.ExtractHemogenPack, null, null, sendMessages: false);
                }

                if (pawn.IsHashIntervalTick(2500, delta))
                {
                    float mtb = PrisonBreakUtility.InitiatePrisonBreakMtbDays(pawn);
                    if (mtb >= 0f && Rand.MTBEventOccurs(mtb, 60000f, 2500f))
                    {
                        PrisonBreakUtility.StartPrisonBreak(pawn);
                    }
                }
            }
            else
            {
                if (pawn.IsHashIntervalTick(2500, delta))
                {
                    float mtb = SlaveRebellionUtility.InitiateSlaveRebellionMtbDays(pawn);
                    if (mtb >= 0f && Rand.MTBEventOccurs(mtb, 60000f, 2500f))
                    {
                        SlaveRebellionUtility.StartSlaveRebellion(pawn);
                    }
                }
            }

            CompatManager.RecordHit(FeatureId.IdlePawnTrackers);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdlePawnTrackers, ex);
            return true;
        }
    }

    private static bool RoyaltyTickPrefix(Pawn_RoyaltyTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdlePawnTrackers))
        {
            return true;
        }

        try
        {
            Pawn pawn = __instance.pawn;
            if (pawn.IsHashIntervalTick(37500, delta) && RoyalTitleUtility.ShouldGetBestowingCeremonyQuest(pawn, out Faction questFaction))
            {
                RoyalTitleUtility.GenerateBestowingCeremonyQuest(pawn, questFaction);
            }

            List<RoyalTitle> titles = titlesRef!(__instance);
            Dictionary<Faction, Pawn> heirs = heirsRef!(__instance);
            List<FactionPermit> permits = factionPermitsRef!(__instance);

            if (titles.Count == 0 && heirs.Count == 0 && permits.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.IdlePawnTrackers);
                return false;
            }

            if (titles.Count > 0)
            {
                List<RoyalTitle> activeTitles = __instance.AllTitlesInEffectForReading;
                for (int i = 0; i < activeTitles.Count; i++)
                {
                    activeTitles[i].RoyalTitleTick(delta);
                }
            }

            if (!pawn.Spawned || pawn.RaceProps.Animal)
            {
                CompatManager.RecordHit(FeatureId.IdlePawnTrackers);
                return false;
            }

            if (heirs.Count > 0)
            {
                List<Faction>? clearTmp = null;
                foreach (KeyValuePair<Faction, Pawn> kv in heirs)
                {
                    Pawn heir = kv.Value;
                    if (heir == null || !heir.Dead)
                    {
                        continue;
                    }

                    RoyalTitleDef? currentTitle = __instance.GetCurrentTitle(kv.Key);
                    if (currentTitle != null && currentTitle.canBeInherited)
                    {
                        Find.LetterStack.ReceiveLetter(
                            "LetterTitleHeirLostLabel".Translate(),
                            "LetterTitleHeirLost".Translate(pawn.Named("HOLDER"), heir.Named("HEIR"), kv.Key.Named("FACTION")),
                            LetterDefOf.NegativeEvent,
                            pawn);

                        if (clearTmp == null)
                        {
                            clearTmp = factionHeirsToClearTmpRef!(__instance);
                            clearTmp.Clear();
                        }
                        clearTmp.Add(kv.Key);
                    }
                }

                if (clearTmp != null)
                {
                    for (int i = 0; i < clearTmp.Count; i++)
                    {
                        heirs[clearTmp[i]] = null!;
                    }
                    clearTmp.Clear();
                }
            }

            if (permits.Count > 0)
            {
                int ticks = Find.TickManager.TicksGame;
                for (int i = 0; i < permits.Count; i++)
                {
                    FactionPermit fp = permits[i];
                    if (fp.LastUsedTick > 0 && ticks == fp.LastUsedTick + fp.Permit.CooldownTicks)
                    {
                        Messages.Message("MessagePermitCooldownFinished".Translate(pawn, fp.Permit.LabelCap), pawn, MessageTypeDefOf.PositiveEvent);
                    }
                }
            }

            CompatManager.RecordHit(FeatureId.IdlePawnTrackers);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdlePawnTrackers, ex);
            return true;
        }
    }

    private static bool IdeoTickPrefix(Pawn_IdeoTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.IdlePawnTrackers))
        {
            return true;
        }

        try
        {
            Ideo? ideo = ideoRef!(__instance);
            if (ideo == null)
            {
                CompatManager.RecordSkip(FeatureId.IdlePawnTrackers);
                return false;
            }

            Pawn pawn = ideoPawnRef!(__instance);
            bool skippedCertainty = true;

            if (!pawn.Destroyed && !pawn.InMentalState && !Find.IdeoManager.classicMode && !pawn.Deathresting)
            {
                if (pawn.DevelopmentalStage.Baby())
                {
                    certaintyIntRef!(__instance) = 0f;
                }
                else
                {
                    float changePerDay = pawn.needs?.mood != null
                        ? ConversionTuning.CertaintyPerDayByMoodCurve.Evaluate(pawn.needs.mood.CurLevelPercentage)
                        : 0f;
                    ref float certainty = ref certaintyIntRef!(__instance);
                    if ((changePerDay > 0f && certainty < 1f) || (changePerDay < 0f && certainty > 0f))
                    {
                        skippedCertainty = false;
                        certainty = Mathf.Clamp01(certainty + applyCertaintyChangeFactorFn!(__instance, changePerDay / 60000f) * delta);
                    }
                }
            }

            ref int lastId = ref lastCacheIdRef!(__instance);
            if (ideo.currentCacheId != lastId)
            {
                skippedCertainty = false;
                lastId = ideo.currentCacheId;
                recacheIdeoComponentsFn!(__instance);
            }

            if (skippedCertainty)
            {
                CompatManager.RecordSkip(FeatureId.IdlePawnTrackers);
            }
            else
            {
                CompatManager.RecordHit(FeatureId.IdlePawnTrackers);
            }
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.IdlePawnTrackers, ex);
            return true;
        }
    }
}
