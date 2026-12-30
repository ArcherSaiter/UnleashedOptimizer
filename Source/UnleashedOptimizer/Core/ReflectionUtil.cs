using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace UnleashedOptimizer.Core;

internal static class ReflectionUtil
{
    public const string WppOwnerPrefix = "wowgag.wpp|wowgag.guiperformancepatch";

    private static readonly Type ListThingType = typeof(List<Thing>);

    /// <summary>
    /// Detects WPP's worker-thread main-only bailout control-flow exception without taking a compile-time dependency on WPP.dll.
    /// Must NEVER be swallowed, logged as an error, or allowed to trigger circuit breakers / RemoveHediff.
    /// </summary>
    public static bool IsWppMainOnlyException(Exception? ex)
    {
        return ex != null && string.Equals(ex.GetType().Name, "WppMainOnlyException", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true when WPP's WppPawnTrackerSkip17 is loaded; its ImmBlockers() check disables
    /// WPP's engine-field-injected ImmunityHandlerTickInterval skip if any foreign mod patches
    /// HediffDef.PossibleToDevelopImmunityNaturally.
    /// </summary>
    public static bool IsWppImmunitySkipPresent()
    {
        return AccessTools.TypeByName("WPP.WppPawnTrackerSkip17") != null;
    }

    public static AccessTools.FieldRef<List<T>, int>? TryListVersionRef<T>()
    {
        try
        {
            FieldInfo? fi = typeof(List<T>).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi == null || fi.FieldType != typeof(int))
            {
                return null;
            }
            return AccessTools.FieldRefAccess<List<T>, int>("_version");
        }
        catch
        {
            return null;
        }
    }

    public static AccessTools.FieldRef<HashSet<T>, int>? TryHashSetVersionRef<T>()
    {
        try
        {
            FieldInfo? fi = typeof(HashSet<T>).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi != null && fi.FieldType == typeof(int))
            {
                return AccessTools.FieldRefAccess<HashSet<T>, int>("_version");
            }
            fi = typeof(HashSet<T>).GetField("m_version", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi != null && fi.FieldType == typeof(int))
            {
                return AccessTools.FieldRefAccess<HashSet<T>, int>("m_version");
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static AccessTools.FieldRef<TInstance, TField>? TryFieldRef<TInstance, TField>(string fieldName)
    {
        try
        {
            FieldInfo? fi = AccessTools.Field(typeof(TInstance), fieldName);
            if (fi == null || !typeof(TField).IsAssignableFrom(fi.FieldType))
            {
                return null;
            }
            return AccessTools.FieldRefAccess<TInstance, TField>(fieldName);
        }
        catch
        {
            return null;
        }
    }

    public static MethodInfo? FindDeclaredMethod(Type type, string name, Type[]? parameters = null)
    {
        return parameters == null
            ? AccessTools.DeclaredMethod(type, name)
            : AccessTools.DeclaredMethod(type, name, parameters);
    }

    public static bool IsMethodOverridden(Type type, Type baseDeclaringType, string methodName, Type[]? parameters = null)
    {
        MethodInfo? m = parameters == null
            ? AccessTools.Method(type, methodName)
            : AccessTools.Method(type, methodName, parameters);
        return m != null && m.DeclaringType != baseDeclaringType;
    }

    public static bool IsProfilerOwner(string? owner)
    {
        if (string.IsNullOrEmpty(owner))
        {
            return false;
        }
        return owner.IndexOf("DubsPerformanceAnalyzer", StringComparison.OrdinalIgnoreCase) >= 0
            || owner.IndexOf("PerformanceAnalyzer", StringComparison.OrdinalIgnoreCase) >= 0
            || string.Equals(owner, "Dubwise.DubsPerformanceAnalyzer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(owner, "Dubwise.DubsPerformanceAnalyzer.steam", StringComparison.OrdinalIgnoreCase)
            || owner.StartsWith("dpa.", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasForeignPatch(MethodBase? method, string? allowOwnerPrefix = null)
    {
        if (method == null)
        {
            return false;
        }
        Patches? info = Harmony.GetPatchInfo(method);
        if (info == null)
        {
            return false;
        }
        return HasForeignIn(info.Prefixes, allowOwnerPrefix)
            || HasForeignIn(info.Postfixes, allowOwnerPrefix)
            || HasForeignIn(info.Transpilers, allowOwnerPrefix)
            || HasForeignIn(info.Finalizers, allowOwnerPrefix);
    }

    public static bool HasForeignSkippingPrefix(MethodBase? method, string? allowOwnerPrefix = null)
    {
        if (method == null)
        {
            return false;
        }
        Patches? info = Harmony.GetPatchInfo(method);
        if (info?.Prefixes == null || info.Prefixes.Count == 0)
        {
            return false;
        }
        foreach (Patch p in info.Prefixes)
        {
            if (p.PatchMethod == null || p.PatchMethod.ReturnType != typeof(bool))
            {
                continue;
            }
            string? owner = p.owner;
            if (string.IsNullOrEmpty(owner)
                || owner.StartsWith("unleashed.optimizer", StringComparison.Ordinal)
                || IsProfilerOwner(owner)
                || MatchesAllowPrefix(owner, allowOwnerPrefix))
            {
                continue;
            }
            return true;
        }
        return false;
    }

    public static bool MatchesAllowPrefix(string? owner, string? allowOwnerPrefix)
    {
        if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(allowOwnerPrefix))
        {
            return false;
        }

        int start = 0;
        int len = allowOwnerPrefix.Length;
        while (start <= len)
        {
            int sep = allowOwnerPrefix.IndexOf('|', start);
            int segLen = (sep >= 0 ? sep : len) - start;
            if (segLen > 0
                && owner.Length >= segLen
                && string.Compare(owner, 0, allowOwnerPrefix, start, segLen, StringComparison.Ordinal) == 0)
            {
                return true;
            }
            if (sep < 0)
            {
                break;
            }
            start = sep + 1;
        }
        return false;
    }

    private static bool HasForeignIn(IReadOnlyCollection<Patch>? patches, string? allowOwnerPrefix)
    {
        if (patches == null || patches.Count == 0)
        {
            return false;
        }
        foreach (Patch p in patches)
        {
            string? owner = p.owner;
            if (string.IsNullOrEmpty(owner))
            {
                continue;
            }
            if (owner.StartsWith("unleashed.optimizer", StringComparison.Ordinal))
            {
                continue;
            }
            if (IsProfilerOwner(owner))
            {
                continue;
            }
            if (MatchesAllowPrefix(owner, allowOwnerPrefix))
            {
                continue;
            }
            return true;
        }
        return false;
    }
}
