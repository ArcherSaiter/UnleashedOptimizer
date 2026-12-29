using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.PawnTicks;

internal static class FastSkillAndRecordTickOpt
{
    private sealed class SkillIndexMap
    {
        public List<SkillRecord>? SourceList;
        public int Version;
        public int Count;
        public SkillRecord?[] ByIndex = Array.Empty<SkillRecord>();
    }

    private sealed class Holder
    {
        public SkillIndexMap? Map;
    }

    private static readonly ConditionalWeakTable<Pawn_SkillTracker, Holder> SkillMaps = new();

    private static AccessTools.FieldRef<Pawn_SkillTracker, Pawn>? skillPawnRef;
    private static AccessTools.FieldRef<Pawn_SkillTracker, int>? lastResetTickRef;
    private static AccessTools.FieldRef<Pawn_RecordsTracker, DefMap<RecordDef, float>>? recordsMapRef;
    private static AccessTools.FieldRef<List<SkillRecord>, int>? skillListVersionRef;

    private static volatile RecordDef[]? timeRecords;

    public static void Install(Harmony harmony)
    {
        skillPawnRef = ReflectionUtil.TryFieldRef<Pawn_SkillTracker, Pawn>("pawn")
            ?? throw new InvalidOperationException("Pawn_SkillTracker.pawn not found.");
        lastResetTickRef = ReflectionUtil.TryFieldRef<Pawn_SkillTracker, int>("lastXpSinceMidnightResetTimestamp")
            ?? throw new InvalidOperationException("Pawn_SkillTracker.lastXpSinceMidnightResetTimestamp not found.");
        recordsMapRef = ReflectionUtil.TryFieldRef<Pawn_RecordsTracker, DefMap<RecordDef, float>>("records")
            ?? throw new InvalidOperationException("Pawn_RecordsTracker.records not found.");
        skillListVersionRef = ReflectionUtil.TryListVersionRef<SkillRecord>()
            ?? throw new InvalidOperationException("List<SkillRecord>._version not found.");

        string baseId = FeatureRegistry.Get(FeatureId.FastSkillAndRecordTick).SubId;

        // Sub-patch 1: O(1) GetSkill(SkillDef)
        MethodInfo? getSkill = AccessTools.DeclaredMethod(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.GetSkill), new[] { typeof(SkillDef) });
        if (getSkill != null)
        {
            var hGet = new Harmony(baseId + ".getskill");
            hGet.Patch(getSkill, prefix: new HarmonyMethod(typeof(FastSkillAndRecordTickOpt), nameof(GetSkillPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastSkillAndRecordTick, getSkill, GuardMode.StepAsideOnConflict, subHarmony: hGet);
        }

        // Sub-patch 2: Fast SkillsTickInterval(int delta)
        MethodInfo? skillsTick = AccessTools.DeclaredMethod(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.SkillsTickInterval), new[] { typeof(int) });
        if (skillsTick != null)
        {
            var hTick = new Harmony(baseId + ".skilltick");
            hTick.Patch(skillsTick, prefix: new HarmonyMethod(typeof(FastSkillAndRecordTickOpt), nameof(SkillsTickIntervalPrefix)));
            CompatManager.RegisterGuard(FeatureId.FastSkillAndRecordTick, skillsTick, GuardMode.StepAsideOnConflict, subHarmony: hTick);
            CompatManager.RegisterGuard(
                FeatureId.FastSkillAndRecordTick,
                AccessTools.DeclaredMethod(typeof(SkillRecord), nameof(SkillRecord.Interval)),
                GuardMode.StepAsideOnAnyForeignPatch,
                subHarmony: hTick);
        }

        // Sub-patch 3: Pre-filtered RecordType.Time array for Pawn_RecordsTracker.RecordsTickUpdate
        MethodInfo? recUpdate = AccessTools.DeclaredMethod(typeof(Pawn_RecordsTracker), "RecordsTickUpdate", new[] { typeof(int) });
        if (recUpdate != null)
        {
            var hRec = new Harmony(baseId + ".recordstick");
            hRec.Patch(recUpdate, prefix: new HarmonyMethod(typeof(FastSkillAndRecordTickOpt), nameof(RecordsTickUpdatePrefix)));
            CompatManager.RegisterGuard(FeatureId.FastSkillAndRecordTick, recUpdate, GuardMode.StepAsideOnConflict, subHarmony: hRec);
        }

        GameLifecycleHooks.OnSessionReset += () => timeRecords = null;
    }

    private static SkillIndexMap BuildSkillMap(List<SkillRecord> skills, int ver, int count)
    {
        int maxIdx = DefDatabase<SkillDef>.DefCount;
        for (int i = 0; i < count; i++)
        {
            SkillDef? d = skills[i]?.def;
            if (d != null && d.index > maxIdx)
            {
                maxIdx = d.index;
            }
        }

        var arr = new SkillRecord?[maxIdx + 8];
        for (int i = 0; i < count; i++)
        {
            SkillRecord sr = skills[i];
            if (sr?.def != null && sr.def.index < arr.Length)
            {
                arr[sr.def.index] = sr;
            }
        }

        return new SkillIndexMap
        {
            SourceList = skills,
            Version = ver,
            Count = count,
            ByIndex = arr
        };
    }

    private static bool GetSkillPrefix(Pawn_SkillTracker __instance, SkillDef skillDef, ref SkillRecord __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastSkillAndRecordTick))
        {
            return true;
        }

        try
        {
            if (skillDef == null)
            {
                return true;
            }

            List<SkillRecord> skills = __instance.skills;
            int count = skills.Count;
            if (count == 0)
            {
                return true;
            }

            Holder holder = SkillMaps.GetOrCreateValue(__instance);
            int ver = skillListVersionRef!(skills);
            SkillIndexMap? map = Volatile.Read(ref holder.Map);
            if (map == null || !ReferenceEquals(map.SourceList, skills) || map.Version != ver || map.Count != count)
            {
                map = BuildSkillMap(skills, ver, count);
                Volatile.Write(ref holder.Map, map);
            }

            ushort idx = skillDef.index;
            if (idx < map.ByIndex.Length && map.ByIndex[idx] is { } found)
            {
                CompatManager.RecordHit(FeatureId.FastSkillAndRecordTick);
                __result = found;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSkillAndRecordTick, ex);
            return true;
        }
    }

    private static float GetDecayAmount(int level) => level switch
    {
        10 => -0.1f,
        11 => -0.2f,
        12 => -0.4f,
        13 => -0.6f,
        14 => -1f,
        15 => -1.8f,
        16 => -2.8f,
        17 => -4f,
        18 => -6f,
        19 => -8f,
        20 => -12f,
        _ => 0f
    };

    private static bool SkillsTickIntervalPrefix(Pawn_SkillTracker __instance, int delta)
    {
        if (!CompatManager.IsActive(FeatureId.FastSkillAndRecordTick))
        {
            return true;
        }

        try
        {
            Pawn pawn = skillPawnRef!(__instance);
            if (!pawn.IsHashIntervalTick(200, delta))
            {
                return false;
            }
            if (ModsConfig.AnomalyActive && pawn.IsMutant && !pawn.mutant.Def.canGainXP)
            {
                return false;
            }

            List<SkillRecord> skills = __instance.skills;
            int count = skills.Count;
            int ticksGame = Find.TickManager.TicksGame;
            int lastReset = lastResetTickRef!(__instance);

            if (GenLocalDate.HourInteger(pawn) == 0 && (lastReset < 0 || ticksGame - lastReset >= 30000))
            {
                for (int i = 0; i < count; i++)
                {
                    skills[i].xpSinceMidnight = 0f;
                }
                lastResetTickRef(__instance) = ticksGame;
            }

            bool anyHighSkill = false;
            for (int i = 0; i < count; i++)
            {
                if (skills[i].levelInt >= 10)
                {
                    anyHighSkill = true;
                    break;
                }
            }

            if (!anyHighSkill)
            {
                CompatManager.RecordSkip(FeatureId.FastSkillAndRecordTick);
                return false;
            }

            TraitSet? traits = pawn.story?.traits;
            if (traits != null && ModsConfig.AnomalyActive && traits.HasTrait(TraitDefOf.PerfectMemory))
            {
                CompatManager.RecordSkip(FeatureId.FastSkillAndRecordTick);
                return false;
            }

            float decayFactor = (traits != null && traits.HasTrait(TraitDefOf.GreatMemory)) ? 0.5f : 1f;
            for (int i = 0; i < count; i++)
            {
                SkillRecord sr = skills[i];
                int lvl = sr.levelInt;
                if (lvl >= 10 && lvl <= 20)
                {
                    sr.Learn(GetDecayAmount(lvl) * decayFactor);
                }
            }

            CompatManager.RecordHit(FeatureId.FastSkillAndRecordTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSkillAndRecordTick, ex);
            return true;
        }
    }

    private static RecordDef[] GetTimeRecords()
    {
        RecordDef[]? arr = timeRecords;
        if (arr != null)
        {
            return arr;
        }

        List<RecordDef> all = DefDatabase<RecordDef>.AllDefsListForReading;
        var list = new List<RecordDef>(16);
        for (int i = 0; i < all.Count; i++)
        {
            RecordDef r = all[i];
            if (r.type == RecordType.Time)
            {
                list.Add(r);
            }
        }
        arr = list.ToArray();
        timeRecords = arr;
        return arr;
    }

    private static bool RecordsTickUpdatePrefix(Pawn_RecordsTracker __instance, int interval)
    {
        if (!CompatManager.IsActive(FeatureId.FastSkillAndRecordTick))
        {
            return true;
        }

        try
        {
            Pawn pawn = __instance.pawn;
            DefMap<RecordDef, float> map = recordsMapRef!(__instance);
            RecordDef[] arr = GetTimeRecords();

            for (int i = 0; i < arr.Length; i++)
            {
                RecordDef r = arr[i];
                if (r.Worker.ShouldMeasureTimeNow(pawn))
                {
                    map[r] += interval;
                }
            }

            CompatManager.RecordHit(FeatureId.FastSkillAndRecordTick);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.FastSkillAndRecordTick, ex);
            return true;
        }
    }
}
