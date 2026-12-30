using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal static class HediffSetBodyPartIndexOpt
{
    private static AccessTools.FieldRef<HediffSet, List<Hediff_MissingPart>?>? cachedCommonAncestorsRef;

    public static void Install(Harmony harmony)
    {
        HediffSetSnapshotCache.EnsureInitialized();
        cachedCommonAncestorsRef = ReflectionUtil.TryFieldRef<HediffSet, List<Hediff_MissingPart>?>("cachedMissingPartsCommonAncestors")
            ?? throw new InvalidOperationException("HediffSet.cachedMissingPartsCommonAncestors not found.");

        string baseId = FeatureRegistry.Get(FeatureId.HediffSetBodyPartIndex).SubId;

        // Sub-harmony 1: Core body-part & added-part queries + CacheMissingPartsCommonAncestors fast path
        var hParts = new Harmony(baseId + ".bodyparts");
        PatchWithGuard(hParts, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.HasMissingPartFor), new[] { typeof(BodyPartRecord) }), nameof(HasMissingPartForPrefix));
        PatchWithGuard(hParts, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.GetMissingPartFor), new[] { typeof(BodyPartRecord) }), nameof(GetMissingPartForPrefix));
        PatchWithGuard(hParts, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.HasDirectlyAddedPartFor), new[] { typeof(BodyPartRecord) }), nameof(HasDirectlyAddedPartForPrefix));
        PatchWithGuard(hParts, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.GetDirectlyAddedPartFor), new[] { typeof(BodyPartRecord) }), nameof(GetDirectlyAddedPartForPrefix));
        PatchWithGuard(hParts, AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.AncestorHasDirectlyAddedParts), new[] { typeof(BodyPartRecord) }), nameof(AncestorAddedPrefix));
        PatchWithGuard(hParts, AccessTools.DeclaredMethod(typeof(HediffSet), "CacheMissingPartsCommonAncestors"), nameof(CacheMissingCommonAncestorsPrefix));

        MethodInfo? partOrAnc = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.PartOrAnyAncestorHasDirectlyAddedParts), new[] { typeof(BodyPartRecord) });
        if (partOrAnc != null)
        {
            var hPartOrAnc = new Harmony(baseId + ".partorancestor");
            hPartOrAnc.Patch(partOrAnc, prefix: new HarmonyMethod(typeof(HediffSetBodyPartIndexOpt), nameof(PartOrAncestorAddedPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.HediffSetBodyPartIndex,
                partOrAnc,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hPartOrAnc);
        }

        // Sub-harmony 2: PartIsMissing (isolated so WOWGAG GppBodyParts only supersedes this sub-patch)
        MethodInfo? partIsMissing = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.PartIsMissing), new[] { typeof(BodyPartRecord) });
        if (partIsMissing != null)
        {
            var hMissing = new Harmony(baseId + ".partismissing");
            hMissing.Patch(partIsMissing, prefix: new HarmonyMethod(typeof(HediffSetBodyPartIndexOpt), nameof(PartIsMissingPrefix)));
            CompatManager.RegisterGuard(FeatureId.HediffSetBodyPartIndex, partIsMissing, GuardMode.StepAsideOnConflict, subHarmony: hMissing);
        }

        // Sub-harmony 3: GetPartHealth
        MethodInfo? getPartHealth = AccessTools.DeclaredMethod(typeof(HediffSet), nameof(HediffSet.GetPartHealth), new[] { typeof(BodyPartRecord) });
        if (getPartHealth != null)
        {
            var hHp = new Harmony(baseId + ".parthealth");
            hHp.Patch(getPartHealth, prefix: new HarmonyMethod(typeof(HediffSetBodyPartIndexOpt), nameof(GetPartHealthPrefix)));
            CompatManager.RegisterGuard(FeatureId.HediffSetBodyPartIndex, getPartHealth, GuardMode.StepAsideOnConflict, subHarmony: hHp);
        }

        static void PatchWithGuard(Harmony subH, MethodInfo? method, string prefixName)
        {
            if (method != null)
            {
                subH.Patch(method, prefix: new HarmonyMethod(typeof(HediffSetBodyPartIndexOpt), prefixName));
                CompatManager.RegisterGuard(FeatureId.HediffSetBodyPartIndex, method, GuardMode.StepAsideOnConflict, subHarmony: subH);
            }
        }
    }

    private static bool PartIsMissingPrefix(HediffSet __instance, BodyPartRecord part, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            if (part == null)
            {
                __result = false;
                return false;
            }
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = false;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            __result = snap.HasMissingParts && snap.MissingByPart!.ContainsKey(part);
            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool HasMissingPartForPrefix(HediffSet __instance, BodyPartRecord part, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            if (part == null)
            {
                __result = false;
                return false;
            }
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = false;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            __result = snap.HasMissingParts && snap.MissingByPart!.ContainsKey(part);
            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool GetMissingPartForPrefix(HediffSet __instance, BodyPartRecord part, ref Hediff? __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            if (part == null)
            {
                __result = null;
                return false;
            }
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = null;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            __result = snap.HasMissingParts && snap.MissingByPart!.TryGetValue(part, out Hediff_MissingPart? mp) ? mp : null;
            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool HasDirectlyAddedPartForPrefix(HediffSet __instance, BodyPartRecord part, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            if (part == null)
            {
                __result = false;
                return false;
            }
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = false;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            __result = snap.HasAddedParts && snap.AddedByPart!.ContainsKey(part);
            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool GetDirectlyAddedPartForPrefix(HediffSet __instance, BodyPartRecord part, ref Hediff? __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            if (part == null)
            {
                __result = null;
                return false;
            }
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = null;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            __result = snap.HasAddedParts && snap.AddedByPart!.TryGetValue(part, out Hediff_AddedPart? ap) ? ap : null;
            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool PartOrAncestorAddedPrefix(HediffSet __instance, BodyPartRecord part, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            if (part == null)
            {
                __result = false;
                return false;
            }
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = false;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            if (!snap.HasAddedParts)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = false;
                return false;
            }

            Dictionary<BodyPartRecord, Hediff_AddedPart> added = snap.AddedByPart!;
            for (BodyPartRecord? cur = part; cur != null; cur = cur.parent)
            {
                if (added.ContainsKey(cur))
                {
                    CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool AncestorAddedPrefix(HediffSet __instance, BodyPartRecord part, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            BodyPartRecord? parent = part?.parent;
            if (parent == null)
            {
                __result = false;
                return false;
            }
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = false;
                return false;
            }

            HediffSetSnapshot snap = HediffSetSnapshotCache.Get(__instance, hediffs, count);
            if (!snap.HasAddedParts)
            {
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = false;
                return false;
            }

            Dictionary<BodyPartRecord, Hediff_AddedPart> added = snap.AddedByPart!;
            for (BodyPartRecord? cur = parent; cur != null; cur = cur.parent)
            {
                if (added.ContainsKey(cur))
                {
                    CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool CacheMissingCommonAncestorsPrefix(HediffSet __instance)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            if (count == 0 || !HediffSetSnapshotCache.Get(__instance, hediffs, count).HasMissingParts)
            {
                List<Hediff_MissingPart>? list = cachedCommonAncestorsRef!(__instance);
                if (list == null)
                {
                    cachedCommonAncestorsRef(__instance) = new List<Hediff_MissingPart>();
                }
                else
                {
                    list.Clear();
                }
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }

    private static bool GetPartHealthPrefix(HediffSet __instance, BodyPartRecord part, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.HediffSetBodyPartIndex))
        {
            return true;
        }

        try
        {
            if (part == null)
            {
                __result = 0f;
                return false;
            }

            List<Hediff> hediffs = __instance.hediffs;
            int count = hediffs.Count;
            Hediff[]? partHediffs = null;
            if (count == 0
                || HediffSetSnapshotCache.Get(__instance, hediffs, count).HediffsByPart is not { } byPart
                || !byPart.TryGetValue(part, out partHediffs))
            {
                float maxHp = Mathf.Max(part.def.GetMaxHealth(__instance.pawn), 0f);
                if (!part.def.destroyableByDamage)
                {
                    maxHp = Mathf.Max(maxHp, 1f);
                }
                CompatManager.RecordSkip(FeatureId.HediffSetBodyPartIndex);
                __result = Mathf.RoundToInt(maxHp);
                return false;
            }

            float hp = part.def.GetMaxHealth(__instance.pawn);
            for (int i = 0; i < partHediffs.Length; i++)
            {
                Hediff h = partHediffs[i];
                if (h is Hediff_MissingPart)
                {
                    CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
                    __result = 0f;
                    return false;
                }
                if (h is Hediff_Injury inj)
                {
                    hp = inj.destroysBodyParts ? (hp - inj.Severity) : Mathf.Max(hp - inj.Severity, 1f);
                }
            }

            hp = Mathf.Max(hp, 0f);
            if (!part.def.destroyableByDamage)
            {
                hp = Mathf.Max(hp, 1f);
            }
            CompatManager.RecordHit(FeatureId.HediffSetBodyPartIndex);
            __result = Mathf.RoundToInt(hp);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.HediffSetBodyPartIndex, ex);
            return true;
        }
    }
}
