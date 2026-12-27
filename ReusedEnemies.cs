using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.Scripts.Snapshot;
using MegabonkTogether.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

/// <summary>
/// The game reuses the objects of dead enemies, but the mod gave a client's enemy one more EnemyInterpolator with every
/// spawn. After ten minutes each enemy carried dozens of them, every one with its own Update: the clients went from
/// 30 fps to 3 while the host was fine. Now a reused enemy keeps the one it has.
/// </summary>
[HarmonyPatch(typeof(SynchronizationService), "ProcessSpawnedEnemy")]
internal static class ReusedEnemies
{
    private const float REPORT_INTERVAL = 60f;

    private static readonly FieldInfo snapshots = AccessTools.Field(typeof(EnemyInterpolator), "snapshotsBuffer");
    private static readonly FieldInfo owner = AccessTools.Field(typeof(EnemyInterpolator), "enemy");
    private static float nextReport;
    private static int added;
    private static int reused;

    [HarmonyTranspiler]
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var replaced = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo { Name: "AddComponent", IsGenericMethod: true } method && method.GetGenericArguments()[0] == typeof(EnemyInterpolator))
            {
                instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(ReusedEnemies), nameof(GetOrAdd));
                replaced++;
            }

            yield return instruction;
        }

        Plugin.Log.LogInfo($"[Live] Reused enemies: {replaced} places changed");
    }

    public static EnemyInterpolator GetOrAdd(GameObject gameObject)
    {
        var interpolator = gameObject.GetComponent<EnemyInterpolator>();
        if (interpolator == null)
        {
            interpolator = gameObject.AddComponent<EnemyInterpolator>();
            added++;
        }
        else
        {
            (snapshots?.GetValue(interpolator) as IList)?.Clear(); // Where the previous enemy walked
            Leftovers.ForgetEnemy(owner?.GetValue(interpolator) as Assets.Scripts.Actors.Enemies.Enemy);
            reused++;
        }

        if (Time.unscaledTime >= nextReport)
        {
            nextReport = Time.unscaledTime + REPORT_INTERVAL;
            Plugin.Log.LogInfo($"[Live] Reused enemies: {added} components added, {reused} times reused");
        }

        return interpolator;
    }
}
