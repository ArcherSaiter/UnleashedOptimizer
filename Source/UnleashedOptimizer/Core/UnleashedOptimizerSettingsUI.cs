using System;
using System.Collections.Generic;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer;

internal static class UnleashedOptimizerSettingsUI
{
    private static FeatureTab currentTab = FeatureTab.Stats;
    private static Vector2 scrollPos;
    private static float cachedContentHeight = 600f;
    private static readonly List<TabRecord> Tabs = new(7);

    private static readonly Color RowEvenBg = new(1f, 1f, 1f, 0.028f);
    private static readonly Color RowOddBg = new(1f, 1f, 1f, 0.008f);
    private static readonly Color ActiveBadgeColor = new(0.32f, 0.85f, 0.45f);
    private static readonly Color OffBadgeColor = new(0.60f, 0.60f, 0.64f);
    private static readonly Color CompatBadgeColor = new(0.95f, 0.72f, 0.25f);
    private static readonly Color TrippedBadgeColor = new(0.95f, 0.35f, 0.35f);
    private static readonly Color LosslessTagColor = new(0.35f, 0.80f, 0.88f);
    private static readonly Color ConfigTagColor = new(0.90f, 0.68f, 0.30f);

    public static void Draw(Rect inRect, UnleashedOptimizerSettings settings)
    {
        float y = inRect.y;

        // Top summary & preset bar
        DrawHeader(new Rect(inRect.x, y, inRect.width, 76f), settings);
        y += 80f;

        // Tabs row (TabDrawer expects tabs below top + menu section)
        float tabHeight = 32f;
        Rect menuRect = new(inRect.x, y + tabHeight, inRect.width, inRect.height - (y - inRect.y) - tabHeight);

        Tabs.Clear();
        Tabs.Add(new TabRecord("UO_Tab_Stats".Translate(), () => SwitchTab(FeatureTab.Stats), currentTab == FeatureTab.Stats));
        Tabs.Add(new TabRecord("UO_Tab_PawnTicks".Translate(), () => SwitchTab(FeatureTab.PawnTicks), currentTab == FeatureTab.PawnTicks));
        Tabs.Add(new TabRecord("UO_Tab_Lookups".Translate(), () => SwitchTab(FeatureTab.Lookups), currentTab == FeatureTab.Lookups));
        Tabs.Add(new TabRecord("UO_Tab_ColonyAI".Translate(), () => SwitchTab(FeatureTab.ColonyAI), currentTab == FeatureTab.ColonyAI));
        Tabs.Add(new TabRecord("UO_Tab_Managers".Translate(), () => SwitchTab(FeatureTab.Managers), currentTab == FeatureTab.Managers));
        Tabs.Add(new TabRecord("UO_Tab_MediaUI".Translate(), () => SwitchTab(FeatureTab.MediaUI), currentTab == FeatureTab.MediaUI));
        Tabs.Add(new TabRecord("UO_Tab_Compat".Translate(), () => SwitchTab(FeatureTab.Compat), currentTab == FeatureTab.Compat));

        Widgets.DrawMenuSection(menuRect);
        TabDrawer.DrawTabs(menuRect, Tabs);

        Rect inner = menuRect.ContractedBy(10f);
        Rect viewRect = new(0f, 0f, inner.width - 18f, Mathf.Max(cachedContentHeight, inner.height));

        Widgets.BeginScrollView(inner, ref scrollPos, viewRect);
        var listing = new Listing_Standard();
        listing.Begin(new Rect(0f, 0f, viewRect.width, 10000f));

        if (currentTab == FeatureTab.Compat)
        {
            DrawCompatTab(listing, settings);
        }
        else
        {
            DrawFeatureTab(listing, settings, currentTab);
        }

        cachedContentHeight = listing.CurHeight + 12f;
        listing.End();
        Widgets.EndScrollView();
    }

    private static void SwitchTab(FeatureTab tab)
    {
        if (currentTab != tab)
        {
            currentTab = tab;
            scrollPos = Vector2.zero;
        }
    }

    private static void DrawHeader(Rect rect, UnleashedOptimizerSettings settings)
    {
        int active = 0;
        int stepped = 0;
        int tripped = 0;
        long totalOps = 0;

        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureId id = (FeatureId)i;
            FeatureRuntimeState st = CompatManager.GetState(id);
            if (st.Tripped) tripped++;
            else if (st.SteppedAside) stepped++;
            else if (CompatManager.IsActive(id)) active++;

            totalOps += CompatManager.GetHits(id) + CompatManager.GetSkips(id);
        }

        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(rect.x, rect.y, rect.width * 0.55f, 28f), "UO_Settings_Header".Translate());

        Text.Font = GameFont.Tiny;
        GUI.color = Color.gray;
        Widgets.Label(new Rect(rect.x, rect.y + 26f, rect.width * 0.62f, 22f), "UO_Settings_Subtitle".Translate());
        GUI.color = new Color(0.78f, 0.90f, 0.80f);
        Widgets.Label(
            new Rect(rect.x, rect.y + 48f, rect.width, 22f),
            "UO_Settings_Summary".Translate(active, FeatureRegistry.Count, stepped, tripped, totalOps.ToString("N0")));
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        // Preset buttons on top-right
        float btnW = 104f;
        float gap = 6f;
        float startX = rect.xMax - (btnW * 4f + gap * 3f);
        float btnY = rect.y + 2f;

        if (Widgets.ButtonText(new Rect(startX, btnY, btnW, 26f), "UO_Preset_Recommended".Translate()))
        {
            settings.ApplyPresetRecommended();
        }
        if (Widgets.ButtonText(new Rect(startX + (btnW + gap), btnY, btnW, 26f), "UO_Preset_LosslessOnly".Translate()))
        {
            settings.ApplyPresetLosslessOnly();
        }
        if (Widgets.ButtonText(new Rect(startX + (btnW + gap) * 2f, btnY, btnW, 26f), "UO_Preset_AllOn".Translate()))
        {
            settings.ApplyPresetAll(true);
        }
        if (Widgets.ButtonText(new Rect(startX + (btnW + gap) * 3f, btnY, btnW, 26f), "UO_Preset_AllOff".Translate()))
        {
            settings.ApplyPresetAll(false);
        }
    }

    private static void DrawFeatureTab(Listing_Standard listing, UnleashedOptimizerSettings settings, FeatureTab tab)
    {
        string secKey = tab switch
        {
            FeatureTab.Stats => "UO_Sec_Stats",
            FeatureTab.PawnTicks => "UO_Sec_PawnTicks",
            FeatureTab.Lookups => "UO_Sec_Lookups",
            FeatureTab.ColonyAI => "UO_Sec_ColonyAI",
            FeatureTab.Managers => "UO_Sec_Managers",
            FeatureTab.MediaUI => "UO_Sec_MediaUI",
            _ => "UO_Sec_Compat"
        };

        Text.Font = GameFont.Small;
        GUI.color = new Color(0.85f, 0.90f, 1f);
        listing.Label(secKey.Translate());
        GUI.color = Color.white;
        listing.GapLine(6f);

        int rowIdx = 0;
        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureMeta meta = FeatureRegistry.All[i];
            if (meta.Tab != tab)
            {
                continue;
            }

            DrawFeatureRow(listing, settings, meta, rowIdx++);

            // Extra per-feature controls
            if (meta.Id == FeatureId.TieredStatCache && settings.TieredStatCache)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_StatCacheShortTicks".Translate(settings.StatCacheShortTicks),
                    ref settings.StatCacheShortTicks,
                    1,
                    60);
                DrawIndentSlider(
                    listing,
                    "UO_Set_StatCacheEventTicks".Translate(settings.StatCacheEventTicks),
                    ref settings.StatCacheEventTicks,
                    1,
                    240);

                Rect moddedRect = listing.GetRect(24f);
                moddedRect.xMin += 28f;
                bool cacheModded = settings.CacheModdedStatParts;
                Widgets.CheckboxLabeled(moddedRect, "UO_Set_CacheModdedStatParts".Translate(), ref cacheModded);
                settings.CacheModdedStatParts = cacheModded;
                TooltipHandler.TipRegion(moddedRect, "UO_Set_CacheModdedStatParts_Tip".Translate());
                listing.Gap(4f);
            }
            else if (meta.Id == FeatureId.BillProductCountCache && settings.BillProductCountCache)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_BillCacheTicks".Translate(settings.BillCountCacheTicks),
                    ref settings.BillCountCacheTicks,
                    1,
                    300);

                Rect customRect = listing.GetRect(24f);
                customRect.xMin += 28f;
                bool custom = settings.CacheCustomBillCounters;
                Widgets.CheckboxLabeled(customRect, "UO_Set_CacheCustomBillCounters".Translate(), ref custom);
                settings.CacheCustomBillCounters = custom;
                TooltipHandler.TipRegion(customRect, "UO_Set_CacheCustomBillCounters_Tip".Translate());
                listing.Gap(4f);
            }
            else if (meta.Id == FeatureId.RoomStatsAndTemp && settings.RoomStatsAndTemp)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_RoomStatCooldownTicks".Translate(settings.RoomStatCooldownTicks),
                    ref settings.RoomStatCooldownTicks,
                    0,
                    120);
            }
            else if (meta.Id == FeatureId.FastMinorUIReadouts && settings.FastMinorUIReadouts)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_MinorReadoutRefreshTicks".Translate(settings.MinorReadoutRefreshTicks),
                    ref settings.MinorReadoutRefreshTicks,
                    1,
                    30);
            }
            else if (meta.Id == FeatureId.SafeThingTickThrottle && settings.SafeThingTickThrottle)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_FrozenRottableThrottleFactor".Translate(settings.FrozenRottableThrottleFactor),
                    ref settings.FrozenRottableThrottleFactor,
                    1,
                    8);
                DrawIndentSlider(
                    listing,
                    "UO_Set_ClimateBuildingThrottleFactor".Translate(settings.ClimateBuildingThrottleFactor),
                    ref settings.ClimateBuildingThrottleFactor,
                    1,
                    6);
            }
            else if (meta.Id == FeatureId.FastPlantTickAndGrowth && settings.FastPlantTickAndGrowth)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_WildPlantTickMultiplier".Translate(settings.WildPlantTickMultiplier),
                    ref settings.WildPlantTickMultiplier,
                    1,
                    20);

                Rect leafRect = listing.GetRect(24f);
                leafRect.xMin += 28f;
                bool disableLeaves = settings.DisableLeafMotes;
                Widgets.CheckboxLabeled(leafRect, "UO_Set_DisableLeafMotes".Translate(), ref disableLeaves);
                settings.DisableLeafMotes = disableLeaves;
                TooltipHandler.TipRegion(leafRect, "UO_Set_DisableLeafMotes_Tip".Translate());
                listing.Gap(4f);
            }
            else if (meta.Id == FeatureId.FastWildPlantAndVisuals && settings.FastWildPlantAndVisuals)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_WildPlantSpawnerThrottleFactor".Translate(settings.WildPlantSpawnerThrottleFactor),
                    ref settings.WildPlantSpawnerThrottleFactor,
                    1,
                    10);
            }
            else if (meta.Id == FeatureId.FastWorldTick && settings.FastWorldTick)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_WorldObjectTickInterval".Translate(settings.WorldObjectTickInterval),
                    ref settings.WorldObjectTickInterval,
                    1,
                    250);
            }
            else if (meta.Id == FeatureId.FastThoughtOpinionOffset && settings.FastThoughtOpinionOffset)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_OpinionCacheTicks".Translate(settings.OpinionCacheTicks),
                    ref settings.OpinionCacheTicks,
                    1,
                    180);
            }
            else if (meta.Id == FeatureId.SmartPawnCadence && settings.SmartPawnCadence)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_CalmPawnTickRate".Translate(settings.CalmPawnTickRate),
                    ref settings.CalmPawnTickRate,
                    1,
                    30);
                DrawIndentSlider(
                    listing,
                    "UO_Set_SleepingPawnTickRate".Translate(settings.SleepingPawnTickRate),
                    ref settings.SleepingPawnTickRate,
                    1,
                    60);
                DrawIndentSlider(
                    listing,
                    "UO_Set_WildAnimalTickRate".Translate(settings.WildAnimalTickRate),
                    ref settings.WildAnimalTickRate,
                    15,
                    90);
                DrawIndentSlider(
                    listing,
                    "UO_Set_WorldPawnIntervalRate".Translate(settings.WorldPawnIntervalRate),
                    ref settings.WorldPawnIntervalRate,
                    15,
                    120);
            }
            else if (meta.Id == FeatureId.FastIdleWorkSearch && settings.FastIdleWorkSearch)
            {
                DrawIndentSlider(
                    listing,
                    "UO_Set_IdleWorkSearchCooldownTicks".Translate(settings.IdleWorkSearchCooldownTicks),
                    ref settings.IdleWorkSearchCooldownTicks,
                    30,
                    480);
            }
        }

        listing.Gap(8f);
        Text.Font = GameFont.Tiny;
        GUI.color = Color.gray;
        listing.Label("UO_Settings_RestartNote".Translate());
        GUI.color = Color.white;
        Text.Font = GameFont.Small;
    }

    private static void DrawFeatureRow(Listing_Standard listing, UnleashedOptimizerSettings settings, FeatureMeta meta, int rowIndex)
    {
        FeatureRuntimeState st = CompatManager.GetState(meta.Id);
        bool enabled = settings.IsFeatureEnabled(meta.Id);

        float rowH = 56f;
        Rect row = listing.GetRect(rowH);
        Widgets.DrawBoxSolid(row, (rowIndex & 1) == 0 ? RowEvenBg : RowOddBg);

        Rect inner = row.ContractedBy(6f, 4f);

        // Left checkbox + title
        float checkAreaW = inner.width - 230f;
        bool newVal = enabled;
        Text.Font = GameFont.Small;
        Widgets.CheckboxLabeled(new Rect(inner.x, inner.y, checkAreaW, 24f), meta.TitleKey.Translate(), ref newVal);
        if (newVal != enabled)
        {
            settings.SetFeatureEnabled(meta.Id, newVal);
            CompatManager.SyncSettings(settings);
            DebugLogger.LogToggleChange(meta, newVal);
        }

        // Right-side tags (Lossless/Interval + Status badge)
        float badgeX = inner.xMax - 110f;
        DrawBadge(new Rect(badgeX, inner.y + 1f, 108f, 20f), st, enabled);

        string tagText = meta.RequiresRestartForIL
            ? "UO_Tag_Restart".Translate()
            : (meta.IsLossless ? "UO_Tag_Lossless".Translate() : "UO_Tag_Configurable".Translate());
        Color tagColor = meta.IsLossless ? LosslessTagColor : ConfigTagColor;
        DrawPill(new Rect(badgeX - 116f, inner.y + 1f, 110f, 20f), tagText, tagColor);

        // Short 1-line explanation
        Text.Font = GameFont.Tiny;
        GUI.color = new Color(0.76f, 0.78f, 0.82f);
        Widgets.Label(new Rect(inner.x + 4f, inner.y + 25f, inner.width - 8f, 24f), meta.ShortKey.Translate());
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        string tip = meta.TipKey.Translate();
        if (st.SteppedAside && !string.IsNullOrEmpty(st.StepAsideReason))
        {
            tip += "\n\nCompat: " + st.StepAsideReason;
        }
        else if (!string.IsNullOrEmpty(st.CoexistNotes))
        {
            tip += "\n\n" + "UO_Compat_Coexist".Translate(st.CoexistNotes);
        }
        TooltipHandler.TipRegion(row, tip);
        listing.Gap(2f);
    }

    private static void DrawIndentSlider(Listing_Standard listing, string label, ref int value, int min, int max)
    {
        Rect r = listing.GetRect(26f);
        r.xMin += 28f;
        r.xMax -= 16f;

        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(r.x, r.y + 2f, r.width * 0.58f, 22f), label);
        Text.Font = GameFont.Small;

        float val = Widgets.HorizontalSlider(new Rect(r.x + r.width * 0.60f, r.y + 3f, r.width * 0.40f, 20f), value, min, max, middleAlignment: true);
        value = Mathf.RoundToInt(val);
        listing.Gap(2f);
    }

    private static void DrawCompatTab(Listing_Standard listing, UnleashedOptimizerSettings settings)
    {
        Text.Font = GameFont.Small;
        GUI.color = new Color(0.85f, 0.90f, 1f);
        listing.Label("UO_Sec_Compat".Translate());
        GUI.color = Color.white;
        listing.GapLine(6f);

        bool cb = settings.EnableCircuitBreaker;
        listing.CheckboxLabeled("UO_Compat_CircuitBreaker".Translate(), ref cb, "UO_Compat_CircuitBreaker_Tip".Translate());
        if (cb != settings.EnableCircuitBreaker)
        {
            settings.EnableCircuitBreaker = cb;
            CompatManager.SyncSettings(settings);
        }

        bool dbg = settings.EnableDebugLogging;
        listing.CheckboxLabeled("UO_Compat_DebugLog".Translate(), ref dbg, "UO_Compat_DebugLog_Tip".Translate());
        if (dbg != settings.EnableDebugLogging)
        {
            settings.EnableDebugLogging = dbg;
            CompatManager.SyncSettings(settings);
        }

        if (settings.EnableDebugLogging)
        {
            Rect telRect = listing.GetRect(24f);
            telRect.xMin += 24f;
            bool tel = settings.DebugPeriodicTelemetry;
            Widgets.CheckboxLabeled(telRect, "UO_Compat_DebugTelemetry".Translate(), ref tel);
            TooltipHandler.TipRegion(telRect, "UO_Compat_DebugTelemetry_Tip".Translate());
            if (tel != settings.DebugPeriodicTelemetry)
            {
                settings.DebugPeriodicTelemetry = tel;
                CompatManager.SyncSettings(settings);
            }

            if (settings.DebugPeriodicTelemetry)
            {
                int prevInterval = settings.DebugLogIntervalSeconds;
                DrawIndentSlider(
                    listing,
                    "UO_Compat_DebugInterval".Translate(settings.DebugLogIntervalSeconds),
                    ref settings.DebugLogIntervalSeconds,
                    5,
                    300);
                if (settings.DebugLogIntervalSeconds != prevInterval)
                {
                    CompatManager.SyncSettings(settings);
                }
            }

            Rect errRect = listing.GetRect(24f);
            errRect.xMin += 24f;
            bool vErr = settings.DebugVerboseErrors;
            Widgets.CheckboxLabeled(errRect, "UO_Compat_DebugVerboseErrors".Translate(), ref vErr);
            TooltipHandler.TipRegion(errRect, "UO_Compat_DebugVerboseErrors_Tip".Translate());
            if (vErr != settings.DebugVerboseErrors)
            {
                settings.DebugVerboseErrors = vErr;
                CompatManager.SyncSettings(settings);
            }
            listing.Gap(4f);
        }

        listing.Gap(4f);
        Rect btnRow = listing.GetRect(28f);
        float bw = 148f;
        float bgap = 8f;
        if (Widgets.ButtonText(new Rect(btnRow.x, btnRow.y, bw, 26f), "UO_Compat_ResetCounters".Translate()))
        {
            CompatManager.ResetCounters();
            DebugLogger.Info("UI", "Optimization counters reset by user.");
        }
        if (Widgets.ButtonText(new Rect(btnRow.x + (bw + bgap), btnRow.y, bw, 26f), "UO_Compat_CopyReport".Translate()))
        {
            GUIUtility.systemCopyBuffer = CompatManager.BuildReport();
            Messages.Message("UO_Compat_CopiedMsg".Translate(), MessageTypeDefOf.TaskCompletion, historical: false);
        }
        if (Widgets.ButtonText(new Rect(btnRow.x + (bw + bgap) * 2f, btnRow.y, bw, 26f), "UO_Compat_DumpDebugLog".Translate()))
        {
            DebugLogger.DumpFullDiagnosticSnapshot(settings);
            Messages.Message("UO_Compat_DumpedMsg".Translate(), MessageTypeDefOf.TaskCompletion, historical: false);
        }
        if (Widgets.ButtonText(new Rect(btnRow.x + (bw + bgap) * 3f, btnRow.y, bw, 26f), "UO_Compat_RerunAudit".Translate()))
        {
            CompatManager.RunCompatibilityAudit();
            Messages.Message("UO_Compat_AuditedMsg".Translate(), MessageTypeDefOf.TaskCompletion, historical: false);
        }

        listing.Gap(8f);

        // Table header
        Rect hdr = listing.GetRect(22f);
        Text.Font = GameFont.Tiny;
        GUI.color = Color.gray;
        Widgets.Label(new Rect(hdr.x + 4f, hdr.y, 210f, 20f), "UO_Compat_ColFeature".Translate());
        Widgets.Label(new Rect(hdr.x + 218f, hdr.y, 100f, 20f), "UO_Compat_ColStatus".Translate());
        Widgets.Label(new Rect(hdr.x + 324f, hdr.y, 145f, 20f), "UO_Compat_ColStats".Translate());
        Widgets.Label(new Rect(hdr.x + 474f, hdr.y, hdr.width - 474f, 20f), "UO_Compat_ColNotes".Translate());
        GUI.color = Color.white;
        listing.GapLine(4f);

        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureMeta meta = FeatureRegistry.All[i];
            FeatureRuntimeState st = CompatManager.GetState(meta.Id);
            bool enabled = settings.IsFeatureEnabled(meta.Id);

            Rect row = listing.GetRect(24f);
            Widgets.DrawBoxSolid(row, (i & 1) == 0 ? RowEvenBg : RowOddBg);

            Widgets.Label(new Rect(row.x + 4f, row.y + 2f, 210f, 20f), meta.TitleKey.Translate());
            DrawBadge(new Rect(row.x + 218f, row.y + 2f, 98f, 18f), st, enabled);

            long hits = CompatManager.GetHits(meta.Id);
            long skips = CompatManager.GetSkips(meta.Id);
            Widgets.Label(new Rect(row.x + 324f, row.y + 2f, 145f, 20f), $"{skips:N0} skip / {hits:N0} hit");

            string note = !string.IsNullOrEmpty(st.StepAsideReason)
                ? st.StepAsideReason
                : !string.IsNullOrEmpty(st.CoexistNotes)
                    ? st.CoexistNotes
                    : "UO_Compat_None".Translate().ToString();

            GUI.color = st.SteppedAside || st.Tripped ? CompatBadgeColor : Color.gray;
            Widgets.Label(new Rect(row.x + 474f, row.y + 2f, row.width - 478f, 20f), note);
            GUI.color = Color.white;
            TooltipHandler.TipRegion(row, note);
        }

        Text.Font = GameFont.Small;
    }

    private static void DrawBadge(Rect rect, FeatureRuntimeState st, bool enabled)
    {
        string label;
        Color c;
        if (st.Tripped)
        {
            label = "UO_Badge_Tripped".Translate();
            c = TrippedBadgeColor;
        }
        else if (st.SteppedAside)
        {
            label = "UO_Badge_Compat".Translate();
            c = CompatBadgeColor;
        }
        else if (!enabled || !st.PatchInstalled)
        {
            label = "UO_Badge_Off".Translate();
            c = OffBadgeColor;
        }
        else
        {
            label = "UO_Badge_Active".Translate();
            c = ActiveBadgeColor;
        }
        DrawPill(rect, label, c);
    }

    private static void DrawPill(Rect rect, string text, Color color)
    {
        Widgets.DrawBoxSolid(rect, new Color(color.r, color.g, color.b, 0.16f));
        Color prev = GUI.color;
        GUI.color = new Color(color.r, color.g, color.b, 0.65f);
        Widgets.DrawBox(rect, 1);
        GUI.color = color;
        Text.Font = GameFont.Tiny;
        TextAnchor prevAnchor = Text.Anchor;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(rect, text);
        Text.Anchor = prevAnchor;
        Text.Font = GameFont.Small;
        GUI.color = prev;
    }
}
