using MegabonkTogether.Common;
using MegabonkTogether.Configuration;
using MegabonkTogether.Scripts;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// live.json of the "live" branch, written by live.sh
    /// </summary>
    internal class LivePatchInfo
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("base")]
        public string Base { get; set; } // The only version of the mod it fits

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } // Empty = take the current patch away

        [JsonPropertyName("note")]
        public string Note { get; set; }
    }

    /// <summary>
    /// Changes the mod while the game is running: a small dll with Harmony patches from the repository the updates come from.
    /// Every patch holds all the changes since the last version and replaces the previous patch.
    /// Turned off together with the updates (CheckForUpdates).
    /// </summary>
    internal static class LiveUpdater
    {
        private const string REPOSITORY = "bvorontsov2323-jpg/megabonk-ffa";
        private const string BRANCH = " refs/heads/live";
        private static readonly TimeSpan interval = TimeSpan.FromSeconds(15);
        private static readonly HttpClient httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };

        private static string lastCommit;
        private static HarmonyLib.Harmony harmony;
        private static Assembly assembly;

        public static int CurrentId { get; private set; }

        public static void Initialize()
        {
            if (!ModConfig.CheckForUpdates.Value) return;

            httpClient.DefaultRequestHeaders.Add("User-Agent", "MegabonkTogether-AutoUpdater");
            Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        await Check();
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogDebug($"[Live] {ex.Message}"); // Offline, next time
                    }

                    await Task.Delay(interval);
                }
            });
        }

        private static async Task Check()
        {
            // What git itself asks. Raw files by branch name are up to 5 minutes old, files of a commit never change.
            var refs = await httpClient.GetStringAsync($"https://github.com/{REPOSITORY}.git/info/refs?service=git-upload-pack");
            var line = refs.Split('\n').FirstOrDefault(l => l.EndsWith(BRANCH));
            if (line == null) return;

            var end = line.Length - BRANCH.Length;
            if (end < 40) return;

            var commit = line.Substring(end - 40, 40);
            if (commit == lastCommit || !commit.All(Uri.IsHexDigit)) return;

            var url = $"https://raw.githubusercontent.com/{REPOSITORY}/{commit}/";
            var info = JsonSerializer.Deserialize<LivePatchInfo>(await httpClient.GetStringAsync(url + "live.json"));
            byte[] dll = null;
            if (info.Base == MyPluginInfo.PLUGIN_VERSION && !string.IsNullOrEmpty(info.Sha256))
            {
                dll = await httpClient.GetByteArrayAsync(url + "live.dll");
                if (!Convert.ToHexString(SHA256.HashData(dll)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The patch is damaged");
                }
            }

            lastCommit = commit;
            MainThreadDispatcher.Enqueue(() => Apply(info, dll));
        }

        private static void Apply(LivePatchInfo info, byte[] dll)
        {
            if (dll == null)
            {
                if (assembly == null) return;

                Remove();
                Plugin.Log.LogInfo("[Live] Patch taken away");
                Show("Mod: live patch removed");
                return;
            }

            var previous = assembly;
            var previousId = CurrentId;
            try
            {
                var next = Assembly.Load(dll);
                Remove();
                Install(next, info.Id);
                Plugin.Log.LogInfo($"[Live] Patch {info.Id} is active: {info.Note}");
                Show($"Mod patched #{info.Id}: {info.Note}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Live] Patch {info.Id} failed, going back to {previousId}: {ex}");
                if (assembly == previous && previous != null) return; // Not even loaded

                Remove();
                if (previous != null) Install(previous, previousId);
                Show($"Mod: patch #{info.Id} failed");
            }
        }

        private static void Install(Assembly patch, int id)
        {
            assembly = patch;
            CurrentId = id;
            harmony = new HarmonyLib.Harmony($"{MyPluginInfo.PLUGIN_GUID}.live.{id}");
            harmony.PatchAll(patch);
            Call(patch, "Load");
        }

        private static void Remove()
        {
            if (assembly == null) return;

            try
            {
                Call(assembly, "Unload");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Live] {ex}");
            }

            harmony.UnpatchSelf();
            harmony = null;
            assembly = null;
            CurrentId = 0;
        }

        private static void Call(Assembly patch, string method)
        {
            patch.GetType("LivePatch")?.GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null);
        }

        private static void Show(string text)
        {
            try
            {
                var feed = UnityEngine.Object.FindObjectOfType<ServerFeed>();
                if (feed != null) feed.SetFeed(text, 8f, null);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Live] {ex.Message}");
            }
        }
    }
}
