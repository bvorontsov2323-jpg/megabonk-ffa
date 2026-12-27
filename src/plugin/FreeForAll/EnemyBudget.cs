using Assets.Scripts.Actors.Enemies;
using Assets.Scripts.Game.Spawning;
using Assets.Scripts.Game.Spawning.New;
using Assets.Scripts.Game.Spawning.New.Summoners;
using Assets.Scripts.Managers;
using HarmonyLib;
using MegabonkTogether.Services;
using Microsoft.Extensions.DependencyInjection;
using MonoMod.Utils;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// The game spawns enemies for one player. Here every living player has a crowd of his own, as big and as fast to come
    /// as in a solo run. They appear around him, then run to whoever is the closest.
    /// Players running together share a crowd which grows slower, else it would be 4 times as dense as in a solo run.
    /// </summary>
    internal static class EnemyBudget
    {
        public const float GROUP_DISTANCE = 40f;
        public const float SHARE_IN_GROUP = 0.6f; // What each more player adds to a group: 1, 1.6, 2.2, 2.8
        public const float MIN_SPAWN_DISTANCE = 15f; // The game keeps 20 or more to the player it spawns for, but knows nothing of the others
        private const float CLOSER_FACTOR = 0.85f;
        private const float REFRESH_INTERVAL = 0.5f;

        private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();
        private static readonly IEnemyManagerService enemyManagerService = Plugin.Services.GetService<IEnemyManagerService>();

        private static readonly IGameBalanceService gameBalanceService = Plugin.Services.GetService<IGameBalanceService>();

        private static readonly (int count, float validUntil)[] soloTargets = new (int, float)[2];
        private static List<Target> targets = [];
        private static float nextRefresh;

        public static List<(Vector3 position, int enemies)> SimulatedPlayers { get; set; } // SelfTest

        public static int Spawned { get; set; } // SelfTest

        /// <summary>
        /// How many times the enemies of a solo run are wanted on the map
        /// </summary>
        public static float Multiplier
        {
            get
            {
                Refresh();
                return Mathf.Max(1f, targets.Sum(t => t.Weight));
            }
        }

        /// <summary>
        /// Only the players who miss enemies bring credits, so the others do not get them faster than in a solo run
        /// </summary>
        public static float IncomeMultiplier
        {
            get
            {
                Refresh();
                var missing = targets.Where(t => !IsFull(t)).Sum(t => t.Weight);
                return missing > 0f ? missing : Multiplier; // The game slows down by itself when everybody is full
            }
        }

        internal class Target
        {
            public uint Id;
            public Vector3 Position;
            public float Weight;
            public int Enemies;
        }

        /// <summary>
        /// What the stage and the swarm want for one player. A swarm which is over is not asked any more.
        /// </summary>
        public static void SetSoloTarget(bool isSwarm, int target)
        {
            soloTargets[isSwarm ? 1 : 0] = (target, Time.time + 3f);
        }

        private static bool IsFull(Target target)
        {
            var solo = soloTargets.Where(t => t.validUntil > Time.time).Sum(t => t.count);
            if (solo == 0) return false;

            var limit = gameBalanceService.GetMaxEnemiesSpawnable() / Mathf.Max(1f, targets.Sum(t => t.Weight));
            return target.Enemies >= Mathf.Min(solo, limit) * target.Weight;
        }

        /// <summary>
        /// Any player who misses enemies, not the one who has the fewest
        /// </summary>
        public static uint? PickTarget()
        {
            Refresh();
            var candidates = targets.Where(t => !IsFull(t)).ToList();
            if (candidates.Count == 0) candidates = targets;
            if (candidates.Count == 0) return null;

            var roll = Random.value * candidates.Sum(t => t.Weight);
            var target = candidates[^1];
            foreach (var candidate in candidates)
            {
                roll -= candidate.Weight;
                if (roll > 0f) continue;

                target = candidate;
                break;
            }

            target.Enemies++; // Until the next count
            return target.Id;
        }

        /// <summary>
        /// The player it already follows, or the closest one if he is dead
        /// </summary>
        public static uint? PickOwner(Enemy enemy)
        {
            Refresh();
            var id = DynamicData.For(enemy).Get<uint?>("targetId");
            if (id.HasValue && targets.Any(t => t.Id == id.Value)) return id;

            var position = enemy.transform.position;
            return targets.OrderBy(t => Vector3.Distance(t.Position, position)).FirstOrDefault()?.Id;
        }

        /// <summary>
        /// Enemies always run to the closest player, whoever they appeared for. Null = the current one is fine.
        /// The new player must be a bit closer, so they do not hesitate between two players side by side.
        /// </summary>
        public static uint? FindCloserTarget(Vector3 position, uint currentId)
        {
            Refresh();
            var current = targets.FirstOrDefault(t => t.Id == currentId);
            var closest = targets.OrderBy(t => Vector3.Distance(t.Position, position)).FirstOrDefault();
            if (closest == null || closest == current) return null;
            if (current == null) return closest.Id;

            var isCloser = Vector3.Distance(closest.Position, position) < Vector3.Distance(current.Position, position) * CLOSER_FACTOR;
            return isCloser ? closest.Id : null;
        }

        public static bool IsTooClose(Vector3 position)
        {
            return targets.Any(t => Vector3.Distance(t.Position, position) < MIN_SPAWN_DISTANCE);
        }

        /// <summary>
        /// Challenges and other summoners keep their size
        /// </summary>
        public static bool IsShared(BaseSummoner summoner)
        {
            var controller = EnemyManager.Instance?.summonerController;
            return controller != null && (summoner.Pointer == controller.stageSummoner?.Pointer || summoner.Pointer == controller.swarmSummoner?.Pointer);
        }

        public static void Reset()
        {
            targets = [];
            nextRefresh = 0f;
        }

        private static void Refresh()
        {
            if (Time.unscaledTime < nextRefresh) return;

            nextRefresh = Time.unscaledTime + REFRESH_INTERVAL;
            LiveTuning.Refresh();
            var players = SimulatedPlayers != null
                ? SimulatedPlayers.Select((player, i) => new Target { Id = (uint)i, Position = player.position, Enemies = player.enemies }).ToList()
                : GetAlivePlayers();

            foreach (var player in players)
            {
                var neighbours = players.Count(p => p != player && Vector3.Distance(p.Position, player.Position) < GROUP_DISTANCE);
                player.Weight = (1f + LiveTuning.GroupShare * neighbours) / (1f + neighbours);
            }

            targets = players;
        }

        private static List<Target> GetAlivePlayers()
        {
            var result = new List<Target>();
            var counts = enemyManagerService.CountEnemiesByTarget();
            foreach (var player in playerManagerService.GetAllPlayersAlive())
            {
                Vector3 position;
                if (playerManagerService.IsRemoteConnectionId(player.ConnectionId))
                {
                    var netPlayer = playerManagerService.GetNetPlayerByNetplayId(player.ConnectionId);
                    if (netPlayer == null || netPlayer.Model == null) continue;
                    position = netPlayer.Model.transform.position;
                }
                else
                {
                    if (GameManager.Instance?.player == null) continue;
                    position = GameManager.Instance.player.transform.position;
                }

                counts.TryGetValue(player.ConnectionId, out var enemies);
                result.Add(new Target { Id = player.ConnectionId, Position = position, Enemies = enemies });
            }

            return result;
        }
    }

    [HarmonyPatch]
    internal static class EnemyBudgetPatches
    {
        private static readonly IPlayerManagerService playerManagerService = Plugin.Services.GetService<IPlayerManagerService>();
        private static readonly ISynchronizationService synchronizationService = Plugin.Services.GetService<ISynchronizationService>();

        private static Enemy relocatedEnemy;
        private static bool isRetrying;

        /// <summary>
        /// How many enemies the summoner wants on the map
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(StageSummoner), nameof(StageSummoner.GetNumTargetEnemies))]
        [HarmonyPatch(typeof(SwarmSummoner), nameof(SwarmSummoner.GetNumTargetEnemies))]
        public static void GetNumTargetEnemies_Postfix(BaseSummoner __instance, ref int __result)
        {
            if (!Rules.InRun || !EnemyBudget.IsShared(__instance)) return;

            __result = Mathf.RoundToInt(__result * LiveTuning.Enemies);
            EnemyBudget.SetSoloTarget(__instance.Pointer == EnemyManager.Instance.summonerController.swarmSummoner?.Pointer, __result);
            __result = Mathf.RoundToInt(__result * EnemyBudget.Multiplier);
        }

        /// <summary>
        /// How fast it earns the credits to spawn them
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(BaseSummoner), nameof(BaseSummoner.GetMultiplier))]
        public static void GetMultiplier_Postfix(BaseSummoner __instance, ref float __result)
        {
            if (Rules.InRun && EnemyBudget.IsShared(__instance)) __result *= EnemyBudget.IncomeMultiplier * LiveTuning.SpawnSpeed;
        }

        /// <summary>
        /// An enemy left behind comes back to its own player
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Enemy), nameof(Enemy.TeleportToPlayer))]
        [HarmonyPatch(typeof(Enemy), nameof(Enemy.VerifyPosition))]
        public static void Relocate_Prefix(Enemy __instance)
        {
            relocatedEnemy = __instance;
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(Enemy), nameof(Enemy.TeleportToPlayer))]
        [HarmonyPatch(typeof(Enemy), nameof(Enemy.VerifyPosition))]
        public static void Relocate_Finalizer()
        {
            relocatedEnemy = null;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SpawnPositions), nameof(SpawnPositions.GetEnemySpawnPosition))]
        public static void GetEnemySpawnPosition_Postfix(EnemyData __0, int __1, bool __2, float __3, ref Vector3 __result)
        {
            if (isRetrying || !synchronizationService.HasNetplaySessionStarted() || !(synchronizationService.IsServerMode() ?? false))
            {
                return;
            }

            if (Rules.InRun && EnemyBudget.IsTooClose(__result))
            {
                isRetrying = true; // Keeps the same player
                try
                {
                    for (var i = 0; i < 3 && EnemyBudget.IsTooClose(__result); i++)
                    {
                        __result = SpawnPositions.GetEnemySpawnPosition(__0, __1, __2, __3);
                    }
                }
                finally
                {
                    isRetrying = false;
                }
            }

            // Only a new enemy takes its player out of the queue. The others left it there and shifted all the next ones.
            if (relocatedEnemy != null)
            {
                var hasTarget = playerManagerService.TryGetGetNetplayerPosition(out var id);
                ClearQueue();
                if (hasTarget && Rules.InRun) SetTarget(relocatedEnemy, id);
            }
        }

        /// <summary>
        /// The queue also redirects the position of the player, so it must be empty when no enemy came out
        /// </summary>
        [HarmonyFinalizer]
        [HarmonyPatch(typeof(EnemyManager), nameof(EnemyManager.SpawnEnemy), [typeof(EnemyData), typeof(int), typeof(bool), typeof(EEnemyFlag), typeof(bool)])]
        public static void SpawnEnemy_Finalizer(Enemy __result)
        {
            if (__result != null) EnemyBudget.Spawned++;
            ClearQueue();
        }

        /// <summary>
        /// Used by the prefix of upstream which chooses the player, null = keep the current one
        /// </summary>
        public static bool TryPickTarget(out uint? id)
        {
            id = null;
            if (isRetrying) return true;
            if (!Rules.InRun) return false;

            id = relocatedEnemy != null ? EnemyBudget.PickOwner(relocatedEnemy) : EnemyBudget.PickTarget();
            return id.HasValue;
        }

        private static void ClearQueue()
        {
            while (playerManagerService.TryGetGetNetplayerPosition(out _)) { }
        }

        public static void SetTarget(Enemy enemy, uint id)
        {
            var body = playerManagerService.GetConnectionIdsAndRigidBodies().FirstOrDefault(p => p.Item1 == id).Item2;
            if (body == null) return;

            enemy.target = body;
            DynamicData.For(enemy).Set("targetId", id);
        }
    }
}
