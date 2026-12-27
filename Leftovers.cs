using Assets.Scripts.Actors.Enemies;
using Assets.Scripts.Inventory__Items__Pickups.Weapons.Projectiles;
using HarmonyLib;
using LiteNetLib;
using MegabonkTogether;
using MegabonkTogether.Common.Messages;
using MegabonkTogether.Scripts.Snapshot;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using MonoMod.Utils;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

/// <summary>
/// What the shots of the others left behind on a client: a muzzle flash for every shot of a revolver, shotgun or sniper
/// was never removed, and neither were projectiles whose object the host reused before it had said that they are gone.
/// </summary>
[HarmonyPatch]
internal static class Leftovers
{
    private const float MUZZLE_SECONDS = 3f;
    private const int REPORT_INTERVAL = 60_000;

    private static readonly IUdpClientService udpClientService = Plugin.Services.GetService<IUdpClientService>();
    private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();
    private static readonly IProjectileManagerService projectileManagerService = Plugin.Services.GetService<IProjectileManagerService>();
    private static readonly IEnemyManagerService enemyManagerService = Plugin.Services.GetService<IEnemyManagerService>();
    private static readonly FieldInfo spawned = AccessTools.Field(typeof(ProjectileManagerService), "spawnedProjectile");
    private static readonly FieldInfo interpolator = AccessTools.Field(typeof(ProjectileManagerService), "projectileInterpolator");
    private static readonly FieldInfo active = AccessTools.Field(typeof(ProjectileInterpolator), "activeProjectiles");
    private static readonly Dictionary<IntPtr, uint> projectiles = [];
    private static long nextReport = Environment.TickCount64 + REPORT_INTERVAL;
    private static int muzzles;
    private static int oldProjectiles;
    private static int oldEnemies;

    [HarmonyTranspiler]
    [HarmonyPatch(typeof(SynchronizationService), "OnReceivedSpawnedProjectile")]
    public static IEnumerable<CodeInstruction> Muzzle_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var replaced = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo { Name: "Play" } method && method.DeclaringType == typeof(AttackMuzzle))
            {
                instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(Leftovers), nameof(PlayAndRemove));
                replaced++;
            }

            yield return instruction;
        }

        Plugin.Log.LogInfo($"[Live] Leftovers: {replaced} muzzles changed");
    }

    public static void PlayAndRemove(AttackMuzzle muzzle)
    {
        muzzle.Play();
        UnityEngine.Object.Destroy(muzzle.gameObject, MUZZLE_SECONDS);
        muzzles++;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ProjectileManagerService), nameof(ProjectileManagerService.AddSpawnedProjectile))]
    public static void AddProjectile_Postfix(ProjectileBase projectile, uint __result, ConcurrentDictionary<uint, ProjectileBase> ___spawnedProjectile)
    {
        Report();
        if (__result == 0 || projectile is null) return;

        var pointer = Ptr(projectile);
        if (projectiles.TryGetValue(pointer, out var old) && old != __result && ___spawnedProjectile.TryGetValue(old, out var known)
            && known is not null && Ptr(known) == pointer && ___spawnedProjectile.TryRemove(old, out _))
        {
            oldProjectiles++;
            if (udpClientService.IsHost() == true)
            {
                IGameNetworkMessage message = new ProjectileDone { ProjectileId = old, SenderConnectionId = playerManagerService.GetLocalPlayer().ConnectionId };
                udpClientService.SendToAllClients(message, DeliveryMethod.ReliableOrdered);
            }
        }

        projectiles[pointer] = __result;
    }

    /// <summary>
    /// On clients. A late death of the old number would kill the new enemy.
    /// Not as a patch of SetSpawnedEnemy: that crashed every client at its first enemy.
    /// </summary>
    public static void ForgetEnemy(Enemy previous)
    {
        Report();
        if (previous is null) return;

        var id = DynamicData.For(previous).Get<uint?>("netplayId");
        if (!id.HasValue || enemyManagerService.GetEnemyById(id.Value) is not { } known || Ptr(known) != Ptr(previous)) return;

        enemyManagerService.RemoveEnemyById(id.Value);
        oldEnemies++;
    }

    private static IntPtr Ptr(object obj) => ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)obj).Pointer;

    private static void Report()
    {
        if (Environment.TickCount64 < nextReport) return;

        nextReport = Environment.TickCount64 + REPORT_INTERVAL;
        var shown = interpolator.GetValue(projectileManagerService) is { } script ? (active.GetValue(script) as IDictionary)?.Count : 0;
        Plugin.Log.LogInfo($"[Live] Leftovers: {muzzles} muzzles removed, projectiles {(spawned.GetValue(projectileManagerService) as ICollection)?.Count} own {shown} of others, old numbers removed: {oldProjectiles} projectiles, {oldEnemies} enemies");
    }
}
