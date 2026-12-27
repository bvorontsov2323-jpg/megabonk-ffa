using MegabonkTogether.Scripts.NetPlayer;
using Assets.Scripts.Actors.Enemies;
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
        private static bool isLiveTest; // Waits for a patch from live.sh and for its removal

        public static bool IsActive { get; private set; }

        public static void Initialize()
        {
            var flag = Path.Combine(BepInEx.Paths.BepInExRootPath, "ffa-selftest");
            if (!File.Exists(flag)) return;

            isLiveTest = File.ReadAllText(flag).Contains("live");
            File.Delete(flag);
            IsActive = true;
        }

        public static void TryStart()
        {
            if (!IsActive || hasStarted) return;

            hasStarted = true;
            EnemyBudget.SimulatedPlayers = [(Vector3.zero, 0)];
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

            if (isLiveTest)
            {
                yield return TestLive();
                Log("DONE");
                Application.Quit();
                yield break;
            }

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
            var row = UiManager.Instance.encounterWindows.activeEncounterWindow.GetComponent<LevelupScreen>().b_refresh.transform.parent;
            Log($"buttons: {row.name}, layout {row.GetComponent<UnityEngine.UI.HorizontalLayoutGroup>() != null}, children {row.childCount}");
            Screenshot("2-levelup");
            yield return new WaitForSeconds(0.5f);
            yield return Close(KeyCode.Alpha1);
            Check("levelup picked with 1", !UiManager.Instance.encounterWindows.encounterInProgress);
            yield return TestBanish();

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
            yield return TestEnemyBudget();
            yield return TestEndless();
            yield return TestSession();

            Log("DONE");
            Application.Quit();
        }

        private static IEnumerator TestLive()
        {
            var summoner = EnemyManager.Instance.summonerController.stageSummoner;
            var interval = summoner.GetSummonInterval();
            Log($"LIVE waiting, interval {interval}, patch {LiveUpdater.CurrentId}");
            var timeout = Time.realtimeSinceStartup + 60f;
            while (LiveUpdater.CurrentId == 0 && Time.realtimeSinceStartup < timeout) yield return new WaitForSeconds(0.2f);
            Check($"live patch {LiveUpdater.CurrentId} changed the running game: {interval} -> {summoner.GetSummonInterval()}, enemies x{LiveTuning.Enemies}", LiveUpdater.CurrentId != 0 && summoner.GetSummonInterval() != interval);
            Screenshot("7-live");
            timeout = Time.realtimeSinceStartup + 60f;
            while (LiveUpdater.CurrentId != 0 && Time.realtimeSinceStartup < timeout) yield return new WaitForSeconds(0.2f);
            Check($"live patch taken away: {summoner.GetSummonInterval()}, enemies x{LiveTuning.Enemies}", LiveUpdater.CurrentId == 0 && summoner.GetSummonInterval() == interval);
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

        private static IEnumerator TestBanish()
        {
            var inventory = GameManager.Instance.player.inventory;
            Log($"refreshes {inventory.refreshes}, skips {inventory.skips}, banishes {inventory.banishes}");
            var banishes = inventory.banishes;
            var weapons = UnlockUtility.GetAvailableWeapons().Count + UnlockUtility.GetAvailableTomes().Count;
            UiManager.Instance.encounterWindows.AddEncounter(EEncounter.Levelup);
            yield return new WaitForSeconds(1f);
            var screen = UiManager.Instance.encounterWindows.activeEncounterWindow.GetComponent<LevelupScreen>();
            yield return Press(KeyCode.B);
            Check("B starts the banish", screen.upgradePicker.banishMode);
            Screenshot("2-banish");
            yield return new WaitForSeconds(0.5f);
            yield return Press(KeyCode.B);
            Check("B again cancels it", !screen.upgradePicker.banishMode);
            yield return new WaitForSeconds(0.6f);
            var name = "";
            for (var i = 0; i < 3 && inventory.banishes == banishes; i++) // The game refuses what we already own
            {
                name = screen.upgradePicker.buttons[i].t_name.text;
                if (!screen.upgradePicker.banishMode) yield return Press(KeyCode.B);
                yield return Press(KeyCode.Alpha1 + i);
                yield return new WaitForSeconds(0.5f);
            }

            Check($"B then the number banishes {name}", inventory.banishes == banishes - 1);
            Log($"after the banish: window open {UiManager.Instance.encounterWindows.encounterInProgress}, paused {MyTime.paused}, pool {weapons} -> {UnlockUtility.GetAvailableWeapons().Count + UnlockUtility.GetAvailableTomes().Count}");
        }

        private static IEnumerator Press(KeyCode key)
        {
            ChoiceHud.SimulatedKey = key;
            yield return new WaitForSeconds(0.1f);
            ChoiceHud.SimulatedKey = KeyCode.None;
            yield return new WaitForSeconds(0.1f);
        }

        /// <summary>
        /// A session without network: we are the host, the second player is a doll. Runs the real target code of the host.
        /// </summary>
        private static IEnumerator TestSession()
        {
            var players = Plugin.Services.GetService<IPlayerManagerService>();
            var isStarted = true;
            try
            {
                Plugin.Services.GetService<IUdpClientService>().UpdateMode(true);
                players.AddPlayer(1, true, true);
                players.AddPlayer(2, false, false, "Doll");
                players.SpawnPlayers();
                Plugin.Services.GetService<ISynchronizationService>().StartGame();
            }
            catch (System.Exception ex)
            {
                isStarted = false;
                Log($"FAIL session: {ex.ToString().Replace("\n", " | ")}");
            }

            if (!isStarted) yield break;

            EnemyBudget.SimulatedPlayers = null;
            EnemyBudget.Reset();
            var doll = players.GetNetPlayerByNetplayId(2);
            var summoner = EnemyManager.Instance.summonerController.stageSummoner;
            var home = GameManager.Instance.player.transform.position;
            var toCenter = new Vector3(-home.x, 0f, -home.z).normalized;

            summoner.slowmode = false;
            summoner.credits = 60f;
            yield return HoldDoll(doll, home + toCenter * 90f, 8f);
            CheckTargets("90 m apart", doll, 5);
            Screenshot("6-session");

            yield return HoldDoll(doll, home + toCenter * 12f, 3f);
            CheckTargets("the other one came close", doll, 1);
            yield return HoldDoll(doll, home + toCenter * 90f, 3f);
            CheckTargets("he ran away again", doll, 1);
        }

        private static IEnumerator HoldDoll(NetPlayer doll, Vector3 position, float seconds)
        {
            for (var time = 0f; time < seconds; time += 0.1f)
            {
                var health = GameManager.Instance.player.inventory.playerHealth;
                health.hp = health.maxHp;
                doll.Model.transform.position = position;
                doll.Rigidbody.transform.position = position;
                yield return new WaitForSeconds(0.1f);
            }
        }

        private static void CheckTargets(string name, NetPlayer doll, int minimum)
        {
            var counts = new int[3];
            var near = new int[3];
            var wrong = 0;
            foreach (var enemy in Il2CppFindHelper.FindAllGameObjects().Where(o => o.activeInHierarchy).Select(o => o.GetComponent<Enemy>()).Where(e => e != null && !e.IsDead()))
            {
                var id = MonoMod.Utils.DynamicData.For(enemy).Get<uint?>("targetId");
                if (id == null) continue; // From before the session

                var toUs = Vector3.Distance(enemy.transform.position, GameManager.Instance.player.transform.position);
                var toDoll = Vector3.Distance(enemy.transform.position, doll.Model.transform.position);
                counts[id.Value]++;
                near[toUs < toDoll ? 1 : 2]++;
                if (id == 1 ? toDoll < toUs * 0.75f : toUs < toDoll * 0.75f) wrong++;
            }

            Check($"session, {name}: run to us {counts[1]}, to the other {counts[2]} (closest: {near[1]} / {near[2]}), {wrong} to the wrong one", counts[1] >= minimum && counts[2] >= minimum && wrong <= (counts[1] + counts[2]) / 20);
        }

        private static IEnumerator TestEnemyBudget()
        {
            var summoner = EnemyManager.Instance.summonerController.stageSummoner;
            var target = summoner.GetNumTargetEnemies();
            var income = summoner.GetMultiplier();
            var time = MyTime.stageTimer;
            MyTime.stageTimer = 300f;
            yield return new WaitForSeconds(0.2f); // The jump starts an event of the timeline, which pauses the stage enemies
            var spawnedAlone = 0;
            foreach (var (name, distance, players, expected) in new[] { ("alone", 0f, 1, 1f), ("4 apart", 200f, 4, 4f), ("4 together", 5f, 4, 2.8f) })
            {
                EnemyBudget.SimulatedPlayers = Enumerable.Range(0, players).Select(p => (new Vector3(p * distance, 0f, 0f), 0)).ToList();
                EnemyBudget.Reset();
                Check($"{name}: {summoner.GetNumTargetEnemies()} enemies wanted, income x{summoner.GetMultiplier():F2}", Mathf.Abs(summoner.GetMultiplier() - income * expected) < 0.01f);

                var picks = Enumerable.Range(0, 400).Select(_ => EnemyBudget.PickTarget()).GroupBy(id => id).Select(g => g.Count()).ToList();
                Check($"{name}: 400 enemies go to {string.Join(" / ", picks)}", picks.Count == players && picks.Min() > 60);
                summoner.slowmode = false;
                summoner.credits = 0f;
                yield return new WaitForSeconds(0.5f);

                var enemies = EnemyManager.Instance.GetNumEnemies();
                var frames = Time.frameCount;
                var spawned = EnemyBudget.Spawned;
                for (var i = 0; i < 60; i++)
                {
                    var health = GameManager.Instance.player.inventory.playerHealth;
                    health.hp = health.maxHp; // Stay alive in the crowd
                    yield return new WaitForSeconds(0.1f);
                }

                Log($"{name}: enemies {enemies} -> {EnemyManager.Instance.GetNumEnemies()}, spawned {EnemyBudget.Spawned - spawned} in 6s, {(Time.frameCount - frames) / 6} fps, alive {!GameManager.Instance.player.IsDead()}");
                if (players == 1) spawnedAlone = EnemyBudget.Spawned - spawned;
                var ratio = (EnemyBudget.Spawned - spawned) / (float)Mathf.Max(1, spawnedAlone);
                Check($"{name}: really spawned x{ratio:F1}", spawnedAlone > 0 && ratio > expected * 0.6f && ratio < expected * 1.5f);
            }

            // Player 0 at 0 m, 1 at 30 m, 2 at 200 m
            EnemyBudget.SimulatedPlayers = [(Vector3.zero, 0), (new Vector3(30f, 0f, 0f), 0), (new Vector3(200f, 0f, 0f), 0)];
            EnemyBudget.Reset();
            uint? Turn(float x, uint current) => EnemyBudget.FindCloserTarget(new Vector3(x, 0f, 0f), current);
            Check("enemies turn to the closest player", Turn(25f, 0) == 1 && Turn(100f, 0) == 1 && Turn(140f, 0) == 2 && Turn(5f, 2) == 0);
            Check("enemies do not hesitate between two players", Turn(14f, 0) == null && Turn(15.5f, 0) == null && Turn(14.5f, 1) == null);
            Check("enemies leave a dead player", Turn(10f, 9) == 0);

            // One stands still with a full crowd, the three others go on as if they were alone
            EnemyBudget.SimulatedPlayers = [.. Enumerable.Range(0, 4).Select(p => (new Vector3(p * 200f, 0f, 0f), p == 0 ? 500 : 20))];
            EnemyBudget.Reset();
            summoner.GetNumTargetEnemies();
            var received = Enumerable.Range(0, 60).Select(_ => EnemyBudget.PickTarget()).ToList();
            EnemyBudget.Reset();
            Check($"a full player gets no more ({received.Count(id => id == 0)}), income x{summoner.GetMultiplier() / income:F1}", received.All(id => id != 0) && Mathf.Abs(summoner.GetMultiplier() - income * 3f) < 0.01f);

            EnemyBudget.SimulatedPlayers = [(Vector3.zero, 0)];
            EnemyBudget.Reset();
            var live = Path.Combine(BepInEx.Paths.ConfigPath, "ffa-live.cfg");
            if (!File.Exists(live))
            {
                var normal = summoner.GetNumTargetEnemies();
                File.WriteAllText(live, "Enemies = 2\nSpawnSpeed = 3\n");
                yield return new WaitForSeconds(1f);
                var isApplied = Mathf.Abs(summoner.GetNumTargetEnemies() - normal * 2) < 10 && Mathf.Abs(summoner.GetMultiplier() - income * 3f) < 0.01f;
                File.Delete(live);
                yield return new WaitForSeconds(1f);
                Check("numbers can be changed during the run", isApplied && Mathf.Abs(summoner.GetMultiplier() - income) < 0.01f);
            }

            MyTime.stageTimer = time;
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
