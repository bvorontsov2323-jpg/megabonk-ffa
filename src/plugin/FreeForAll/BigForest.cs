using Assets.Scripts._Data.MapsAndStages;
using Assets.Scripts.Game.MapGeneration;
using Assets.Scripts.Managers;
using Assets.Scripts.MapGeneration.ProceduralTiles;
using HarmonyLib;
using MegabonkTogether.Configuration;
using System.Collections.Generic;
using UnityEngine;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// Bigger forest during netplay. The host decides the size and sends it with RunStarted,
    /// every player must generate exactly the same tiles.
    /// </summary>
    internal static class BigForest
    {
        public const float MIN_SIZE = 1f;
        public const float MAX_SIZE = 2.5f;

        // Game data assets are edited in place, so the untouched values are kept to never scale twice
        private static readonly Dictionary<int, int> originalSizes = [];
        private static readonly Dictionary<int, (float Shrines, float Chests)> originalCounts = [];

        private static float sessionSize = 1f;

        /// <summary>
        /// How many times more ground there is. Objects are scaled with it to keep the usual density.
        /// </summary>
        public static float AreaFactor { get; private set; } = 1f;

        public static float HostSize => Sanitize(ModConfig.ForestSize.Value);

        public static void SetSessionSize(float size)
        {
            sessionSize = Sanitize(size);
            Plugin.Log.LogInfo($"[BigForest] Forest size for this session: x{sessionSize:F2}");
        }

        /// <summary>
        /// Called right before a map is generated. Also restores the original values outside of netplay.
        /// </summary>
        public static void Apply()
        {
            AreaFactor = 1f;

            var map = MapController.currentMap;
            var parameters = MapController.currentStage?.mapParameters;
            if (map == null || parameters == null)
            {
                return;
            }

            if (!originalSizes.TryGetValue(parameters.GetInstanceID(), out var originalSize))
            {
                originalSize = parameters.size;
                originalSizes[parameters.GetInstanceID()] = originalSize;
            }

            if (!originalCounts.TryGetValue(map.GetInstanceID(), out var counts))
            {
                counts = (map.numShrinesMultiplier, map.numChestsMultiplier);
                originalCounts[map.GetInstanceID()] = counts;
            }

            var newSize = originalSize;
            var isBig = Rules.InLobby && map.eMap == EMap.Forest && map.mapType == EMapType.Tiles;
            if (isBig)
            {
                newSize = Mathf.RoundToInt(originalSize * sessionSize);
                if ((newSize - originalSize) % 2 != 0)
                {
                    newSize++; // Keep the parity the generator was made for
                }

                AreaFactor = (float)(newSize * newSize) / (originalSize * originalSize);
            }

            parameters.size = newSize;
            map.numShrinesMultiplier = counts.Shrines * AreaFactor;
            map.numChestsMultiplier = counts.Chests * AreaFactor;

            Plugin.Log.LogInfo($"[BigForest] {map.eMap}: grid {originalSize} -> {newSize}, objects x{AreaFactor:F2}");
        }

        private static float Sanitize(float size)
        {
            return float.IsFinite(size) ? Mathf.Clamp(size, MIN_SIZE, MAX_SIZE) : MIN_SIZE;
        }
    }

    [HarmonyPatch(typeof(MapGenerationController._GenerateMap_d__39))]
    internal static class BigForestGenerationPatches
    {
        /// <summary>
        /// First step of the generation, the tiles are not created yet
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(nameof(MapGenerationController._GenerateMap_d__39.MoveNext))]
        public static void MoveNext_Prefix(MapGenerationController._GenerateMap_d__39 __instance)
        {
            if (__instance.__1__state == 0)
            {
                BigForest.Apply();
            }
        }
    }

    [HarmonyPatch(typeof(RandomObjectPlacer))]
    internal static class BigForestObjectPatches
    {
        /// <summary>
        /// The game places a fixed amount of objects whatever the map size is.
        /// Unique objects are left alone.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(nameof(RandomObjectPlacer.RandomObjectSpawner))]
        public static void RandomObjectSpawner_Prefix(RandomMapObject __0, ref float __1)
        {
            if (BigForest.AreaFactor > 1f && __0 != null && __0.amount > 1)
            {
                __1 *= BigForest.AreaFactor;
            }
        }
    }
}
