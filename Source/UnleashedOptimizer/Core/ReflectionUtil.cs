using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace UnleashedOptimizer.Core;

internal static class ReflectionUtil
{
    private static readonly Type ListThingType = typeof(List<Thing>);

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
            if (!string.IsNullOrEmpty(allowOwnerPrefix) && owner.StartsWith(allowOwnerPrefix, StringComparison.Ordinal))
            {
                continue;
            }
            return true;
        }
        return false;
    }
}
