using Assets.Scripts.Game.Spawning.New;
using Assets.Scripts.Game.Spawning.New.Timelines;
using Assets.Scripts.Inventory__Items__Pickups.Chests;
using Assets.Scripts.Actors.Enemies;
using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.Common.Models;
using MegabonkTogether.FreeForAll;
using MegabonkTogether.Scripts;
using MegabonkTogether.Scripts.Button;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.Localization.Components;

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
/// The open rooms of Steam friends as buttons instead of typing the code.
/// The host writes the code into his Steam status, which only his Steam friends in the same game can read.
/// Without any open room the code field stays, for people who are not friends on Steam.
/// </summary>
internal static class SteamRooms
{
    private const string KEY = "ffa_room";
    private const int MAX_ROOMS = 4;
    private static readonly string prefix = typeof(Plugin).Assembly.GetName().Version.ToString(3) + ":";
    private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
    private static readonly List<CustomButton> buttons = [];
    private static List<(string Code, string Name)> rooms = [];
    private static float nextRefresh;
    private static string published = "";
    private static bool hasFailed;

    public static void Tick()
    {
        if (hasFailed || synchronizationService.HasNetplaySessionStarted() && published == "") return;

        try
        {
            var isRefresh = Time.unscaledTime >= nextRefresh;
            if (isRefresh)
            {
                nextRefresh = Time.unscaledTime + 2f;
                Publish();
            }

            ShowRooms(isRefresh);
        }
        catch (Exception ex)
        {
            hasFailed = true; // The code still works
            Clear();
            Plugin.Log.LogWarning($"[Live] No rooms over Steam: {ex}");
        }
    }

    private static void Publish()
    {
        var mode = Plugin.Instance.Mode;
        var isOpen = mode.Mode == NetworkModeType.Friendlies && mode.Role == Role.Host && !synchronizationService.HasNetplaySessionStarted();
        var room = isOpen ? mode.RoomCode ?? "" : "";
        if (room == published) return;

        SteamFriends.SetRichPresence(KEY, room == "" ? "" : prefix + room);
        published = room;
        Plugin.Log.LogInfo(room == "" ? "[Live] Room hidden from Steam friends" : "[Live] Room visible for Steam friends");
    }

    private static void ShowRooms(bool isRefresh)
    {
        var tab = Plugin.Instance.NetworkTab;
        if (tab == null) return;

        var host = Get<CustomButton>(tab, "hostButton");
        var input = Get<TMP_InputField>(tab, "codeInput");
        var join = Get<CustomButton>(tab, "joinButton");
        var label = Get<GameObject>(tab, "codeLabel");
        if (host == null || input == null || join == null || label == null) return;

        if (!host.gameObject.activeInHierarchy)
        {
            Clear();
            return;
        }

        if (isRefresh || buttons.Count == 0 && rooms.Count > 0)
        {
            var found = FindRooms();
            if (!found.SequenceEqual(rooms) || buttons.Count != found.Count)
            {
                Clear();
                rooms = found;
                for (var i = 0; i < rooms.Count; i++) buttons.Add(CreateButton(tab, host.transform.parent, input, rooms[i], i));
            }

            label.GetComponent<TextMeshProUGUI>().text = rooms.Count > 0 ? "Open rooms:" : "No open rooms. Code:";
        }

        input.gameObject.SetActive(rooms.Count == 0);
        join.gameObject.SetActive(rooms.Count == 0);
    }

    private static CustomButton CreateButton(NetworkMenuTab tab, Transform parent, TMP_InputField input, (string Code, string Name) room, int index)
    {
        var obj = GameObject.Instantiate(Plugin.Instance.GetMainMenu().btnPlay.gameObject);
        obj.transform.SetParent(parent, false);

        var original = obj.GetComponent<MyButtonNormal>();
        if (original != null) UnityEngine.Object.DestroyImmediate(original);

        var click = obj.GetComponentInChildren<UnityEngine.UI.Button>();
        if (click != null) click.onClick = new();

        var localize = obj.GetComponentInChildren<LocalizeStringEvent>();
        if (localize != null) UnityEngine.Object.DestroyImmediate(localize);

        var button = obj.AddComponent<CustomButton>();
        button.SetOnClickAction(() =>
        {
            input.text = room.Code;
            AccessTools.Method(typeof(NetworkMenuTab), "OnJoinClicked").Invoke(tab, null);
        });

        var text = obj.GetComponent<ButtonTextWrapper>();
        text.t_text.text = room.Name;
        text.t_text.fontSize = 26;

        var rect = obj.GetComponent<RectTransform>();
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = new Vector2(index % 2 == 0 ? -120f : 120f, -80f - index / 2 * 55f);
        rect.sizeDelta = new Vector2(230f, 50f);
        obj.SetActive(true);
        return button;
    }

    private static void Clear()
    {
        foreach (var button in buttons)
        {
            if (button != null) GameObject.Destroy(button.gameObject);
        }

        buttons.Clear();
        rooms = [];
    }

    private static List<(string, string)> FindRooms()
    {
        var result = new List<(string, string)>();
        var count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
        for (var i = 0; i < count && result.Count < MAX_ROOMS; i++)
        {
            var id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
            var room = SteamFriends.GetFriendRichPresence(id, KEY);
            if (string.IsNullOrEmpty(room) || !room.StartsWith(prefix)) continue;

            var code = room.Substring(prefix.Length);
            if (code.Length > 10 || !code.All(char.IsLetterOrDigit)) continue;

            var name = (SteamFriends.GetFriendPersonaName(id) ?? "Friend").Replace("<", "").Replace(">", "");
            result.Add((code, name.Length > 14 ? name.Substring(0, 14) : name));
        }

        return result;
    }

    private static T Get<T>(NetworkMenuTab tab, string field) where T : class => AccessTools.Field(typeof(NetworkMenuTab), field).GetValue(tab) as T;
}

[HarmonyPatch(typeof(WindowManager), nameof(WindowManager.Update))]
internal static class SteamRoomsTickPatch
{
    public static void Postfix() => SteamRooms.Tick();
}
