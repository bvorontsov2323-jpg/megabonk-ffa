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
    /// <summary>
    /// Called by LiveUpdater. A newer patch starts with empty static fields.
    /// </summary>
    public static void Load() => SpreadStart.Load();

    public static void Unload()
    {
        ChoiceHud.SimulatedKey = KeyCode.None;
        SpreadStart.Unload();
        SteamRooms.Unload();
    }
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
    private const string STATE_KEY = "ffa_state";
    private const int MAX_ROOMS = 4;
    private static string lastState = "";
    private static readonly string prefix = typeof(Plugin).Assembly.GetName().Version.ToString(3) + ":";
    private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
    private static readonly List<CustomButton> buttons = [];
    private static List<(string Code, string Name)> rooms = [];
    private static float nextRefresh;
    private static string published = "";
    private static string closedRoom = ""; // Its game has begun, the server lets nobody in anymore
    private static bool isCodeWanted;
    private static bool hasFailed;

    public static void Tick()
    {
        var code = Plugin.Instance.Mode.RoomCode ?? "";
        if (code == "") closedRoom = "";
        else if (synchronizationService.IsLoading() || synchronizationService.HasNetplaySessionStarted()) closedRoom = code;

        if (hasFailed || synchronizationService.HasNetplaySessionStarted() && published == "") return;

        try
        {
            var isRefresh = Time.unscaledTime >= nextRefresh;
            if (isRefresh)
            {
                nextRefresh = Time.unscaledTime + 2f;
                Publish();
                CheckFriends();
            }

            ShowRooms(isRefresh);
        }
        catch (Exception ex)
        {
            hasFailed = true; // The code still works
            SteamFriends.SetRichPresence(STATE_KEY, "failed: " + ex.GetType().Name);
            Clear();
            Plugin.Log.LogWarning($"[Live] No rooms over Steam: {ex}");
        }
    }

    /// <summary>
    /// The next patch shows the room again within 2 s
    /// </summary>
    public static void Unload()
    {
        try
        {
            Clear();
            if (hasFailed) return;

            SteamFriends.SetRichPresence(KEY, "");
            SteamFriends.SetRichPresence(STATE_KEY, "");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[Live] {ex.Message}");
        }
    }

    private static void Publish()
    {
        var mode = Plugin.Instance.Mode;
        var isOpen = mode.Mode == NetworkModeType.Friendlies && mode.Role == Role.Host && !synchronizationService.HasNetplaySessionStarted()
            && mode.RoomCode != closedRoom && (GameManager.Instance == null || GameManager.Instance.player == null);
        var room = isOpen ? mode.RoomCode ?? "" : "";
        if (room == published) return;

        var isAccepted = SteamFriends.SetRichPresence(KEY, room == "" ? "" : prefix + room);
        if (!isAccepted) Plugin.Log.LogWarning("[Live] Steam refused the status");
        published = room;
        Plugin.Log.LogInfo(room == "" ? "[Live] Room hidden from Steam friends" : "[Live] Room visible for Steam friends");
    }

    /// <summary>
    /// Ask Steam for the status of every friend in the game, and log what comes back (no names)
    /// </summary>
    private static void CheckFriends()
    {
        SteamFriends.SetRichPresence(STATE_KEY, $"{prefix}{LiveUpdater.CurrentId} sees {rooms.Count}");

        var app = SteamUtils.GetAppID().m_AppId;
        var count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
        var state = $"me {SteamFriends.GetPersonaState()}, friends {count}, in the game:";
        for (var i = 0; i < count; i++)
        {
            var id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
            if (!SteamFriends.GetFriendGamePlayed(id, out var game) || (uint)(game.m_gameID.m_GameID & 0xFFFFFF) != app) continue;

            SteamFriends.RequestFriendRichPresence(id);
            var hasRoom = !string.IsNullOrEmpty(SteamFriends.GetFriendRichPresence(id, KEY));
            state += $" [keys {SteamFriends.GetFriendRichPresenceKeyCount(id)}, room {hasRoom}, mod '{SteamFriends.GetFriendRichPresence(id, STATE_KEY)}']";
        }

        if (state == lastState) return;

        lastState = state;
        Plugin.Log.LogInfo("[Live] Steam: " + state);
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
            isCodeWanted = false;
            Clear();
            return;
        }

        if (isRefresh || buttons.Count == 0 && rooms.Count > 0)
        {
            var found = FindRooms();
            if (!found.SequenceEqual(rooms) || buttons.Count != (found.Count == 0 ? 0 : found.Count + 1))
            {
                Clear();
                rooms = found;
                for (var i = 0; i < rooms.Count; i++)
                {
                    var room = rooms[i];
                    buttons.Add(CreateButton(host.transform.parent, room.Name, i, () =>
                    {
                        input.text = room.Code;
                        AccessTools.Method(typeof(NetworkMenuTab), "OnJoinClicked").Invoke(tab, null);
                    }));
                }

                // The room of a friend's friend is not in the list
                if (rooms.Count > 0) buttons.Add(CreateButton(host.transform.parent, "Enter code", rooms.Count, () => isCodeWanted = true));
            }

            label.GetComponent<TextMeshProUGUI>().text = rooms.Count == 0 ? "No open rooms yet. Code:" : isCodeWanted ? "Code:" : "Open rooms:";
        }

        var isCodeShown = rooms.Count == 0 || isCodeWanted;
        input.gameObject.SetActive(isCodeShown);
        join.gameObject.SetActive(isCodeShown);
        foreach (var button in buttons)
        {
            if (button != null) button.gameObject.SetActive(!isCodeShown);
        }
    }

    private static CustomButton CreateButton(Transform parent, string label, int index, Action onClick)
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
        button.SetOnClickAction(onClick);

        var text = obj.GetComponent<ButtonTextWrapper>();
        text.t_text.text = label;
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
    /// <summary>
    /// The mod's own code after WindowManager.Update throws each frame while the host picks a character
    /// (a cast that never works). Nothing after it ran, and the log grew by megabytes.
    /// </summary>
    [HarmonyFinalizer]
    public static Exception Finalizer(Exception __exception) => __exception is NullReferenceException ? null : __exception;

    [HarmonyPostfix]
    [HarmonyPriority(Priority.First)]
    public static void Postfix()
    {
        SteamRooms.Tick();
        RoomsScreen.Tick();
        SpreadStart.Tick();
        ChoiceCounters.Tick();
    }
}

/// <summary>
/// The same cast when the character window is closed. The confirm button stayed grey after leaving a room.
/// </summary>
[HarmonyPatch(typeof(WindowManager), nameof(WindowManager.WindowClosed))]
internal static class CharacterWindowClosedPatch
{
    public static Exception Finalizer(Exception __exception, Window closedWindow)
    {
        if (__exception is not NullReferenceException) return __exception;

        var confirm = closedWindow == null ? null : closedWindow.GetComponent<CharacterMenu>()?.b_confirm;
        if (confirm == null) return null;

        confirm.state = MyButton.EButtonState.Active;
        confirm.RefreshState();
        return null;
    }
}

/// <summary>
/// Everybody came out of the same portal. Now each player starts in his own quarter of the map.
/// Every game moves only its own player; the others see it through the usual position updates.
/// </summary>
[HarmonyPatch(typeof(SpawnPlayerPortal), nameof(SpawnPlayerPortal.StartPortal))]
internal static class SpreadStart
{
    private const float RADIUS = 0.25f; // Of the map size, from the middle
    private const float MAX_WAIT = 15f;
    private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
    private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();
    private static SpawnPlayerPortal portal;
    private static bool isWaiting;
    private static bool wasMoving;
    private static float timer;
    private static float doneTime;
    private static Vector3 from;
    private static Vector3? target;
    private static float checkTime;

    private const string KEPT = "ffa_spread";

    public static void Unload() => AppDomain.CurrentDomain.SetData(KEPT, isWaiting ? new[] { from.x, from.y, from.z } : null);

    /// <summary>
    /// The patch was replaced while waiting at the portal
    /// </summary>
    public static void Load()
    {
        if (AppDomain.CurrentDomain.GetData(KEPT) is not float[] kept || kept.Length != 3) return;

        AppDomain.CurrentDomain.SetData(KEPT, null);
        from = new Vector3(kept[0], kept[1], kept[2]);
        portal = UnityEngine.Object.FindObjectOfType<SpawnPlayerPortal>();
        isWaiting = true;
    }

    public static void Postfix(SpawnPlayerPortal __instance)
    {
        portal = __instance;
        from = __instance.transform.position;
        isWaiting = true;
        wasMoving = false;
        timer = doneTime = 0f;
        target = null;
    }

    /// <summary>
    /// The portal opens, then drags the player out of it for a second. Moving him earlier would be undone.
    /// Without the animation the game destroys the portal at once.
    /// </summary>
    public static void Tick()
    {
        if (!isWaiting && target == null) return;

        try
        {
            if (!Rules.InRun || !synchronizationService.HasNetplaySessionStarted()) return;

            if (target != null)
            {
                CheckArrival();
                return;
            }

            timer += Time.deltaTime; // Stands still while waiting for the others
            var isMoving = portal != null && portal.movePlayer;
            wasMoving |= isMoving;
            var isDone = portal == null || wasMoving && !isMoving || timer > MAX_WAIT;
            doneTime = isDone ? doneTime + Time.deltaTime : 0f;
            if (doneTime < 0.3f) return;

            isWaiting = false;
            portal = null;
            Move();
        }
        catch (Exception ex)
        {
            isWaiting = false;
            target = null;
            Plugin.Log.LogWarning($"[Live] Start position: {ex}");
        }
    }

    private static void CheckArrival()
    {
        if (Time.time < checkTime) return;

        var player = PlayerMovement.Instance;
        var wanted = target.Value;
        target = null;
        if (player == null) return;

        var offset = player.transform.position - wanted;
        offset.y = 0f;
        var isThere = offset.magnitude < 40f;
        Plugin.Log.LogInfo($"[Live] Start: {(isThere ? "arrived" : "did not arrive, moved again")}, {player.transform.position}");
        if (isThere) return;

        player.rb.position = wanted;
        player.transform.position = wanted;
        player.rb.velocity = Vector3.zero;
    }

    private static void Move()
    {
        var movement = PlayerMovement.Instance;
        var size = Plugin.Instance.OriginalWorldSize;
        var ids = playerManagerService.GetAllPlayers().Select(p => p.ConnectionId).OrderBy(id => id).ToList();
        var index = ids.IndexOf(playerManagerService.GetLocalPlayer().ConnectionId);
        if (movement == null || size.x <= 0f || ids.Count < 2 || index < 0) return;

        var start = (playerManagerService.GetSeed() % 360 + 360) % 360;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            // The first try is the exact spot, then wider around it but inside the own part of the circle
            var spread = attempt / 60f;
            var angle = (start + 360f * index / ids.Count + UnityEngine.Random.Range(-1f, 1f) * spread * 120f / ids.Count) * Mathf.Deg2Rad;
            var radius = size.x * (RADIUS + UnityEngine.Random.Range(-0.08f, 0.08f) * spread);
            var above = new Vector3(Mathf.Cos(angle) * radius, from.y + 150f, Mathf.Sin(angle) * radius);

            // Whatever is hit first has to be flat ground, not a tree, a rock or a roof
            if (!Physics.Raycast(above, Vector3.down, out var hit, 300f, movement.whatIsGround)) continue;
            if ((movement.whatIsGroundOnly.value & (1 << hit.collider.gameObject.layer)) == 0 || hit.normal.y < 0.9f) continue;
            if (Mathf.Abs(hit.point.y - from.y) > 60f) continue;
            if (Physics.CheckSphere(hit.point + Vector3.up * 3f, 1.5f, movement.whatIsGround)) continue;

            target = hit.point + Vector3.up * 2.5f;
            checkTime = Time.time + 0.7f;
            movement.TeleportPlayer(target.Value);
            Plugin.Log.LogInfo($"[Live] Start {index + 1} of {ids.Count}: {hit.point}, {(hit.point - from).magnitude:0} m from the portal, map {size.x}, try {attempt + 1}");
            return;
        }

        Plugin.Log.LogWarning($"[Live] No free start position, map {size.x}: stays at the portal");
    }
}

/// <summary>
/// Rocket.FixedUpdate asks for the position of the rocket's owner, but on clients nobody took the request back.
/// From then on the client took his own position from the owner of the rocket: for the others he was glued to him.
/// </summary>
[HarmonyPatch(typeof(Rocket), nameof(Rocket.FixedUpdate))]
internal static class RocketRequestPatch
{
    private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
    private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();

    public static void Postfix(Rocket __instance)
    {
        if (!synchronizationService.HasNetplaySessionStarted() || (synchronizationService.IsServerMode() ?? false)) return;
        if (playerManagerService.GetNetPlayerByWeapon(__instance.weaponBase) != null) playerManagerService.UnqueueNetplayerPositionRequest();
    }
}

/// <summary>
/// A request lives inside one call. Whatever is left when we send our own position was forgotten (an exception on the way).
/// </summary>
[HarmonyPatch(typeof(PlayerManagerService), nameof(PlayerManagerService.GetLocalPlayerUpdate))]
internal static class ForgottenRequestsPatch
{
    private static float nextLog;

    public static void Prefix(PlayerManagerService __instance)
    {
        var count = 0;
        while (count < 10000 && __instance.PeakNetplayerPositionRequest().HasValue)
        {
            __instance.UnqueueNetplayerPositionRequest();
            count++;
        }

        if (count == 0 || Time.unscaledTime < nextLog) return;

        nextLog = Time.unscaledTime + 30f;
        Plugin.Log.LogWarning($"[Live] {count} forgotten position requests removed");
    }
}

/// <summary>
/// How many bans, skips and refreshes are left, on the button itself: the number of the game is tiny and hidden by the frame
/// </summary>
internal static class ChoiceCounters
{
    private static bool hasFailed;

    public static void Tick()
    {
        if (hasFailed || !Rules.InRun) return;

        try
        {
            var window = UiManager.Instance?.encounterWindows?.activeEncounterWindow;
            var screen = window == null ? null : window.GetComponent<LevelupScreen>();
            var inventory = GameManager.Instance?.player?.inventory;
            if (screen == null || inventory == null) return;

            Show(screen.b_refresh, inventory.refreshes);
            Show(screen.b_skip, inventory.skips);
            Show(screen.b_banish, inventory.banishes);
        }
        catch (Exception ex)
        {
            hasFailed = true;
            Plugin.Log.LogWarning($"[Live] Counters: {ex}");
        }
    }

    private static void Show(MyButtonOffersUtility button, int left)
    {
        if (button == null || !button.gameObject.activeInHierarchy) return;

        var wrapper = button.GetComponentInChildren<ButtonTextWrapper>();
        var text = wrapper == null ? null : wrapper.t_text;
        if (text == null || !(text.text ?? "").StartsWith("[")) return; // The key is written first

        var wanted = $"{text.text.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').TrimEnd()} {left}";
        if (text.text == wanted) return;

        text.text = wanted;
        text.ForceMeshUpdate();
        wrapper.Refresh();
    }
}

/// <summary>
/// The mod button opens the rooms at once, with "Create room" above them. The name and the settings are one button away.
/// The number of the live patch stands on the mod button, to compare it with the others.
/// </summary>
internal static class RoomsScreen
{
    private static bool hasFailed;
    private static bool isSettingsWanted;
    private static int lastTab;

    public static void Tick()
    {
        if (hasFailed || Rules.InRun) return;

        try
        {
            ShowPatchNumber();

            var tab = Plugin.Instance.NetworkTab;
            if (tab == null) return;

            if (tab.GetInstanceID() != lastTab)
            {
                lastTab = tab.GetInstanceID();
                isSettingsWanted = false;
            }

            var friendlies = Get<CustomButton>(tab, "friendliesButton");
            var back = Get<CustomButton>(tab, "friendliesBackButton");
            var host = Get<CustomButton>(tab, "hostButton");
            var close = Get<CustomButton>(tab, "closeButton");
            if (friendlies == null || back == null || host == null || close == null) return;

            SetText(friendlies, "Rooms");
            SetText(back, "Settings");
            SetText(host, "Create room");
            var title = Get<GameObject>(tab, "friendliesTitle").GetComponent<TextMeshProUGUI>();
            if (title.text != "Rooms") title.text = "Rooms";

            if (friendlies.gameObject.activeInHierarchy && !isSettingsWanted)
            {
                Call(tab, "UpdateModalContents", false);
                Call(tab, "UpdateFriendliesUI", true);
            }

            // Both at the bottom: close on the left, settings on the right
            var isRooms = host.gameObject.activeInHierarchy;
            if (isRooms && !close.gameObject.activeSelf) close.gameObject.SetActive(true);
            if (!isRooms && close.gameObject.activeSelf && !friendlies.gameObject.activeSelf) close.gameObject.SetActive(false);
            Place(close, isRooms ? -160f : 0f);
            Place(back, 160f);
        }
        catch (Exception ex)
        {
            hasFailed = true;
            Plugin.Log.LogWarning($"[Live] Rooms screen: {ex}");
        }
    }

    public static void OnSettings() => isSettingsWanted = true;

    public static void OnRooms() => isSettingsWanted = false;

    private static void ShowPatchNumber()
    {
        var button = Plugin.Instance.PlayTogetherButton;
        if (button == null) return;

        var wrapper = button.GetComponent<ButtonTextWrapper>();
        var version = wrapper == null || wrapper.t_text == null ? null : wrapper.t_text.transform.Find("VersionText");
        var text = version == null ? null : version.GetComponent<TextMeshProUGUI>();
        if (text == null || LiveUpdater.CurrentId == 0) return;

        var wanted = $"v{typeof(Plugin).Assembly.GetName().Version.ToString(3)} FFA #{LiveUpdater.CurrentId}";
        if (text.text != wanted) text.text = wanted;
    }

    private static void SetText(CustomButton button, string wanted)
    {
        var text = button.GetComponent<ButtonTextWrapper>().t_text;
        if (text.text != wanted) text.text = wanted;
    }

    private static void Place(CustomButton button, float x)
    {
        var rect = button.GetComponent<RectTransform>();
        if (rect.anchoredPosition.x != x) rect.anchoredPosition = new Vector2(x, rect.anchoredPosition.y);
    }

    private static void Call(NetworkMenuTab tab, string method, bool value) => AccessTools.Method(typeof(NetworkMenuTab), method).Invoke(tab, [value]);

    private static T Get<T>(NetworkMenuTab tab, string field) where T : class => AccessTools.Field(typeof(NetworkMenuTab), field).GetValue(tab) as T;
}

[HarmonyPatch(typeof(NetworkMenuTab))]
internal static class RoomsScreenPatches
{
    [HarmonyPrefix]
    [HarmonyPatch("OnFriendliesBackClicked")]
    public static void Back_Prefix() => RoomsScreen.OnSettings();

    [HarmonyPrefix]
    [HarmonyPatch("OnFriendliesClicked")]
    public static void Friendlies_Prefix() => RoomsScreen.OnRooms();
}
