using Assets.Scripts.Game.Spawning.New;
using Assets.Scripts.Game.Spawning.New.Timelines;
using Assets.Scripts.Inventory__Items__Pickups.Chests;
using Assets.Scripts.Actors.Enemies;
using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.Common.Models;
using MegabonkTogether.FreeForAll;
using MegabonkTogether.Scripts;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using Steamworks;
using TMPro;
using UnityEngine;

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

/// <summary>
/// Join a friend without typing the code: the host writes it into his Steam status, which only his Steam friends in the same game can read.
/// Join with an empty code field takes the room of a friend.
/// </summary>
internal static class SteamRooms
{
    private const string KEY = "ffa_room";
    private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
    private static readonly string prefix = typeof(Plugin).Assembly.GetName().Version.ToString(3) + ":";
    private static float nextTick;
    private static string published = "";
    private static bool hasFailed;

    public static void Tick()
    {
        if (hasFailed || Time.unscaledTime < nextTick) return;

        nextTick = Time.unscaledTime + 2f;
        try
        {
            var mode = Plugin.Instance.Mode;
            var isOpen = mode.Mode == NetworkModeType.Friendlies && mode.Role == Role.Host && !synchronizationService.HasNetplaySessionStarted();
            var room = isOpen ? mode.RoomCode ?? "" : "";
            if (room != published)
            {
                SteamFriends.SetRichPresence(KEY, room == "" ? "" : prefix + room);
                published = room;
                Plugin.Log.LogInfo(room == "" ? "[Live] Room hidden from Steam friends" : "[Live] Room visible for Steam friends");
            }

            var input = Plugin.Instance.NetworkTab == null ? null : GetInput(Plugin.Instance.NetworkTab);
            if (input == null || !input.gameObject.activeInHierarchy) return;

            var placeholder = input.placeholder?.GetComponent<TextMeshProUGUI>();
            if (placeholder == null) return;

            var text = Find(out _, out var friend) ? $"{friend}: press Join" : "No open room yet";
            if (placeholder.text != text) placeholder.text = text;
        }
        catch (Exception ex)
        {
            hasFailed = true; // The code still works
            Plugin.Log.LogWarning($"[Live] No rooms over Steam: {ex}");
        }
    }

    public static bool Find(out string code, out string friend)
    {
        var count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
        for (var i = 0; i < count; i++)
        {
            var id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
            var room = SteamFriends.GetFriendRichPresence(id, KEY);
            if (string.IsNullOrEmpty(room) || !room.StartsWith(prefix)) continue;

            code = room.Substring(prefix.Length);
            if (code.Length > 10 || !code.All(char.IsLetterOrDigit)) continue;

            friend = SteamFriends.GetFriendPersonaName(id) ?? "Friend";
            if (friend.Length > 14) friend = friend.Substring(0, 14);
            return true;
        }

        code = friend = "";
        return false;
    }

    public static TMP_InputField GetInput(NetworkMenuTab tab) => AccessTools.Field(typeof(NetworkMenuTab), "codeInput").GetValue(tab) as TMP_InputField;
}

[HarmonyPatch(typeof(WindowManager), nameof(WindowManager.Update))]
internal static class SteamRoomsTickPatch
{
    public static void Postfix() => SteamRooms.Tick();
}

[HarmonyPatch(typeof(NetworkMenuTab), "OnJoinClicked")]
internal static class JoinWithoutCodePatch
{
    public static void Prefix(NetworkMenuTab __instance)
    {
        try
        {
            var input = SteamRooms.GetInput(__instance);
            if (input != null && string.IsNullOrWhiteSpace(input.text) && SteamRooms.Find(out var code, out _)) input.text = code;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[Live] {ex}");
        }
    }
}
