using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using Verse;

namespace UnleashedOptimizer.Optimizations.ColonyAI;

internal static class RoomStatsAndTempOpt
{
    private sealed class RoomCooldownState
    {
        public int NextAllowedDirtyTick;
        public bool HasPendingNonStructural;
    }

    private static readonly ConditionalWeakTable<Room, RoomCooldownState> RoomCooldowns = new();
    private static readonly ConditionalWeakTable<MapTemperature, StrongBox<bool>> OverlayWasOn = new();

    private static AccessTools.FieldRef<Room, bool>? dirtyRef;
    private static AccessTools.FieldRef<Room, DefMap<RoomStatDef, float>?>? statsRef;
    private static AccessTools.FieldRef<Room, RoomRoleDef?>? roleRef;

    private static AccessTools.FieldRef<MapTemperature, Map>? mapTempMapRef;
    private static AccessTools.FieldRef<MapTemperature, CellBoolDrawer?>? mapTempDrawerRef;

    private static RoomStatDef[]? sortedStats;

    public static void Install(Harmony harmony)
    {
        dirtyRef = ReflectionUtil.TryFieldRef<Room, bool>("statsAndRoleDirty")
            ?? throw new InvalidOperationException("Room.statsAndRoleDirty not found.");
        statsRef = ReflectionUtil.TryFieldRef<Room, DefMap<RoomStatDef, float>?>("stats")
            ?? throw new InvalidOperationException("Room.stats not found.");
        roleRef = ReflectionUtil.TryFieldRef<Room, RoomRoleDef?>("role")
            ?? throw new InvalidOperationException("Room.role not found.");

        mapTempMapRef = ReflectionUtil.TryFieldRef<MapTemperature, Map>("map")
            ?? throw new InvalidOperationException("MapTemperature.map not found.");
        mapTempDrawerRef = ReflectionUtil.TryFieldRef<MapTemperature, CellBoolDrawer?>("drawerInt")
            ?? throw new InvalidOperationException("MapTemperature.drawerInt not found.");

        MethodInfo updateStats = AccessTools.DeclaredMethod(typeof(Room), "UpdateRoomStatsAndRole")
            ?? throw new InvalidOperationException("Room.UpdateRoomStatsAndRole not found.");
        MethodInfo notifyContained = AccessTools.DeclaredMethod(typeof(Room), nameof(Room.Notify_ContainedThingSpawnedOrDespawned), new[] { typeof(Thing) })
            ?? throw new InvalidOperationException("Room.Notify_ContainedThingSpawnedOrDespawned not found.");
        MethodInfo getStat = AccessTools.DeclaredMethod(typeof(Room), nameof(Room.GetStat), new[] { typeof(RoomStatDef) })
            ?? throw new InvalidOperationException("Room.GetStat not found.");
        MethodInfo getRole = AccessTools.PropertyGetter(typeof(Room), nameof(Room.Role))
            ?? throw new InvalidOperationException("Room.get_Role not found.");

        MethodInfo mapTempTick = AccessTools.DeclaredMethod(typeof(MapTemperature), nameof(MapTemperature.MapTemperatureTick))
            ?? throw new InvalidOperationException("MapTemperature.MapTemperatureTick not found.");
        MethodInfo mapTempUpdate = AccessTools.DeclaredMethod(typeof(MapTemperature), nameof(MapTemperature.TemperatureUpdate))
            ?? throw new InvalidOperationException("MapTemperature.TemperatureUpdate not found.");

        harmony.Patch(updateStats, prefix: new HarmonyMethod(typeof(RoomStatsAndTempOpt), nameof(UpdateRoomStatsPrefix)));
        harmony.Patch(notifyContained, prefix: new HarmonyMethod(typeof(RoomStatsAndTempOpt), nameof(NotifyContainedPrefix)));
        harmony.Patch(getStat, prefix: new HarmonyMethod(typeof(RoomStatsAndTempOpt), nameof(FlushPendingRoomPrefix)));
        harmony.Patch(getRole, prefix: new HarmonyMethod(typeof(RoomStatsAndTempOpt), nameof(FlushPendingRoomPrefix)));

        harmony.Patch(mapTempTick, prefix: new HarmonyMethod(typeof(RoomStatsAndTempOpt), nameof(MapTemperatureTickPrefix)));
        harmony.Patch(mapTempUpdate, prefix: new HarmonyMethod(typeof(RoomStatsAndTempOpt), nameof(TemperatureUpdatePrefix)));

        CompatManager.RegisterGuard(FeatureId.RoomStatsAndTemp, updateStats, GuardMode.StepAsideOnConflict);
        CompatManager.RegisterGuard(FeatureId.RoomStatsAndTemp, mapTempTick, GuardMode.StepAsideOnConflict);
    }

    private static RoomStatDef[] GetSortedStats()
    {
        RoomStatDef[]? arr = sortedStats;
        if (arr != null)
        {
            return arr;
        }

        List<RoomStatDef> all = DefDatabase<RoomStatDef>.AllDefsListForReading;
        arr = new RoomStatDef[all.Count];
        for (int i = 0; i < all.Count; i++)
        {
            arr[i] = all[i];
        }
        Array.Sort(arr, static (a, b) => b.updatePriority.CompareTo(a.updatePriority));
        sortedStats = arr;
        return arr;
    }

    private static bool UpdateRoomStatsPrefix(Room __instance)
    {
        if (!CompatManager.IsActive(FeatureId.RoomStatsAndTemp))
        {
            return true;
        }

        try
        {
            dirtyRef!(__instance) = false;
            if (__instance.ProperRoom && __instance.RegionCount <= 60)
            {
                DefMap<RoomStatDef, float>? map = statsRef!(__instance);
                if (map == null)
                {
                    map = new DefMap<RoomStatDef, float>();
                    statsRef(__instance) = map;
                }

                RoomStatDef[] statDefs = GetSortedStats();
                for (int i = 0; i < statDefs.Length; i++)
                {
                    RoomStatDef sd = statDefs[i];
                    map[sd] = sd.Worker.GetScore(__instance);
                }

                List<RoomRoleDef> roles = DefDatabase<RoomRoleDef>.AllDefsListForReading;
                RoomRoleDef? bestRole = null;
                float bestScore = float.MinValue;
                for (int i = 0; i < roles.Count; i++)
                {
                    RoomRoleDef r = roles[i];
                    float score = r.Worker.GetScore(__instance);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestRole = r;
                    }
                }
                roleRef!(__instance) = bestRole;
            }
            else
            {
                statsRef!(__instance) = null;
                roleRef!(__instance) = RoomRoleDefOf.None;
            }

            CompatManager.RecordHit(FeatureId.RoomStatsAndTemp);
            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RoomStatsAndTemp, ex);
            return true;
        }
    }

    private static bool NotifyContainedPrefix(Room __instance, Thing th)
    {
        if (!CompatManager.IsActive(FeatureId.RoomStatsAndTemp))
        {
            return true;
        }

        int cooldown = UnleashedOptimizerMod.Settings?.RoomStatCooldownTicks ?? 60;
        if (cooldown <= 0 || th == null)
        {
            return true;
        }

        try
        {
            ThingCategory cat = th.def.category;
            if (cat != ThingCategory.Item && cat != ThingCategory.Filth)
            {
                return true;
            }

            if (__instance.IsDoorway)
            {
                return true;
            }

            RoomCooldownState st = RoomCooldowns.GetOrCreateValue(__instance);
            int now = GenTicks.TicksGame;
            if (now < st.NextAllowedDirtyTick)
            {
                st.HasPendingNonStructural = true;
                CompatManager.RecordSkip(FeatureId.RoomStatsAndTemp);
                return false;
            }

            st.NextAllowedDirtyTick = now + cooldown;
            st.HasPendingNonStructural = false;
            return true;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RoomStatsAndTemp, ex);
            return true;
        }
    }

    private static void FlushPendingRoomPrefix(Room __instance)
    {
        if (!CompatManager.IsActive(FeatureId.RoomStatsAndTemp))
        {
            return;
        }

        if ((UnleashedOptimizerMod.Settings?.RoomStatCooldownTicks ?? 60) <= 0)
        {
            return;
        }

        if (RoomCooldowns.TryGetValue(__instance, out RoomCooldownState? st)
            && st.HasPendingNonStructural
            && GenTicks.TicksGame >= st.NextAllowedDirtyTick)
        {
            st.HasPendingNonStructural = false;
            dirtyRef!(__instance) = true;
        }
    }

    private static bool MapTemperatureTickPrefix(MapTemperature __instance)
    {
        if (!CompatManager.IsActive(FeatureId.RoomStatsAndTemp))
        {
            return true;
        }

        try
        {
            if (Find.TickManager.TicksGame % 120 == 7 || DebugSettings.fastEcology)
            {
                Map map = mapTempMapRef!(__instance);
                IReadOnlyList<Room> allRooms = map.regionGrid.AllRooms;
                for (int i = 0; i < allRooms.Count; i++)
                {
                    allRooms[i].TempTracker.EqualizeTemperature();
                }
            }

            if (Find.TickManager.TicksGame % 60 == 0)
            {
                if (Find.PlaySettings.showTemperatureOverlay)
                {
                    __instance.Drawer.SetDirty();
                    CompatManager.RecordHit(FeatureId.RoomStatsAndTemp);
                }
                else
                {
                    CompatManager.RecordSkip(FeatureId.RoomStatsAndTemp);
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RoomStatsAndTemp, ex);
            return true;
        }
    }

    private static void TemperatureUpdatePrefix(MapTemperature __instance)
    {
        if (!CompatManager.IsActive(FeatureId.RoomStatsAndTemp))
        {
            return;
        }

        try
        {
            bool show = Find.PlaySettings.showTemperatureOverlay && !Find.ScreenshotModeHandler.Active;
            StrongBox<bool> box = OverlayWasOn.GetOrCreateValue(__instance);
            if (show && !box.Value)
            {
                box.Value = true;
                mapTempDrawerRef!(__instance)?.SetDirty();
            }
            else if (!show && box.Value)
            {
                box.Value = false;
            }
        }
        catch (Exception ex)
        {
            CompatManager.ReportRuntimeError(FeatureId.RoomStatsAndTemp, ex);
        }
    }
}
