using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using Verse;

namespace UnleashedOptimizer.Core;

public enum GuardMode
{
    StepAsideOnConflict,
    StepAsideOnAnyForeignPatch,
    ObserveCoexist,
    StepAsideOnSkippingPrefix
}

public sealed class FeatureRuntimeState
{
    public bool EnabledInSettings;
    public bool PatchInstalled;
    public bool SteppedAside;
    public bool Tripped;
    public string StepAsideReason = string.Empty;
    public string CoexistNotes = string.Empty;
}

public static class CompatManager
{
    private sealed class GuardEntry
    {
        public FeatureId Feature;
        public MethodBase Method = null!;
        public GuardMode Mode;
        public string? AllowOwnerPrefix;
        public Harmony? SubHarmony;
    }

    private static readonly FeatureRuntimeState[] States = new FeatureRuntimeState[FeatureRegistry.Count];
    private static readonly Harmony?[] FeatureHarmonies = new Harmony?[FeatureRegistry.Count];
    private static readonly bool[] ActiveGates = new bool[FeatureRegistry.Count];
    private static readonly long[] HitCounts = new long[FeatureRegistry.Count];
    private static readonly long[] SkipCounts = new long[FeatureRegistry.Count];
    private static readonly List<GuardEntry> Guards = new List<GuardEntry>(48);
    private static readonly object GuardLock = new object();

    public static bool EnableCircuitBreaker = true;
    public static bool DebugLogging = false;
    public static event Action? OnAuditCompleted;

    static CompatManager()
    {
        for (int i = 0; i < States.Length; i++)
        {
            States[i] = new FeatureRuntimeState();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsActive(FeatureId id)
    {
        return ActiveGates[(int)id];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RecordHit(FeatureId id)
    {
        Interlocked.Increment(ref HitCounts[(int)id]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RecordSkip(FeatureId id)
    {
        Interlocked.Increment(ref SkipCounts[(int)id]);
    }

    public static long GetHits(FeatureId id) => Interlocked.Read(ref HitCounts[(int)id]);
    public static long GetSkips(FeatureId id) => Interlocked.Read(ref SkipCounts[(int)id]);

    public static void ResetCounters()
    {
        for (int i = 0; i < HitCounts.Length; i++)
        {
            Interlocked.Exchange(ref HitCounts[i], 0L);
            Interlocked.Exchange(ref SkipCounts[i], 0L);
        }
    }

    public static FeatureRuntimeState GetState(FeatureId id) => States[(int)id];

    public static void SyncSettings(UnleashedOptimizerSettings settings)
    {
        EnableCircuitBreaker = settings.EnableCircuitBreaker;
        DebugLogging = settings.EnableDebugLogging;

        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureId id = (FeatureId)i;
            States[i].EnabledInSettings = settings.IsFeatureEnabled(id);
            RecomputeGate(i);
        }

        DebugLogger.SyncSettings(settings);
    }

    private static void RecomputeGate(int idx)
    {
        FeatureRuntimeState s = States[idx];
        Volatile.Write(ref ActiveGates[idx], s.EnabledInSettings && s.PatchInstalled && !s.SteppedAside && !s.Tripped);
    }

    public static void TryApplyFeature(FeatureId id, bool enabled, Action<Harmony> apply)
    {
        int idx = (int)id;
        FeatureMeta meta = FeatureRegistry.Get(id);
        FeatureRuntimeState state = States[idx];
        state.EnabledInSettings = enabled;

        if (!enabled && meta.RequiresRestartForIL)
        {
            state.PatchInstalled = false;
            RecomputeGate(idx);
            if (DebugLogging)
            {
                Log.Message($"[UnleashedOptimizer][Debug][Init] Skipped IL transpiler feature {meta.Key} (disabled in settings; requires restart).");
            }
            return;
        }

        Harmony harmony = new Harmony(meta.SubId);
        FeatureHarmonies[idx] = harmony;

        try
        {
            apply(harmony);
            state.PatchInstalled = true;
            if (DebugLogging)
            {
                Log.Message($"[UnleashedOptimizer][Debug][Init] Installed feature: {meta.Key}");
            }
        }
        catch (Exception ex)
        {
            try
            {
                harmony.UnpatchAll(harmony.Id);
            }
            catch
            {
                // Ignore cleanup failure during rollback.
            }
            state.PatchInstalled = false;
            state.Tripped = true;
            state.StepAsideReason = $"Init failed: {ex.GetType().Name}: {ex.Message}";
            Log.Error($"[UnleashedOptimizer] Feature {meta.Key} failed to initialize and was disabled: {ex}");
        }

        RecomputeGate(idx);
    }

    public static void RegisterGuard(
        FeatureId feature,
        MethodBase? method,
        GuardMode mode,
        string? allowOwnerPrefix = null,
        Harmony? subHarmony = null)
    {
        if (method == null)
        {
            return;
        }
        lock (GuardLock)
        {
            Guards.Add(new GuardEntry
            {
                Feature = feature,
                Method = method,
                Mode = mode,
                AllowOwnerPrefix = allowOwnerPrefix,
                SubHarmony = subHarmony
            });
        }
    }

    public static void SchedulePostStartupAudit()
    {
        LongEventHandler.ExecuteWhenFinished(RunCompatibilityAudit);
    }

    public static void RunCompatibilityAudit()
    {
        GuardEntry[] snapshot;
        lock (GuardLock)
        {
            snapshot = Guards.ToArray();
        }

        var coexistMap = new List<string>[FeatureRegistry.Count];
        var subHarmoniesUnpatched = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < snapshot.Length; i++)
        {
            GuardEntry entry = snapshot[i];
            int idx = (int)entry.Feature;
            FeatureRuntimeState state = States[idx];
            if (!state.PatchInstalled || state.Tripped)
            {
                continue;
            }

            Patches? patchInfo;
            try
            {
                patchInfo = Harmony.GetPatchInfo(entry.Method);
            }
            catch
            {
                continue;
            }

            if (patchInfo == null)
            {
                continue;
            }

            var conflicts = new List<string>();
            var neighbors = new List<string>();

            InspectPatches(patchInfo.Transpilers, "Transpiler", entry, isTranspiler: true, isPrefix: false, conflicts, neighbors);
            InspectPatches(patchInfo.Prefixes, "Prefix", entry, isTranspiler: false, isPrefix: true, conflicts, neighbors);
            InspectPatches(patchInfo.Postfixes, "Postfix", entry, isTranspiler: false, isPrefix: false, conflicts, neighbors);
            InspectPatches(patchInfo.Finalizers, "Finalizer", entry, isTranspiler: false, isPrefix: false, conflicts, neighbors);

            string methodLabel = (entry.Method.DeclaringType != null ? entry.Method.DeclaringType.Name + "." : "") + entry.Method.Name;

            if (neighbors.Count > 0)
            {
                coexistMap[idx] ??= new List<string>();
                string note = $"{methodLabel} <- {string.Join(", ", neighbors)}";
                if (!coexistMap[idx].Contains(note))
                {
                    coexistMap[idx].Add(note);
                }
            }

            if (conflicts.Count > 0)
            {
                string reason = $"{methodLabel} <- {string.Join(", ", conflicts)}";
                if (entry.SubHarmony != null)
                {
                    if (subHarmoniesUnpatched.Add(entry.SubHarmony.Id))
                    {
                        try
                        {
                            entry.SubHarmony.UnpatchAll(entry.SubHarmony.Id);
                        }
                        catch
                        {
                            // Ignore
                        }
                    }
                    state.CoexistNotes = AppendLine(state.CoexistNotes, "Sub-patch stepped aside: " + reason);
                    Log.Warning($"[UnleashedOptimizer] [Compat] Sub-patch in {FeatureRegistry.Get(entry.Feature).Key} stepped aside due to {reason}.");
                }
                else
                {
                    Harmony? fh = FeatureHarmonies[idx];
                    if (fh != null)
                    {
                        try
                        {
                            fh.UnpatchAll(fh.Id);
                        }
                        catch
                        {
                            // Ignore
                        }
                    }
                    state.SteppedAside = true;
                    state.StepAsideReason = string.IsNullOrEmpty(state.StepAsideReason)
                        ? reason
                        : state.StepAsideReason + "; " + reason;
                    RecomputeGate(idx);
                    Log.Warning($"[UnleashedOptimizer] [Compat] {FeatureRegistry.Get(entry.Feature).Key} stepped aside due to conflicting patch on {reason}.");
                }
            }
        }

        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            if (coexistMap[i] != null && coexistMap[i].Count > 0)
            {
                string joined = string.Join(" | ", coexistMap[i]);
                States[i].CoexistNotes = string.IsNullOrEmpty(States[i].CoexistNotes)
                    ? joined
                    : States[i].CoexistNotes + " | " + joined;
            }
        }

        if (DebugLogging)
        {
            Log.Message(BuildReport());
        }

        OnAuditCompleted?.Invoke();
    }

    private static void InspectPatches(
        IReadOnlyCollection<Patch>? patches,
        string kind,
        GuardEntry entry,
        bool isTranspiler,
        bool isPrefix,
        List<string> conflicts,
        List<string> neighbors)
    {
        if (patches == null || patches.Count == 0)
        {
            return;
        }

        foreach (Patch p in patches)
        {
            string? owner = p.owner;
            if (string.IsNullOrEmpty(owner) || owner.StartsWith("unleashed.optimizer", StringComparison.Ordinal))
            {
                continue;
            }
            if (ReflectionUtil.IsProfilerOwner(owner))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(entry.AllowOwnerPrefix) && owner.StartsWith(entry.AllowOwnerPrefix, StringComparison.Ordinal))
            {
                string allowTag = $"{owner} ({kind}, allowed)";
                if (!neighbors.Contains(allowTag))
                {
                    neighbors.Add(allowTag);
                }
                continue;
            }

            bool isConflict = false;
            if (entry.Mode == GuardMode.StepAsideOnAnyForeignPatch)
            {
                isConflict = true;
            }
            else if (entry.Mode == GuardMode.StepAsideOnConflict)
            {
                if (isTranspiler)
                {
                    isConflict = true;
                }
                else if (isPrefix && p.PatchMethod != null && p.PatchMethod.ReturnType == typeof(bool))
                {
                    isConflict = true;
                }
            }
            else if (entry.Mode == GuardMode.StepAsideOnSkippingPrefix)
            {
                if (isPrefix && p.PatchMethod != null && p.PatchMethod.ReturnType == typeof(bool))
                {
                    isConflict = true;
                }
            }

            string tag = $"{owner} ({kind})";
            if (isConflict)
            {
                if (!conflicts.Contains(tag))
                {
                    conflicts.Add(tag);
                }
            }
            else if (!neighbors.Contains(tag))
            {
                neighbors.Add(tag);
            }
        }
    }

    public static void ReportRuntimeError(FeatureId id, Exception ex)
    {
        int idx = (int)id;
        FeatureMeta meta = FeatureRegistry.Get(id);
        FeatureRuntimeState state = States[idx];

        if (EnableCircuitBreaker)
        {
            state.Tripped = true;
            state.StepAsideReason = $"Runtime error: {ex.GetType().Name}: {ex.Message}";
            RecomputeGate(idx);
        }

        DebugLogger.LogRuntimeError(meta, ex, state.Tripped);
    }

    public static string BuildReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== UnleashedOptimizer Compatibility & Status Report ===");
        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            FeatureId id = (FeatureId)i;
            FeatureMeta meta = FeatureRegistry.Get(id);
            FeatureRuntimeState st = States[i];
            string status = st.Tripped ? "TRIPPED"
                : st.SteppedAside ? "STEPPED_ASIDE"
                : !st.EnabledInSettings ? "DISABLED"
                : st.PatchInstalled ? "ACTIVE"
                : "NOT_INSTALLED";

            sb.Append($"- {meta.Key}: {status} | hits={GetHits(id)}, skips={GetSkips(id)}");
            if (!string.IsNullOrEmpty(st.StepAsideReason))
            {
                sb.Append($" | reason={st.StepAsideReason}");
            }
            if (!string.IsNullOrEmpty(st.CoexistNotes))
            {
                sb.Append($" | notes={st.CoexistNotes}");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string AppendLine(string existing, string add)
    {
        return string.IsNullOrEmpty(existing) ? add : existing + " | " + add;
    }
}
