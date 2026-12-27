using Assets.Scripts._Data.MapsAndStages;
using Assets.Scripts.Game.Combat;
using Assets.Scripts.Game.Other;
using Assets.Scripts.Inventory__Items__Pickups.Progression;
using Assets.Scripts.Inventory.Stats;
using Assets.Scripts.Managers;
using Assets.Scripts.Menu.Shop;
using Assets.Scripts.UI.InGame.Rewards;
using Assets.Scripts.Utility;
using Assets.Scripts.Inventory__Items__Pickups;
using MegabonkTogether.Configuration;
using MegabonkTogether.Helpers;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// When the free for all rules apply
    /// </summary>
    internal static class Rules
    {
        private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();

        public static bool InLobby => SelfTest.IsActive || synchronizationService.HasNetplaySessionInitialized();

        public static bool InRun => SelfTest.IsActive || (synchronizationService.HasNetplaySessionStarted() && !synchronizationService.IsSharedExperienceEnabled());
    }

    /// <summary>
    /// Development only: plays a short solo forest run with the free for all rules and asks for screenshots.
    /// Runs once when BepInEx/ffa-selftest exists. Saves, stats and leaderboards are blocked until the game is closed.
    /// </summary>
    internal static class SelfTest
    {
        private static bool hasStarted;

        public static bool IsActive { get; private set; }

        public static void Initialize()
        {
            var flag = Path.Combine(BepInEx.Paths.BepInExRootPath, "ffa-selftest");
            if (!File.Exists(flag)) return;

            File.Delete(flag);
            IsActive = true;
        }

        public static void TryStart()
        {
            if (!IsActive || hasStarted) return;

            hasStarted = true;
            CoroutineRunner.Instance.Run(Run());
        }

        private static IEnumerator Run()
        {
            yield return new WaitForSeconds(3f);

            var map = DataManager.Instance.GetMap(EMap.Forest);
            BigForest.SetSessionSize(BigForest.HostSize);
            EndlessRun.SetSession(true, EndlessRun.HostGrowth);
            MapController.StartNewMap(new RunConfig { mapData = map, stageData = map.stages[0], mapTierIndex = 0 });

            var timeout = Time.realtimeSinceStartup + 60f;
            while (!IsPlaying() && Time.realtimeSinceStartup < timeout) yield return new WaitForSeconds(0.5f);
            Check("run started", IsPlaying());
            if (!IsPlaying()) { Application.Quit(); yield break; }

            yield return new WaitForSeconds(1f);
            var names = Il2CppFindHelper.FindAllGameObjects().Select(o => o.name).ToList();
            Log($"objects: chests={names.Count(n => n.StartsWith("Chest") && n.EndsWith("(Clone)"))} shrines={names.Count(n => n.Contains("Shrine") && n.EndsWith("(Clone)"))} pots={names.Count(n => n.StartsWith("Pot") && n.EndsWith("(Clone)"))} total={names.Count}");
            var enabled = 0;
            foreach (var weapon in DataManager.Instance.unsortedWeapons) if (weapon.isEnabled) enabled++;
            Check($"all {enabled} weapons are available", UnlockUtility.GetAvailableWeapons().Count == enabled);
            Log($"available: weapons={UnlockUtility.GetAvailableWeapons().Count} of {DataManager.Instance.unsortedWeapons.Count}, tomes={UnlockUtility.GetAvailableTomes().Count} of {DataManager.Instance.unsortedTomes.Count}");
            ModConfig.UnlockEverything.Value = false;
            var bought = (InventoryUtility.GetNumAvailableWeaponSlots(), InventoryUtility.GetNumAvailableTomeSlots());
            ModConfig.UnlockEverything.Value = true;
            Check($"4 weapon and 4 tome slots (bought: {bought.Item1} and {bought.Item2})", InventoryUtility.GetNumAvailableWeaponSlots() == 4 && InventoryUtility.GetNumAvailableTomeSlots() == 4);
            Screenshot("1-start");

            var inventory = GameManager.Instance.player.inventory;
            inventory.AddXp(12);
            yield return new WaitForSeconds(1.5f);
            CheckChoice("levelup");
            Screenshot("2-levelup");
            yield return new WaitForSeconds(0.5f);
            yield return Close(KeyCode.Alpha1);
            Check("levelup picked with 1", !UiManager.Instance.encounterWindows.encounterInProgress);

            var windows = UiManager.Instance.encounterWindows;
            windows.AddEncounter(EEncounter.RandomStats); // No shrine was charged, so it fails on purpose
            yield return new WaitForSeconds(0.3f);
            Check("broken choice is dropped", !windows.encounterInProgress && !MyTime.paused);

            inventory.ChangeGold(5000);
            var objects = Il2CppFindHelper.FindAllGameObjects().Where(o => o.activeInHierarchy).ToList(); // No prefabs
            yield return TestChoice("charge", () =>
            {
                var shrine = objects.Where(o => o != null).Select(o => o.GetComponent<ChargeShrine>()).First(o => o != null);
                ChargeShrine.lastRewardShrine = shrine;
                shrine.Reward();
            });
            yield return TestChoice("moai", () => objects.Where(o => o != null).Select(o => o.GetComponent<InteractableShrineMoai>()).First(o => o != null).Interact());
            yield return TestChoice("shadyguy", () => objects.Where(o => o != null).Select(o => o.GetComponent<InteractableShadyGuy>()).First(o => o != null).Interact());

            var before = CountItems();
            UiManager.Instance.encounterWindows.AddEncounter(EEncounter.ChestFree);
            yield return new WaitForSeconds(0.4f);
            Check("chest gave an item without window", CountItems() == before + 1 && !UiManager.Instance.encounterWindows.encounterInProgress);
            Screenshot("4-chest");
            yield return new WaitForSeconds(1.2f);
            Screenshot("4-chest-later");
            yield return new WaitForSeconds(0.5f);

            yield return TestDifficulty(objects);
            yield return TestEndless();

            Log("DONE");
            Application.Quit();
        }

        private static IEnumerator TestChoice(string name, System.Action open)
        {
            var isOpened = true;
            try
            {
                open();
            }
            catch (System.Exception ex)
            {
                isOpened = false;
                Log($"FAIL {name}: {ex.ToString().Replace("\n", " | ")}");
            }

            if (!isOpened) yield break;

            yield return new WaitForSeconds(1.2f);
            CheckChoice(name);
            Screenshot($"3-{name}");
            yield return new WaitForSeconds(0.6f);
            yield return Close(KeyCode.Alpha1);
            Check($"{name} picked with 1", !UiManager.Instance.encounterWindows.encounterInProgress);
        }

        private static IEnumerator TestDifficulty(System.Collections.Generic.List<GameObject> objects)
        {
            var before = SharedDifficulty.Own; // The items picked above can give some, like Skuleg
            Check($"starts with our own difficulty ({before})", SharedDifficulty.Total == before && Mathf.Approximately(PlayerStats.GetStat(EStat.Difficulty), before));

            var shrines = objects.Where(o => o != null).Select(o => o.GetComponent<InteractableShrineGreed>()).Where(o => o != null).Take(2).ToList();
            shrines[0].Interact();
            yield return new WaitForSeconds(1f);
            var own = SharedDifficulty.Own;
            Check($"own greed shrine adds difficulty ({own})", own > before && Mathf.Approximately(PlayerStats.GetStat(EStat.Difficulty), own));

            Plugin.CAN_SEND_MESSAGES = false;
            shrines[1].Interact();
            Plugin.CAN_SEND_MESSAGES = true;
            yield return new WaitForSeconds(1f);
            Check("greed shrine of a friend is not counted as ours", shrines[1].done && Mathf.Approximately(SharedDifficulty.Own, own));

            SharedDifficulty.SimulatedOthers = 0.5f;
            yield return new WaitForSeconds(1f);
            var total = PlayerStats.GetStat(EStat.Difficulty);
            Check($"difficulty of friends is added ({total})", Mathf.Abs(total - own - 0.5f) < 0.001f);

            GameManager.Instance.player.inventory.playerStats.UpdateStat(EStat.Difficulty);
            Check("no drift after an update", Mathf.Abs(PlayerStats.GetStat(EStat.Difficulty) - total) < 0.001f);
            Screenshot("4-difficulty");
            yield return new WaitForSeconds(0.6f);
        }

        private static IEnumerator TestEndless()
        {
            var controller = EnemyManager.Instance.summonerController;
            var duration = controller.timeline.stageTime;
            Log($"scaling: stage lasts {duration}s, per minute hp={CombatScaling.hpMultiplicationPerMinute} damage={CombatScaling.damageMultiplicationPerMinute}");

            foreach (var minute in new[] { 0, 5, 10, 15, 20, 30, 40 })
            {
                var overtime = Mathf.Max(0f, minute * 60f - duration);
                var difficulty = MyTime.difficultyTimer;
                var swarm = MyTime.finalSwarmTimer;
                MyTime.difficultyTimer = minute * 60f;
                MyTime.finalSwarmTimer = overtime * EndlessRun.HostGrowth;
                Log($"scaling at {minute} min: hp x{1f + CombatScaling.GetHpMultiplierAddition(out _, out _, out _):F1}, damage x{1f + CombatScaling.GetDamageMultiplierAddition(out _, out _, out _):F1}");
                MyTime.difficultyTimer = difficulty;
                MyTime.finalSwarmTimer = swarm;
            }

            controller.OnBossDied(false);
            Check("boss death does not stop the waves", !controller.isFinalBossDead && !controller.areSummonersDestroyed);

            var events = controller.timeline.events.Count;
            controller.currentTimelineEvent = events - 1;
            MyTime.stageTimer = duration - 2f;
            yield return new WaitForSeconds(4f);
            Check("second lap started instead of the final swarm", EndlessRun.Lap == 1 && !controller.isFinalSwarmStarted && controller.timeline.stageTime == duration * 2f);
            Check("swarms and minibosses repeat", controller.timeline.events.Count > events);

            var minibosses = controller.minibossCount;
            var next = controller.timeline.events[events];
            MyTime.stageTimer = next.GetTimeSeconds() - 1f;
            yield return new WaitForSeconds(3f);
            Check($"repeated {next.eTimelineEvent} started", controller.currentTimelineEvent == events);
            Log($"enemies alive: {EnemyManager.Instance.GetNumEnemies()} of {EnemyManager.Instance.GetNumMaxEnemies()}, minibosses {minibosses} -> {controller.minibossCount}, swarm timer {MyTime.finalSwarmTimer:F1}");
            Screenshot("5-endless");
            yield return new WaitForSeconds(1f);
        }

        private static IEnumerator Close(KeyCode key)
        {
            for (var i = 0; i < 6 && UiManager.Instance.encounterWindows.encounterInProgress; i++)
            {
                ChoiceHud.SimulatedKey = key;
                yield return new WaitForSeconds(0.1f);
                ChoiceHud.SimulatedKey = KeyCode.None;
                yield return new WaitForSeconds(0.5f);
            }
        }

        private static int CountItems()
        {
            var count = 0;
            var inventory = GameManager.Instance.player.inventory.itemInventory;
            foreach (var item in inventory.items) count += inventory.GetAmount(item.Key);
            return count;
        }

        private static void CheckChoice(string name)
        {
            Check($"{name} is shown", ChoiceHud.IsShown());
            Check($"{name} does not pause", !MyTime.paused);
            Check($"{name} keeps the camera", Cursor.lockState == CursorLockMode.Locked);
        }

        private static bool IsPlaying()
        {
            return GameManager.Instance?.player?.playerInput != null && GameManager.Instance.player.inventory != null && GameManager.Instance.player.playerInput.CanInput();
        }

        private static void Check(string name, bool isOk) => Log($"{(isOk ? "PASS" : "FAIL")} {name}");

        private static void Log(string text) => Plugin.Log.LogInfo($"[SelfTest] {text}");

        /// <summary>
        /// The test script watches the log and captures the game window
        /// </summary>
        private static void Screenshot(string name) => Log($"SHOT {name}");
    }
}
