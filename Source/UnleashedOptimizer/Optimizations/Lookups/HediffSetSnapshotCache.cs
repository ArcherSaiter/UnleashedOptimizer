using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.Lookups;

internal sealed class HediffSetSnapshot
{
    public static readonly HediffSetSnapshot Empty = new()
    {
        Version = 0,
        Count = 0,
        Epoch = 0,
        Bloom0 = 0UL,
        Bloom1 = 0UL,
        FirstByDef = new Dictionary<HediffDef, Hediff>(0),
        HasTempInjury = false,
        HasMissingParts = false,
        HasAddedParts = false,
        MissingByPart = null,
        AddedByPart = null,
        HediffsByPart = null,
        StatHediffs = Array.Empty<Hediff>(),
        CapModHediffs = Array.Empty<Hediff>(),
        EffecterComps = Array.Empty<HediffComp_Effecter>()
    };

    public List<Hediff>? SourceList;
    public int Version;
    public int Count;
    public int Epoch;
    public ulong Bloom0;
    public ulong Bloom1;
    public Dictionary<HediffDef, Hediff> FirstByDef = null!;
    public bool HasTempInjury;
    public bool HasMissingParts;
    public bool HasAddedParts;
    public Dictionary<BodyPartRecord, Hediff_MissingPart>? MissingByPart;
    public Dictionary<BodyPartRecord, Hediff_AddedPart>? AddedByPart;
    public Dictionary<BodyPartRecord, Hediff[]>? HediffsByPart;
    public Hediff[] StatHediffs = Array.Empty<Hediff>();
    public Hediff[] CapModHediffs = Array.Empty<Hediff>();
    public HediffComp_Effecter[] EffecterComps = Array.Empty<HediffComp_Effecter>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool BloomContains(ushort index)
    {
        int bit = index & 127;
        return bit < 64
            ? (Bloom0 & (1UL << bit)) != 0
            : (Bloom1 & (1UL << (bit - 64))) != 0;
    }
}

internal static class HediffSetSnapshotCache
{
    private const byte DefFlagHasStats = 1;
    private const byte DefFlagHasCapMods = 2;

    private sealed class Holder
    {
        public HediffSetSnapshot? Current;
    }

    private static readonly ConditionalWeakTable<HediffSet, Holder> Cache = new();
    private static readonly ConcurrentDictionary<HediffDef, byte> DefFlags = new();
    private static readonly ConcurrentDictionary<Type, bool> DynamicCurStageTypes = new();
    private static readonly ConcurrentDictionary<Type, bool> DynamicCapModsTypes = new();

    private static AccessTools.FieldRef<List<Hediff>, int>? listVersionRef;
    private static int classEpoch = 1;
    private static bool hooksInstalled;

    public static void EnsureInitialized()
    {
        if (hooksInstalled)
        {
            return;
        }
        listVersionRef ??= ReflectionUtil.TryListVersionRef<Hediff>()
            ?? throw new InvalidOperationException("List<Hediff>._version not found.");

        hooksInstalled = true;
        GameLifecycleHooks.OnSessionReset += InvalidateClassification;
        CompatManager.OnAuditCompleted += InvalidateClassification;
    }

    private static void InvalidateClassification()
    {
        DefFlags.Clear();
        DynamicCurStageTypes.Clear();
        DynamicCapModsTypes.Clear();
        Interlocked.Increment(ref classEpoch);
    }

    private static byte GetDefFlags(HediffDef def)
    {
        return DefFlags.GetOrAdd(def, static d =>
        {
            byte flags = 0;
            List<HediffStage>? stages = d.stages;
            if (stages != null)
            {
                for (int i = 0; i < stages.Count; i++)
                {
                    HediffStage? st = stages[i];
                    if (st == null)
                    {
                        continue;
                    }
                    if (st.statOffsets != null
                        || st.statOffsetsBySeverity != null
                        || st.statFactors != null
                        || st.statFactorsBySeverity != null)
                    {
                        flags |= DefFlagHasStats;
                    }
                    if (st.capMods != null && st.capMods.Count > 0)
                    {
                        flags |= DefFlagHasCapMods;
                    }
                    if ((flags & (DefFlagHasStats | DefFlagHasCapMods)) == (DefFlagHasStats | DefFlagHasCapMods))
                    {
                        break;
                    }
                }
            }
            return flags;
        });
    }

    private static bool HasDynamicCurStage(Type t)
    {
        return DynamicCurStageTypes.GetOrAdd(t, static type =>
        {
            PropertyInfo? prop = AccessTools.Property(type, nameof(Hediff.CurStage));
            MethodInfo? getter = prop?.GetGetMethod(true);
            return getter != null && (getter.DeclaringType != typeof(Hediff) || ReflectionUtil.HasForeignPatch(getter));
        });
    }

    private static bool HasDynamicCapMods(Type t)
    {
        return DynamicCapModsTypes.GetOrAdd(t, static type =>
        {
            PropertyInfo? prop = AccessTools.Property(type, nameof(Hediff.CapMods));
            MethodInfo? getter = prop?.GetGetMethod(true);
            return getter != null && (getter.DeclaringType != typeof(Hediff) || ReflectionUtil.HasForeignPatch(getter));
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HediffSetSnapshot Get(HediffSet hs, List<Hediff> hediffs, int count)
    {
        if (count == 0)
        {
            return HediffSetSnapshot.Empty;
        }

        EnsureInitialized();
        Holder holder = Cache.GetOrCreateValue(hs);
        int ver = listVersionRef!(hediffs);
        int epoch = Volatile.Read(ref classEpoch);
        HediffSetSnapshot? snap = Volatile.Read(ref holder.Current);
        if (snap != null
            && ReferenceEquals(snap.SourceList, hediffs)
            && snap.Version == ver
            && snap.Count == count
            && snap.Epoch == epoch)
        {
            return snap;
        }

        return RebuildSnapshot(holder, hediffs, count, ver, epoch);
    }

    private static HediffSetSnapshot RebuildSnapshot(Holder holder, List<Hediff> hediffs, int count, int ver, int epoch)
    {
        ulong b0 = 0;
        ulong b1 = 0;
        var firstByDef = new Dictionary<HediffDef, Hediff>(count);
        bool tempInj = false;
        HediffDef hypo = HediffDefOf.Hypothermia;
        HediffDef heat = HediffDefOf.Heatstroke;

        Dictionary<BodyPartRecord, Hediff_MissingPart>? missingByPart = null;
        Dictionary<BodyPartRecord, Hediff_AddedPart>? addedByPart = null;
        Dictionary<BodyPartRecord, List<Hediff>>? partLists = null;
        List<Hediff>? statList = null;
        List<Hediff>? capList = null;
        List<HediffComp_Effecter>? effList = null;

        for (int i = 0; i < count; i++)
        {
            Hediff h = hediffs[i];
            if (h == null)
            {
                continue;
            }

            HediffDef? def = h.def;
            byte defFlags = 0;
            if (def != null)
            {
                int bit = def.index & 127;
                if (bit < 64)
                {
                    b0 |= 1UL << bit;
                }
                else
                {
                    b1 |= 1UL << (bit - 64);
                }

                if (!firstByDef.ContainsKey(def))
                {
                    firstByDef.Add(def, h);
                }
                if (def == hypo || def == heat)
                {
                    tempInj = true;
                }

                defFlags = GetDefFlags(def);
            }

            BodyPartRecord? part = h.Part;
            if (part != null)
            {
                if (h is Hediff_MissingPart mp)
                {
                    missingByPart ??= new Dictionary<BodyPartRecord, Hediff_MissingPart>(4);
                    if (!missingByPart.ContainsKey(part))
                    {
                        missingByPart.Add(part, mp);
                    }
                }
                else if (h is Hediff_AddedPart ap)
                {
                    addedByPart ??= new Dictionary<BodyPartRecord, Hediff_AddedPart>(4);
                    if (!addedByPart.ContainsKey(part))
                    {
                        addedByPart.Add(part, ap);
                    }
                }

                partLists ??= new Dictionary<BodyPartRecord, List<Hediff>>(count);
                if (!partLists.TryGetValue(part, out List<Hediff>? plist))
                {
                    plist = new List<Hediff>(2);
                    partLists.Add(part, plist);
                }
                plist.Add(h);
            }

            Type hType = h.GetType();
            if ((defFlags & DefFlagHasStats) != 0 || HasDynamicCurStage(hType))
            {
                (statList ??= new List<Hediff>(4)).Add(h);
            }
            if ((defFlags & DefFlagHasCapMods) != 0 || HasDynamicCurStage(hType) || HasDynamicCapMods(hType))
            {
                (capList ??= new List<Hediff>(4)).Add(h);
            }
            HediffComp_Effecter? effComp = h.TryGetComp<HediffComp_Effecter>();
            if (effComp != null)
            {
                (effList ??= new List<HediffComp_Effecter>(2)).Add(effComp);
            }
        }

        Dictionary<BodyPartRecord, Hediff[]>? byPart = null;
        if (partLists != null)
        {
            byPart = new Dictionary<BodyPartRecord, Hediff[]>(partLists.Count);
            foreach (KeyValuePair<BodyPartRecord, List<Hediff>> kv in partLists)
            {
                byPart.Add(kv.Key, kv.Value.ToArray());
            }
        }

        var built = new HediffSetSnapshot
        {
            SourceList = hediffs,
            Version = ver,
            Count = count,
            Epoch = epoch,
            Bloom0 = b0,
            Bloom1 = b1,
            FirstByDef = firstByDef,
            HasTempInjury = tempInj,
            HasMissingParts = missingByPart != null && missingByPart.Count > 0,
            HasAddedParts = addedByPart != null && addedByPart.Count > 0,
            MissingByPart = missingByPart,
            AddedByPart = addedByPart,
            HediffsByPart = byPart,
            StatHediffs = statList != null ? statList.ToArray() : Array.Empty<Hediff>(),
            CapModHediffs = capList != null ? capList.ToArray() : Array.Empty<Hediff>(),
            EffecterComps = effList != null ? effList.ToArray() : Array.Empty<HediffComp_Effecter>()
        };

        Volatile.Write(ref holder.Current, built);
        return built;
    }
}
