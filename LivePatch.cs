using Assets.Scripts.Game.Spawning.New;
using Assets.Scripts.Game.Spawning.New.Timelines;
using Assets.Scripts.Inventory__Items__Pickups.Chests;
using Assets.Scripts.Actors.Enemies;
using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.FreeForAll;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;

/// <summary>
/// Everything changed since 5.2.1, sent into the running games by live.sh.
/// Move it into the plugin with the next version and empty this file.
/// </summary>
internal static class LivePatch
{
}

/// <summary>
/// The game takes the gold and removes the chest when the chest window is closed.
/// Without the window nobody did it: the chest stayed, free of charge.
/// </summary>
[HarmonyPatch(typeof(InteractableChest))]
internal static class ChestPaymentPatches
{
    private static bool isClosed;

    [HarmonyPrefix]
    [HarmonyPatch(nameof(InteractableChest.Interact))]
    public static void Interact_Prefix()
    {
        isClosed = false;
    }

    /// <summary>
    /// The game does it itself when the chest animation is off in its settings
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(nameof(InteractableChest.OnChestWindowClose))]
    public static void OnChestWindowClose_Prefix()
    {
        isClosed = true;
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(InteractableChest.Interact))]
    public static void Interact_Postfix(InteractableChest __instance, bool __result)
    {
        if (__result && !isClosed && InstantChests.IsEnabled) __instance.OnChestWindowClose();
    }
}

/// <summary>
/// The timed bosses appeared once, next to the host. Now every living player gets his own.
/// </summary>
[HarmonyPatch(typeof(SummonerController), nameof(SummonerController.EventMiniboss))]
internal static class BossForEverybodyPatch
{
    private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
    private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();
    private static bool isSpawning;

    public static bool Prefix(SummonerController __instance, TimelineEvent __0)
    {
        if (isSpawning || !Rules.InRun || !synchronizationService.HasNetplaySessionStarted() || !(synchronizationService.IsServerMode() ?? false))
        {
            return true;
        }

        var ids = playerManagerService.GetAllPlayersAlive().Select(p => p.ConnectionId)
            .Where(id => !playerManagerService.IsRemoteConnectionId(id) || playerManagerService.GetNetPlayerByNetplayId(id) != null).ToList();
        if (ids.Count == 0) return true;

        isSpawning = true;
        try
        {
            foreach (var id in ids)
            {
                ClearQueue();
                for (var i = 0; i < 10; i++) playerManagerService.AddGetNetplayerPosition(id); // One for each boss, curses add more
                __instance.EventMiniboss(__0);
            }

            Plugin.Log.LogInfo($"[Live] Bosses for {ids.Count} players");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[Live] Bosses: {ex}");
        }
        finally
        {
            ClearQueue();
            isSpawning = false;
        }

        return false;
    }

    private static void ClearQueue()
    {
        while (playerManagerService.TryGetGetNetplayerPosition(out _)) { }
    }
}

/// <summary>
/// Everybody fights his own boss, so it has the health of a solo run
/// </summary>
[HarmonyPatch(typeof(GameBalanceService), nameof(GameBalanceService.GetEnemyHpMultiplier))]
internal static class BossHealthPatch
{
    private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();

    public static void Postfix(EEnemyFlag enemyFlag, ref float __result)
    {
        if (Rules.InRun && enemyFlag == EEnemyFlag.SummonerMiniboss)
        {
            __result /= 1f + (Math.Max(1, playerManagerService.GetAllPlayersAlive().Count()) - 1) * 0.1f;
        }
    }
}
