using Assets.Scripts.Game.Combat;
using Assets.Scripts.Inventory__Items__Pickups.Stats;
using Assets.Scripts.Menu.Shop;
using Assets.Scripts.Utility;
using HarmonyLib;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using TMPro;
using UnityEngine;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// Difficulty of the run = difficulty of every player added together (tomes, greed shrines, items...).
    /// The game only knows the difficulty stat of the local player, so the part of the other players is added to it.
    /// Enemy hp, damage, speed and spawns then follow without any other change.
    /// </summary>
    internal static class SharedDifficulty
    {
        private const float REFRESH_INTERVAL = 0.5f;

        private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();

        private static IntPtr trackedStats;
        private static float others;
        private static float nextRefresh;

        /// <summary>
        /// What the local player brings, sent to the other players
        /// </summary>
        public static float Own { get; private set; }

        public static float Total => Own + others;

        public static float SimulatedOthers { get; set; } // SelfTest

        public static void OnStatUpdated(PlayerStatsNew stats)
        {
            if (!Rules.InRun || stats.Pointer != GetLocalStats()?.Pointer)
            {
                return;
            }

            trackedStats = stats.Pointer;
            Own = stats.stats[EStat.Difficulty];
            stats.stats[EStat.Difficulty] = Own + others;
        }

        public static void Tick()
        {
            if (Time.unscaledTime < nextRefresh)
            {
                return;
            }

            nextRefresh = Time.unscaledTime + REFRESH_INTERVAL;

            var stats = GetLocalStats();
            if (stats == null)
            {
                return;
            }

            // Dead players still count, the pace must not drop when somebody dies
            var newOthers = SimulatedOthers + playerManagerService.GetAllPlayersExceptLocal().Sum(p => float.IsFinite(p.Difficulty) ? p.Difficulty : 0f);
            if (Mathf.Abs(newOthers - others) < 0.0001f && stats.Pointer == trackedStats)
            {
                return;
            }

            others = newOthers;
            stats.UpdateStat(EStat.Difficulty); // Calls OnStatUpdated
            Plugin.Log.LogInfo($"[SharedDifficulty] own {Own:P0} + others {others:P0}");
        }

        private static PlayerStatsNew GetLocalStats()
        {
            return GameManager.Instance?.player?.inventory?.playerStats;
        }
    }

    /// <summary>
    /// The timer in the middle counts up from zero, with the difficulty of the run next to it
    /// </summary>
    internal static class RunHud
    {
        private static TextMeshProUGUI difficultyText;

        public static void Refresh(GameTimer timer)
        {
            var stageTimer = timer.t_timerStage;
            if (stageTimer == null || GameManager.Instance.isCrypt) // The crypt has a real time limit
            {
                return;
            }

            if (EndlessRun.IsActive)
            {
                SetText(stageTimer, FormatTime(MyTime.runTimer));
            }

            if (difficultyText == null)
            {
                var go = UnityEngine.Object.Instantiate(stageTimer.gameObject, stageTimer.transform.parent);
                go.name = "SharedDifficulty";
                go.transform.localPosition = stageTimer.transform.localPosition + new Vector3(250f, 0f, 0f);
                difficultyText = go.GetComponent<TextMeshProUGUI>();
                difficultyText.fontSize = stageTimer.fontSize * 0.55f;
                difficultyText.enableWordWrapping = false;
            }

            var enemyHp = 1f + CombatScaling.GetHpMultiplierAddition(out _, out _, out _) + SharedDifficulty.Total * 1.1f; // Same formula as EnemyStats.GetHp
            SetText(difficultyText, $"Difficulty {SharedDifficulty.Total * 100f:F0}%\n<size=75%>Enemy HP x{enemyHp:F1}</size>");
        }

        private static string FormatTime(float time)
        {
            var span = TimeSpan.FromSeconds(Math.Max(0f, time));
            return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:D2}:{span.Seconds:D2}" : $"{span.Minutes}:{span.Seconds:D2}";
        }

        private static void SetText(TextMeshProUGUI target, string text)
        {
            if (target.text != text) target.text = text;
        }
    }

    [HarmonyPatch]
    internal static class SharedDifficultyPatches
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerStatsNew), nameof(PlayerStatsNew.UpdateStat))]
        public static void UpdateStat_Postfix(PlayerStatsNew __instance, EStat __0)
        {
            if (__0 == EStat.Difficulty)
            {
                SharedDifficulty.OnStatUpdated(__instance);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameTimer), nameof(GameTimer.UpdateTimers))]
        public static void UpdateTimers_Postfix(GameTimer __instance)
        {
            if (!Rules.InRun || GameManager.Instance == null)
            {
                return;
            }

            SharedDifficulty.Tick();
            RunHud.Refresh(__instance);
        }

        /// <summary>
        /// A greed shrine used by another player is replayed here. Its difficulty already comes with the shared one,
        /// so only show that it is used, else it would count once per player.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(InteractableShrineGreed), nameof(InteractableShrineGreed.Interact))]
        public static bool GreedInteract_Prefix(InteractableShrineGreed __instance, ref bool __result)
        {
            if (!Rules.InRun || Plugin.CAN_SEND_MESSAGES)
            {
                return true;
            }

            __result = !__instance.done;
            if (!__instance.done)
            {
                __instance.done = true;
                __instance.fx?.SetActive(true);
                __instance.fxLoop?.SetActive(true);
                UnityEngine.Object.Destroy(__instance.minimapIcon);
                UnityEngine.Object.Destroy(__instance.alertIcon);
            }

            return false;
        }
    }
}
