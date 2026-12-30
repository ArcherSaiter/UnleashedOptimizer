using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;
using Verse.AI.Group;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

/// <summary>
/// Eliminates two high-frequency per-pawn and per-workgiver hot loops in independent, WPP-coexisting sub-patches:
/// 1. (.tempstats) Lock-free CAS-seqlock cache on GenTemperature.ComfortableTemperatureRange(Pawn) &amp;
///    SafeTemperatureRange(Pawn), eliminating ~8 stat evaluations per pawn every 60 ticks from
///    HediffGiver_Heat / HediffGiver_Hypothermia and danger/apparel lookups.
/// 2. (.forbid) Fast-path ForbidUtility.IsForbidden(Thing, Pawn) with same-tick per-map active-ritual
///    detection, eliminating the per-call foreach(Lord) scan across every haul/bill/food/workgiver check.
/// </summary>
internal static class FastPawnIntervalHotspotsOpt
{
    private const int TempSlots = 4096;
    private const int TempMask = TempSlots - 1;

    private struct TempRangeSlot
    {
        public int Seq;
        public int PawnId;
        public int Tick;
        public int SessionGen;
        public int HediffVer;
        public int ApparelVer;
        public int XenoVer;
        public int EndoVer;
        public int IdeoId;
        public int TraitCount;
        public float Min;
        public float Max;
    }

    private sealed class MapRitualSnap
    {
        public int Tick = -1;
        public int LordsCount = -1;
        public int LordsVer = -1;
        public bool HasRitualLord;
    }

    private static readonly TempRangeSlot[] TempTable = new TempRangeSlot[TempSlots];
    private static readonly ConditionalWeakTable<Map, MapRitualSnap> RitualSnaps = new();

    private static AccessTools.FieldRef<List<Hediff>, int>? hediffVerRef;
    private static AccessTools.FieldRef<List<Apparel>, int>? apparelVerRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? xenoRef;
    private static AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>>? endoRef;
    private static AccessTools.FieldRef<List<Gene>, int>? geneVerRef;
    private static AccessTools.FieldRef<List<Lord>, int>? lordListVerRef;

    private static int sessionGen = 1;

    [ThreadStatic]
    private static bool tlComputingTemp;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastPawnIntervalHotspots).SubId;

        hediffVerRef = ReflectionUtil.TryListVersionRef<Hediff>();
        apparelVerRef = ReflectionUtil.TryListVersionRef<Apparel>();
        xenoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("xenogenes");
        endoRef = ReflectionUtil.TryFieldRef<Pawn_GeneTracker, List<Gene>>("endogenes");
        geneVerRef = ReflectionUtil.TryListVersionRef<Gene>();
        lordListVerRef = ReflectionUtil.TryListVersionRef<Lord>();

        // Sub-patch A: GenTemperature.ComfortableTemperatureRange(Pawn) & SafeTemperatureRange(Pawn)
        MethodInfo? mComfy = AccessTools.DeclaredMethod(typeof(GenTemperature), nameof(GenTemperature.ComfortableTemperatureRange), new[] { typeof(Pawn) });
        MethodInfo? mSafe = AccessTools.DeclaredMethod(typeof(GenTemperature), nameof(GenTemperature.SafeTemperatureRange), new[] { typeof(Pawn) });
        if (mComfy != null || mSafe != null)
        {
            var hTemp = new Harmony(baseId + ".tempstats");
            if (mComfy != null)
            {
                hTemp.Patch(
                    mComfy,
                    prefix: new HarmonyMethod(typeof(FastPawnIntervalHotspotsOpt), nameof(ComfyTempRangePrefix)) { priority = Priority.Low });
                CompatManager.RegisterGuard(
                    FeatureId.FastPawnIntervalHotspots,
                    mComfy,
                    GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hTemp);
            }
            if (mSafe != null)
            {
                hTemp.Patch(
                    mSafe,
                    prefix: new HarmonyMethod(typeof(FastPawnIntervalHotspotsOpt), nameof(SafeTempRangePrefix)) { priority = Priority.Low });
                CompatManager.RegisterGuard(
                    FeatureId.FastPawnIntervalHotspots,
                    mSafe,
                    GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hTemp);
            }
        }

        // Sub-patch B: ForbidUtility.IsForbidden(Thing, Pawn)
        MethodInfo? mIsForbidden = AccessTools.DeclaredMethod(
            typeof(ForbidUtility),
            nameof(ForbidUtility.IsForbidden),
            new[] { typeof(Thing), typeof(Pawn) });
        if (mIsForbidden != null)
        {
            var hForbid = new Harmony(baseId + ".forbid");
            hForbid.Patch(
                mIsForbidden,
                prefix: new HarmonyMethod(typeof(FastPawnIntervalHotspotsOpt), nameof(IsForbiddenPrefix)) { priority = Priority.Low });
            CompatManager.RegisterGuard(
                FeatureId.FastPawnIntervalHotspots,
                mIsForbidden,
                GuardMode.StepAsideOnTranspilerOrLowerPrefix,
                allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                subHarmony: hForbid);
        }

        GameLifecycleHooks.OnSessionReset += () =>
        {
            Interlocked.Increment(ref sessionGen);
            RitualSnaps.Clear();
        };
    }

    // --- Sub-patch A: ComfortableTemperatureRange & SafeTemperatureRange ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetOrComputeComfyRange(Pawn p, out FloatRange range)
    {
        if (tlComputingTemp || Current.ProgramState != ProgramState.Playing || Scribe.mode != LoadSaveMode.Inactive)
        {
            range = default;
            return false;
        }

        int now = GenTicks.TicksGame;
        int sess = Volatile.Read(ref sessionGen);
        int pawnId = p.thingIDNumber;

        List<Hediff>? hediffs = p.health?.hediffSet?.hediffs;
        List<Apparel>? apparel = p.apparel?.WornApparel;
        int hv = hediffs != null && hediffVerRef != null ? hediffVerRef(hediffs) : 0;
        int av = apparel != null && apparelVerRef != null ? apparelVerRef(apparel) : 0;

        int xv = 0;
        int ev = 0;
        if (ModsConfig.BiotechActive && p.genes is { } genes && xenoRef != null && endoRef != null && geneVerRef != null)
        {
            List<Gene>? x = xenoRef(genes);
            List<Gene>? e = endoRef(genes);
            if (x != null) xv = geneVerRef(x);
            if (e != null) ev = geneVerRef(e);
        }

        int ideoId = ModsConfig.IdeologyActive && p.Ideo is { } ideo ? ideo.currentCacheId : 0;
        int traitCount = p.story?.traits?.allTraits?.Count ?? 0;

        ref TempRangeSlot slot = ref TempTable[pawnId & TempMask];
        int s1 = Volatile.Read(ref slot.Seq);
        if ((s1 & 1) == 0 && s1 != 0)
        {
            int cId = slot.PawnId;
            int cTick = slot.Tick;
            int cSess = slot.SessionGen;
            int cHv = slot.HediffVer;
            int cAv = slot.ApparelVer;
            int cXv = slot.XenoVer;
            int cEv = slot.EndoVer;
            int cIdeo = slot.IdeoId;
            int cTraits = slot.TraitCount;
            float cMin = slot.Min;
            float cMax = slot.Max;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == s1
                && cId == pawnId
                && cSess == sess
                && cHv == hv
                && cAv == av
                && cXv == xv
                && cEv == ev
                && cIdeo == ideoId
                && cTraits == traitCount
                && (uint)(now - cTick) < 30u)
            {
                range = new FloatRange(cMin, cMax);
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalHotspots);
                return true;
            }
        }

        tlComputingTemp = true;
        try
        {
            float min = p.GetStatValue(StatDefOf.ComfyTemperatureMin, applyPostProcess: true, 1);
            float max = p.GetStatValue(StatDefOf.ComfyTemperatureMax, applyPostProcess: true, 1);
            range = new FloatRange(min, max);

            int s0 = Volatile.Read(ref slot.Seq);
            if ((s0 & 1) == 0 && Interlocked.CompareExchange(ref slot.Seq, s0 + 1, s0) == s0)
            {
                slot.PawnId = pawnId;
                slot.Tick = now;
                slot.SessionGen = sess;
                slot.HediffVer = hv;
                slot.ApparelVer = av;
                slot.XenoVer = xv;
                slot.EndoVer = ev;
                slot.IdeoId = ideoId;
                slot.TraitCount = traitCount;
                slot.Min = min;
                slot.Max = max;
                Thread.MemoryBarrier();
                Volatile.Write(ref slot.Seq, s0 + 2);
            }

            CompatManager.RecordHit(FeatureId.FastPawnIntervalHotspots);
            return true;
        }
        finally
        {
            tlComputingTemp = false;
        }
    }

    private static bool ComfyTempRangePrefix(Pawn? p, ref FloatRange __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalHotspots) || p == null)
        {
            return true;
        }

        try
        {
            if (TryGetOrComputeComfyRange(p, out FloatRange range))
            {
                __result = range;
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnIntervalHotspots, ex);
            return true;
        }
    }

    private static bool SafeTempRangePrefix(Pawn? p, ref FloatRange __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalHotspots) || p == null)
        {
            return true;
        }

        try
        {
            if (TryGetOrComputeComfyRange(p, out FloatRange range))
            {
                __result = new FloatRange(range.min - 10f, range.max + 10f);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnIntervalHotspots, ex);
            return true;
        }
    }

    // --- Sub-patch B: ForbidUtility.IsForbidden(Thing, Pawn) ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MapHasActiveRitualLord(Map map, List<Lord> lords, int now)
    {
        int count = lords.Count;
        int ver = lordListVerRef != null ? lordListVerRef(lords) : count;

        MapRitualSnap snap = RitualSnaps.GetOrCreateValue(map);
        if (Volatile.Read(ref snap.Tick) == now
            && snap.LordsCount == count
            && snap.LordsVer == ver)
        {
            return snap.HasRitualLord;
        }

        bool found = false;
        for (int i = 0; i < count; i++)
        {
            LordToil? toil = lords[i]?.CurLordToil;
            if (toil is LordToil_Ritual || toil is LordToil_PsychicRitual)
            {
                found = true;
                break;
            }
        }

        snap.HasRitualLord = found;
        snap.LordsCount = count;
        snap.LordsVer = ver;
        Volatile.Write(ref snap.Tick, now);
        return found;
    }

    private static bool IsForbiddenPrefix(Thing? t, Pawn? pawn, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastPawnIntervalHotspots) || t == null || pawn == null)
        {
            return true;
        }

        try
        {
            if (!ForbidUtility.CaresAboutForbidden(pawn, cellTarget: false))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalHotspots);
                __result = false;
                return false;
            }

            if ((t.Spawned || t.SpawnedParentOrMe != pawn) && t.PositionHeld.IsForbidden(pawn))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalHotspots);
                __result = true;
                return false;
            }

            Faction? pFac = pawn.Faction;
            if (pFac != null && t.IsForbidden(pFac))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalHotspots);
                __result = true;
                return false;
            }

            Faction? hFac = pawn.HostFaction;
            if (hFac != null && hFac != pFac && t.IsForbidden(hFac))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalHotspots);
                __result = true;
                return false;
            }

            Map? map = pawn.MapHeld;
            List<Lord>? lords = map?.lordManager?.lords;
            if (map == null || lords == null || lords.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalHotspots);
                __result = false;
                return false;
            }

            Lord? lord = pawn.GetLord();
            if (lord != null && lord.extraForbiddenThings.Count > 0 && lord.extraForbiddenThings.Contains(t))
            {
                CompatManager.RecordHit(FeatureId.FastPawnIntervalHotspots);
                __result = true;
                return false;
            }

            if (!MapHasActiveRitualLord(map, lords, GenTicks.TicksGame))
            {
                CompatManager.RecordSkip(FeatureId.FastPawnIntervalHotspots);
                __result = false;
                return false;
            }

            int count = lords.Count;
            for (int i = 0; i < count; i++)
            {
                Lord lord2 = lords[i];
                if (lord2 == lord)
                {
                    continue;
                }

                LordToil? toil = lord2.CurLordToil;
                if (toil is LordToil_Ritual ritual && ritual.ReservedThings.Contains(t))
                {
                    CompatManager.RecordHit(FeatureId.FastPawnIntervalHotspots);
                    __result = true;
                    return false;
                }

                if (toil is LordToil_PsychicRitual psychic
                    && psychic.RitualData?.psychicRitual?.def is PsychicRitualDef_InvocationCircle { TargetRole: not null } invDef
                    && psychic.RitualData.psychicRitual.assignments.FirstAssignedPawn(invDef.TargetRole) == t
                    && !(psychic.RitualData.CurPsychicRitualToil is PsychicRitualToil_TargetCleanup))
                {
                    CompatManager.RecordHit(FeatureId.FastPawnIntervalHotspots);
                    __result = true;
                    return false;
                }
            }

            CompatManager.RecordHit(FeatureId.FastPawnIntervalHotspots);
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastPawnIntervalHotspots, ex);
            return true;
        }
    }
}
