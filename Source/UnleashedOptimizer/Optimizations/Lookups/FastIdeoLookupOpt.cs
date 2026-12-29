using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal static class FastIdeoLookupOpt
{
    private sealed class RoleIndex
    {
        public int CacheId;
        public int Epoch;
        public Dictionary<Pawn, Precept_Role> ByPawn = null!;
        public Precept_Role[]? CustomRoles;
    }

    private sealed class PreceptIndex
    {
        public int CacheId;
        public List<Precept>? PreceptsList;
        public int PreceptsVer;
        public int PreceptsCount;
        public Dictionary<PreceptDef, Precept> FirstByDef = null!;
        public Dictionary<PreceptDef, int> CountByDef = null!;
        public Dictionary<ThoughtDef, Precept[]> ThoughtPrecepts = null!;
        public Precept_Weapon[]? WeaponPrecepts;
        public HashSet<ThingDef>? BuildingDefs;
        public HashSet<ThingDef>? VeneratedAnimals;
        public bool AnyWillingToConstructOther;
        public bool LikesHumanLeatherApparel;
    }

    private sealed class Holder
    {
        public RoleIndex? Role;
        public PreceptIndex? Precept;
    }

    private static readonly ConditionalWeakTable<Ideo, Holder> Caches = new();
    private static int roleEpoch = 1;

    private static AccessTools.FieldRef<Ideo, List<Precept>>? preceptsRef;
    private static AccessTools.FieldRef<List<Precept>, int>? preceptListVerRef;
    private static AccessTools.FieldRef<List<Precept>>? tmpThoughtPreceptsRef;

    public static void Install(Harmony harmony)
    {
        preceptsRef = ReflectionUtil.TryFieldRef<Ideo, List<Precept>>("precepts")
            ?? throw new InvalidOperationException("Ideo.precepts not found.");
        preceptListVerRef = ReflectionUtil.TryListVersionRef<Precept>()
            ?? throw new InvalidOperationException("List<Precept>._version not found.");
        FieldInfo fTmpThought = AccessTools.Field(typeof(Ideo), "tmpThoughtPrecepts")
            ?? throw new InvalidOperationException("Ideo.tmpThoughtPrecepts not found.");
        tmpThoughtPreceptsRef = AccessTools.StaticFieldRefAccess<List<Precept>>(fTmpThought);

        string baseId = FeatureRegistry.Get(FeatureId.FastIdeoLookup).SubId;

        // Sub-patch A: Ideo.GetRole(Pawn)
        MethodInfo? mGetRole = AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.GetRole), new[] { typeof(Pawn) });
        if (mGetRole != null)
        {
            var hRole = new Harmony(baseId + ".role");
            hRole.Patch(mGetRole, prefix: new HarmonyMethod(typeof(FastIdeoLookupOpt), nameof(GetRolePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastIdeoLookup, mGetRole, GuardMode.StepAsideOnConflict, subHarmony: hRole);
        }

        // Role-epoch invalidators
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.RecachePrecepts)));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.RecachePossibleRoles)));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_Role), nameof(Precept_Role.Notify_PawnAssigned), new[] { typeof(Pawn) }));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_Role), nameof(Precept_Role.Notify_PawnUnassigned), new[] { typeof(Pawn) }));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleSingle), nameof(Precept_RoleSingle.Assign), new[] { typeof(Pawn), typeof(bool) }));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleSingle), nameof(Precept_RoleSingle.RecacheActivity)));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleSingle), nameof(Precept_RoleSingle.ExposeData)));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.Assign), new[] { typeof(Pawn), typeof(bool) }));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.Unassign), new[] { typeof(Pawn), typeof(bool) }));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.RecacheActivity)));
        BumpOn(harmony, AccessTools.DeclaredMethod(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.ExposeData)));

        // Sub-patch B: Precept & Ideo property lookups
        var hPrecepts = new Harmony(baseId + ".precepts");
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.GetPrecept), new[] { typeof(PreceptDef) }), nameof(GetPreceptPrefix));
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.GetPreceptCountOfDef), new[] { typeof(PreceptDef) }), nameof(GetPreceptCountPrefix));
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.GetFirstPreceptAllowingSituationalThought), new[] { typeof(ThoughtDef) }), nameof(GetFirstThoughtPreceptPrefix));
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.GetAllPreceptsAllowingSituationalThought), new[] { typeof(ThoughtDef) }), nameof(GetAllThoughtPreceptsPrefix));
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.GetDispositionForWeapon), new[] { typeof(ThingDef) }), nameof(GetWeaponDispositionPrefix));
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.HasPreceptForBuilding), new[] { typeof(ThingDef) }), nameof(HasPreceptForBuildingPrefix));
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.MembersCanBuild), new[] { typeof(Thing) }), nameof(MembersCanBuildPrefix));
        PatchGuard(hPrecepts, AccessTools.PropertyGetter(typeof(Ideo), nameof(Ideo.LikesHumanLeatherApparel)), nameof(LikesHumanLeatherPrefix));
        PatchGuard(hPrecepts, AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.IsVeneratedAnimal), new[] { typeof(ThingDef) }), nameof(IsVeneratedAnimalPrefix));

        GameLifecycleHooks.OnSessionReset += () => Interlocked.Increment(ref roleEpoch);
    }

    private static void BumpOn(Harmony harmony, MethodInfo? target)
    {
        if (target != null)
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(FastIdeoLookupOpt), nameof(BumpRoleEpoch)));
        }
    }

    private static void PatchGuard(Harmony subHarmony, MethodInfo? target, string prefixName)
    {
        if (target != null)
        {
            subHarmony.Patch(target, prefix: new HarmonyMethod(typeof(FastIdeoLookupOpt), prefixName));
            CompatManager.RegisterGuard(FeatureId.FastIdeoLookup, target, GuardMode.StepAsideOnConflict, subHarmony: subHarmony);
        }
    }

    private static void BumpRoleEpoch()
    {
        Interlocked.Increment(ref roleEpoch);
    }

    private static RoleIndex GetOrBuildRoleIndex(Ideo ideo)
    {
        Holder holder = Caches.GetOrCreateValue(ideo);
        int epoch = Volatile.Read(ref roleEpoch);
        int cacheId = ideo.currentCacheId;
        RoleIndex? existing = Volatile.Read(ref holder.Role);
        if (existing != null && existing.CacheId == cacheId && existing.Epoch == epoch)
        {
            return existing;
        }

        List<Precept_Role> roles = ideo.RolesListForReading;
        var byPawn = new Dictionary<Pawn, Precept_Role>(roles.Count);
        List<Precept_Role>? custom = null;

        for (int i = 0; i < roles.Count; i++)
        {
            Precept_Role role = roles[i];
            if (role is Precept_RoleSingle single)
            {
                Pawn? cp = single.ChosenPawnValue;
                if (cp != null && !byPawn.ContainsKey(cp))
                {
                    byPawn.Add(cp, single);
                }
            }
            else if (role is Precept_RoleMulti multi)
            {
                List<IdeoRoleInstance> list = multi.chosenPawns;
                for (int j = 0; j < list.Count; j++)
                {
                    Pawn? cp = list[j].pawn;
                    if (cp != null && !byPawn.ContainsKey(cp))
                    {
                        byPawn.Add(cp, multi);
                    }
                }
            }
            else
            {
                custom ??= new List<Precept_Role>(2);
                custom.Add(role);
            }
        }

        var rebuilt = new RoleIndex
        {
            CacheId = cacheId,
            Epoch = epoch,
            ByPawn = byPawn,
            CustomRoles = custom?.ToArray()
        };

        Volatile.Write(ref holder.Role, rebuilt);
        return rebuilt;
    }

    private static PreceptIndex GetOrBuildPreceptIndex(Ideo ideo)
    {
        List<Precept> precepts = preceptsRef!(ideo);
        int ver = preceptListVerRef!(precepts);
        int count = precepts.Count;
        int cacheId = ideo.currentCacheId;

        Holder holder = Caches.GetOrCreateValue(ideo);
        PreceptIndex? existing = Volatile.Read(ref holder.Precept);
        if (existing != null
            && existing.CacheId == cacheId
            && ReferenceEquals(existing.PreceptsList, precepts)
            && existing.PreceptsVer == ver
            && existing.PreceptsCount == count)
        {
            return existing;
        }

        var firstByDef = new Dictionary<PreceptDef, Precept>(count);
        var countByDef = new Dictionary<PreceptDef, int>(count);
        var thoughtLists = new Dictionary<ThoughtDef, List<Precept>>();
        List<Precept_Weapon>? weaponList = null;
        HashSet<ThingDef>? buildingDefs = null;
        HashSet<ThingDef>? veneratedAnimals = null;
        bool willingConstruct = false;
        bool likesHumanLeather = false;

        for (int i = 0; i < count; i++)
        {
            Precept p = precepts[i];
            PreceptDef def = p.def;
            if (def != null)
            {
                if (!firstByDef.ContainsKey(def))
                {
                    firstByDef.Add(def, p);
                }
                countByDef[def] = countByDef.TryGetValue(def, out int c) ? c + 1 : 1;

                if (def.willingToConstructOtherIdeoBuildables)
                {
                    willingConstruct = true;
                }
                if (def.likesHumanLeatherApparel)
                {
                    likesHumanLeather = true;
                }

                List<PreceptComp> comps = def.comps;
                if (comps != null)
                {
                    for (int j = 0; j < comps.Count; j++)
                    {
                        if (comps[j] is PreceptComp_SituationalThought st && st.thought != null)
                        {
                            if (!thoughtLists.TryGetValue(st.thought, out List<Precept>? tl))
                            {
                                tl = new List<Precept>(2);
                                thoughtLists.Add(st.thought, tl);
                            }
                            if (tl.Count == 0 || tl[tl.Count - 1] != p)
                            {
                                tl.Add(p);
                            }
                        }
                    }
                }
            }

            if (p is Precept_Weapon pw)
            {
                weaponList ??= new List<Precept_Weapon>(2);
                weaponList.Add(pw);
            }
            if (p is Precept_Building pb && pb.ThingDef != null)
            {
                buildingDefs ??= new HashSet<ThingDef>();
                buildingDefs.Add(pb.ThingDef);
            }
            if (p is Precept_Animal pa && pa.ThingDef != null)
            {
                veneratedAnimals ??= new HashSet<ThingDef>();
                veneratedAnimals.Add(pa.ThingDef);
            }
        }

        var thoughtArrs = new Dictionary<ThoughtDef, Precept[]>(thoughtLists.Count);
        foreach (KeyValuePair<ThoughtDef, List<Precept>> kv in thoughtLists)
        {
            thoughtArrs.Add(kv.Key, kv.Value.ToArray());
        }

        var rebuilt = new PreceptIndex
        {
            CacheId = cacheId,
            PreceptsList = precepts,
            PreceptsVer = ver,
            PreceptsCount = count,
            FirstByDef = firstByDef,
            CountByDef = countByDef,
            ThoughtPrecepts = thoughtArrs,
            WeaponPrecepts = weaponList?.ToArray(),
            BuildingDefs = buildingDefs,
            VeneratedAnimals = veneratedAnimals,
            AnyWillingToConstructOther = willingConstruct,
            LikesHumanLeatherApparel = likesHumanLeather
        };

        Volatile.Write(ref holder.Precept, rebuilt);
        return rebuilt;
    }

    private static bool GetRolePrefix(Ideo __instance, Pawn? p, ref Precept_Role? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (p == null)
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = null;
                return false;
            }

            RoleIndex idx = GetOrBuildRoleIndex(__instance);
            if (idx.ByPawn.Count == 0 && idx.CustomRoles == null)
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = null;
                return false;
            }

            if (idx.ByPawn.TryGetValue(p, out Precept_Role? found))
            {
                CompatManager.RecordHit(FeatureId.FastIdeoLookup);
                __result = found;
                return false;
            }

            Precept_Role[]? custom = idx.CustomRoles;
            if (custom != null)
            {
                for (int i = 0; i < custom.Length; i++)
                {
                    if (custom[i].IsAssigned(p))
                    {
                        CompatManager.RecordHit(FeatureId.FastIdeoLookup);
                        __result = custom[i];
                        return false;
                    }
                }
            }

            CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
            __result = null;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool GetPreceptPrefix(Ideo __instance, PreceptDef? preceptDef, ref Precept? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (preceptDef == null || !__instance.HasPrecept(preceptDef))
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = null;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            __result = idx.FirstByDef.TryGetValue(preceptDef, out Precept? p) ? p : null;
            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool GetPreceptCountPrefix(Ideo __instance, PreceptDef? preceptDef, ref int __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (preceptDef == null || !__instance.HasPrecept(preceptDef))
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = 0;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            __result = idx.CountByDef.TryGetValue(preceptDef, out int c) ? c : 0;
            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool GetFirstThoughtPreceptPrefix(Ideo __instance, ThoughtDef? def, ref Precept? __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (def == null || !__instance.cachedPossibleSituationalThoughts.Contains(def))
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = null;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            __result = idx.ThoughtPrecepts.TryGetValue(def, out Precept[]? arr) && arr.Length > 0 ? arr[0] : null;
            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool GetAllThoughtPreceptsPrefix(Ideo __instance, ThoughtDef? def, ref List<Precept> __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            List<Precept> tmp = tmpThoughtPreceptsRef!();
            tmp.Clear();

            if (def == null || !__instance.cachedPossibleSituationalThoughts.Contains(def))
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = tmp;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            if (idx.ThoughtPrecepts.TryGetValue(def, out Precept[]? arr))
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    tmp.Add(arr[i]);
                }
            }

            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            __result = tmp;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool GetWeaponDispositionPrefix(Ideo __instance, ThingDef td, ref IdeoWeaponDisposition __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (!td.IsWeapon || td.weaponClasses.NullOrEmpty())
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = IdeoWeaponDisposition.None;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            Precept_Weapon[]? wp = idx.WeaponPrecepts;
            if (wp == null)
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = IdeoWeaponDisposition.None;
                return false;
            }

            for (int i = 0; i < wp.Length; i++)
            {
                IdeoWeaponDisposition disp = wp[i].GetDispositionForWeapon(td);
                if (disp != IdeoWeaponDisposition.None)
                {
                    CompatManager.RecordHit(FeatureId.FastIdeoLookup);
                    __result = disp;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            __result = IdeoWeaponDisposition.None;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool HasPreceptForBuildingPrefix(Ideo __instance, ThingDef? buildingDef, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (buildingDef == null)
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = false;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            HashSet<ThingDef>? bDefs = idx.BuildingDefs;
            __result = bDefs != null && bDefs.Contains(buildingDef);
            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool MembersCanBuildPrefix(Ideo __instance, Thing thing, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (__instance.classicMode)
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = true;
                return false;
            }

            BuildableDef bDef = thing.def.entityDefToBuild ?? thing.def;
            if (bDef.canGenerateDefaultDesignator
                || thing.StyleSourcePrecept?.ideo == __instance
                || __instance.cachedPossibleBuildables.Contains(bDef))
            {
                CompatManager.RecordHit(FeatureId.FastIdeoLookup);
                __result = true;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            if (bDef is ThingDef td && idx.BuildingDefs != null && idx.BuildingDefs.Contains(td))
            {
                CompatManager.RecordHit(FeatureId.FastIdeoLookup);
                __result = true;
                return false;
            }

            __result = idx.AnyWillingToConstructOther;
            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool LikesHumanLeatherPrefix(Ideo __instance, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            __result = idx.LikesHumanLeatherApparel;
            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }

    private static bool IsVeneratedAnimalPrefix(Ideo __instance, ThingDef? thingDef, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastIdeoLookup))
        {
            return true;
        }

        try
        {
            if (!ModsConfig.IdeologyActive || thingDef == null)
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = false;
                return false;
            }

            PreceptIndex idx = GetOrBuildPreceptIndex(__instance);
            HashSet<ThingDef>? set = idx.VeneratedAnimals;
            if (set == null)
            {
                CompatManager.RecordSkip(FeatureId.FastIdeoLookup);
                __result = false;
                return false;
            }

            __result = set.Contains(thingDef);
            CompatManager.RecordHit(FeatureId.FastIdeoLookup);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastIdeoLookup, ex);
            return true;
        }
    }
}
