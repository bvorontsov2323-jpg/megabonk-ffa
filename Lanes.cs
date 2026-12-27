using HarmonyLib;
using LiteNetLib;
using MegabonkTogether;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

/// <summary>
/// Nearly everything went through one ordered queue, which lets 64 messages through per round trip. Every hit of every
/// player was in there too, so in a big fight the deaths of enemies waited for minutes behind hits.
/// Deaths get the lane of the spawns, and hits passed on by the host may get lost, like the host's own hits already do.
/// Only the way of sending changes, the messages are the same: players without this patch understand them.
/// </summary>
[HarmonyPatch]
internal static class Lanes
{
    private const byte ENEMY_DIED = 6;
    private const byte ENEMY_DAMAGED = 20;
    private const int REPORT_INTERVAL = 60_000;

    private static readonly Dictionary<(byte type, DeliveryMethod method), int> counts = [];
    private static readonly Dictionary<int, (int ordered, int unordered)> queues = [];
    private static int sends;
    private static long nextReport = Environment.TickCount64 + REPORT_INTERVAL;
    private static bool hasFailed;

    [HarmonyTargetMethods]
    public static IEnumerable<MethodBase> Targets() => AccessTools.GetDeclaredMethods(typeof(NetPeer))
        .Where(m => m.Name == "SendInternal" && m.GetParameters()[0].ParameterType == typeof(byte[]));

    private static readonly FieldInfo relayPeer = AccessTools.Field(typeof(UdpClientService), "relayPeer");
    private static readonly IUdpClientService udpClientService = Plugin.Services.GetService<IUdpClientService>();

    [HarmonyPrefix]
    public static void Prefix(NetPeer __instance, byte[] data, int start, int length, ref DeliveryMethod deliveryMethod)
    {
        if (hasFailed || length < 2) return;

        try
        {
            var type = data[start];
            if (ReferenceEquals(relayPeer.GetValue(udpClientService), __instance) && !TryReadRelayed(data, start, length, out type)) return;

            if (deliveryMethod == DeliveryMethod.ReliableOrdered)
            {
                if (type == ENEMY_DIED) deliveryMethod = DeliveryMethod.ReliableUnordered;
                else if (type == ENEMY_DAMAGED) deliveryMethod = udpClientService.IsHost() == true ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableUnordered;
            }

            // Behind its spawn, or the "done" of a projectile overtakes it and the projectile stays forever
            else if (deliveryMethod == DeliveryMethod.ReliableUnordered && IsProjectile(type)) deliveryMethod = DeliveryMethod.ReliableOrdered;

            Count(__instance, type, deliveryMethod);
        }
        catch (Exception ex)
        {
            hasFailed = true;
            Plugin.Log.LogWarning($"[Live] Lanes: {ex}");
        }
    }

    private static bool IsProjectile(byte type) => type is 7 or (>= 33 and <= 38) or 50 or 51 or 60 or 61;

    /// <summary>
    /// RelayEnvelope: member count, target, has target, list of those left out, then the message itself
    /// </summary>
    private static bool TryReadRelayed(byte[] data, int start, int length, out byte type)
    {
        type = 0;
        const int LIST = 1 + 4 + 1;
        if (length < LIST + 4 + 4 + 1) return false;

        var left = Math.Max(0, BitConverter.ToInt32(data, start + LIST)); // -1 is null
        if (left > 16 || length < LIST + 4 + left * 4 + 4 + 1) return false;

        var payload = LIST + 4 + left * 4 + 4;
        if (BitConverter.ToInt32(data, start + payload - 4) != length - payload) return false;

        type = data[start + payload];
        return true;
    }

    private static void Count(NetPeer peer, byte type, DeliveryMethod method)
    {
        lock (counts)
        {
            counts[(type, method)] = counts.GetValueOrDefault((type, method)) + 1;
            if (++sends % 20 == 0)
            {
                var ordered = peer.GetPacketsCountInReliableQueue(0, true);
                var unordered = peer.GetPacketsCountInReliableQueue(0, false);
                var most = queues.GetValueOrDefault(peer.Id);
                queues[peer.Id] = (Math.Max(most.ordered, ordered), Math.Max(most.unordered, unordered));
            }

            var now = Environment.TickCount64;
            if (now < nextReport) return;

            var seconds = (now - nextReport + REPORT_INTERVAL) / 1000f;
            nextReport = now + REPORT_INTERVAL;
            var types = string.Join(", ", counts.OrderByDescending(c => c.Value).Take(9).Select(c => $"{c.Key.type} {c.Key.method} {c.Value / seconds:F0}/s"));
            Plugin.Log.LogInfo($"[Live] Lanes: longest queues {string.Join(", ", queues.Select(q => $"peer {q.Key}: {q.Value.ordered} ordered {q.Value.unordered} unordered"))}; sent {types}");
            Plugin.Log.LogInfo($"[Live] Memory: mod {GC.GetTotalMemory(false) >> 20} MB, game {Il2CppInterop.Runtime.IL2CPP.il2cpp_gc_get_used_size() >> 20} of {Il2CppInterop.Runtime.IL2CPP.il2cpp_gc_get_heap_size() >> 20} MB");
            counts.Clear();
            queues.Clear();
        }
    }
}
