using System;
using System.Reflection;
using HarmonyLib;
using Verse;
using Verse.Profile;

namespace UnleashedOptimizer.Core;

internal static class GameLifecycleHooks
{
    public static event Action? OnSessionReset;

    public static void Install(Harmony harmony)
    {
        Postfix(AccessTools.Method(typeof(Game), nameof(Game.LoadGame)), nameof(NotifyLoadGame));
        Postfix(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)), nameof(NotifyInitNewGame));
        Postfix(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)), nameof(NotifyClearAll));
        DebugLogger.Install(harmony);

        void Postfix(MethodInfo? m, string handlerName)
        {
            if (m != null)
            {
                harmony.Patch(m, postfix: new HarmonyMethod(typeof(GameLifecycleHooks), handlerName));
            }
        }
    }

    private static void NotifyLoadGame() => NotifyReset("Game.LoadGame");
    private static void NotifyInitNewGame() => NotifyReset("Game.InitNewGame");
    private static void NotifyClearAll() => NotifyReset("MemoryUtility.ClearAllMapsAndWorld");

    private static void NotifyReset(string trigger)
    {
        try
        {
            DebugLogger.LogSessionReset(trigger);
            OnSessionReset?.Invoke();
        }
        catch (Exception ex)
        {
            Log.ErrorOnce($"[UnleashedOptimizer] Error resetting session caches: {ex}", 0x51A82D11);
        }
    }
}
