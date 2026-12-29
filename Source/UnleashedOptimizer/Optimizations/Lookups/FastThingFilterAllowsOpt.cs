using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal static class FastThingFilterAllowsOpt
{
    private sealed class FilterPlan
    {
        public List<SpecialThingFilterDef>? DisallowedList;
        public int DisallowedVer;
        public int DisallowedCount;
        public bool OnlySpecial;
        public int Epoch;
        public SpecialThingFilterDef[] AllDisallowed = Array.Empty<SpecialThingFilterDef>();
        public SpecialThingFilterDef[]?[] ByDefArr = Array.Empty<SpecialThingFilterDef[]?>();
    }

    private sealed class Holder
    {
        public FilterPlan? Current;
    }

    private static readonly ConditionalWeakTable<ThingFilter, Holder> FilterCaches = new();
    private static readonly object InitLock = new();

    [ThreadStatic]
    private static ThingFilter? tlLastFilter;

    [ThreadStatic]
    private static FilterPlan? tlLastPlan;

    private static ushort[]?[]? catAncestorsByDef;
    private static sbyte[]? qualityFlagByDef;
    private static int classEpoch = 1;

    private static AccessTools.FieldRef<ThingFilter, HashSet<ThingDef>>? allowedDefsRef;
    private static AccessTools.FieldRef<ThingFilter, List<SpecialThingFilterDef>>? disallowedSpecialRef;
    private static AccessTools.FieldRef<ThingFilter, bool>? onlySpecialRef;
    private static AccessTools.FieldRef<ThingFilter, FloatRange>? allowedHpRef;
    private static AccessTools.FieldRef<ThingFilter, FloatRange>? allowedMbRef;
    private static AccessTools.FieldRef<ThingFilter, QualityRange>? allowedQualRef;
    private static AccessTools.FieldRef<List<SpecialThingFilterDef>, int>? sfListVerRef;

    private static volatile bool foreignCategoryMethod;
    private static volatile bool foreignFollowQualityMethod;
    private static MethodInfo? mIsWithinCategory;
    private static MethodInfo? mFollowQuality;

    public static void Install(Harmony harmony)
    {
        allowedDefsRef = ReflectionUtil.TryFieldRef<ThingFilter, HashSet<ThingDef>>("allowedDefs")
            ?? throw new InvalidOperationException("ThingFilter.allowedDefs not found.");
        disallowedSpecialRef = ReflectionUtil.TryFieldRef<ThingFilter, List<SpecialThingFilterDef>>("disallowedSpecialFilters")
            ?? throw new InvalidOperationException("ThingFilter.disallowedSpecialFilters not found.");
        onlySpecialRef = ReflectionUtil.TryFieldRef<ThingFilter, bool>("onlySpecialFilters")
            ?? throw new InvalidOperationException("ThingFilter.onlySpecialFilters not found.");
        allowedHpRef = ReflectionUtil.TryFieldRef<ThingFilter, FloatRange>("allowedHitPointsPercents")
            ?? throw new InvalidOperationException("ThingFilter.allowedHitPointsPercents not found.");
        allowedMbRef = ReflectionUtil.TryFieldRef<ThingFilter, FloatRange>("allowedMentalBreakChance")
            ?? throw new InvalidOperationException("ThingFilter.allowedMentalBreakChance not found.");
        allowedQualRef = ReflectionUtil.TryFieldRef<ThingFilter, QualityRange>("allowedQualities")
            ?? throw new InvalidOperationException("ThingFilter.allowedQualities not found.");
        sfListVerRef = ReflectionUtil.TryListVersionRef<SpecialThingFilterDef>()
            ?? throw new InvalidOperationException("List<SpecialThingFilterDef>._version not found.");

        string baseId = FeatureRegistry.Get(FeatureId.FastThingFilterAllows).SubId;

        mIsWithinCategory = AccessTools.DeclaredMethod(typeof(ThingDef), nameof(ThingDef.IsWithinCategory), new[] { typeof(ThingCategoryDef) });
        if (mIsWithinCategory != null)
        {
            var hCat = new Harmony(baseId + ".category");
            hCat.Patch(mIsWithinCategory, prefix: new HarmonyMethod(typeof(FastThingFilterAllowsOpt), nameof(IsWithinCategoryPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastThingFilterAllows, mIsWithinCategory, GuardMode.StepAsideOnConflict, subHarmony: hCat);
        }

        mFollowQuality = AccessTools.DeclaredMethod(typeof(QualityUtility), nameof(QualityUtility.FollowQualityThingFilter), new[] { typeof(ThingDef) });
        if (mFollowQuality != null)
        {
            var hQual = new Harmony(baseId + ".qualityflag");
            hQual.Patch(mFollowQuality, prefix: new HarmonyMethod(typeof(FastThingFilterAllowsOpt), nameof(FollowQualityPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastThingFilterAllows, mFollowQuality, GuardMode.StepAsideOnConflict, subHarmony: hQual);
        }

        MethodInfo? allowsMethod = AccessTools.DeclaredMethod(typeof(ThingFilter), nameof(ThingFilter.Allows), new[] { typeof(Thing) });
        if (allowsMethod != null)
        {
            var hAllows = new Harmony(baseId + ".allows");
            hAllows.Patch(allowsMethod, prefix: new HarmonyMethod(typeof(FastThingFilterAllowsOpt), nameof(AllowsPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastThingFilterAllows, allowsMethod, GuardMode.StepAsideOnConflict, subHarmony: hAllows);
        }

        RefreshForeignFlags();
        CompatManager.OnAuditCompleted += ResetCaches;
        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static void ResetCaches()
    {
        RefreshForeignFlags();
        Volatile.Write(ref catAncestorsByDef, null);
        Volatile.Write(ref qualityFlagByDef, null);
        Interlocked.Increment(ref classEpoch);
    }

    private static void RefreshForeignFlags()
    {
        foreignCategoryMethod = ReflectionUtil.HasForeignPatch(mIsWithinCategory);
        foreignFollowQualityMethod = ReflectionUtil.HasForeignPatch(mFollowQuality);
    }

    private static ushort[]?[] EnsureCatTable(ushort indexNeeded)
    {
        ushort[]?[]? tbl = Volatile.Read(ref catAncestorsByDef);
        if (tbl != null && indexNeeded < tbl.Length)
        {
            return tbl;
        }

        lock (InitLock)
        {
            tbl = catAncestorsByDef;
            if (tbl != null && indexNeeded < tbl.Length)
            {
                return tbl;
            }
            int size = Math.Max(DefDatabase<ThingDef>.DefCount + 64, indexNeeded + 64);
            var next = new ushort[size][];
            if (tbl != null)
            {
                Array.Copy(tbl, next, tbl.Length);
            }
            Volatile.Write(ref catAncestorsByDef, next);
            return next;
        }
    }

    private static sbyte[] EnsureQualityTable(ushort indexNeeded)
    {
        sbyte[]? tbl = Volatile.Read(ref qualityFlagByDef);
        if (tbl != null && indexNeeded < tbl.Length)
        {
            return tbl;
        }

        lock (InitLock)
        {
            tbl = qualityFlagByDef;
            if (tbl != null && indexNeeded < tbl.Length)
            {
                return tbl;
            }
            int size = Math.Max(DefDatabase<ThingDef>.DefCount + 64, indexNeeded + 64);
            var next = new sbyte[size];
            if (tbl != null)
            {
                Array.Copy(tbl, next, tbl.Length);
            }
            Volatile.Write(ref qualityFlagByDef, next);
            return next;
        }
    }

    private static ushort[] BuildCatAncestors(ThingDef def)
    {
        List<ThingCategoryDef>? cats = def.thingCategories;
        if (cats == null || cats.Count == 0)
        {
            return Array.Empty<ushort>();
        }

        var list = new List<ushort>(6);
        for (int i = 0; i < cats.Count; i++)
        {
            for (ThingCategoryDef? cur = cats[i]; cur != null; cur = cur.parent)
            {
                ushort idx = cur.index;
                bool dup = false;
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j] == idx)
                    {
                        dup = true;
                        break;
                    }
                }
                if (!dup)
                {
                    list.Add(idx);
                }
            }
        }
        return list.Count == 0 ? Array.Empty<ushort>() : list.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWithinCategoryCached(ThingDef def, ThingCategoryDef? category)
    {
        if (category == null || def.thingCategories == null)
        {
            return false;
        }
        if (foreignCategoryMethod)
        {
            return def.IsWithinCategory(category);
        }

        ushort defIdx = def.index;
        ushort[]?[] tbl = EnsureCatTable(defIdx);
        ushort[]? arr = Volatile.Read(ref tbl[defIdx]);
        if (arr == null)
        {
            arr = BuildCatAncestors(def);
            Volatile.Write(ref tbl[defIdx], arr);
        }

        ushort targetIdx = category.index;
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i] == targetIdx)
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FollowQualityCached(ThingDef def)
    {
        if (foreignFollowQualityMethod)
        {
            return def.FollowQualityThingFilter();
        }

        ushort defIdx = def.index;
        sbyte[] tbl = EnsureQualityTable(defIdx);
        sbyte flag = Volatile.Read(ref tbl[defIdx]);
        if (flag == 0)
        {
            bool hasComp = def.HasComp(typeof(CompQuality));
            flag = (sbyte)(hasComp ? 1 : -1);
            Volatile.Write(ref tbl[defIdx], flag);
        }
        return flag == 1;
    }

    private static bool IsWithinCategoryPrefix(ThingDef __instance, ThingCategoryDef category, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastThingFilterAllows))
        {
            return true;
        }

        try
        {
            if (category == null || __instance.thingCategories == null)
            {
                __result = false;
                return false;
            }

            ushort defIdx = __instance.index;
            ushort[]?[] tbl = EnsureCatTable(defIdx);
            ushort[]? arr = Volatile.Read(ref tbl[defIdx]);
            if (arr == null)
            {
                arr = BuildCatAncestors(__instance);
                Volatile.Write(ref tbl[defIdx], arr);
            }

            ushort targetIdx = category.index;
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] == targetIdx)
                {
                    CompatManager.RecordHit(FeatureId.FastThingFilterAllows);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastThingFilterAllows);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastThingFilterAllows, ex);
            return true;
        }
    }

    private static bool FollowQualityPrefix(ThingDef def, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastThingFilterAllows))
        {
            return true;
        }

        try
        {
            if (def == null)
            {
                __result = false;
                return false;
            }
            ushort defIdx = def.index;
            sbyte[] tbl = EnsureQualityTable(defIdx);
            sbyte flag = Volatile.Read(ref tbl[defIdx]);
            if (flag == 0)
            {
                bool hasComp = def.HasComp(typeof(CompQuality));
                flag = (sbyte)(hasComp ? 1 : -1);
                Volatile.Write(ref tbl[defIdx], flag);
            }
            CompatManager.RecordHit(FeatureId.FastThingFilterAllows);
            __result = flag == 1;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastThingFilterAllows, ex);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SpecialThingFilterDef[] GetApplicableFilters(FilterPlan plan, ThingDef def)
    {
        ushort defIdx = def.index;
        SpecialThingFilterDef[]?[] arr = Volatile.Read(ref plan.ByDefArr);
        if (defIdx < arr.Length)
        {
            SpecialThingFilterDef[]? cached = Volatile.Read(ref arr[defIdx]);
            if (cached != null)
            {
                return cached;
            }
        }

        return GetOrComputeApplicableFilters(plan, def, defIdx);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SpecialThingFilterDef[] GetOrComputeApplicableFilters(FilterPlan plan, ThingDef def, ushort defIdx)
    {
        lock (plan)
        {
            SpecialThingFilterDef[]?[] arr = plan.ByDefArr;
            if (defIdx >= arr.Length)
            {
                int newLen = Math.Max(DefDatabase<ThingDef>.DefCount + 64, defIdx + 64);
                var resized = new SpecialThingFilterDef[]?[newLen];
                if (arr.Length > 0)
                {
                    Array.Copy(arr, resized, arr.Length);
                }
                Volatile.Write(ref plan.ByDefArr, resized);
                arr = resized;
            }

            SpecialThingFilterDef[]? existing = arr[defIdx];
            if (existing != null)
            {
                return existing;
            }

            SpecialThingFilterDef[] all = plan.AllDisallowed;
            bool onlySp = plan.OnlySpecial;
            List<SpecialThingFilterDef>? list = null;
            for (int i = 0; i < all.Length; i++)
            {
                SpecialThingFilterDef sf = all[i];
                if ((onlySp || IsWithinCategoryCached(def, sf.parentCategory)) && sf.Worker.CanEverMatch(def))
                {
                    (list ??= new List<SpecialThingFilterDef>(4)).Add(sf);
                }
            }

            SpecialThingFilterDef[] computed = list != null ? list.ToArray() : Array.Empty<SpecialThingFilterDef>();
            Volatile.Write(ref arr[defIdx], computed);
            return computed;
        }
    }

    private static bool AllowsPrefix(ThingFilter __instance, Thing t, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastThingFilterAllows))
        {
            return true;
        }

        try
        {
            if (t == null || __instance.GetType() != typeof(ThingFilter))
            {
                return true;
            }

            if (t is MinifiedThing mt)
            {
                t = mt.InnerThing;
            }
            ThingDef def = t.def;
            bool onlySpecial = onlySpecialRef!(__instance);
            if (!onlySpecial && !allowedDefsRef!(__instance).Contains(def))
            {
                CompatManager.RecordSkip(FeatureId.FastThingFilterAllows);
                __result = false;
                return false;
            }

            if (def.useHitPoints)
            {
                FloatRange hpRange = allowedHpRef!(__instance);
                if (hpRange.min > 0f || hpRange.max < 1f)
                {
                    float hp = GenMath.RoundedHundredth((float)t.HitPoints / (float)t.MaxHitPoints);
                    if (!hpRange.IncludesEpsilon(Mathf.Clamp01(hp)))
                    {
                        CompatManager.RecordSkip(FeatureId.FastThingFilterAllows);
                        __result = false;
                        return false;
                    }
                }
            }

            if (ModsConfig.AnomalyActive && t is Book book && !allowedMbRef!(__instance).IncludesEpsilon(Mathf.Clamp01(book.MentalBreakChancePerHour)))
            {
                CompatManager.RecordSkip(FeatureId.FastThingFilterAllows);
                __result = false;
                return false;
            }

            QualityRange qr = allowedQualRef!(__instance);
            if (qr != QualityRange.All && FollowQualityCached(def) && t.TryGetQuality(out QualityCategory qc) && !qr.Includes(qc))
            {
                CompatManager.RecordSkip(FeatureId.FastThingFilterAllows);
                __result = false;
                return false;
            }

            List<SpecialThingFilterDef> disallowed = disallowedSpecialRef!(__instance);
            int sfCount = disallowed.Count;
            if (sfCount == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastThingFilterAllows);
                __result = true;
                return false;
            }

            int ver = sfListVerRef!(disallowed);
            int ep = Volatile.Read(ref classEpoch);
            FilterPlan? plan = ReferenceEquals(tlLastFilter, __instance) ? tlLastPlan : null;
            if (plan == null
                || !ReferenceEquals(plan.DisallowedList, disallowed)
                || plan.DisallowedVer != ver
                || plan.DisallowedCount != sfCount
                || plan.OnlySpecial != onlySpecial
                || plan.Epoch != ep)
            {
                Holder holder = FilterCaches.GetOrCreateValue(__instance);
                plan = Volatile.Read(ref holder.Current);
                if (plan == null
                    || !ReferenceEquals(plan.DisallowedList, disallowed)
                    || plan.DisallowedVer != ver
                    || plan.DisallowedCount != sfCount
                    || plan.OnlySpecial != onlySpecial
                    || plan.Epoch != ep)
                {
                    plan = new FilterPlan
                    {
                        DisallowedList = disallowed,
                        DisallowedVer = ver,
                        DisallowedCount = sfCount,
                        OnlySpecial = onlySpecial,
                        Epoch = ep,
                        AllDisallowed = disallowed.ToArray()
                    };
                    Volatile.Write(ref holder.Current, plan);
                }
                tlLastFilter = __instance;
                tlLastPlan = plan;
            }

            SpecialThingFilterDef[] applicable = GetApplicableFilters(plan, def);
            if (applicable.Length == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastThingFilterAllows);
                __result = true;
                return false;
            }

            for (int i = 0; i < applicable.Length; i++)
            {
                if (applicable[i].Worker.Matches(t))
                {
                    CompatManager.RecordHit(FeatureId.FastThingFilterAllows);
                    __result = false;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastThingFilterAllows);
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastThingFilterAllows, ex);
            return true;
        }
    }
}
