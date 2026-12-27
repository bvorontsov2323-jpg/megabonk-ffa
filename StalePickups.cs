using Assets.Scripts.Inventory__Items__Pickups.Pickups;
using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

/// <summary>
/// The game merges XP orbs and reuses their objects without telling, and the mod kept every old number of them.
/// After 15 minutes a magnet announced 13000 orbs instead of some hundreds, and everything ordered (chests, items)
/// waited behind that for many seconds. An object which gets a new number loses the old one now.
/// Looking an orb up by its object does not go through all of them any more either.
/// </summary>
[HarmonyPatch(typeof(PickupManagerService))]
internal static class StalePickups
{
    private const int REPORT_INTERVAL = 60_000;

    private static readonly Dictionary<IntPtr, uint> ids = [];
    private static long nextReport = Environment.TickCount64 + REPORT_INTERVAL;
    private static int removed;

    [HarmonyPostfix]
    [HarmonyPatch(nameof(PickupManagerService.AddSpawnedPickup))]
    public static void Add_Postfix(Pickup pickup, uint __result, ConcurrentDictionary<uint, Pickup> ___spawnedPickups)
    {
        if (__result != 0) Remember(pickup, __result, ___spawnedPickups);
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(PickupManagerService.SetSpawnedPickup))]
    public static void Set_Postfix(uint pickupId, Pickup pickup, ConcurrentDictionary<uint, Pickup> ___spawnedPickups) => Remember(pickup, pickupId, ___spawnedPickups);

    [HarmonyPrefix]
    [HarmonyPatch(nameof(PickupManagerService.GetPickupByReference))]
    public static bool Get_Prefix(Pickup pickup, ConcurrentDictionary<uint, Pickup> ___spawnedPickups, ref KeyValuePair<uint, Pickup> __result)
    {
        if (pickup is null || !ids.TryGetValue(Ptr(pickup), out var id) || !___spawnedPickups.TryGetValue(id, out var known) || Ptr(known) != Ptr(pickup)) return true;

        __result = new KeyValuePair<uint, Pickup>(id, known);
        return false;
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(PickupManagerService.ResetForNextLevel))]
    public static void Reset_Postfix() => ids.Clear();

    private static IntPtr Ptr(Pickup pickup) => ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)(object)pickup).Pointer;

    private static void Remember(Pickup pickup, uint id, ConcurrentDictionary<uint, Pickup> spawned)
    {
        if (pickup is null) return;

        // Not RemoveSpawnedPickupById: that takes the object out of the game's own list, where it is in use again
        if (ids.TryGetValue(Ptr(pickup), out var old) && old != id && spawned.TryGetValue(old, out var known) && Ptr(known) == Ptr(pickup) && spawned.TryRemove(old, out _)) removed++;

        ids[Ptr(pickup)] = id;

        if (Environment.TickCount64 < nextReport) return;

        nextReport = Environment.TickCount64 + REPORT_INTERVAL;
        Plugin.Log.LogInfo($"[Live] Pickups: {spawned.Count} known, {removed} old numbers removed");
    }
}
