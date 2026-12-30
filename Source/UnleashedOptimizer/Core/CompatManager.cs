using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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
    StepAsideOnSkippingPrefix,
    StepAsideOnTranspilerOrLowerPrefix,
    StepAsideOnLowerPrefix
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

    private sealed class ThreadCounters
    {
        public readonly long[] Hits = new long[FeatureRegistry.Count];
        public readonly long[] Skips = new long[FeatureRegistry.Count];
    }

    private static readonly FeatureRuntimeState[] States = new FeatureRuntimeState[FeatureRegistry.Count];
    private static readonly Harmony?[] FeatureHarmonies = new Harmony?[FeatureRegistry.Count];
    private static readonly bool[] ActiveGates = new bool[FeatureRegistry.Count];
    private static readonly ConcurrentBag<ThreadCounters> AllThreadCounters = new();
    private static readonly long[] ResetHitOffsets = new long[FeatureRegistry.Count];
    private static readonly long[] ResetSkipOffsets = new long[FeatureRegistry.Count];
    private static readonly List<GuardEntry> Guards = new List<GuardEntry>(48);
    private static readonly Dictionary<string, (FeatureId Feature, string Reason)> UnpatchedSubHarmonies = new(StringComparer.Ordinal);
    private static readonly object GuardLock = new object();

    [ThreadStatic]
    private static ThreadCounters? tlCounters;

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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ThreadCounters RegisterThreadCounters()
    {
        var tc = new ThreadCounters();
        tlCounters = tc;
        AllThreadCounters.Add(tc);
        return tc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsActive(FeatureId id)
    {
        return ActiveGates[(int)id];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RecordHit(FeatureId id)
    {
        ThreadCounters tc = tlCounters ?? RegisterThreadCounters();
        tc.Hits[(int)id]++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RecordSkip(FeatureId id)
    {
        ThreadCounters tc = tlCounters ?? RegisterThreadCounters();
        tc.Skips[(int)id]++;
    }

    private static long SumRawHits(int idx)
    {
        long sum = 0;
        foreach (ThreadCounters tc in AllThreadCounters)
        {
            sum += Volatile.Read(ref tc.Hits[idx]);
        }
        return sum;
    }

    private static long SumRawSkips(int idx)
    {
        long sum = 0;
        foreach (ThreadCounters tc in AllThreadCounters)
        {
            sum += Volatile.Read(ref tc.Skips[idx]);
        }
        return sum;
    }

    public static long GetHits(FeatureId id)
    {
        int idx = (int)id;
        long val = SumRawHits(idx) - Volatile.Read(ref ResetHitOffsets[idx]);
        return val > 0 ? val : 0;
    }

    public static long GetSkips(FeatureId id)
    {
        int idx = (int)id;
        long val = SumRawSkips(idx) - Volatile.Read(ref ResetSkipOffsets[idx]);
        return val > 0 ? val : 0;
    }

    public static void ResetCounters()
    {
        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            Volatile.Write(ref ResetHitOffsets[i], SumRawHits(i));
            Volatile.Write(ref ResetSkipOffsets[i], SumRawSkips(i));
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
        // Two hops push RunCompatibilityAudit past StaticConstructorOnStartupUtility.CallAll()
        // and any ExecuteWhenFinished actions queued by [StaticConstructorOnStartup] mods.
        LongEventHandler.ExecuteWhenFinished(() =>
            LongEventHandler.ExecuteWhenFinished(() =>
                LongEventHandler.ExecuteWhenFinished(RunCompatibilityAudit)));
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

        for (int i = 0; i < FeatureRegistry.Count; i++)
        {
            States[i].CoexistNotes = string.Empty;
        }

        foreach (KeyValuePair<string, (FeatureId Feature, string Reason)> kv in UnpatchedSubHarmonies)
        {
            subHarmoniesUnpatched.Add(kv.Key);
            int idx = (int)kv.Value.Feature;
            States[idx].CoexistNotes = AppendLine(States[idx].CoexistNotes, "Sub-patch stepped aside: " + kv.Value.Reason);
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            GuardEntry entry = snapshot[i];
            int idx = (int)entry.Feature;
            FeatureRuntimeState state = States[idx];
            if (!state.PatchInstalled || state.Tripped || state.SteppedAside)
            {
                continue;
            }
            if (entry.SubHarmony != null && subHarmoniesUnpatched.Contains(entry.SubHarmony.Id))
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

            string? ourOwnerId = entry.SubHarmony != null
                ? entry.SubHarmony.Id
                : FeatureHarmonies[idx]?.Id;
            int ourMinPrefixPriority = Priority.Low;
            if ((entry.Mode == GuardMode.StepAsideOnTranspilerOrLowerPrefix || entry.Mode == GuardMode.StepAsideOnLowerPrefix)
                && patchInfo.Prefixes != null)
            {
                int minPrio = int.MaxValue;
                foreach (Patch p in patchInfo.Prefixes)
                {
                    if (IsOurPatchOwner(p.owner, ourOwnerId) && p.priority < minPrio)
                    {
                        minPrio = p.priority;
                    }
                }
                if (minPrio != int.MaxValue)
                {
                    ourMinPrefixPriority = minPrio;
                }
            }

            var conflicts = new List<string>();
            var neighbors = new List<string>();

            InspectPatches(patchInfo.Transpilers, "Transpiler", entry, isTranspiler: true, isPrefix: false, ourMinPrefixPriority, ourOwnerId, conflicts, neighbors);
            InspectPatches(patchInfo.Prefixes, "Prefix", entry, isTranspiler: false, isPrefix: true, ourMinPrefixPriority, ourOwnerId, conflicts, neighbors);
            InspectPatches(patchInfo.Postfixes, "Postfix", entry, isTranspiler: false, isPrefix: false, ourMinPrefixPriority, ourOwnerId, conflicts, neighbors);
            InspectPatches(patchInfo.Finalizers, "Finalizer", entry, isTranspiler: false, isPrefix: false, ourMinPrefixPriority, ourOwnerId, conflicts, neighbors);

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
                        UnpatchedSubHarmonies[entry.SubHarmony.Id] = (entry.Feature, reason);
                        state.CoexistNotes = AppendLine(state.CoexistNotes, "Sub-patch stepped aside: " + reason);
                        Log.Warning($"[UnleashedOptimizer] [Compat] Sub-patch in {FeatureRegistry.Get(entry.Feature).Key} stepped aside due to {reason}.");
                    }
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

    private static bool IsOurPatchOwner(string? owner, string? exactOwnerId)
    {
        if (string.IsNullOrEmpty(owner))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(exactOwnerId))
        {
            return string.Equals(owner, exactOwnerId, StringComparison.Ordinal);
        }
        return owner.StartsWith("unleashed.optimizer", StringComparison.Ordinal);
    }

    private static bool RequestsAfterOwner(Patch p, string? ourOwnerId)
    {
        string[]? after = p.after;
        if (after == null || after.Length == 0)
        {
            return false;
        }
        for (int i = 0; i < after.Length; i++)
        {
            string id = after[i];
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }
            if ((!string.IsNullOrEmpty(ourOwnerId) && string.Equals(id, ourOwnerId, StringComparison.Ordinal))
                || id.StartsWith("unleashed.optimizer", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static void InspectPatches(
        IReadOnlyCollection<Patch>? patches,
        string kind,
        GuardEntry entry,
        bool isTranspiler,
        bool isPrefix,
        int ourMinPrefixPriority,
        string? ourOwnerId,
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
            if (ReflectionUtil.MatchesAllowPrefix(owner, entry.AllowOwnerPrefix))
            {
                string allowTag = $"{owner} ({kind}, allowed)";
                if (!neighbors.Contains(allowTag))
                {
                    neighbors.Add(allowTag);
                }
                continue;
            }

            bool isConflict = false;
            bool runsBeforeUs = false;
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
            else if (entry.Mode == GuardMode.StepAsideOnTranspilerOrLowerPrefix || entry.Mode == GuardMode.StepAsideOnLowerPrefix)
            {
                if (isTranspiler && entry.Mode == GuardMode.StepAsideOnTranspilerOrLowerPrefix)
                {
                    isConflict = true;
                }
                else if (isPrefix && p.PatchMethod != null)
                {
                    bool requestsAfterUs = RequestsAfterOwner(p, ourOwnerId);
                    if (p.PatchMethod.ReturnType == typeof(bool))
                    {
                        if (p.priority <= ourMinPrefixPriority || requestsAfterUs)
                        {
                            isConflict = true;
                        }
                        else
                        {
                            runsBeforeUs = true;
                        }
                    }
                    else
                    {
                        if (p.priority < ourMinPrefixPriority || requestsAfterUs)
                        {
                            isConflict = true;
                        }
                        else if (p.priority > ourMinPrefixPriority)
                        {
                            runsBeforeUs = true;
                        }
                    }
                }
            }

            string tag = runsBeforeUs ? $"{owner} ({kind}, runs before)" : $"{owner} ({kind})";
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
        // WPP uses WppMainOnlyException as normal control flow on worker threads to defer execution
        // back to the main thread. Re-throw it intact so we never log a false error, trip circuit
        // breakers, or fall through to double-execute vanilla on the worker thread.
        if (ReflectionUtil.IsWppMainOnlyException(ex))
        {
            ExceptionDispatchInfo.Capture(ex).Throw();
        }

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
