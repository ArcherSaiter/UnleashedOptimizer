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

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class BillProductCountCacheOpt
{
    private readonly struct CachedCount
    {
        public readonly int Value;
        public readonly int Tick;
        public readonly int DefGen;
        public readonly int EquippedGen;
        public readonly int BillGen;

        public CachedCount(int value, int tick, int defGen, int equippedGen, int billGen)
        {
            Value = value;
            Tick = tick;
            DefGen = defGen;
            EquippedGen = equippedGen;
            BillGen = billGen;
        }
    }

    private sealed class BillHolder
    {
        public CachedCount Entry;
        public int HasEntry;
        public int BillGen = 1;
    }

    private readonly struct SkipKey : IEquatable<SkipKey>
    {
        public readonly int MapId;
        public readonly ushort WorkGiverIndex;

        public SkipKey(int mapId, ushort wgIndex)
        {
            MapId = mapId;
            WorkGiverIndex = wgIndex;
        }

        public bool Equals(SkipKey other) => MapId == other.MapId && WorkGiverIndex == other.WorkGiverIndex;
        public override int GetHashCode() => (MapId * 397) ^ WorkGiverIndex;
    }

    private readonly struct SkipEntry
    {
        public readonly int Tick;
        public readonly int MutationGen;
        public readonly bool ShouldSkip;

        public SkipEntry(int tick, int mutationGen, bool shouldSkip)
        {
            Tick = tick;
            MutationGen = mutationGen;
            ShouldSkip = shouldSkip;
        }
    }

    private static readonly ConditionalWeakTable<Bill_Production, BillHolder> BillCache = new();
    private static readonly int[] DefMutationGen = new int[ushort.MaxValue + 1];
    private static readonly ConcurrentDictionary<int, int> MapEquippedGen = new();
    private static readonly ConcurrentDictionary<SkipKey, SkipEntry> SkipCache = new();

    private static int globalBillMutationGen = 1;

    [ThreadStatic]
    private static bool tlCounting;

    public static void Install(Harmony harmony)
    {
        MethodInfo countProducts = AccessTools.DeclaredMethod(
            typeof(RecipeWorkerCounter),
            nameof(RecipeWorkerCounter.CountProducts),
            new[] { typeof(Bill_Production) })
            ?? throw new InvalidOperationException("RecipeWorkerCounter.CountProducts not found.");

        MethodInfo shouldSkip = AccessTools.DeclaredMethod(
            typeof(WorkGiver_DoBill),
            nameof(WorkGiver_DoBill.ShouldSkip),
            new[] { typeof(Pawn), typeof(bool) })
            ?? throw new InvalidOperationException("WorkGiver_DoBill.ShouldSkip not found.");

        harmony.Patch(
            countProducts,
            prefix: new HarmonyMethod(typeof(BillProductCountCacheOpt), nameof(CountProductsPrefix)),
            postfix: new HarmonyMethod(typeof(BillProductCountCacheOpt), nameof(CountProductsPostfix)),
            finalizer: new HarmonyMethod(typeof(BillProductCountCacheOpt), nameof(CountProductsFinalizer)));

        harmony.Patch(
            shouldSkip,
            prefix: new HarmonyMethod(typeof(BillProductCountCacheOpt), nameof(ShouldSkipPrefix)),
            postfix: new HarmonyMethod(typeof(BillProductCountCacheOpt), nameof(ShouldSkipPostfix)));

        // Item mutation invalidators.
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(ListerThings), nameof(ListerThings.Add), new[] { typeof(Thing) }), nameof(OnListerMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(ListerThings), nameof(ListerThings.Remove), new[] { typeof(Thing) }), nameof(OnListerMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.SplitOff), new[] { typeof(int) }), nameof(OnThingMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.TryAbsorbStack), new[] { typeof(Thing), typeof(bool) }), nameof(OnThingMutated));

        // Bill settings/completion invalidators.
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Bill_Production), nameof(Bill_Production.Notify_IterationCompleted)), nameof(OnBillMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Bill_Production), nameof(Bill_Production.ValidateSettings)), nameof(OnBillMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Bill_Production), nameof(Bill_Production.SetStoreMode)), nameof(OnBillMutated));

        // Equipped gear invalidators (for includeEquipped bills).
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelAdded)), nameof(OnPawnGearMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelRemoved)), nameof(OnPawnGearMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded)), nameof(OnPawnGearMutated));
        PatchPostfix(harmony, AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved)), nameof(OnPawnGearMutated));

        GameLifecycleHooks.OnSessionReset += () =>
        {
            SkipCache.Clear();
            MapEquippedGen.Clear();
            Interlocked.Increment(ref globalBillMutationGen);
        };

        CompatManager.RegisterGuard(FeatureId.BillProductCountCache, countProducts, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.BillProductCountCache, shouldSkip, GuardMode.StepAsideOnConflict);
    }

    private static void PatchPostfix(Harmony harmony, MethodInfo? m, string handler)
    {
        if (m != null)
        {
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(BillProductCountCacheOpt), handler));
        }
    }

    private static void OnListerMutated(ListerThings __instance, Thing t)
    {
        if (__instance == null || __instance.use != ListerThingsUse.Global || t?.def == null)
        {
            return;
        }
        ThingDef inner = t.GetInnerIfMinified().def;
        Interlocked.Increment(ref DefMutationGen[inner.index]);
        Interlocked.Increment(ref globalBillMutationGen);
    }

    private static void OnThingMutated(Thing __instance)
    {
        if (__instance?.def == null)
        {
            return;
        }
        ThingDef inner = __instance.GetInnerIfMinified().def;
        Interlocked.Increment(ref DefMutationGen[inner.index]);
        Interlocked.Increment(ref globalBillMutationGen);
    }

    private static void OnBillMutated(Bill_Production __instance)
    {
        if (__instance != null && BillCache.TryGetValue(__instance, out BillHolder? h))
        {
            Interlocked.Increment(ref h.BillGen);
        }
        Interlocked.Increment(ref globalBillMutationGen);
    }

    private static void OnPawnGearMutated(object __instance)
    {
        Pawn? pawn = __instance switch
        {
            Pawn_ApparelTracker at => at.pawn,
            Pawn_EquipmentTracker et => et.pawn,
            _ => null
        };
        int mapId = pawn?.MapHeld?.uniqueID ?? -1;
        if (mapId >= 0)
        {
            MapEquippedGen.AddOrUpdate(mapId, 1, static (_, prev) => prev + 1);
            Interlocked.Increment(ref globalBillMutationGen);
        }
    }

    private static bool CountProductsPrefix(
        RecipeWorkerCounter __instance,
        Bill_Production bill,
        ref int __result,
        out bool __state)
    {
        __state = false;
        if (!CompatManager.IsActive(FeatureId.BillProductCountCache) || tlCounting)
        {
            return true;
        }

        try
        {
            if (bill?.Map == null
                || FloatMenuMakerMap.makingFor != null
                || Scribe.mode != LoadSaveMode.Inactive
                || bill.recipe?.products == null
                || bill.recipe.products.Count != 1)
            {
                return true;
            }

            UnleashedOptimizerSettings? settings = UnleashedOptimizerMod.Settings;
            if (settings == null)
            {
                return true;
            }

            if (__instance.GetType() != typeof(RecipeWorkerCounter) && !settings.CacheCustomBillCounters)
            {
                return true;
            }

            ThingDef prodDef = bill.recipe.products[0].thingDef;
            int ttl = settings.BillCountCacheTicks;
            int now = GenTicks.TicksGame;
            int defGen = Volatile.Read(ref DefMutationGen[prodDef.index]);
            int eqGen = bill.includeEquipped
                ? MapEquippedGen.GetValueOrDefault(bill.Map.uniqueID, 0)
                : 0;

            BillHolder holder = BillCache.GetOrCreateValue(bill);
            int billGen = Volatile.Read(ref holder.BillGen);
            if (Volatile.Read(ref holder.HasEntry) == 1)
            {
                CachedCount c = holder.Entry;
                if (c.DefGen == defGen
                    && c.EquippedGen == eqGen
                    && c.BillGen == billGen
                    && (uint)(now - c.Tick) < (uint)ttl)
                {
                    CompatManager.RecordHit(FeatureId.BillProductCountCache);
                    __result = c.Value;
                    return false;
                }
            }

            __state = true;
            tlCounting = true;
            return true;
        }
        catch (Exception ex)
        {
            tlCounting = false;
            CompatManager.ReportRuntimeError(FeatureId.BillProductCountCache, ex);
            return true;
        }
    }

    private static void CountProductsPostfix(Bill_Production bill, int __result, ref bool __state)
    {
        if (!__state)
        {
            return;
        }

        tlCounting = false;
        __state = false;
        try
        {
            if (bill?.Map == null || bill.recipe?.products == null || bill.recipe.products.Count != 1)
            {
                return;
            }
            ThingDef prodDef = bill.recipe.products[0].thingDef;
            BillHolder holder = BillCache.GetOrCreateValue(bill);
            int defGen = Volatile.Read(ref DefMutationGen[prodDef.index]);
            int eqGen = bill.includeEquipped
                ? MapEquippedGen.GetValueOrDefault(bill.Map.uniqueID, 0)
                : 0;
            int billGen = Volatile.Read(ref holder.BillGen);

            holder.Entry = new CachedCount(__result, GenTicks.TicksGame, defGen, eqGen, billGen);
            Volatile.Write(ref holder.HasEntry, 1);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.BillProductCountCache, ex);
        }
    }

    private static Exception? CountProductsFinalizer(Exception? __exception, ref bool __state)
    {
        if (__state)
        {
            tlCounting = false;
            __state = false;
        }
        return __exception;
    }

    private static bool CanMemoizeShouldSkip(WorkGiver_DoBill wg, Pawn pawn, bool forced)
    {
        if (forced || FloatMenuMakerMap.makingFor != null || pawn?.Map == null)
        {
            return false;
        }
        List<ThingDef>? fixedDefs = wg.def.fixedBillGiverDefs;
        if (fixedDefs == null || fixedDefs.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < fixedDefs.Count; i++)
        {
            if (fixedDefs[i].race != null)
            {
                return false;
            }
        }
        return true;
    }

    private static bool ShouldSkipPrefix(WorkGiver_DoBill __instance, Pawn pawn, bool forced, ref bool __result, out bool __state)
    {
        __state = false;
        if (!CompatManager.IsActive(FeatureId.BillProductCountCache))
        {
            return true;
        }

        try
        {
            if (!CanMemoizeShouldSkip(__instance, pawn, forced))
            {
                return true;
            }

            var key = new SkipKey(pawn.Map.uniqueID, __instance.def.index);
            int now = GenTicks.TicksGame;
            int mut = Volatile.Read(ref globalBillMutationGen);

            if (SkipCache.TryGetValue(key, out SkipEntry entry)
                && entry.Tick == now
                && entry.MutationGen == mut)
            {
                CompatManager.RecordSkip(FeatureId.BillProductCountCache);
                __result = entry.ShouldSkip;
                return false;
            }

            __state = true;
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.BillProductCountCache, ex);
            return true;
        }
    }

    private static void ShouldSkipPostfix(WorkGiver_DoBill __instance, Pawn pawn, bool __result, bool __state)
    {
        if (!__state || pawn?.Map == null)
        {
            return;
        }

        try
        {
            var key = new SkipKey(pawn.Map.uniqueID, __instance.def.index);
            SkipCache[key] = new SkipEntry(GenTicks.TicksGame, Volatile.Read(ref globalBillMutationGen), __result);
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.BillProductCountCache, ex);
        }
    }
}
