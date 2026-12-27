using System;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// Numbers of the host which can be changed during a run: BepInEx/config/ffa-live.cfg, lines like "Enemies = 1.5".
    /// Without the file everything is normal. Only numbers the host alone decides belong here, nothing is sent to the others.
    /// </summary>
    internal static class LiveTuning
    {
        private static readonly string path = Path.Combine(BepInEx.Paths.ConfigPath, "ffa-live.cfg");
        private static DateTime lastWrite;

        public static float Enemies { get; private set; } = 1f; // How many are wanted on the map
        public static float SpawnSpeed { get; private set; } = 1f; // How fast they come
        public static float GroupShare { get; private set; } = EnemyBudget.SHARE_IN_GROUP;
        public static int MaxEnemies { get; private set; } // 0 = the usual cap

        public static void Refresh()
        {
            try
            {
                var write = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
                if (write == lastWrite) return;

                var lines = write == default ? [] : File.ReadAllLines(path);
                lastWrite = write;
                Enemies = Read(lines, nameof(Enemies), 1f, 0f, 10f);
                SpawnSpeed = Read(lines, nameof(SpawnSpeed), 1f, 0f, 10f);
                GroupShare = Read(lines, nameof(GroupShare), EnemyBudget.SHARE_IN_GROUP, 0f, 1f);
                MaxEnemies = (int)Read(lines, nameof(MaxEnemies), 0f, 0f, 1000f);
                Plugin.Log.LogInfo(FormattableString.Invariant($"[LiveTuning] Enemies {Enemies}, SpawnSpeed {SpawnSpeed}, GroupShare {GroupShare}, MaxEnemies {MaxEnemies}"));
            }
            catch (IOException)
            {
                // Being written, next time
            }
        }

        /// <summary>
        /// For live patches, the file wins when it is written later
        /// </summary>
        public static void Override(float? enemies = null, float? spawnSpeed = null, float? groupShare = null, int? maxEnemies = null)
        {
            Enemies = enemies ?? Enemies;
            SpawnSpeed = spawnSpeed ?? SpawnSpeed;
            GroupShare = groupShare ?? GroupShare;
            MaxEnemies = maxEnemies ?? MaxEnemies;
        }

        private static float Read(string[] lines, string name, float normal, float min, float max)
        {
            foreach (var line in lines)
            {
                var parts = line.Split('=');
                if (parts.Length != 2 || !parts[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value)) return Mathf.Clamp(value, min, max);
            }

            return normal;
        }
    }
}
