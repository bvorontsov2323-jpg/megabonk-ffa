using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.Common.Messages;
using MegabonkTogether.Common.Models;
using MegabonkTogether.Services;
using LiteNetLib;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

/// <summary>
/// The host sends the positions of the enemies 40 times a second. With more than some 30 of them on the move they do not
/// fit into one packet, and the mod sent all of that as reliable and in order. The deaths of enemies waited behind it for
/// up to two minutes: the clients saw hundreds of enemies which were dead for the host.
/// Now positions go out in small packets which may get lost, the next one is there 30 ms later anyway.
/// </summary>
internal static class Traffic
{
    private const int MAX_BYTES = 900; // The mod's own limit is 1000, the relay puts some bytes around it
    private const float BIG_INTERVAL = 0.1f; // One player alone does not fit: reliable, but rarely
    private const float REPORT_INTERVAL = 60f;

    private static readonly IUdpClientService udpClientService = Plugin.Services.GetService<IUdpClientService>();
    private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();
    private static readonly Dictionary<uint, float> nextBig = [];
    private static int lastFrame = -1;
    private static float nextReport;
    private static int packets;
    private static int bigPackets;
    private static int largest;

    public static bool HasFailed { get; private set; }

    /// <summary>
    /// False when the original has to do it
    /// </summary>
    public static bool Try(Action send)
    {
        if (HasFailed) return false;

        try
        {
            send();
            return true;
        }
        catch (Exception ex)
        {
            HasFailed = true;
            Plugin.Log.LogWarning($"[Live] Traffic: {ex}");
            return false;
        }
    }

    public static void SendPlayers()
    {
        if (Time.frameCount == lastFrame) return; // Below 60 fps the mod sends the same twice

        lastFrame = Time.frameCount;
        foreach (var player in playerManagerService.GetAllPlayers().ToList())
        {
            var bytes = Serialize(new LobbyUpdates { Players = [player] });
            largest = Math.Max(largest, bytes.Length);
            if (bytes.Length <= MAX_BYTES)
            {
                Send(bytes);
                continue;
            }

            if (nextBig.TryGetValue(player.ConnectionId, out var next) && Time.unscaledTime < next) continue;

            nextBig[player.ConnectionId] = Time.unscaledTime + BIG_INTERVAL;
            bigPackets++;
            udpClientService.SendToAllClients(bytes, DeliveryMethod.ReliableOrdered);
        }

        Report();
    }

    public static void SendSplit<T>(List<T> items, Func<List<T>, IGameNetworkMessage> create)
    {
        if (items.Count == 0) return;

        var bytes = Serialize(create(items));
        if (bytes.Length <= MAX_BYTES || items.Count == 1)
        {
            if (bytes.Length <= MAX_BYTES) Send(bytes);
            else udpClientService.SendToAllClients(bytes, DeliveryMethod.ReliableOrdered);
            return;
        }

        var size = Math.Clamp(items.Count * (MAX_BYTES - 50) / bytes.Length, 1, items.Count - 1);
        for (var i = 0; i < items.Count; i += size) SendSplit(items.GetRange(i, Math.Min(size, items.Count - i)), create);
    }

    private static byte[] Serialize(IGameNetworkMessage message) => MemoryPackSerializer.Serialize(message);

    private static void Send(byte[] bytes)
    {
        packets++;
        udpClientService.SendToAllClients(bytes, DeliveryMethod.Unreliable);
    }

    private static void Report()
    {
        if (Time.unscaledTime < nextReport) return;

        if (nextReport > 0f) Plugin.Log.LogInfo($"[Live] Traffic: {packets / REPORT_INTERVAL:F0} packets/s, {bigPackets} big ones, largest player {largest} bytes");
        nextReport = Time.unscaledTime + REPORT_INTERVAL;
        packets = bigPackets = 0;
    }
}

[HarmonyPatch(typeof(UdpClientService))]
internal static class TrafficPatches
{
    private static readonly IEnemyManagerService enemyManagerService = Plugin.Services.GetService<IEnemyManagerService>();
    private static readonly IProjectileManagerService projectileManagerService = Plugin.Services.GetService<IProjectileManagerService>();
    private static readonly IFinalBossOrbManagerService finalBossOrbManagerService = Plugin.Services.GetService<IFinalBossOrbManagerService>();

    [HarmonyPrefix]
    [HarmonyPatch("SendLobbyUpdate")]
    public static bool Players_Prefix() => !Traffic.Try(Traffic.SendPlayers);

    [HarmonyPrefix]
    [HarmonyPatch("SendEnemiesUpdate")]
    public static bool Enemies_Prefix() => !Traffic.Try(() =>
    {
        Traffic.SendSplit(enemyManagerService.GetAllEnemiesDeltaAndUpdate().ToList(), part => new LobbyUpdates { Enemies = part });
        Traffic.SendSplit(finalBossOrbManagerService.GetAllOrbs().ToList(), part => new LobbyUpdates { BossOrbs = part });
    });

    [HarmonyPrefix]
    [HarmonyPatch("SendProjectilesUpdate")]
    public static bool Projectiles_Prefix() => !Traffic.Try(() =>
        Traffic.SendSplit(projectileManagerService.GetAllProjectilesDeltaAndUpdate().ToList(), part => new ProjectilesUpdate { Projectiles = part }));
}
