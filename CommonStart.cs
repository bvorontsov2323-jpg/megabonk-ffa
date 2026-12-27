using Assets.Scripts.Game.Spawning.New;
using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.Common.Messages;
using MegabonkTogether.Extensions;
using MegabonkTogether.FreeForAll;
using MegabonkTogether.Helpers;
using MegabonkTogether.Patches;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

/// <summary>
/// No enemies until everybody stands on the map: a faster PC does not get a head start.
/// The host spawns for all, so only he waits. The clocks go on, each game counts its own and the clients
/// do not know when the host is done: holding them here would only put the host behind the others.
/// </summary>
internal static class CommonStart
{
    private const float MAX_WAIT = 30f;
    private const float PORTAL_RANGE = 30f; // The portal throws the player out 3 m in front of it
    private const float TIME_AT_SPOT = 1f; // SpreadStart checks after 0.7 s and may move the player again
    private const float TIME_WITHOUT_SPOT = 10f; // No free spot found: he stays at the portal, its animation is long over by then
    private const float MAX_ALONE = 3f;

    private class Arrival
    {
        public float First; // Message since the start
        public float? AwaySince;
        public bool IsThere;
    }

    private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
    private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();
    private static readonly IUdpClientService udpClientService = Plugin.Services.GetService<IUdpClientService>();
    private static readonly FieldInfo stateField = AccessTools.Field(typeof(SynchronizationService), "currentState");
    private static readonly FieldInfo peersField = AccessTools.Field(typeof(UdpClientService), "gamePeers");
    private static readonly FieldInfo relayField = AccessTools.Field(typeof(UdpClientService), "relayPeer");
    private static readonly Dictionary<uint, Arrival> arrivals = [];
    private static Vector3 portal;
    private static float? startTime;
    private static float? aloneSince;
    private static bool isOldLobbyQueued;
    private static string shownText;

    public static bool IsHolding { get; private set; }

    private static State CurrentState => (State)stateField.GetValue(synchronizationService);

    /// <summary>
    /// Before the mod decides whether it has to wait for the lobby
    /// </summary>
    public static void OnStartPortal(SpawnPlayerPortal spawnPortal)
    {
        Stop();
        aloneSince = null;
        isOldLobbyQueued = false;

        if (!synchronizationService.HasNetplaySessionInitialized() || CurrentState is not (State.Loading or State.LoadingNextLevel)) return;

        // Left to the menu while waiting: the mod stops the coroutine but keeps the reference, the next run would never start
        if (SpawnPlayerPortalPatches.WaitForLobbyCoroutine != null)
        {
            CoroutineRunner.Instance.Stop(SpawnPlayerPortalPatches.WaitForLobbyCoroutine);
            SpawnPlayerPortalPatches.WaitForLobbyCoroutine = null;
            Plugin.Log.LogInfo("[Live] Common start: removed the waiting of an earlier run");
        }

        // The own player gets ready only by that coroutine. Ready before it = left over, the mod would skip the waiting.
        var self = playerManagerService.GetLocalPlayer();
        if (self != null) self.IsReady = false;

        var isHost = synchronizationService.IsServerMode() ?? false;
        isOldLobbyQueued = !isHost && CurrentState == State.LoadingNextLevel;
        portal = spawnPortal.transform.position;
        IsHolding = isHost;
    }

    /// <summary>
    /// Nothing is received between two stages. The last messages of the old stage say that everybody is ready,
    /// the client believed them and started the new stage alone. The host repeats the real state all the time.
    /// </summary>
    public static void OnPolled()
    {
        if (!isOldLobbyQueued) return;

        isOldLobbyQueued = false;
        foreach (var player in playerManagerService.GetAllPlayers()) player.IsReady = false;
        Plugin.Log.LogInfo("[Live] Common start: forgot who was ready in the last stage");
    }

    public static void OnPlayerSeen(uint id, Vector3 position)
    {
        if (!IsHolding || startTime == null) return;

        var now = Time.unscaledTime;
        if (!arrivals.TryGetValue(id, out var arrival)) arrivals[id] = arrival = new Arrival { First = now };
        if (arrival.IsThere) return;

        var offset = position - portal;
        offset.y = 0f;
        arrival.AwaySince = offset.magnitude > PORTAL_RANGE ? arrival.AwaySince ?? now : null;

        var isAtSpot = now - arrival.AwaySince >= TIME_AT_SPOT;
        if (!isAtSpot && now - arrival.First < TIME_WITHOUT_SPOT) return;

        arrival.IsThere = true;
        Plugin.Log.LogInfo($"[Live] Common start: {id} arrived after {now - startTime.Value:F1} s, {offset.magnitude:F0} m from the portal{(isAtSpot ? "" : ", without an own spot")}");
    }

    public static void Tick()
    {
        try
        {
            CheckAlone();
            if (IsHolding) CheckArrivals();
        }
        catch (Exception ex)
        {
            Stop(); // Better a head start than no enemies at all
            Plugin.Log.LogWarning($"[Live] Common start: {ex}");
        }
    }

    private static void CheckArrivals()
    {
        var state = CurrentState;
        if (state == State.Ready && startTime == null) return; // The mod still waits for the maps

        if (state != State.Started || !Rules.InRun)
        {
            Stop();
            return;
        }

        var now = Time.unscaledTime;
        var others = playerManagerService.GetAllPlayersExceptLocal().ToList();
        if (startTime == null)
        {
            startTime = now;
            Plugin.Log.LogInfo($"[Live] Common start: no enemies yet, waiting for {string.Join(", ", others.Select(p => p.ConnectionId))}");
        }

        var self = playerManagerService.GetLocalPlayer();
        var body = GameManager.Instance?.player;
        if (self != null && body != null) OnPlayerSeen(self.ConnectionId, body.transform.position);

        // Who disconnected is not in the list anymore. Dead counts only if he said so in this stage.
        var missing = others.Where(p => !arrivals.TryGetValue(p.ConnectionId, out var arrival) || !arrival.IsThere && p.Hp > 0).Select(p => p.ConnectionId).ToList();
        if (self != null && self.Hp > 0 && !(arrivals.TryGetValue(self.ConnectionId, out var own) && own.IsThere)) missing.Add(self.ConnectionId);

        var time = now - startTime.Value;
        if (missing.Count > 0 && time < MAX_WAIT)
        {
            Show($"Enemies wait for {missing.Count} player{(missing.Count == 1 ? "" : "s")}");
            return;
        }

        Stop();
        Plugin.Log.LogInfo($"[Live] Common start: go after {time:F1} s{(missing.Count > 0 ? $", missing: {string.Join(", ", missing)}" : ", everybody is there")}");
    }

    /// <summary>
    /// The others left while this game was still loading: the mod goes to the menu only if there is a player already
    /// </summary>
    private static void CheckAlone()
    {
        if (SpawnPlayerPortalPatches.WaitForLobbyCoroutine == null || CurrentState != State.Ready || !IsAlone())
        {
            aloneSince = null;
            return;
        }

        var now = Time.unscaledTime;
        aloneSince ??= now;
        if (now - aloneSince < MAX_ALONE) return;

        aloneSince = float.PositiveInfinity; // Once is enough, the menu takes a moment
        Plugin.Log.LogInfo("[Live] Common start: nobody left to wait for, back to the menu");
        Plugin.GoToMainMenu();
    }

    private static bool IsAlone()
    {
        var isHost = synchronizationService.IsServerMode();
        if (isHost == null) return false;
        if (isHost.Value) return playerManagerService.GetAllPlayers().Count() < 2;

        return ((ICollection)peersField.GetValue(udpClientService)).Count == 0 && relayField.GetValue(udpClientService) == null;
    }

    private static void Show(string text)
    {
        if (shownText == text) return;

        shownText = text;
        ScreenTextHelper.Show(text, new Vector2(0f, 250f), false);
    }

    private static void Stop()
    {
        IsHolding = false;
        startTime = null;
        arrivals.Clear();
        if (shownText == null) return;

        shownText = null;
        ScreenTextHelper.Clear();
    }
}

[HarmonyPatch]
internal static class CommonStartPatches
{
    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    [HarmonyPatch(typeof(SpawnPlayerPortal), nameof(SpawnPlayerPortal.StartPortal))]
    public static void StartPortal_Prefix(SpawnPlayerPortal __instance)
    {
        try
        {
            CommonStart.OnStartPortal(__instance);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[Live] Common start: {ex}");
        }
    }

    /// <summary>
    /// The only way to the timeline (TickTimeline) and to all summoners, called by EnemyManager.FixedUpdate
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(SummonerController), nameof(SummonerController.Tick))]
    public static bool SummonerTick_Prefix()
    {
        if (CommonStart.IsHolding) CommonStart.Tick();
        return !CommonStart.IsHolding;
    }

    [HarmonyPostfix]
    [HarmonyPriority(Priority.First)]
    [HarmonyPatch(typeof(WindowManager), nameof(WindowManager.Update))]
    public static void Update_Postfix() => CommonStart.Tick();

    [HarmonyPostfix]
    [HarmonyPatch(typeof(UdpClientService), nameof(UdpClientService.Poll))]
    public static void Poll_Postfix() => CommonStart.OnPolled();

    /// <summary>
    /// On the host only the clients themselves send these
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(SynchronizationService), nameof(SynchronizationService.OnPlayerUpdate))]
    public static void PlayerUpdate_Postfix(PlayerUpdate playerUpdate)
    {
        if (CommonStart.IsHolding && playerUpdate != null) CommonStart.OnPlayerSeen(playerUpdate.ConnectionId, playerUpdate.Position.ToUnityVector3());
    }
}
