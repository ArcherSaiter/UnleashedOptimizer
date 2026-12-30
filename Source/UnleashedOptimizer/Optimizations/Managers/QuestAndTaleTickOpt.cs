using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Managers;

internal static class QuestAndTaleTickOpt
{
    private sealed class QuestTickState
    {
        public List<Quest>? HistList;
        public int LastHistVersion = -1;
        public int EarliestClearTick = int.MaxValue;
        public readonly List<Quest> PendingHistorical = new();
    }

    private sealed class TaleExpireState
    {
        public List<Tale>? SourceList;
        public int LastVersion = -1;
        public int LastUsedGen = -1;
        public int NextExpireAbsTick = int.MinValue;
    }

    private static readonly ConditionalWeakTable<QuestManager, QuestTickState> QuestStates = new();
    private static readonly ConditionalWeakTable<TaleManager, TaleExpireState> TaleStates = new();

    private static AccessTools.FieldRef<QuestManager, List<Quest>>? histQuestsRef;
    private static AccessTools.FieldRef<QuestManager, List<Quest>>? activeQuestsRef;
    private static AccessTools.FieldRef<List<Quest>, int>? questListVerRef;
    private static AccessTools.FieldRef<Quest, bool>? questCleanedUpRef;
    private static AccessTools.FieldRef<Quest, List<QuestPart>>? questPartsRef;

    private static AccessTools.FieldRef<TaleManager, List<Tale>>? talesRef;
    private static AccessTools.FieldRef<List<Tale>, int>? taleListVerRef;
    private static Action<TaleManager, Tale>? removeTaleDelegate;

    private static int taleUsedGen = 1;

    public static void Install(Harmony harmony)
    {
        histQuestsRef = ReflectionUtil.TryFieldRef<QuestManager, List<Quest>>("historicalQuests")
            ?? throw new InvalidOperationException("QuestManager.historicalQuests not found.");
        activeQuestsRef = ReflectionUtil.TryFieldRef<QuestManager, List<Quest>>("activeQuests")
            ?? throw new InvalidOperationException("QuestManager.activeQuests not found.");
        questListVerRef = ReflectionUtil.TryListVersionRef<Quest>()
            ?? throw new InvalidOperationException("List<Quest>._version not found.");
        questCleanedUpRef = ReflectionUtil.TryFieldRef<Quest, bool>("cleanedUp")
            ?? throw new InvalidOperationException("Quest.cleanedUp not found.");
        questPartsRef = ReflectionUtil.TryFieldRef<Quest, List<QuestPart>>("parts")
            ?? throw new InvalidOperationException("Quest.parts not found.");

        talesRef = ReflectionUtil.TryFieldRef<TaleManager, List<Tale>>("tales")
            ?? throw new InvalidOperationException("TaleManager.tales not found.");
        taleListVerRef = ReflectionUtil.TryListVersionRef<Tale>()
            ?? throw new InvalidOperationException("List<Tale>._version not found.");
        MethodInfo removeTale = AccessTools.DeclaredMethod(typeof(TaleManager), "RemoveTale", new[] { typeof(Tale) })
            ?? throw new InvalidOperationException("TaleManager.RemoveTale not found.");
        removeTaleDelegate = AccessTools.MethodDelegate<Action<TaleManager, Tale>>(removeTale);

        MethodInfo qmTick = AccessTools.DeclaredMethod(typeof(QuestManager), nameof(QuestManager.QuestManagerTick))
            ?? throw new InvalidOperationException("QuestManager.QuestManagerTick not found.");
        MethodInfo qTick = AccessTools.DeclaredMethod(typeof(Quest), nameof(Quest.QuestTick))
            ?? throw new InvalidOperationException("Quest.QuestTick not found.");
        MethodInfo tmTick = AccessTools.DeclaredMethod(typeof(TaleManager), nameof(TaleManager.TaleManagerTick))
            ?? throw new InvalidOperationException("TaleManager.TaleManagerTick not found.");
        MethodInfo rmExpired = AccessTools.DeclaredMethod(typeof(TaleManager), "RemoveExpiredTales")
            ?? throw new InvalidOperationException("TaleManager.RemoveExpiredTales not found.");

        string baseId = FeatureRegistry.Get(FeatureId.QuestAndTaleTick).SubId;
        var hQuest = new Harmony(baseId + ".quest");
        hQuest.Patch(qmTick, prefix: new HarmonyMethod(typeof(QuestAndTaleTickOpt), nameof(QuestManagerTickPrefix)) { priority = Priority.Low });

        var hTale = new Harmony(baseId + ".tale");
        hTale.Patch(tmTick, prefix: new HarmonyMethod(typeof(QuestAndTaleTickOpt), nameof(TaleManagerTickPrefix)) { priority = Priority.Low });

        MethodInfo? newlyUsed = AccessTools.DeclaredMethod(typeof(Tale), nameof(Tale.Notify_NewlyUsed));
        if (newlyUsed != null)
        {
            hTale.Patch(newlyUsed, postfix: new HarmonyMethod(typeof(QuestAndTaleTickOpt), nameof(OnTaleUsed)));
        }

        CompatManager.RegisterGuard(FeatureId.QuestAndTaleTick, qmTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, subHarmony: hQuest);
        CompatManager.RegisterGuard(FeatureId.QuestAndTaleTick, qTick, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hQuest);
        CompatManager.RegisterGuard(FeatureId.QuestAndTaleTick, tmTick, GuardMode.StepAsideOnTranspilerOrLowerPrefix, subHarmony: hTale);
        CompatManager.RegisterGuard(FeatureId.QuestAndTaleTick, rmExpired, GuardMode.StepAsideOnAnyForeignPatch, subHarmony: hTale);
    }

    private static void OnTaleUsed()
    {
        Interlocked.Increment(ref taleUsedGen);
    }

    private static bool QuestManagerTickPrefix(QuestManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.QuestAndTaleTick))
        {
            return true;
        }

        try
        {
            List<Quest> historical = histQuestsRef!(__instance);
            List<Quest> active = activeQuestsRef!(__instance);
            QuestTickState state = QuestStates.GetOrCreateValue(__instance);

            int histVer = questListVerRef!(historical);
            if (!ReferenceEquals(state.HistList, historical) || state.LastHistVersion != histVer)
            {
                RebuildPendingHistorical(historical, state, histVer);
            }

            int nowGame = Find.TickManager.TicksGame;
            if (state.PendingHistorical.Count > 0 && nowGame >= state.EarliestClearTick)
            {
                TickPendingHistorical(state, nowGame);
            }
            else if (state.PendingHistorical.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.QuestAndTaleTick);
            }

            bool anyBecameHistorical = false;
            for (int j = 0; j < active.Count; j++)
            {
                Quest q = active[j];
                q.QuestTick();
                if (q.Historical)
                {
                    historical.Add(q);
                    if (!questCleanedUpRef!(q) || questPartsRef!(q).Count > 0)
                    {
                        state.PendingHistorical.Add(q);
                        UpdateEarliestClear(state, q);
                    }
                    state.LastHistVersion = questListVerRef!(historical);
                    active[j] = null!;
                    anyBecameHistorical = true;
                }
            }

            if (anyBecameHistorical)
            {
                active.RemoveAll(static q => q == null);
            }

            CompatManager.RecordHit(FeatureId.QuestAndTaleTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.QuestAndTaleTick, ex);
            return true;
        }
    }

    private static void RebuildPendingHistorical(List<Quest> historical, QuestTickState state, int ver)
    {
        state.PendingHistorical.Clear();
        state.EarliestClearTick = int.MaxValue;
        for (int i = 0; i < historical.Count; i++)
        {
            Quest q = historical[i];
            if (!questCleanedUpRef!(q) || questPartsRef!(q).Count > 0)
            {
                state.PendingHistorical.Add(q);
                UpdateEarliestClear(state, q);
            }
        }
        state.HistList = historical;
        state.LastHistVersion = ver;
    }

    private static void TickPendingHistorical(QuestTickState state, int nowGame)
    {
        int nextEarliest = int.MaxValue;
        List<Quest> pending = state.PendingHistorical;
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            Quest q = pending[i];
            if (!questCleanedUpRef!(q))
            {
                q.CleanupQuestParts();
            }
            if (q.TicksSinceCleanup >= 1800000)
            {
                questPartsRef!(q).Clear();
                pending.RemoveAt(i);
            }
            else if (questPartsRef!(q).Count == 0 && questCleanedUpRef!(q))
            {
                pending.RemoveAt(i);
            }
            else
            {
                int due = !questCleanedUpRef!(q) ? int.MinValue : (q.cleanupTick + 1800000);
                if (due < nextEarliest)
                {
                    nextEarliest = due;
                }
            }
        }
        state.EarliestClearTick = nextEarliest;
        _ = nowGame;
    }

    private static void UpdateEarliestClear(QuestTickState state, Quest q)
    {
        int due = !questCleanedUpRef!(q) ? int.MinValue : (q.cleanupTick + 1800000);
        if (due < state.EarliestClearTick)
        {
            state.EarliestClearTick = due;
        }
    }

    private static bool TaleManagerTickPrefix(TaleManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.QuestAndTaleTick))
        {
            return true;
        }

        try
        {
            List<Tale> tales = talesRef!(__instance);
            TaleExpireState state = TaleStates.GetOrCreateValue(__instance);
            int ver = taleListVerRef!(tales);
            int used = Volatile.Read(ref taleUsedGen);
            int nowAbs = Find.TickManager.TicksAbs;

            if (ReferenceEquals(state.SourceList, tales)
                && state.LastVersion == ver
                && state.LastUsedGen == used
                && nowAbs < state.NextExpireAbsTick)
            {
                CompatManager.RecordSkip(FeatureId.QuestAndTaleTick);
                return false;
            }

            int earliestExpire = int.MaxValue;
            for (int i = tales.Count - 1; i >= 0; i--)
            {
                Tale t = tales[i];
                if (t.Expired)
                {
                    removeTaleDelegate!(__instance, t);
                    continue;
                }

                if (t.Unused && t.def.type == TaleType.Expirable)
                {
                    // Subtract 2 ticks safety margin for float rounding on expireDays * 60000f.
                    int expTick = t.date + Math.Max(0, (int)Math.Floor(t.def.expireDays * 60000f) - 2);
                    if (expTick < earliestExpire)
                    {
                        earliestExpire = expTick;
                    }
                }
            }

            state.SourceList = tales;
            state.LastVersion = taleListVerRef!(tales);
            state.LastUsedGen = used;
            state.NextExpireAbsTick = earliestExpire;
            CompatManager.RecordHit(FeatureId.QuestAndTaleTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.QuestAndTaleTick, ex);
            return true;
        }
    }
}
