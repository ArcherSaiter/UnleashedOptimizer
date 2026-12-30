using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnleashedOptimizer.Optimizations.Lookups;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.Stats;

internal static class FastStatEvaluationOpt
{
    private const byte CompOffsetBit = 1;
    private const byte CompFactorBit = 2;

    private sealed class CompPlan
    {
        public int Count;
        public ThingComp[] OffsetComps = Array.Empty<ThingComp>();
        public ThingComp[] FactorComps = Array.Empty<ThingComp>();
    }

    private sealed class IdeoPlan
    {
        public int CacheId;
        public List<Precept>? PreceptsList;
        public int PreceptsVer;
        public int Epoch;
        public PreceptDef[] OffsetPrecepts = Array.Empty<PreceptDef>();
        public PreceptDef[] FactorPrecepts = Array.Empty<PreceptDef>();
    }

    private sealed class BladelinkHolder
    {
        public int CompsCount = -1;
        public CompBladelinkWeapon? Bladelink;
    }

    private sealed class GearDefInfo
    {
        public bool HasEquippedOffsets;
        public Dictionary<StatDef, float>? OffsetsByStat;
        public bool DefHasBladelinkComp;
        public int DefCompCount;
    }

    private sealed class ApparelPlan
    {
        public List<Apparel>? ApparelList;
        public int Version;
        public int Count;
        public int Epoch;
        public Apparel[] StatApparel = Array.Empty<Apparel>();
    }

    private static readonly ConditionalWeakTable<ThingWithComps, CompPlan> CompPlans = new();
    private static readonly ConditionalWeakTable<ThingWithComps, BladelinkHolder> BladelinkCache = new();
    private static readonly ConditionalWeakTable<Ideo, IdeoPlan> IdeoPlans = new();
    private static readonly ConditionalWeakTable<Pawn_ApparelTracker, ApparelPlan> ApparelPlans = new();

    private static readonly ConcurrentDictionary<Type, byte> CompTypeFlags = new();
    private static readonly object GearDefLock = new();
    private static GearDefInfo?[] gearDefByIndex = Array.Empty<GearDefInfo?>();

    private static AccessTools.FieldRef<StatWorker, StatDef>? statFieldRef;
    private static AccessTools.FieldRef<List<Precept>, int>? preceptVersionRef;
    private static AccessTools.FieldRef<List<Apparel>, int>? apparelVersionRef;

    private static MethodInfo? mStatOffsetFromGear;
    private static MethodInfo? mThingCompOffset;
    private static MethodInfo? mThingCompFactor;

    private static volatile bool foreignStatOffsetFromGear;
    private static volatile bool foreignCompOffset;
    private static volatile bool foreignCompFactor;
    private static int planEpoch = 1;

    public static void Install(Harmony harmony)
    {
        HediffSetSnapshotCache.EnsureInitialized();
        GenePlanCache.EnsureInitialized();

        statFieldRef = ReflectionUtil.TryFieldRef<StatWorker, StatDef>("stat")
            ?? throw new InvalidOperationException("StatWorker.stat not found.");
        preceptVersionRef = ReflectionUtil.TryListVersionRef<Precept>();
        apparelVersionRef = ReflectionUtil.TryListVersionRef<Apparel>();

        MethodInfo getValUnf = AccessTools.DeclaredMethod(
            typeof(StatWorker),
            nameof(StatWorker.GetValueUnfinalized),
            new[] { typeof(StatRequest), typeof(bool) })
            ?? throw new InvalidOperationException("StatWorker.GetValueUnfinalized not found.");

        mStatOffsetFromGear = AccessTools.DeclaredMethod(
            typeof(StatWorker),
            nameof(StatWorker.StatOffsetFromGear),
            new[] { typeof(Thing), typeof(StatDef) });
        mThingCompOffset = AccessTools.DeclaredMethod(
            typeof(ThingComp),
            nameof(ThingComp.GetStatOffset),
            new[] { typeof(StatDef) });
        mThingCompFactor = AccessTools.DeclaredMethod(
            typeof(ThingComp),
            nameof(ThingComp.GetStatFactor),
            new[] { typeof(StatDef) });

        string baseId = FeatureRegistry.Get(FeatureId.FastStatEvaluation).SubId;

        var hUnf = new Harmony(baseId + ".getvalunf");
        hUnf.Patch(
            getValUnf,
            prefix: new HarmonyMethod(typeof(FastStatEvaluationOpt), nameof(GetValueUnfinalizedPrefix)) { priority = Priority.Normal });
        CompatManager.RegisterGuard(FeatureId.FastStatEvaluation, getValUnf, GuardMode.StepAsideOnConflict, subHarmony: hUnf);

        if (mStatOffsetFromGear != null)
        {
            var hGear = new Harmony(baseId + ".gear");
            hGear.Patch(
                mStatOffsetFromGear,
                prefix: new HarmonyMethod(typeof(FastStatEvaluationOpt), nameof(StatOffsetFromGearPrefix)) { priority = Priority.Normal });
            CompatManager.RegisterGuard(FeatureId.FastStatEvaluation, mStatOffsetFromGear, GuardMode.StepAsideOnConflict, subHarmony: hGear);
        }

        RefreshForeignFlags();
        CompatManager.OnAuditCompleted += () =>
        {
            RefreshForeignFlags();
            CompTypeFlags.Clear();
            Volatile.Write(ref gearDefByIndex, Array.Empty<GearDefInfo?>());
            Interlocked.Increment(ref planEpoch);
        };
        GameLifecycleHooks.OnSessionReset += () =>
        {
            CompTypeFlags.Clear();
            Volatile.Write(ref gearDefByIndex, Array.Empty<GearDefInfo?>());
            Interlocked.Increment(ref planEpoch);
        };
    }

    private static void RefreshForeignFlags()
    {
        foreignStatOffsetFromGear = ReflectionUtil.HasForeignPatch(mStatOffsetFromGear);
        foreignCompOffset = ReflectionUtil.HasForeignPatch(mThingCompOffset);
        foreignCompFactor = ReflectionUtil.HasForeignPatch(mThingCompFactor);
    }

    private static byte GetCompFlags(Type t)
    {
        return CompTypeFlags.GetOrAdd(t, static type =>
        {
            byte f = 0;
            MethodInfo? mOff = AccessTools.Method(type, nameof(ThingComp.GetStatOffset), new[] { typeof(StatDef) });
            if (mOff != null && (mOff.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(mOff)))
            {
                f |= CompOffsetBit;
            }
            MethodInfo? mFac = AccessTools.Method(type, nameof(ThingComp.GetStatFactor), new[] { typeof(StatDef) });
            if (mFac != null && (mFac.DeclaringType != typeof(ThingComp) || ReflectionUtil.HasForeignPatch(mFac)))
            {
                f |= CompFactorBit;
            }
            return f;
        });
    }

    private static CompPlan GetCompPlan(ThingWithComps twc, List<ThingComp> allComps)
    {
        CompPlan? plan = null;
        if (CompPlans.TryGetValue(twc, out CompPlan? existing))
        {
            plan = Volatile.Read(ref existing);
            if (plan.Count == allComps.Count)
            {
                return plan;
            }
        }

        List<ThingComp>? off = null;
        List<ThingComp>? fac = null;
        for (int i = 0; i < allComps.Count; i++)
        {
            ThingComp? c = allComps[i];
            if (c == null)
            {
                continue;
            }
            byte flags = GetCompFlags(c.GetType());
            if ((flags & CompOffsetBit) != 0)
            {
                (off ??= new List<ThingComp>(2)).Add(c);
            }
            if ((flags & CompFactorBit) != 0)
            {
                (fac ??= new List<ThingComp>(2)).Add(c);
            }
        }

        plan = new CompPlan
        {
            Count = allComps.Count,
            OffsetComps = off != null ? off.ToArray() : Array.Empty<ThingComp>(),
            FactorComps = fac != null ? fac.ToArray() : Array.Empty<ThingComp>()
        };
        CompPlans.AddOrUpdate(twc, plan);
        return plan;
    }

    private static IdeoPlan GetIdeoPlan(Ideo ideo)
    {
        int cacheId = ideo.currentCacheId;
        List<Precept> precepts = ideo.PreceptsListForReading;
        int ver = preceptVersionRef != null ? preceptVersionRef(precepts) : precepts.Count;
        int ep = Volatile.Read(ref planEpoch);

        IdeoPlan plan = IdeoPlans.GetOrCreateValue(ideo);
        if (plan.CacheId == cacheId && ReferenceEquals(plan.PreceptsList, precepts) && plan.PreceptsVer == ver && plan.Epoch == ep)
        {
            return plan;
        }

        List<PreceptDef>? off = null;
        List<PreceptDef>? fac = null;
        for (int i = 0; i < precepts.Count; i++)
        {
            PreceptDef? def = precepts[i]?.def;
            if (def == null)
            {
                continue;
            }
            bool hasCond = def.conditionalStatAffecters != null && def.conditionalStatAffecters.Count > 0;
            if (hasCond || (def.statOffsets != null && def.statOffsets.Count > 0))
            {
                (off ??= new List<PreceptDef>(4)).Add(def);
            }
            if (hasCond || (def.statFactors != null && def.statFactors.Count > 0))
            {
                (fac ??= new List<PreceptDef>(4)).Add(def);
            }
        }

        var built = new IdeoPlan
        {
            CacheId = cacheId,
            PreceptsList = precepts,
            PreceptsVer = ver,
            Epoch = ep,
            OffsetPrecepts = off != null ? off.ToArray() : Array.Empty<PreceptDef>(),
            FactorPrecepts = fac != null ? fac.ToArray() : Array.Empty<PreceptDef>()
        };
        IdeoPlans.AddOrUpdate(ideo, built);
        return built;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static GearDefInfo GetGearDefInfo(ThingDef def)
    {
        ushort idx = def.index;
        GearDefInfo?[] arr = Volatile.Read(ref gearDefByIndex);
        if (idx < arr.Length)
        {
            GearDefInfo? cached = Volatile.Read(ref arr[idx]);
            if (cached != null)
            {
                return cached;
            }
        }
        return BuildAndCacheGearDefInfo(def, idx);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GearDefInfo BuildAndCacheGearDefInfo(ThingDef def, ushort idx)
    {
        lock (GearDefLock)
        {
            GearDefInfo?[] arr = gearDefByIndex;
            if (idx >= arr.Length)
            {
                int newLen = Math.Max(DefDatabase<ThingDef>.DefCount + 64, idx + 64);
                var next = new GearDefInfo?[newLen];
                if (arr.Length > 0)
                {
                    Array.Copy(arr, next, arr.Length);
                }
                Volatile.Write(ref gearDefByIndex, next);
                arr = next;
            }

            GearDefInfo? existing = arr[idx];
            if (existing != null)
            {
                return existing;
            }

            Dictionary<StatDef, float>? map = null;
            List<StatModifier>? eqOff = def.equippedStatOffsets;
            if (eqOff != null && eqOff.Count > 0)
            {
                map = new Dictionary<StatDef, float>(eqOff.Count);
                for (int i = 0; i < eqOff.Count; i++)
                {
                    StatModifier? sm = eqOff[i];
                    if (sm?.stat != null)
                    {
                        map[sm.stat] = map.TryGetValue(sm.stat, out float prev) ? prev + sm.value : sm.value;
                    }
                }
            }

            bool defHasBladelink = false;
            int defCompCount = 0;
            List<CompProperties>? comps = def.comps;
            if (comps != null)
            {
                defCompCount = comps.Count;
                for (int i = 0; i < comps.Count; i++)
                {
                    Type? cc = comps[i]?.compClass;
                    if (cc != null && (cc == typeof(CompBladelinkWeapon) || typeof(CompBladelinkWeapon).IsAssignableFrom(cc)))
                    {
                        defHasBladelink = true;
                        break;
                    }
                }
            }

            var built = new GearDefInfo
            {
                HasEquippedOffsets = map != null && map.Count > 0,
                OffsetsByStat = map,
                DefHasBladelinkComp = defHasBladelink,
                DefCompCount = defCompCount
            };
            Volatile.Write(ref arr[idx], built);
            return built;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CompBladelinkWeapon? GetCachedBladelink(ThingWithComps twc, GearDefInfo defInfo)
    {
        List<ThingComp>? comps = twc.AllComps;
        int count = comps?.Count ?? 0;
        if (!defInfo.DefHasBladelinkComp && count == defInfo.DefCompCount)
        {
            return null;
        }

        BladelinkHolder holder = BladelinkCache.GetOrCreateValue(twc);
        if (Volatile.Read(ref holder.CompsCount) == count)
        {
            return Volatile.Read(ref holder.Bladelink);
        }

        CompBladelinkWeapon? found = twc.GetComp<CompBladelinkWeapon>();
        Volatile.Write(ref holder.Bladelink, found);
        Volatile.Write(ref holder.CompsCount, count);
        return found;
    }

    private static bool StatOffsetFromGearPrefix(Thing gear, StatDef stat, ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastStatEvaluation))
        {
            return true;
        }

        try
        {
            if (gear == null || stat == null)
            {
                return true;
            }

            GearDefInfo defInfo = GetGearDefInfo(gear.def);
            CompBladelinkWeapon? bladelink = gear is ThingWithComps twc ? GetCachedBladelink(twc, defInfo) : null;

            if (!defInfo.HasEquippedOffsets && bladelink == null)
            {
                CompatManager.RecordSkip(FeatureId.FastStatEvaluation);
                __result = 0f;
                return false;
            }

            float val = 0f;
            if (defInfo.OffsetsByStat != null)
            {
                defInfo.OffsetsByStat.TryGetValue(stat, out val);
            }

            if (bladelink != null)
            {
                List<WeaponTraitDef> traits = bladelink.TraitsListForReading;
                for (int i = 0; i < traits.Count; i++)
                {
                    val += traits[i].equippedStatOffsets.GetStatOffsetFromList(stat);
                }
            }

            if (Math.Abs(val) > float.Epsilon && stat.parts != null && stat.parts.Count > 0)
            {
                StatRequest req = StatRequest.For(gear);
                for (int i = 0; i < stat.parts.Count; i++)
                {
                    stat.parts[i].TransformValue(req, ref val);
                }
            }

            CompatManager.RecordHit(FeatureId.FastStatEvaluation);
            __result = val;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastStatEvaluation, ex);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool GearHasStatEffects(Thing gear)
    {
        List<StatModifier>? eqOff = gear.def.equippedStatOffsets;
        if (eqOff != null && eqOff.Count > 0)
        {
            return true;
        }
        return gear is ThingWithComps twc && twc.GetComp<CompBladelinkWeapon>() != null;
    }

    private static ApparelPlan GetApparelPlan(Pawn_ApparelTracker tracker, List<Apparel> worn)
    {
        int ver = apparelVersionRef != null ? apparelVersionRef(worn) : 0;
        int count = worn.Count;
        int ep = Volatile.Read(ref planEpoch);

        ApparelPlan plan = ApparelPlans.GetOrCreateValue(tracker);
        if (ReferenceEquals(plan.ApparelList, worn) && plan.Version == ver && plan.Count == count && plan.Epoch == ep)
        {
            return plan;
        }

        List<Apparel>? list = null;
        for (int i = 0; i < count; i++)
        {
            Apparel? ap = worn[i];
            if (ap != null && GearHasStatEffects(ap))
            {
                (list ??= new List<Apparel>(4)).Add(ap);
            }
        }

        var built = new ApparelPlan
        {
            ApparelList = worn,
            Version = ver,
            Count = count,
            Epoch = ep,
            StatApparel = list != null ? list.ToArray() : Array.Empty<Apparel>()
        };
        ApparelPlans.AddOrUpdate(tracker, built);
        return built;
    }

    private static bool GetValueUnfinalizedPrefix(
        StatWorker __instance,
        StatRequest req,
        bool applyPostProcess,
        ref float __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastStatEvaluation))
        {
            return true;
        }

        try
        {
            // Only replace base StatWorker; specialized workers (MeleeDPS, MarketValue, etc.) run vanilla.
            if (__instance.GetType() != typeof(StatWorker))
            {
                return true;
            }

            StatDef stat = statFieldRef!(__instance);
            if (stat == null)
            {
                return true;
            }

            if (!stat.supressDisabledError && Prefs.DevMode && __instance.IsDisabledFor(req.Thing))
            {
                Log.ErrorOnce(
                    $"Attempted to calculate value for disabled stat {stat}; this is meant as a consistency check, either set the stat to neverDisabled or ensure this pawn cannot accidentally use this stat (thing={req.Thing.ToStringSafe()})",
                    75193282 + stat.index);
            }

            float num = __instance.GetBaseValueFor(req);
            Pawn? pawn = req.Thing as Pawn;

            if (pawn != null)
            {
                // 1. Skills offset
                if (pawn.skills != null)
                {
                    if (stat.skillNeedOffsets != null)
                    {
                        for (int i = 0; i < stat.skillNeedOffsets.Count; i++)
                        {
                            num += stat.skillNeedOffsets[i].ValueFor(pawn);
                        }
                    }
                }
                else
                {
                    num += stat.noSkillOffset;
                }

                // 2. Capacity offsets
                if (stat.capacityOffsets != null)
                {
                    for (int i = 0; i < stat.capacityOffsets.Count; i++)
                    {
                        PawnCapacityOffset co = stat.capacityOffsets[i];
                        num += co.GetOffset(pawn.health.capacities.GetLevel(co.capacity));
                    }
                }

                // 3. Traits offset
                List<Trait>? allTraits = pawn.story?.traits?.allTraits;
                if (allTraits != null)
                {
                    for (int i = 0; i < allTraits.Count; i++)
                    {
                        Trait tr = allTraits[i];
                        if (!tr.Suppressed)
                        {
                            num += tr.OffsetOfStat(stat);
                        }
                    }
                }

                // 4. Hediffs offset (pre-filtered to stat-affecting hediffs!)
                List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
                HediffSetSnapshot hSnap = HediffSetSnapshotCache.Get(pawn.health.hediffSet, hediffs, hediffs.Count);
                Hediff[] statHediffs = hSnap.StatHediffs;
                for (int i = 0; i < statHediffs.Length; i++)
                {
                    Hediff h = statHediffs[i];
                    HediffStage? st = h.CurStage;
                    if (st != null)
                    {
                        num += HediffStatsUtility.GetStatOffsetForSeverity(stat, st, pawn, h.Severity);
                    }
                }

                // 5. Ideo offsets + single hoisted GetRole lookup
                Ideo? ideo = pawn.Ideo;
                IdeoPlan? ideoPlan = null;
                Precept_Role? role = null;
                if (ideo != null)
                {
                    ideoPlan = GetIdeoPlan(ideo);
                    PreceptDef[] offPrecepts = ideoPlan.OffsetPrecepts;
                    for (int i = 0; i < offPrecepts.Length; i++)
                    {
                        PreceptDef pdef = offPrecepts[i];
                        if (pdef.statOffsets != null)
                        {
                            num += pdef.statOffsets.GetStatOffsetFromList(stat);
                        }
                        if (pdef.conditionalStatAffecters != null)
                        {
                            for (int j = 0; j < pdef.conditionalStatAffecters.Count; j++)
                            {
                                ConditionalStatAffecter csa = pdef.conditionalStatAffecters[j];
                                if (csa.statOffsets != null && csa.Applies(req))
                                {
                                    num += csa.statOffsets.GetStatOffsetFromList(stat);
                                }
                            }
                        }
                    }

                    role = ideo.GetRole(pawn);
                    List<RoleEffect>? roleEffects = role?.def.roleEffects;
                    if (roleEffects != null)
                    {
                        for (int i = 0; i < roleEffects.Count; i++)
                        {
                            if (roleEffects[i] is RoleEffect_PawnStatOffset ro && ro.statDef == stat)
                            {
                                num += ro.modifier;
                            }
                        }
                    }
                }

                // 6. Biotech genes offset (pre-filtered)
                GenePlan? genePlan = null;
                if (ModsConfig.BiotechActive && pawn.genes != null)
                {
                    genePlan = GenePlanCache.Get(pawn.genes);
                    Gene[] offGenes = genePlan.StatOffsetGenes;
                    for (int i = 0; i < offGenes.Length; i++)
                    {
                        Gene g = offGenes[i];
                        if (!g.Active)
                        {
                            continue;
                        }
                        num += g.def.statOffsets.GetStatOffsetFromList(stat);
                        if (g.def.conditionalStatAffecters != null)
                        {
                            for (int j = 0; j < g.def.conditionalStatAffecters.Count; j++)
                            {
                                ConditionalStatAffecter csa = g.def.conditionalStatAffecters[j];
                                if (csa.Applies(req))
                                {
                                    num += csa.statOffsets.GetStatOffsetFromList(stat);
                                }
                            }
                        }
                    }
                }

                // 7. LifeStage offset
                num += pawn.ageTracker.CurLifeStage.statOffsets.GetStatOffsetFromList(stat);

                // 8. Worn apparel & equipped primary offsets
                if (pawn.apparel != null)
                {
                    List<Apparel> worn = pawn.apparel.WornApparel;
                    if (worn.Count > 0)
                    {
                        if (foreignStatOffsetFromGear)
                        {
                            for (int i = 0; i < worn.Count; i++)
                            {
                                num += StatWorker.StatOffsetFromGear(worn[i], stat);
                            }
                        }
                        else
                        {
                            Apparel[] statGear = GetApparelPlan(pawn.apparel, worn).StatApparel;
                            for (int i = 0; i < statGear.Length; i++)
                            {
                                num += StatWorker.StatOffsetFromGear(statGear[i], stat);
                            }
                        }
                    }
                }

                ThingWithComps? primary = pawn.equipment?.Primary;
                if (primary != null && (foreignStatOffsetFromGear || GearHasStatEffects(primary)))
                {
                    num += StatWorker.StatOffsetFromGear(primary, stat);
                }

                // 9. Traits factor
                if (allTraits != null)
                {
                    for (int i = 0; i < allTraits.Count; i++)
                    {
                        Trait tr = allTraits[i];
                        if (!tr.Suppressed)
                        {
                            num *= tr.MultiplierOfStat(stat);
                        }
                    }
                }

                // 10. Hediffs factor (reusing StatHediffs!)
                for (int i = 0; i < statHediffs.Length; i++)
                {
                    Hediff h = statHediffs[i];
                    HediffStage? st = h.CurStage;
                    if (st != null)
                    {
                        num *= HediffStatsUtility.GetStatFactorForSeverity(stat, st, pawn, h.Severity);
                    }
                }

                // 11. Ideo factor (reusing ideoPlan & hoisted role!)
                if (ideo != null && ideoPlan != null)
                {
                    PreceptDef[] facPrecepts = ideoPlan.FactorPrecepts;
                    for (int i = 0; i < facPrecepts.Length; i++)
                    {
                        PreceptDef pdef = facPrecepts[i];
                        if (pdef.statFactors != null)
                        {
                            num *= pdef.statFactors.GetStatFactorFromList(stat);
                        }
                        if (pdef.conditionalStatAffecters != null)
                        {
                            for (int j = 0; j < pdef.conditionalStatAffecters.Count; j++)
                            {
                                ConditionalStatAffecter csa = pdef.conditionalStatAffecters[j];
                                if (csa.statFactors != null && csa.Applies(req))
                                {
                                    num *= csa.statFactors.GetStatFactorFromList(stat);
                                }
                            }
                        }
                    }

                    List<RoleEffect>? roleEffects = role?.def.roleEffects;
                    if (roleEffects != null)
                    {
                        for (int i = 0; i < roleEffects.Count; i++)
                        {
                            if (roleEffects[i] is RoleEffect_PawnStatFactor rf && rf.statDef == stat)
                            {
                                num *= rf.modifier;
                            }
                        }
                    }
                }

                // 12. Biotech genes factor (reusing genePlan!)
                if (genePlan != null)
                {
                    Gene[] facGenes = genePlan.StatFactorGenes;
                    for (int i = 0; i < facGenes.Length; i++)
                    {
                        Gene g = facGenes[i];
                        if (!g.Active)
                        {
                            continue;
                        }
                        num *= g.def.statFactors.GetStatFactorFromList(stat);
                        if (g.def.conditionalStatAffecters != null)
                        {
                            for (int j = 0; j < g.def.conditionalStatAffecters.Count; j++)
                            {
                                ConditionalStatAffecter csa = g.def.conditionalStatAffecters[j];
                                if (csa.Applies(req))
                                {
                                    num *= csa.statFactors.GetStatFactorFromList(stat);
                                }
                            }
                        }
                    }
                }

                // 13. LifeStage factor
                num *= pawn.ageTracker.CurLifeStage.statFactors.GetStatFactorFromList(stat);
            }

            // Stuff factors & offsets
            ThingDef? stuffDef = req.StuffDef;
            if (stuffDef != null)
            {
                if (num > 0f || stat.applyFactorsIfNegative)
                {
                    num *= stuffDef.stuffProps.statFactors.GetStatFactorFromList(stat);
                    if (req.Thing.TryGetQuality(out QualityCategory qc))
                    {
                        num *= stuffDef.stuffProps.statFactorsQuality.GetStatFactorFromList(stat, qc);
                    }
                }
                num += stuffDef.stuffProps.statOffsets.GetStatOffsetFromList(stat);
                if (req.Thing.TryGetQuality(out QualityCategory qc2))
                {
                    num += stuffDef.stuffProps.statOffsetsQuality.GetStatOffsetFromList(stat, qc2);
                }
            }

            // Ability stats
            if (req.ForAbility)
            {
                if (stat.statFactors != null)
                {
                    for (int i = 0; i < stat.statFactors.Count; i++)
                    {
                        num *= req.AbilityDef.statBases.GetStatValueFromList(stat.statFactors[i], 1f);
                    }
                }
                Pawn? pawn2 = req.Pawn;
                if (pawn2?.Ideo != null)
                {
                    List<Precept> precepts = pawn2.Ideo.PreceptsListForReading;
                    for (int i = 0; i < precepts.Count; i++)
                    {
                        PreceptDef pdef = precepts[i].def;
                        if (pdef.statFactors != null)
                        {
                            num *= pdef.statFactors.GetStatFactorFromList(stat);
                        }
                        if (pdef.abilityStatFactors != null)
                        {
                            for (int j = 0; j < pdef.abilityStatFactors.Count; j++)
                            {
                                AbilityStatModifiers asm = pdef.abilityStatFactors[j];
                                if (asm.ability == req.AbilityDef)
                                {
                                    num *= asm.modifiers.GetStatFactorFromList(stat);
                                }
                            }
                        }
                    }
                }
            }

            // ThingWithComps, statFactors, post-pawn skills/capacities/inspiration
            if (req.HasThing)
            {
                if (req.Thing is ThingWithComps { AllComps: var allComps } twc && allComps != null && allComps.Count > 0)
                {
                    if (foreignCompOffset)
                    {
                        for (int i = 0; i < allComps.Count; i++)
                        {
                            num += allComps[i].GetStatOffset(stat);
                        }
                    }
                    else
                    {
                        ThingComp[] offComps = GetCompPlan(twc, allComps).OffsetComps;
                        for (int i = 0; i < offComps.Length; i++)
                        {
                            num += offComps[i].GetStatOffset(stat);
                        }
                    }

                    if (foreignCompFactor)
                    {
                        for (int i = 0; i < allComps.Count; i++)
                        {
                            num *= allComps[i].GetStatFactor(stat);
                        }
                    }
                    else
                    {
                        ThingComp[] facComps = GetCompPlan(twc, allComps).FactorComps;
                        for (int i = 0; i < facComps.Length; i++)
                        {
                            num *= facComps[i].GetStatFactor(stat);
                        }
                    }
                }

                if (stat.statFactors != null)
                {
                    for (int i = 0; i < stat.statFactors.Count; i++)
                    {
                        num *= req.Thing.GetStatValue(stat.statFactors[i]);
                    }
                }

                if (pawn != null)
                {
                    if (pawn.skills != null)
                    {
                        if (stat.skillNeedFactors != null)
                        {
                            for (int i = 0; i < stat.skillNeedFactors.Count; i++)
                            {
                                num *= stat.skillNeedFactors[i].ValueFor(pawn);
                            }
                        }
                    }
                    else
                    {
                        num *= stat.noSkillFactor;
                    }

                    if (stat.capacityFactors != null)
                    {
                        for (int i = 0; i < stat.capacityFactors.Count; i++)
                        {
                            PawnCapacityFactor cf = stat.capacityFactors[i];
                            float factor = cf.GetFactor(pawn.health.capacities.GetLevel(cf.capacity));
                            num = Mathf.Lerp(num, num * factor, cf.weight);
                        }
                    }

                    if (pawn.Inspired)
                    {
                        num += pawn.InspirationDef.statOffsets.GetStatOffsetFromList(stat);
                        num *= pawn.InspirationDef.statFactors.GetStatFactorFromList(stat);
                    }
                }
            }

            CompatManager.RecordHit(FeatureId.FastStatEvaluation);
            __result = num;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastStatEvaluation, ex);
            return true;
        }
    }
}
