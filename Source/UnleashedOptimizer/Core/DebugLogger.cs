using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;

namespace UnleashedOptimizer.Core;

internal static class DebugLogger
{
    private static bool enabled;
    private static bool periodicTelemetry = true;
    private static bool verboseErrors = true;
    private static int intervalSeconds = 30;
    private static bool hasSyncedOnce;

    private static long lastReportTimestamp;
    private static int ticksSinceReport;
    private static readonly long[] LastHits = new long[FeatureRegistry.Count];
    private static readonly long[] LastSkips = new long[FeatureRegistry.Count];

    public static bool Enabled => Volatile.Read(ref enabled);

    public static bool VerboseErrors => Volatile.Read(ref enabled) && Volatile.Read(ref verboseErrors);

    public static void Install(Harmony harmony)
    {
        var tickMethod = AccessTools.DeclaredMethod(typeof(TickManager), nameof(TickManager.DoSingleTick));
        if (tickMethod != null)
        {
            harmony.Patch(
                tickMethod,
                postfix: new HarmonyMethod(typeof(DebugLogger), nameof(DoSingleTickPostfix))
                {
                    priority = Priority.Last
                });
        }
    }

    public static void SyncSettings(UnleashedOptimizerSettings settings)
    {
        bool wasEnabled = Volatile.Read(ref enabled);
        bool newEnabled = settings.EnableDebugLogging;

        Volatile.Write(ref periodicTelemetry, settings.DebugPeriodicTelemetry);
        Volatile.Write(ref verboseErrors, settings.DebugVerboseErrors);
        Volatile.Write(ref intervalSeconds, Math.Clamp(settings.DebugLogIntervalSeconds, 5, 300));
        Volatile.Write(ref enabled, newEnabled);

        if (newEnabled && !wasEnabled)
        {
            ResetTelemetryBaseline();
            if (hasSyncedOnce)
            {
                Log.Message(
                    $"[UnleashedOptimizer][Debug] Runtime debug logging ENABLED " +
                    $"(periodicTelemetry={settings.DebugPeriodicTelemetry}, interval={intervalSeconds}s, verboseErrors={settings.DebugVerboseErrors}).");
            }
        }
        else if (!newEnabled && wasEnabled && hasSyncedOnce)
        {
            Log.Message("[UnleashedOptimizer][Debug] Runtime debug logging DISABLED.");
        }

        hasSyncedOnce = true;
    }

    public static void Info(string category, string message)
    {
        if (!Enabled)
        {
            return;
        }
        Log.Message($"[UnleashedOptimizer][Debug][{category}] {message}");
    }

    public static void LogToggleChange(FeatureMeta meta, bool newValue)
    {
        if (!Enabled)
        {
            return;
        }

        FeatureRuntimeState st = CompatManager.GetState(meta.Id);
        string stateTag = st.Tripped ? "TRIPPED"
            : st.SteppedAside ? "STEPPED_ASIDE"
            : !st.PatchInstalled ? "NOT_INSTALLED"
            : newValue ? "ACTIVE" : "DISABLED";
        string ilNote = meta.RequiresRestartForIL ? " (IL transpiler change requires game restart)" : string.Empty;
        Log.Message($"[UnleashedOptimizer][Debug][Settings] Toggled {meta.Key} -> {newValue} (runtime={stateTag}){ilNote}");
    }

    public static void LogSessionReset(string trigger)
    {
        ResetTelemetryBaseline();
        if (!Enabled)
        {
            return;
        }
        Log.Message($"[UnleashedOptimizer][Debug][Lifecycle] Session cache reset triggered by {trigger}.");
    }

    public static void LogRuntimeError(FeatureMeta meta, Exception ex, bool tripped)
    {
        string actionText = tripped ? "tripped circuit breaker and fell back to vanilla" : "reported a runtime error (circuit breaker disabled)";
        if (VerboseErrors)
        {
            int ticks = Find.TickManager != null ? Find.TickManager.TicksGame : -1;
            Log.Error($"[UnleashedOptimizer][Debug][Error] Feature {meta.Key} at tick {ticks} {actionText}:\n{ex}");
        }
        else
        {
            Log.ErrorOnce($"[UnleashedOptimizer] Feature {meta.Key} {actionText}: {ex}", meta.Key.GetHashCode() ^ 0x4A19E3B1);
        }
    }

    public static void DumpFullDiagnosticSnapshot(UnleashedOptimizerSettings settings)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("=== UnleashedOptimizer Full Debug & Diagnostic Snapshot ===");
        sb.AppendLine($"Version: 3.0.0 | RimWorld: {VersionControl.CurrentVersionStringWithRev} | Features: {FeatureRegistry.Count}");

        if (Current.Game != null && Find.TickManager != null)
        {
            int mapCount = Find.Maps != null ? Find.Maps.Count : 0;
            sb.AppendLine(
                $"Game State: TicksGame={Find.TickManager.TicksGame}, Maps={mapCount}, " +
                $"TimeSpeed={Find.TickManager.CurTimeSpeed}, MeanTickTimeMs={Find.TickManager.MeanTickTime:F3}");
        }
        else
        {
            sb.AppendLine("Game State: Main menu / no active game");
        }

        sb.AppendLine("Detected Coexisting Performance Mods:");
        bool anyPerfMod = false;
        foreach (ModMetaData mod in ModsConfig.ActiveModsInLoadOrder)
        {
            string pkg = mod.PackageIdPlayerFacing ?? mod.PackageId ?? string.Empty;
            string name = mod.Name ?? string.Empty;
            if (ContainsAny(pkg, name, "wowgag.wpp", "guiperformancepatch", "wowgag", "rocketman", "missilegirl", "cosmodrome",
                    "performanceesmolas", "esmolas", "axensperformance", "axeno7", "dubsperformanceanalyzer", "dubwise.performanceanalyzer"))
            {
                anyPerfMod = true;
                sb.AppendLine($"  - {name} ({pkg})");
            }
        }
        if (!anyPerfMod)
        {
            sb.AppendLine("  - None detected");
        }

        sb.AppendLine(
            $"Settings: CircuitBreaker={settings.EnableCircuitBreaker}, DebugLog={settings.EnableDebugLogging}, " +
            $"Telemetry={settings.DebugPeriodicTelemetry} ({settings.DebugLogIntervalSeconds}s), VerboseErrors={settings.DebugVerboseErrors}");
        sb.AppendLine(
            $"Tunables: StatShort={settings.StatCacheShortTicks}t, StatEvent={settings.StatCacheEventTicks}t, " +
            $"ModdedStatParts={settings.CacheModdedStatParts}, BillTTL={settings.BillCountCacheTicks}t, " +
            $"CustomBills={settings.CacheCustomBillCounters}, RoomStatCooldown={settings.RoomStatCooldownTicks}t, " +
            $"IdleWorkCooldown={settings.IdleWorkSearchCooldownTicks}t");

        sb.Append(CompatManager.BuildReport());
        Log.Message(sb.ToString());
    }

    private static bool ContainsAny(string a, string b, params string[] needles)
    {
        for (int i = 0; i < needles.Length; i++)
        {
            string n = needles[i];
            if (a.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0
                || b.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    private static void ResetTelemetryBaseline()
    {
        lastReportTimestamp = Stopwatch.GetTimestamp();
        ticksSinceReport = 0;
        for (int i = 0; i < LastHits.Length; i++)
        {
            FeatureId id = (FeatureId)i;
            LastHits[i] = CompatManager.GetHits(id);
            LastSkips[i] = CompatManager.GetSkips(id);
        }
    }

    private static void DoSingleTickPostfix()
    {
        if (!Volatile.Read(ref enabled))
        {
            return;
        }
        OnTick();
    }

    private static void OnTick()
    {
        int ticks = ++ticksSinceReport;
        long now = 0;
        if (lastReportTimestamp == 0)
        {
            lastReportTimestamp = Stopwatch.GetTimestamp();
            return;
        }

        if ((ticks % 15) != 0)
        {
            return;
        }

        if (!Volatile.Read(ref periodicTelemetry))
        {
            return;
        }

        now = Stopwatch.GetTimestamp();
        double elapsedSec = (double)(now - lastReportTimestamp) / Stopwatch.Frequency;
        int targetSec = Volatile.Read(ref intervalSeconds);
        if (elapsedSec < targetSec)
        {
            return;
        }

        EmitTelemetryReport(ticks, elapsedSec, now);
    }

    private static void EmitTelemetryReport(int ticks, double elapsedSec, long nowTimestamp)
    {
        double measuredTps = elapsedSec > 0.001 ? ticks / elapsedSec : 0.0;
        float meanTickMs = Find.TickManager != null ? Find.TickManager.MeanTickTime : 0f;
        int ticksGame = Find.TickManager != null ? Find.TickManager.TicksGame : 0;

        int active = 0;
        int stepped = 0;
        int tripped = 0;
        var deltas = new List<(string key, long dSkips, long dHits)>(FeatureRegistry.Count);

        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureId id = (FeatureId)i;
            FeatureRuntimeState st = CompatManager.GetState(id);
            if (st.Tripped) tripped++;
            else if (st.SteppedAside) stepped++;
            else if (CompatManager.IsActive(id)) active++;

            long curHits = CompatManager.GetHits(id);
            long curSkips = CompatManager.GetSkips(id);
            long dHits = curHits - LastHits[i];
            long dSkips = curSkips - LastSkips[i];
            LastHits[i] = curHits;
            LastSkips[i] = curSkips;

            if (dHits + dSkips > 0)
            {
                deltas.Add((FeatureRegistry.Get(id).Key, dSkips, dHits));
            }
        }

        ticksSinceReport = 0;
        lastReportTimestamp = nowTimestamp;

        deltas.Sort((a, b) => (b.dSkips + b.dHits).CompareTo(a.dSkips + a.dHits));

        var sb = new StringBuilder(512);
        sb.AppendLine(
            $"[UnleashedOptimizer][Debug][Telemetry] tick={ticksGame} | dt={elapsedSec:F1}s | " +
            $"ticks={ticks} (~{measuredTps:F1} TPS, meanTick={meanTickMs:F2} ms) | " +
            $"features={active}/{FeatureRegistry.Count} active, {stepped} compat, {tripped} tripped");

        int limit = Math.Min(deltas.Count, 24);
        for (int i = 0; i < limit; i++)
        {
            var entry = deltas[i];
            sb.AppendLine($"  {entry.key}: +{entry.dSkips:N0} skip / +{entry.dHits:N0} hit");
        }
        if (deltas.Count > limit)
        {
            sb.AppendLine($"  ... +{deltas.Count - limit} additional active modules");
        }

        Log.Message(sb.ToString().TrimEnd());
    }
}
