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

internal static class RoomLevelRegionDangerCacheOpt
{
    private const int RoomSlots = 16;
    private const int RoomSlotMask = RoomSlots - 1;

    private sealed class RoomSlot
    {
        public int Seq;
        public int PawnId;
        public int Tick;
        public int SafeVer;
        public int TempBits;
        public bool VacHot;
        public Danger Danger;
    }

    private sealed class RoomDangerCache
    {
        public readonly RoomSlot[] Slots = new RoomSlot[RoomSlots];

        public RoomDangerCache()
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                Slots[i] = new RoomSlot();
            }
        }
    }

    private sealed class PawnSafeRangeSlot
    {
        public int Seq;
        public int Ver;
        public int Tick = -1;
        public int HediffVer = -1;
        public int ApparelVer = -1;
        public float Min;
        public float Max;
    }

    private static ConditionalWeakTable<Room, RoomDangerCache> RoomCaches = new();
    private static ConditionalWeakTable<Pawn, PawnSafeRangeSlot> PawnSafeRanges = new();
    private static AccessTools.FieldRef<List<Hediff>, int>? hediffVerRef;
    private static AccessTools.FieldRef<List<Apparel>, int>? apparelVerRef;
    private static int sessionGen = 1;

    [ThreadStatic]
    private static Room? tlRoom;

    [ThreadStatic]
    private static int tlPawnId;

    [ThreadStatic]
    private static int tlTick;

    [ThreadStatic]
    private static int tlTempBits;

    [ThreadStatic]
    private static bool tlVacHot;

    [ThreadStatic]
    private static int tlSafeVer;

    [ThreadStatic]
    private static Danger tlDanger;

    [ThreadStatic]
    private static int tlSessionGen;

    public static void Install(Harmony harmony)
    {
        hediffVerRef = ReflectionUtil.TryListVersionRef<Hediff>();
        apparelVerRef = ReflectionUtil.TryListVersionRef<Apparel>();

        MethodInfo dangerFor = AccessTools.DeclaredMethod(typeof(Region), nameof(Region.DangerFor), new[] { typeof(Pawn) })
            ?? throw new InvalidOperationException("Region.DangerFor not found.");

        harmony.Patch(
            dangerFor,
            prefix: new HarmonyMethod(typeof(RoomLevelRegionDangerCacheOpt), nameof(DangerForPrefix)) { priority = Priority.Normal });

        GameLifecycleHooks.OnSessionReset += () =>
        {
            RoomCaches = new ConditionalWeakTable<Room, RoomDangerCache>();
            PawnSafeRanges = new ConditionalWeakTable<Pawn, PawnSafeRangeSlot>();
            Interlocked.Increment(ref sessionGen);
        };

        CompatManager.RegisterGuard(FeatureId.RoomLevelRegionDangerCache, dangerFor, GuardMode.StepAsideOnConflict);
    }

    private static FloatRange GetPawnSafeRangeFast(Pawn p, int now, out int safeVer)
    {
        List<Hediff>? hediffs = p.health?.hediffSet?.hediffs;
        List<Apparel>? apparel = p.apparel?.WornApparel;
        int hv = hediffs != null && hediffVerRef != null ? hediffVerRef(hediffs) : 0;
        int av = apparel != null && apparelVerRef != null ? apparelVerRef(apparel) : 0;

        PawnSafeRangeSlot slot = PawnSafeRanges.GetOrCreateValue(p);
        int s1 = Volatile.Read(ref slot.Seq);
        if ((s1 & 1) == 0 && s1 != 0)
        {
            int cTick = slot.Tick;
            int cVer = slot.Ver;
            int cHv = slot.HediffVer;
            int cAv = slot.ApparelVer;
            float cMin = slot.Min;
            float cMax = slot.Max;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == s1
                && (uint)(now - cTick) < 60u
                && cHv == hv
                && cAv == av)
            {
                safeVer = cVer;
                return new FloatRange(cMin, cMax);
            }
        }

        FloatRange range = p.SafeTemperatureRange();
        int newVer = hv ^ (av * 397) ^ (now >> 6);
        int s0 = Volatile.Read(ref slot.Seq);
        if ((s0 & 1) == 0 && Interlocked.CompareExchange(ref slot.Seq, s0 + 1, s0) == s0)
        {
            slot.Tick = now;
            slot.Ver = newVer;
            slot.HediffVer = hv;
            slot.ApparelVer = av;
            slot.Min = range.min;
            slot.Max = range.max;
            Thread.MemoryBarrier();
            Volatile.Write(ref slot.Seq, s0 + 2);
        }
        safeVer = newVer;

        return range;
    }

    private static bool DangerForPrefix(Region __instance, Pawn p, ref Danger __result)
    {
        if (!CompatManager.IsActive(FeatureId.RoomLevelRegionDangerCache))
        {
            return true;
        }

        try
        {
            if (p == null || Current.ProgramState != ProgramState.Playing)
            {
                return true;
            }

            Room? room = __instance.Room;
            if (room == null)
            {
                return true;
            }

            int now = GenTicks.TicksGame;
            float temp = room.Temperature;
            int tempBits = BitConverter.SingleToInt32Bits(temp);
            bool vacHot = room.Vacuum > 0.5f;
            int pawnId = p.thingIDNumber;
            int curSess = Volatile.Read(ref sessionGen);

            FloatRange safe = GetPawnSafeRangeFast(p, now, out int safeVer);

            if (tlSessionGen == curSess
                && tlPawnId == pawnId
                && (uint)(now - tlTick) < 60u
                && tlSafeVer == safeVer
                && tlTempBits == tempBits
                && tlVacHot == vacHot
                && ReferenceEquals(tlRoom, room))
            {
                CompatManager.RecordHit(FeatureId.RoomLevelRegionDangerCache);
                __result = tlDanger;
                return false;
            }

            RoomDangerCache rc = RoomCaches.GetOrCreateValue(room);
            RoomSlot slot = rc.Slots[pawnId & RoomSlotMask];

            int s1 = Volatile.Read(ref slot.Seq);
            if ((s1 & 1) == 0 && s1 != 0)
            {
                int cPawn = slot.PawnId;
                int cTick = slot.Tick;
                int cSafeVer = slot.SafeVer;
                int cTemp = slot.TempBits;
                bool cVac = slot.VacHot;
                Danger cDanger = slot.Danger;
                Thread.MemoryBarrier();
                if (Volatile.Read(ref slot.Seq) == s1
                    && cPawn == pawnId
                    && (uint)(now - cTick) < 60u
                    && cSafeVer == safeVer
                    && cTemp == tempBits
                    && cVac == vacHot)
                {
                    tlSessionGen = curSess;
                    tlRoom = room;
                    tlPawnId = pawnId;
                    tlTick = now;
                    tlSafeVer = safeVer;
                    tlTempBits = tempBits;
                    tlVacHot = vacHot;
                    tlDanger = cDanger;
                    CompatManager.RecordHit(FeatureId.RoomLevelRegionDangerCache);
                    __result = cDanger;
                    return false;
                }
            }

            Danger danger = safe.Includes(temp)
                ? Danger.None
                : (safe.ExpandedBy(80f).Includes(temp) ? Danger.Some : Danger.Deadly);
            if (vacHot && p.ConcernedByVacuum)
            {
                danger = Danger.Deadly;
            }

            int s0 = Volatile.Read(ref slot.Seq);
            if ((s0 & 1) == 0 && Interlocked.CompareExchange(ref slot.Seq, s0 + 1, s0) == s0)
            {
                slot.PawnId = pawnId;
                slot.Tick = now;
                slot.SafeVer = safeVer;
                slot.TempBits = tempBits;
                slot.VacHot = vacHot;
                slot.Danger = danger;
                Thread.MemoryBarrier();
                Volatile.Write(ref slot.Seq, s0 + 2);
            }

            tlSessionGen = curSess;
            tlRoom = room;
            tlPawnId = pawnId;
            tlTick = now;
            tlSafeVer = safeVer;
            tlTempBits = tempBits;
            tlVacHot = vacHot;
            tlDanger = danger;

            CompatManager.RecordSkip(FeatureId.RoomLevelRegionDangerCache);
            __result = danger;
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RoomLevelRegionDangerCache, ex);
            return true;
        }
    }
}
