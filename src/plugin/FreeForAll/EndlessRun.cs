using Assets.Scripts.Game.Spawning.New;
using Assets.Scripts.Game.Spawning.New.Timelines;
using Assets.Scripts.Managers;
using Assets.Scripts.Utility;
using HarmonyLib;
using MegabonkTogether.Configuration;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Generic;
using UnityEngine;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// The run only ends when everybody is dead.
    /// The final swarm (enemy hp x4 every minute) never starts: the stage gets another lap with the same swarms and minibosses instead.
    /// The usual scaling goes on, plus a slowed down version of the final swarm scaling once the normal duration is over.
    /// </summary>
    internal static class EndlessRun
    {
        private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();
        private static readonly List<TimelineEvent> repeatedEvents = [];

        private static bool isSessionEndless;
        private static float sessionGrowth;
        private static float lapDuration;

        public static bool IsActive => isSessionEndless && Rules.InLobby;

        public static int Lap { get; private set; }

        public static float HostGrowth => float.IsFinite(ModConfig.EndlessGrowth.Value) ? Mathf.Clamp(ModConfig.EndlessGrowth.Value, 0f, 1f) : 0f;

        /// <summary>
        /// The host decides, enemies must have the same strength for everyone
        /// </summary>
        public static void SetSession(bool isEndless, float growth)
        {
            isSessionEndless = isEndless;
            sessionGrowth = float.IsFinite(growth) ? Mathf.Clamp(growth, 0f, 1f) : 0f;
            Plugin.Log.LogInfo($"[EndlessRun] Endless: {isSessionEndless}, growth: {sessionGrowth:F3}");
        }

        /// <summary>
        /// The timeline is a shared game asset. Work on a copy, so neither the laps nor the events removed on clients leak into the next runs.
        /// </summary>
        public static void OnStageStarted(SummonerController controller)
        {
            Lap = 0;
            repeatedEvents.Clear();

            var original = controller?.timeline;
            if (original == null || !Rules.InLobby)
            {
                return;
            }

            var events = new Il2CppSystem.Collections.Generic.List<TimelineEvent>();
            foreach (var timelineEvent in original.events)
            {
                events.Add(timelineEvent);
                if (timelineEvent.eTimelineEvent != ETimelineEvent.EAddEnemyCard)
                {
                    repeatedEvents.Add(timelineEvent);
                }
            }

            controller.timeline = new StageTimeline
            {
                stageTime = original.stageTime,
                checkNewEnemyInterval = original.checkNewEnemyInterval,
                startEnemies = original.startEnemies,
                events = events,
                boss = original.boss,
                minibosses = original.minibosses
            };
            lapDuration = original.stageTime;
        }

        public static void Tick(SummonerController controller)
        {
            var timeline = controller.timeline;
            if (!IsActive || timeline == null || lapDuration <= 1f)
            {
                return;
            }

            if (MyTime.stageTimer >= timeline.stageTime - 1f)
            {
                StartNextLap(timeline);
            }

            if (Lap > 0)
            {
                // Only read by the scaling formulas, the final swarm itself is not running
                MyTime.finalSwarmTimer = Mathf.Max(0f, MyTime.stageTimer - lapDuration) * sessionGrowth;
            }
        }

        private static void StartNextLap(StageTimeline timeline)
        {
            Lap++;
            timeline.stageTime += lapDuration;

            // Clients have no events, they receive the enemies and swarms of the host
            if (SelfTest.IsActive || (synchronizationService.IsServerMode() ?? false))
            {
                foreach (var timelineEvent in repeatedEvents)
                {
                    timeline.events.Add(new TimelineEvent
                    {
                        eTimelineEvent = timelineEvent.eTimelineEvent,
                        enemies = timelineEvent.enemies,
                        duration = timelineEvent.duration,
                        timeMinutes = timelineEvent.timeMinutes + Lap * lapDuration / 60f
                    });
                }
            }

            Plugin.Log.LogInfo($"[EndlessRun] Lap {Lap + 1} started, next one at {timeline.stageTime:F0}s");
        }
    }

    [HarmonyPatch]
    internal static class EndlessRunPatches
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(EnemyManager), nameof(EnemyManager.Start))]
        public static void EnemyManagerStart_Postfix(EnemyManager __instance)
        {
            EndlessRun.OnStageStarted(__instance.summonerController);
            EnemyBudget.Reset();
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SummonerController), nameof(SummonerController.TickTimeline))]
        public static void TickTimeline_Prefix(SummonerController __instance)
        {
            EndlessRun.Tick(__instance);
        }

        /// <summary>
        /// The game stops the enemies and jumps to the final swarm once the stage boss is dead.
        /// The portal still opens, but staying on the map is fine.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SummonerController), nameof(SummonerController.OnBossDied))]
        public static bool OnBossDied_Prefix()
        {
            return !EndlessRun.IsActive;
        }

        /// <summary>
        /// The way to the final boss would end the run for everyone
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(InteractableBossSpawnerFinal), nameof(InteractableBossSpawnerFinal.Interact))]
        public static bool FinalBossInteract_Prefix(ref bool __result)
        {
            if (!EndlessRun.IsActive)
            {
                return true;
            }

            __result = false;
            return false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(InteractableBossSpawnerFinal), nameof(InteractableBossSpawnerFinal.GetInteractString))]
        public static void FinalBossString_Postfix(ref string __result)
        {
            if (EndlessRun.IsActive)
            {
                __result = "Closed: endless run";
            }
        }
    }
}
