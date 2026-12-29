using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;
using Verse.Steam;

namespace UnleashedOptimizer.Optimizations.MediaUI;

/// <summary>
/// Optimizes RimWorld's per-frame GUI readouts, hotkey/toolbar tips, and empty-list HUD drawers:
/// 1. DateReadout &amp; GlobalControlsUtility.DoRealtimeClock: caches formatted clock/date/width across frames.
/// 2. GlobalControls.TemperatureString &amp; MouseoverReadout: throttles same-cell inspections per MinorReadoutRefreshTicks.
/// 3. TimeControls &amp; PlaySettings: eliminates per-frame .Translate()/ToStringReadable() hotkey string allocations.
/// 4. Messages, LetterStack, and GameConditionManager: O(1) skips when empty.
/// </summary>
internal static class FastMinorUIReadoutsOpt
{
    private const string WowgagPrefix = "wowgag.guiperformancepatch";

    // --- DateReadout ---
    private static AccessTools.FieldRef<string?>? drDateStringRef;
    private static AccessTools.FieldRef<int>? drDateDayRef;
    private static AccessTools.FieldRef<Season>? drDateSeasonRef;
    private static AccessTools.FieldRef<Quadrum>? drDateQuadrumRef;
    private static AccessTools.FieldRef<int>? drDateYearRef;
    private static AccessTools.FieldRef<List<string>>? drHours24Ref;
    private static AccessTools.FieldRef<List<string>>? drHours12Ref;
    private static AccessTools.FieldRef<List<string>>? drSeasonsRef;

    private static PlanetTile cachedDateTile = PlanetTile.Invalid;
    private static Vector2 cachedDateLongLat;
    private static int cachedDateTicks = -1;
    private static int cachedDateHour = -1;
    private static Season cachedDateSeason = Season.Undefined;
    private static bool cachedDateTwelveHour;
    private static bool cachedDateSeasonVis;
    private static LoadedLanguage? cachedDateLang;
    private static float cachedDateWidth;
    private static string cachedDateSeasonStr = string.Empty;

    // --- DoRealtimeClock ---
    private static int cachedClockMinuteKey = -1;
    private static bool cachedClockTwelveHour;
    private static LoadedLanguage? cachedClockLang;
    private static string cachedClockStr = string.Empty;

    // --- GlobalControls.TemperatureString ---
    private static Map? cachedTempMap;
    private static IntVec3 cachedTempCell = IntVec3.Invalid;
    private static int cachedTempBucket = -1;
    private static int cachedTempFrame = -999;
    private static TemperatureDisplayMode cachedTempMode;
    private static LoadedLanguage? cachedTempLang;
    private static string? cachedTempResult;

    // --- MouseoverReadout ---
    private static readonly List<string> CachedMouseLines = new(16);
    private static Map? cachedMouseMap;
    private static IntVec3 cachedMouseCell = IntVec3.Invalid;
    private static int cachedMouseBucket = -1;
    private static int cachedMouseFrame = -999;
    private static bool cachedMouseFogged;
    private static LoadedLanguage? cachedMouseLang;

    // --- TimeControls hotkey tips ---
    private static readonly TimeSpeed[] CachedSpeeds = (TimeSpeed[])Enum.GetValues(typeof(TimeSpeed));
    private static readonly string?[] CachedSpeedTips = new string?[5];
    private static readonly int[] CachedSpeedKeyCodes = new int[5];
    private static LoadedLanguage? cachedTimeTipLang;
    private static bool cachedTimeTipDeck;
    private static string cachedHotKeyWord = string.Empty;

    // --- PlaySettings cached tooltips & labels ---
    private static LoadedLanguage? cachedPlayLang;
    private static bool cachedPlayDeck;
    private static string psColonistBarCtrl = string.Empty;
    private static string psColonistBar = string.Empty;
    private static string psLockNorthUp = string.Empty;
    private static string psImportantLoc = string.Empty;
    private static string psFactionBases = string.Empty;
    private static string psLandmarks = string.Empty;
    private static string psDayNight = string.Empty;
    private static string psWorldFeatures = string.Empty;
    private static string psLearningHelper = string.Empty;
    private static string psZones = string.Empty;
    private static string psRoof = string.Empty;
    private static string psFertility = string.Empty;
    private static string psTerrain = string.Empty;
    private static string psAutoHome = string.Empty;
    private static string psAutoRebuild = string.Empty;
    private static string psTempOverlay = string.Empty;
    private static string psCategorized = string.Empty;
    private static string psPollution = string.Empty;
    private static string psVacuum = string.Empty;
    private static string psCodex = string.Empty;

    private static KeyTipCache tipWorldSearch;
    private static KeyTipCache tipMapSearch;
    private static KeyTipCache tipBeauty;
    private static KeyTipCache tipRoomStats;

    // --- Messages, LetterStack, GameConditionManager ---
    private static AccessTools.FieldRef<List<Message>>? liveMessagesRef;
    private static AccessTools.FieldRef<int>? mouseoverMsgIdxRef;

    private static AccessTools.FieldRef<LetterStack, List<Letter>>? lettersRef;
    private static AccessTools.FieldRef<LetterStack, List<Letter>>? letterQueueRef;
    private static AccessTools.FieldRef<LetterStack, int>? mouseoverLetterIdxRef;
    private static AccessTools.FieldRef<LetterStack, float>? lastTopYRef;

    private static AccessTools.FieldRef<GameConditionManager, List<GameCondition>>? activeConditionsRef;

    private struct KeyTipCache
    {
        public string RawKey;
        public string DescKey;
        public bool Deck;
        public int BoundCode;
        public string DeckLabel;
        public LoadedLanguage? Lang;
        public string CachedTip;

        public string GetTip(KeyBindingDef binding, string rawKey, string descKey)
        {
            LoadedLanguage? lang = LanguageDatabase.activeLanguage;
            bool deck = SteamDeck.IsSteamDeckInNonKeyboardMode;
            if (deck)
            {
                string label = binding != null ? SteamDeck.GetKeyBindingLabel(binding) : "?";
                if (!ReferenceEquals(lang, Lang) || Deck != deck || RawKey != rawKey || DescKey != descKey || DeckLabel != label)
                {
                    Lang = lang;
                    Deck = deck;
                    RawKey = rawKey;
                    DescKey = descKey;
                    DeckLabel = label;
                    string desc = descKey.Translate();
                    CachedTip = label != "?" ? $"{rawKey.Translate()}: {label}\n\n{desc}" : desc;
                }
            }
            else
            {
                int code = binding != null ? (int)KeyPrefs.KeyPrefsData.GetBoundKeyCode(binding, KeyPrefs.BindingSlot.A) : 0;
                if (!ReferenceEquals(lang, Lang) || Deck != deck || RawKey != rawKey || DescKey != descKey || BoundCode != code)
                {
                    Lang = lang;
                    Deck = deck;
                    RawKey = rawKey;
                    DescKey = descKey;
                    BoundCode = code;
                    string keyStr = ((KeyCode)code).ToStringReadable();
                    string desc = descKey.Translate();
                    CachedTip = $"{rawKey.Translate()}: {keyStr}\n\n{desc}";
                }
            }
            return CachedTip;
        }
    }

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastMinorUIReadouts).SubId;

        // Sub-patch A: DateReadout & DoRealtimeClock
        drDateStringRef = StaticField<string?>(typeof(DateReadout), "dateString");
        drDateDayRef = StaticField<int>(typeof(DateReadout), "dateStringDay");
        drDateSeasonRef = StaticField<Season>(typeof(DateReadout), "dateStringSeason");
        drDateQuadrumRef = StaticField<Quadrum>(typeof(DateReadout), "dateStringQuadrum");
        drDateYearRef = StaticField<int>(typeof(DateReadout), "dateStringYear");
        drHours24Ref = StaticField<List<string>>(typeof(DateReadout), "fastHourStrings24h");
        drHours12Ref = StaticField<List<string>>(typeof(DateReadout), "fastHourStrings12h");
        drSeasonsRef = StaticField<List<string>>(typeof(DateReadout), "seasonsCached");

        var hClock = new Harmony(baseId + ".clock");
        if (drDateStringRef != null && drDateDayRef != null && drDateSeasonRef != null && drDateQuadrumRef != null
            && drDateYearRef != null && drHours24Ref != null && drHours12Ref != null && drSeasonsRef != null)
        {
            PatchTarget(hClock,
                AccessTools.DeclaredMethod(typeof(DateReadout), nameof(DateReadout.DateOnGUI), new[] { typeof(Rect) }),
                nameof(DateOnGUIPrefix),
                WowgagPrefix);
            MethodInfo? mDrReset = AccessTools.DeclaredMethod(typeof(DateReadout), nameof(DateReadout.Reset));
            if (mDrReset != null)
            {
                hClock.Patch(mDrReset, postfix: new HarmonyMethod(typeof(FastMinorUIReadoutsOpt), nameof(DateResetPostfix)));
            }
        }
        PatchTarget(hClock,
            AccessTools.DeclaredMethod(typeof(GlobalControlsUtility), nameof(GlobalControlsUtility.DoRealtimeClock),
                new[] { typeof(float), typeof(float), typeof(float).MakeByRefType() }),
            nameof(DoRealtimeClockPrefix),
            WowgagPrefix);

        // Sub-patch B: TemperatureString & MouseoverReadout
        var hReadout = new Harmony(baseId + ".readout");
        MethodInfo? mTempStr = AccessTools.DeclaredMethod(typeof(GlobalControls), "TemperatureString");
        if (mTempStr != null)
        {
            hReadout.Patch(
                mTempStr,
                prefix: new HarmonyMethod(typeof(FastMinorUIReadoutsOpt), nameof(TemperatureStringPrefix)),
                postfix: new HarmonyMethod(typeof(FastMinorUIReadoutsOpt), nameof(TemperatureStringPostfix)));
            CompatManager.RegisterGuard(FeatureId.FastMinorUIReadouts, mTempStr, GuardMode.StepAsideOnConflict, allowOwnerPrefix: WowgagPrefix, subHarmony: hReadout);
        }
        PatchTarget(hReadout,
            AccessTools.DeclaredMethod(typeof(MouseoverReadout), nameof(MouseoverReadout.MouseoverReadoutOnGUI)),
            nameof(MouseoverReadoutOnGUIPrefix),
            WowgagPrefix);

        // Sub-patch C: TimeControls & PlaySettings (independent sub-Harmonies so one UI mod only steps aside its own method)
        var hTimeControls = new Harmony(baseId + ".timecontrols");
        PatchTarget(hTimeControls,
            AccessTools.DeclaredMethod(typeof(TimeControls), nameof(TimeControls.DoTimeControlsGUI), new[] { typeof(Rect) }),
            nameof(DoTimeControlsGUIPrefix),
            WowgagPrefix);

        var hWorldControls = new Harmony(baseId + ".worldcontrols");
        PatchTarget(hWorldControls,
            AccessTools.DeclaredMethod(typeof(PlaySettings), "DoWorldViewControls", new[] { typeof(WidgetRow) }),
            nameof(DoWorldViewControlsPrefix),
            WowgagPrefix);

        var hMapControls = new Harmony(baseId + ".mapcontrols");
        PatchTarget(hMapControls,
            AccessTools.DeclaredMethod(typeof(PlaySettings), "DoMapControls", new[] { typeof(WidgetRow) }),
            nameof(DoMapControlsPrefix),
            WowgagPrefix);

        // Sub-patch D: Empty-fast skips for Messages, LetterStack, GameConditionManager
        liveMessagesRef = StaticField<List<Message>>(typeof(Messages), "liveMessages");
        mouseoverMsgIdxRef = StaticField<int>(typeof(Messages), "mouseoverMessageIndex");
        var hHud = new Harmony(baseId + ".hud");
        if (liveMessagesRef != null && mouseoverMsgIdxRef != null)
        {
            PatchTarget(hHud, AccessTools.DeclaredMethod(typeof(Messages), nameof(Messages.Update)), nameof(MessagesUpdatePrefix));
            PatchTarget(hHud, AccessTools.DeclaredMethod(typeof(Messages), nameof(Messages.MessagesDoGUI)), nameof(MessagesDoGUIPrefix));
        }

        lettersRef = ReflectionUtil.TryFieldRef<LetterStack, List<Letter>>("letters");
        letterQueueRef = ReflectionUtil.TryFieldRef<LetterStack, List<Letter>>("letterQueue");
        mouseoverLetterIdxRef = ReflectionUtil.TryFieldRef<LetterStack, int>("mouseoverLetterIndex");
        lastTopYRef = ReflectionUtil.TryFieldRef<LetterStack, float>("lastTopYInt");
        if (lettersRef != null && letterQueueRef != null && mouseoverLetterIdxRef != null && lastTopYRef != null)
        {
            PatchTarget(hHud, AccessTools.DeclaredMethod(typeof(LetterStack), nameof(LetterStack.LettersOnGUI), new[] { typeof(float) }), nameof(LettersOnGUIPrefix), WowgagPrefix);
            PatchTarget(hHud, AccessTools.DeclaredMethod(typeof(LetterStack), nameof(LetterStack.LetterStackTick)), nameof(LetterStackTickPrefix));
            PatchTarget(hHud, AccessTools.DeclaredMethod(typeof(LetterStack), nameof(LetterStack.LetterStackUpdate)), nameof(LetterStackUpdatePrefix));
        }

        activeConditionsRef = ReflectionUtil.TryFieldRef<GameConditionManager, List<GameCondition>>("activeConditions");
        if (activeConditionsRef != null)
        {
            PatchTarget(hHud, AccessTools.DeclaredMethod(typeof(GameConditionManager), nameof(GameConditionManager.DoConditionsUI), new[] { typeof(Rect) }), nameof(DoConditionsUIPrefix), WowgagPrefix);
        }

        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static AccessTools.FieldRef<T>? StaticField<T>(Type owner, string name)
    {
        FieldInfo? f = AccessTools.Field(owner, name);
        return f != null ? AccessTools.StaticFieldRefAccess<T>(f) : null;
    }

    private static void PatchTarget(Harmony subHarmony, MethodInfo? target, string prefixName, string? allowPrefix = null)
    {
        if (target == null) return;
        subHarmony.Patch(target, prefix: new HarmonyMethod(typeof(FastMinorUIReadoutsOpt), prefixName));
        CompatManager.RegisterGuard(FeatureId.FastMinorUIReadouts, target, GuardMode.StepAsideOnConflict, allowOwnerPrefix: allowPrefix, subHarmony: subHarmony);
    }

    private static void ResetCaches()
    {
        cachedDateTile = PlanetTile.Invalid;
        cachedDateTicks = -1;
        cachedDateHour = -1;
        cachedDateLang = null;

        cachedTempMap = null;
        cachedTempCell = IntVec3.Invalid;
        cachedTempBucket = -1;
        cachedTempFrame = -999;
        cachedTempResult = null;

        CachedMouseLines.Clear();
        cachedMouseMap = null;
        cachedMouseCell = IntVec3.Invalid;
        cachedMouseBucket = -1;
        cachedMouseFrame = -999;
    }

    private static void DateResetPostfix()
    {
        cachedDateTicks = -1;
        cachedDateHour = -1;
        cachedDateLang = null;
    }

    // --- Sub-patch A: DateReadout & RealtimeClock ---

    private static bool DateOnGUIPrefix(Rect dateRect)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        PlanetTile tile;
        bool worldSel = WorldRendererUtility.WorldSelected;
        if (worldSel && Find.WorldSelector.SelectedTile.Valid)
        {
            tile = Find.WorldSelector.SelectedTile;
        }
        else if (worldSel && Find.WorldSelector.NumSelectedObjects > 0)
        {
            tile = Find.WorldSelector.FirstSelectedObject.Tile;
        }
        else
        {
            if (Find.CurrentMap == null)
            {
                return false;
            }
            tile = Find.CurrentMap.Tile;
        }

        if (tile != cachedDateTile)
        {
            cachedDateTile = tile;
            cachedDateLongLat = Find.WorldGrid.LongLatOf(tile);
            cachedDateTicks = -1;
        }

        int ticksAbs = Find.TickManager.TicksAbs;
        bool twelveHour = Prefs.TwelveHourClockMode;
        bool seasonVis = !worldSel && Find.CurrentMap != null;
        LoadedLanguage? lang = LanguageDatabase.activeLanguage;

        int hour = GenDate.HourInteger(ticksAbs, cachedDateLongLat.x);
        List<string> hoursList = twelveHour ? drHours12Ref!() : drHours24Ref!();
        string hourStr = (uint)hour < (uint)hoursList.Count ? hoursList[hour] : string.Empty;

        bool timeJumped = Math.Abs(ticksAbs - cachedDateTicks) >= 2500 || ticksAbs < cachedDateTicks;
        if (timeJumped || hour != cachedDateHour || twelveHour != cachedDateTwelveHour || seasonVis != cachedDateSeasonVis || !ReferenceEquals(lang, cachedDateLang) || drDateStringRef!() == null)
        {
            int day = GenDate.DayOfTwelfth(ticksAbs, cachedDateLongLat.x);
            Season season = GenDate.Season(ticksAbs, cachedDateLongLat);
            Quadrum quadrum = GenDate.Quadrum(ticksAbs, cachedDateLongLat.x);
            int year = GenDate.Year(ticksAbs, cachedDateLongLat.x);
            List<string> seasons = drSeasonsRef!();
            cachedDateSeasonStr = seasonVis && (uint)season < (uint)seasons.Count ? seasons[(int)season] : string.Empty;

            if (day != drDateDayRef!() || season != drDateSeasonRef!() || quadrum != drDateQuadrumRef!() || year != drDateYearRef!() || drDateStringRef!() == null)
            {
                drDateStringRef!() = GenDate.DateReadoutStringAt(ticksAbs, cachedDateLongLat);
                drDateDayRef!() = day;
                drDateSeasonRef!() = season;
                drDateQuadrumRef!() = quadrum;
                drDateYearRef!() = year;
            }

            cachedDateTicks = ticksAbs;
            cachedDateHour = hour;
            cachedDateSeason = season;
            cachedDateTwelveHour = twelveHour;
            cachedDateSeasonVis = seasonVis;
            cachedDateLang = lang;

            Text.Font = GameFont.Small;
            cachedDateWidth = Mathf.Max(
                Mathf.Max(Text.CalcSize(hourStr).x, Text.CalcSize(drDateStringRef()!).x),
                Text.CalcSize(cachedDateSeasonStr).x) + 7f;
        }
        else
        {
            Text.Font = GameFont.Small;
        }

        dateRect.xMin = dateRect.xMax - cachedDateWidth;
        bool mouseOver = Mouse.IsOver(dateRect);
        if (mouseOver)
        {
            Widgets.DrawHighlight(dateRect);
        }

        Widgets.BeginGroup(dateRect);
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.UpperRight;
        Rect rect = dateRect.AtZero();
        rect.xMax -= 7f;
        Widgets.Label(rect, hourStr);
        rect.yMin += 26f;
        Widgets.Label(rect, drDateStringRef()!);
        rect.yMin += 26f;
        if (!cachedDateSeasonStr.NullOrEmpty())
        {
            Widgets.Label(rect, cachedDateSeasonStr);
        }
        Text.Anchor = TextAnchor.UpperLeft;
        Widgets.EndGroup();

        if (mouseOver)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 4; i++)
            {
                Quadrum q = (Quadrum)i;
                sb.AppendLine(q.Label() + " - " + q.GetSeason(cachedDateLongLat.y).LabelCap());
            }
            TaggedString tip = "DateReadoutTip".Translate(
                GenDate.DaysPassed, 15, cachedDateSeason.LabelCap(), 15,
                GenDate.Quadrum(GenTicks.TicksAbs, cachedDateLongLat.x).Label(), sb.ToString());
            TooltipHandler.TipRegion(dateRect, new TipSignal(tip, 86423));
        }

        CompatManager.RecordHit(FeatureId.FastMinorUIReadouts);
        return false;
    }

    private static bool DoRealtimeClockPrefix(float leftX, float width, ref float curBaseY)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        DateTime now = DateTime.Now;
        int minuteKey = now.Hour * 60 + now.Minute;
        bool twelveHour = Prefs.TwelveHourClockMode;
        LoadedLanguage? lang = LanguageDatabase.activeLanguage;

        if (minuteKey != cachedClockMinuteKey || twelveHour != cachedClockTwelveHour || !ReferenceEquals(lang, cachedClockLang))
        {
            cachedClockMinuteKey = minuteKey;
            cachedClockTwelveHour = twelveHour;
            cachedClockLang = lang;
            if (twelveHour)
            {
                string amPm = now.Hour >= 12 ? "PM".Translate() : "AM".Translate();
                cachedClockStr = now.ToString("hh:mm") + " " + amPm;
            }
            else
            {
                cachedClockStr = now.ToString("HH:mm");
            }
        }

        Rect rect = new Rect(leftX - 20f, curBaseY - 26f, width + 20f - 7f, 26f);
        TextAnchor prevAnchor = Text.Anchor;
        Text.Anchor = TextAnchor.MiddleRight;
        Widgets.Label(rect, cachedClockStr);
        Text.Anchor = prevAnchor;
        curBaseY -= 26f;
        CompatManager.RecordHit(FeatureId.FastMinorUIReadouts);
        return false;
    }

    // --- Sub-patch B: TemperatureString & MouseoverReadout ---

    private static bool TemperatureStringPrefix(ref string __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        Map? map = Find.CurrentMap;
        if (map == null) return true;

        IntVec3 cell = UI.MouseCell();
        int refreshTicks = UnleashedOptimizerMod.Settings?.MinorReadoutRefreshTicks ?? 10;
        int ticks = Find.TickManager.TicksGame;
        int bucket = refreshTicks > 1 ? ticks / refreshTicks : ticks;
        int frame = Time.frameCount;
        bool paused = Find.TickManager.Paused;
        TemperatureDisplayMode mode = Prefs.TemperatureMode;
        LoadedLanguage? lang = LanguageDatabase.activeLanguage;

        bool valid = cachedTempResult != null
            && ReferenceEquals(map, cachedTempMap)
            && cell == cachedTempCell
            && bucket == cachedTempBucket
            && mode == cachedTempMode
            && ReferenceEquals(lang, cachedTempLang)
            && (!paused || frame - cachedTempFrame < 15);

        if (valid)
        {
            __result = cachedTempResult!;
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }

        cachedTempMap = map;
        cachedTempCell = cell;
        cachedTempBucket = bucket;
        cachedTempFrame = frame;
        cachedTempMode = mode;
        cachedTempLang = lang;
        return true;
    }

    private static void TemperatureStringPostfix(string __result, bool __runOriginal)
    {
        if (!__runOriginal) return;
        if (CompatManager.IsActive(FeatureId.FastMinorUIReadouts))
        {
            cachedTempResult = __result;
        }
    }

    private static bool MouseoverReadoutOnGUIPrefix(MouseoverReadout __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        if (Event.current.type != EventType.Repaint || Find.MainTabsRoot.OpenTab != null)
        {
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }

        Map? map = Find.CurrentMap;
        if (map == null) return false;

        IntVec3 cell = UI.MouseCell();
        if (!cell.InBounds(map))
        {
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }

        int refreshTicks = UnleashedOptimizerMod.Settings?.MinorReadoutRefreshTicks ?? 10;
        int ticks = Find.TickManager.TicksGame;
        int bucket = refreshTicks > 1 ? ticks / refreshTicks : ticks;
        int frame = Time.frameCount;
        bool paused = Find.TickManager.Paused;
        LoadedLanguage? lang = LanguageDatabase.activeLanguage;
        bool fogged = cell.Fogged(map);

        bool cacheHit = ReferenceEquals(map, cachedMouseMap)
            && cell == cachedMouseCell
            && bucket == cachedMouseBucket
            && fogged == cachedMouseFogged
            && ReferenceEquals(lang, cachedMouseLang)
            && (!paused || frame - cachedMouseFrame < 15);

        if (!cacheHit)
        {
            RebuildMouseoverLines(map, cell, fogged);
            cachedMouseMap = map;
            cachedMouseCell = cell;
            cachedMouseBucket = bucket;
            cachedMouseFrame = frame;
            cachedMouseFogged = fogged;
            cachedMouseLang = lang;
            CompatManager.RecordHit(FeatureId.FastMinorUIReadouts);
        }
        else
        {
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
        }

        GenUI.DrawTextWinterShadow(new Rect(256f, UI.screenHeight - 256, -256f, 256f));
        Text.Font = GameFont.Small;
        GUI.color = new Color(1f, 1f, 1f, 0.8f);

        float baseY = UI.screenHeight - 65f;
        for (int i = 0; i < CachedMouseLines.Count; i++)
        {
            Widgets.Label(new Rect(15f, baseY - i * 19f, 999f, 999f), CachedMouseLines[i]);
        }

        GUI.color = Color.white;
        return false;
    }

    private static void RebuildMouseoverLines(Map map, IntVec3 c, bool fogged)
    {
        CachedMouseLines.Clear();
        if (fogged)
        {
            CachedMouseLines.Add("Undiscovered".Translate());
            return;
        }

        CachedMouseLines.Add(MouseoverUtility.GetGlowLabelByValue(map.glowGrid.GroundGlowAt(c)));

        if (map.Biome.inVacuum)
        {
            float vacuum = c.GetVacuum(map);
            CachedMouseLines.Add($"{ "Vacuum".Translate().CapitalizeFirst() } ({vacuum.ToStringPercent("0")})");
        }

        TerrainDef terrain = c.GetTerrain(map);
        bool polluted = c.IsPolluted(map);
        float fertility = c.GetFertility(map);
        string fertStr = fertility > 0.0001f ? (" " + "FertShort".TranslateSimple() + " " + fertility.ToStringPercent()) : "";
        TaggedString terLabel = polluted ? "PollutedTerrain".Translate(terrain.label).CapitalizeFirst() : terrain.LabelCap;
        string? walkStr = terrain.passability != Traversability.Impassable
            ? $" ({"WalkSpeed".Translate(GenPath.SpeedPercentString(terrain.pathCost))}{fertStr})"
            : null;
        CachedMouseLines.Add(terLabel + walkStr);

        Zone? zone = c.GetZone(map);
        if (zone != null)
        {
            CachedMouseLines.Add(zone.label);
        }

        float snowDepth = map.snowGrid.GetDepth(c);
        if (snowDepth > 0.03f)
        {
            WeatherBuildupCategory cat = WeatherBuildupUtility.GetBuildupCategory(snowDepth);
            CachedMouseLines.Add(
                "Snow".Translate() + " (" + WeatherBuildupUtility.GetSnowDescription(cat) + ") ("
                + "WalkSpeed".Translate(GenPath.SpeedPercentString(WeatherBuildupUtility.MovementTicksAddOn(cat))) + ")");
        }

        if (ModsConfig.OdysseyActive)
        {
            float sandDepth = map.sandGrid.GetDepth(c);
            if (sandDepth > 0.03f)
            {
                WeatherBuildupCategory cat = WeatherBuildupUtility.GetBuildupCategory(sandDepth);
                CachedMouseLines.Add(
                    "Sand".Translate() + " (" + WeatherBuildupUtility.GetSandDescription(cat) + ") ("
                    + "WalkSpeed".Translate(GenPath.SpeedPercentString(WeatherBuildupUtility.MovementTicksAddOn(cat))) + ")");
            }
        }

        List<Thing> things = c.GetThingList(map);
        for (int i = 0; i < things.Count; i++)
        {
            Thing t = things[i];
            CompSelectProxy? proxy = t.TryGetComp<CompSelectProxy>();
            if (proxy != null && proxy.thingToSelect != null)
            {
                t = proxy.thingToSelect;
            }
            if (t.def.category != ThingCategory.Mote && (t is not Pawn p || !p.IsHiddenFromPlayer()))
            {
                CachedMouseLines.Add(t.LabelMouseover);
            }
        }

        RoofDef? roof = c.GetRoof(map);
        if (roof != null)
        {
            CachedMouseLines.Add(roof.LabelCap);
        }

        if (map.gasGrid.AnyGasAt(c))
        {
            TryAddGas(GasType.BlindSmoke, map.gasGrid.DensityAt(c, GasType.BlindSmoke));
            TryAddGas(GasType.ToxGas, map.gasGrid.DensityAt(c, GasType.ToxGas));
            TryAddGas(GasType.RotStink, map.gasGrid.DensityAt(c, GasType.RotStink));
            TryAddGas(GasType.DeadlifeDust, map.gasGrid.DensityAt(c, GasType.DeadlifeDust));
        }

        if (ModsConfig.OdysseyActive && map.waterBodyTracker.TryGetWaterBodyAt(c, out WaterBody body) && body.HasFish)
        {
            string fishLabel = "Fish".Translate().CapitalizeFirst();
            string fishNames = body.CommonFishIncludingExtras.Concat(body.UncommonFish).Select(x => x.label).ToCommaList().CapitalizeFirst();
            string gillRot = string.Empty;
            GameCondition_GillRot? activeGill = map.gameConditionManager.GetActiveCondition<GameCondition_GillRot>();
            if (activeGill != null && !activeGill.HiddenByOtherCondition(map))
            {
                gillRot = " (" + activeGill.LabelCap + ")";
            }
            CachedMouseLines.Add($"{fishLabel}: {fishNames} ({body.Population:F0}/{body.MaxPopulation:F0}){gillRot}");
        }
    }

    private static void TryAddGas(GasType type, byte density)
    {
        if (density > 0)
        {
            CachedMouseLines.Add(type.GetLabel().CapitalizeFirst() + " " + (density / 255f).ToStringPercent("F0"));
        }
    }

    // --- Sub-patch C: TimeControls & PlaySettings ---

    private static bool DoTimeControlsGUIPrefix(Rect timerRect)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        TickManager tickManager = Find.TickManager;
        Widgets.BeginGroup(timerRect);
        Rect rect = new Rect(0f, 0f, TimeControls.TimeButSize.x, TimeControls.TimeButSize.y);

        LoadedLanguage? lang = LanguageDatabase.activeLanguage;
        bool deck = SteamDeck.IsSteamDeckInNonKeyboardMode;
        if (!ReferenceEquals(lang, cachedTimeTipLang) || deck != cachedTimeTipDeck)
        {
            cachedTimeTipLang = lang;
            cachedTimeTipDeck = deck;
            cachedHotKeyWord = "HotKeyTip".Translate();
            Array.Clear(CachedSpeedTips, 0, CachedSpeedTips.Length);
        }

        for (int i = 0; i < CachedSpeeds.Length; i++)
        {
            TimeSpeed speed = CachedSpeeds[i];
            if (speed == TimeSpeed.Ultrafast) continue;

            KeyBindingDef? binding = speed switch
            {
                TimeSpeed.Paused => KeyBindingDefOf.TogglePause,
                TimeSpeed.Normal => KeyBindingDefOf.TimeSpeed_Normal,
                TimeSpeed.Fast => KeyBindingDefOf.TimeSpeed_Fast,
                TimeSpeed.Superfast => KeyBindingDefOf.TimeSpeed_Superfast,
                _ => null
            };

            string? tooltip = null;
            int idx = (int)speed;
            if (deck)
            {
                string label = binding != null ? SteamDeck.GetKeyBindingLabel(binding) : "?";
                if (label != "?")
                {
                    tooltip = $"{cachedHotKeyWord}: {label}";
                }
            }
            else if (binding != null)
            {
                int code = (int)KeyPrefs.KeyPrefsData.GetBoundKeyCode(binding, KeyPrefs.BindingSlot.A);
                if (CachedSpeedTips[idx] == null || CachedSpeedKeyCodes[idx] != code)
                {
                    CachedSpeedKeyCodes[idx] = code;
                    CachedSpeedTips[idx] = $"{cachedHotKeyWord}: {((KeyCode)code).ToStringReadable()}";
                }
                tooltip = CachedSpeedTips[idx];
            }

            if (Widgets.ButtonImage(rect, TexButton.SpeedButtonTextures[(uint)speed], doMouseoverSound: true, tooltip) && !tickManager.ForcePaused)
            {
                if (speed == TimeSpeed.Paused)
                {
                    tickManager.TogglePaused();
                    PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.Pause, KnowledgeAmount.SpecificInteraction);
                }
                else
                {
                    tickManager.CurTimeSpeed = speed;
                    PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.TimeControls, KnowledgeAmount.SpecificInteraction);
                }
                PlayTimeSound(tickManager.CurTimeSpeed);
            }

            if ((!tickManager.ForcePaused ? tickManager.CurTimeSpeed : TimeSpeed.Paused) == speed)
            {
                GUI.DrawTexture(rect, TexUI.HighlightTex);
            }
            rect.x += rect.width;
        }

        if (tickManager.slower.ForcedNormalSpeed)
        {
            Widgets.DrawLineHorizontal(rect.width * 2f, rect.height / 2f, rect.width * 2f);
        }
        if (tickManager.ForcePaused)
        {
            Widgets.DrawLineHorizontal(rect.width, rect.height / 2f, rect.width * 3f);
        }

        Widgets.EndGroup();
        GenUI.AbsorbClicksInRect(timerRect);
        UIHighlighter.HighlightOpportunity(timerRect, "TimeControls");

        if (Event.current.type == EventType.KeyDown)
        {
            HandleTimeHotkeys(tickManager);
        }

        CompatManager.RecordHit(FeatureId.FastMinorUIReadouts);
        return false;
    }

    private static void HandleTimeHotkeys(TickManager tickManager)
    {
        if (KeyBindingDefOf.TogglePause.KeyDownEvent)
        {
            tickManager.TogglePaused();
            PlayTimeSound(tickManager.CurTimeSpeed);
            PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.Pause, KnowledgeAmount.SpecificInteraction);
            Event.current.Use();
        }

        if (!Find.WindowStack.WindowsForcePause)
        {
            if (KeyBindingDefOf.TimeSpeed_Normal.KeyDownEvent)
            {
                tickManager.CurTimeSpeed = TimeSpeed.Normal;
                PlayTimeSound(tickManager.CurTimeSpeed);
                PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.TimeControls, KnowledgeAmount.SpecificInteraction);
                Event.current.Use();
            }
            if (KeyBindingDefOf.TimeSpeed_Fast.KeyDownEvent)
            {
                tickManager.CurTimeSpeed = TimeSpeed.Fast;
                PlayTimeSound(tickManager.CurTimeSpeed);
                PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.TimeControls, KnowledgeAmount.SpecificInteraction);
                Event.current.Use();
            }
            if (KeyBindingDefOf.TimeSpeed_Superfast.KeyDownEvent)
            {
                tickManager.CurTimeSpeed = TimeSpeed.Superfast;
                PlayTimeSound(tickManager.CurTimeSpeed);
                PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.TimeControls, KnowledgeAmount.SpecificInteraction);
                Event.current.Use();
            }
            if (KeyBindingDefOf.TimeSpeed_Slower.KeyDownEvent && tickManager.CurTimeSpeed != TimeSpeed.Paused)
            {
                tickManager.CurTimeSpeed--;
                PlayTimeSound(tickManager.CurTimeSpeed);
                PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.TimeControls, KnowledgeAmount.SpecificInteraction);
                Event.current.Use();
            }
            if (KeyBindingDefOf.TimeSpeed_Faster.KeyDownEvent && (int)tickManager.CurTimeSpeed < 3)
            {
                tickManager.CurTimeSpeed++;
                PlayTimeSound(tickManager.CurTimeSpeed);
                PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.TimeControls, KnowledgeAmount.SpecificInteraction);
                Event.current.Use();
            }
        }

        if (Prefs.DevMode)
        {
            if (KeyBindingDefOf.TimeSpeed_Ultrafast.KeyDownEvent)
            {
                tickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                PlayTimeSound(tickManager.CurTimeSpeed);
                Event.current.Use();
            }
            if (KeyBindingDefOf.Dev_TickOnce.KeyDownEvent && tickManager.CurTimeSpeed == TimeSpeed.Paused)
            {
                tickManager.DoSingleTick();
                SoundDefOf.Clock_Stop.PlayOneShotOnCamera();
            }
        }
    }

    private static void PlayTimeSound(TimeSpeed speed)
    {
        SoundDef? def = speed switch
        {
            TimeSpeed.Paused => SoundDefOf.Clock_Stop,
            TimeSpeed.Normal => SoundDefOf.Clock_Normal,
            TimeSpeed.Fast => SoundDefOf.Clock_Fast,
            TimeSpeed.Superfast => SoundDefOf.Clock_Superfast,
            TimeSpeed.Ultrafast => SoundDefOf.Clock_Superfast,
            _ => null
        };
        def?.PlayOneShotOnCamera();
        SteamDeck.Vibrate();
    }

    private static void EnsurePlaySettingLabels()
    {
        LoadedLanguage? lang = LanguageDatabase.activeLanguage;
        bool deck = SteamDeck.IsSteamDeckInNonKeyboardMode;
        if (ReferenceEquals(lang, cachedPlayLang) && deck == cachedPlayDeck)
        {
            return;
        }

        cachedPlayLang = lang;
        cachedPlayDeck = deck;
        psColonistBarCtrl = "ShowColonistBarToggleButtonController".Translate();
        psColonistBar = "ShowColonistBarToggleButton".Translate();
        psLockNorthUp = "LockNorthUpToggleButton".Translate();
        psImportantLoc = "ShowImportantExpandingIconsToggleButton".Translate();
        psFactionBases = "ShowBasesExpandingIconsToggleButton".Translate();
        psLandmarks = "ShowExpandingLandmarksToggleButton".Translate();
        psDayNight = "UsePlanetDayNightSystemToggleButton".Translate();
        psWorldFeatures = "ShowWorldFeaturesToggleButton".Translate();
        psLearningHelper = "ShowLearningHelperWhenEmptyToggleButton".Translate();
        psZones = "ZoneVisibilityToggleButton".Translate();
        psRoof = "ShowRoofOverlayToggleButton".Translate();
        psFertility = "ShowFertilityOverlayToggleButton".Translate();
        psTerrain = "ShowTerrainAffordanceOverlayToggleButton".Translate();
        psAutoHome = "AutoHomeAreaToggleButton".Translate();
        psAutoRebuild = "AutoRebuildButton".Translate();
        psTempOverlay = "ShowTemperatureOverlayToggleButton".Translate();
        psCategorized = "CategorizedResourceReadoutToggleButton".Translate();
        psPollution = "ShowPollutionOverlayToggleButton".Translate();
        psVacuum = "ShowVacuumOverlayToggleButton".Translate();
        psCodex = "EntityCodexGizmoTip".Translate();
    }

    private static bool DoWorldViewControlsPrefix(PlaySettings __instance, WidgetRow row)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        EnsurePlaySettingLabels();
        if (Current.ProgramState == ProgramState.Playing)
        {
            row.ToggleableIcon(ref __instance.showColonistBar, TexButton.ShowColonistBar,
                cachedPlayDeck ? psColonistBarCtrl : psColonistBar, SoundDefOf.Mouseover_ButtonToggle);
        }

        bool prevNorth = __instance.lockNorthUp;
        row.ToggleableIcon(ref __instance.lockNorthUp, TexButton.LockNorthUp, psLockNorthUp, SoundDefOf.Mouseover_ButtonToggle);
        if (prevNorth != __instance.lockNorthUp && __instance.lockNorthUp)
        {
            Find.WorldCameraDriver.RotateSoNorthIsUp();
        }

        row.ToggleableIcon(ref __instance.showImportantExpandingIcons, TexButton.ShowImportantLocations, psImportantLoc, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.showBasesExpandingIcons, TexButton.ShowOtherFactionBases, psFactionBases, SoundDefOf.Mouseover_ButtonToggle);
        if (ModsConfig.OdysseyActive)
        {
            row.ToggleableIcon(ref __instance.showExpandingLandmarks, TexButton.ShowLandmarkIcons, psLandmarks, SoundDefOf.Mouseover_ButtonToggle);
        }
        row.ToggleableIcon(ref __instance.usePlanetDayNightSystem, TexButton.UsePlanetDayNightSystem, psDayNight, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.showWorldFeatures, TexButton.ShowWorldFeatures, psWorldFeatures, SoundDefOf.Mouseover_ButtonToggle);

        string tip = tipWorldSearch.GetTip(KeyBindingDefOf.OpenMapSearch, "HotKeyTip", "SearchTheWorldDesc");
        if (row.ButtonIcon(TexButton.SearchButton, tip) || (KeyBindingDefOf.OpenMapSearch.JustPressed && Event.current.type == EventType.KeyDown))
        {
            Find.WindowStack.Add(new Dialog_WorldSearch());
        }

        CompatManager.RecordHit(FeatureId.FastMinorUIReadouts);
        return false;
    }

    private static bool DoMapControlsPrefix(PlaySettings __instance, WidgetRow row)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        EnsurePlaySettingLabels();
        row.ToggleableIcon(ref __instance.showLearningHelper, TexButton.ShowLearningHelper, psLearningHelper, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.showZones, TexButton.ShowZones, psZones, SoundDefOf.Mouseover_ButtonToggle);

        string beautyTip = tipBeauty.GetTip(KeyBindingDefOf.ToggleBeautyDisplay, "HotKeyTip", "ShowBeautyToggleButton");
        row.ToggleableIcon(ref __instance.showBeauty, TexButton.ShowBeauty, beautyTip, SoundDefOf.Mouseover_ButtonToggle);
        ToggleKey(KeyBindingDefOf.ToggleBeautyDisplay, ref __instance.showBeauty);

        string roomTip = tipRoomStats.GetTip(KeyBindingDefOf.ToggleRoomStatsDisplay, "HotKeyTip", "ShowRoomStatsToggleButton");
        row.ToggleableIcon(ref __instance.showRoomStats, TexButton.ShowRoomStats, roomTip, SoundDefOf.Mouseover_ButtonToggle);
        ToggleKey(KeyBindingDefOf.ToggleRoomStatsDisplay, ref __instance.showRoomStats);

        row.ToggleableIcon(ref __instance.showColonistBar, TexButton.ShowColonistBar,
            cachedPlayDeck ? psColonistBarCtrl : psColonistBar, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.showRoofOverlay, TexButton.ShowRoofOverlay, psRoof, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.showFertilityOverlay, TexButton.ShowFertilityOverlay, psFertility, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.showTerrainAffordanceOverlay, TexButton.ShowTerrainAffordanceOverlay, psTerrain, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.autoHomeArea, TexButton.AutoHomeArea, psAutoHome, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.autoRebuild, TexButton.AutoRebuild, psAutoRebuild, SoundDefOf.Mouseover_ButtonToggle);
        row.ToggleableIcon(ref __instance.showTemperatureOverlay, TexButton.ShowTemperatureOverlay, psTempOverlay, SoundDefOf.Mouseover_ButtonToggle);

        bool cat = Prefs.ResourceReadoutCategorized;
        bool prevCat = cat;
        row.ToggleableIcon(ref cat, TexButton.CategorizedResourceReadout, psCategorized, SoundDefOf.Mouseover_ButtonToggle);
        if (cat != prevCat)
        {
            Prefs.ResourceReadoutCategorized = cat;
        }

        if (ModsConfig.BiotechActive)
        {
            row.ToggleableIcon(ref __instance.showPollutionOverlay, TexButton.ShowPollutionOverlay, psPollution, SoundDefOf.Mouseover_ButtonToggle);
        }

        if (ModsConfig.OdysseyActive && Find.CurrentMap != null && Find.CurrentMap.Biome.inVacuum)
        {
            row.ToggleableIcon(ref __instance.showVacuumOverlay, TexButton.ShowVacuumOverlay, psVacuum, SoundDefOf.Mouseover_ButtonToggle);
        }
        else
        {
            __instance.showVacuumOverlay = false;
        }

        string mapTip = tipMapSearch.GetTip(KeyBindingDefOf.OpenMapSearch, "HotKeyTip", "SearchTheMapDesc");
        if (row.ButtonIcon(TexButton.SearchButton, mapTip) || (KeyBindingDefOf.OpenMapSearch.JustPressed && Event.current.type == EventType.KeyDown))
        {
            Event.current.Use();
            Find.WindowStack.Add(new Dialog_MapSearch(Find.CurrentMap));
        }

        if (ModsConfig.AnomalyActive && Find.Anomaly.AnomalyStudyEnabled)
        {
            UIHighlighter.HighlightOpportunity(row.ButtonIconRect(), "EntityCodex");
            if (row.ButtonIcon(TexButton.CodexButton, psCodex))
            {
                Find.WindowStack.Add(new Dialog_EntityCodex());
            }
        }

        CompatManager.RecordHit(FeatureId.FastMinorUIReadouts);
        return false;
    }

    private static void ToggleKey(KeyBindingDef binding, ref bool value)
    {
        if (binding.KeyDownEvent)
        {
            value = !value;
            (value ? SoundDefOf.Checkbox_TurnedOn : SoundDefOf.Checkbox_TurnedOff).PlayOneShotOnCamera();
        }
    }

    // --- Sub-patch D: Empty-fast skips for Messages, LetterStack, GameConditionManager ---

    private static bool MessagesUpdatePrefix()
    {
        if (CompatManager.IsActive(FeatureId.FastMinorUIReadouts) && liveMessagesRef!().Count == 0)
        {
            mouseoverMsgIdxRef!() = -1;
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }
        return true;
    }

    private static bool MessagesDoGUIPrefix()
    {
        if (CompatManager.IsActive(FeatureId.FastMinorUIReadouts) && liveMessagesRef!().Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }
        return true;
    }

    private static bool LettersOnGUIPrefix(LetterStack __instance, float baseY)
    {
        if (CompatManager.IsActive(FeatureId.FastMinorUIReadouts) && lettersRef!(__instance).Count == 0)
        {
            lastTopYRef!(__instance) = baseY;
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }
        return true;
    }

    private static bool LetterStackTickPrefix(LetterStack __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastMinorUIReadouts)
            && lettersRef!(__instance).Count == 0
            && letterQueueRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }
        return true;
    }

    private static bool LetterStackUpdatePrefix(LetterStack __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastMinorUIReadouts) && lettersRef!(__instance).Count == 0)
        {
            mouseoverLetterIdxRef!(__instance) = -1;
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }
        return true;
    }

    private static bool DoConditionsUIPrefix(GameConditionManager __instance, Rect rect)
    {
        if (!CompatManager.IsActive(FeatureId.FastMinorUIReadouts)) return true;

        if (activeConditionsRef!(__instance).Count == 0)
        {
            if (__instance.Parent != null)
            {
                __instance.Parent.DoConditionsUI(rect);
            }
            CompatManager.RecordSkip(FeatureId.FastMinorUIReadouts);
            return false;
        }
        return true;
    }
}
