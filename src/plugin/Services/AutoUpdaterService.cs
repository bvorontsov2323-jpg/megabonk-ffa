using BepInEx;
using BepInEx.Logging;
using MegabonkTogether.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace MegabonkTogether.Common
{
    /// <summary>
    /// version.json of the "release" branch, written by release.sh
    /// </summary>
    public class ReleaseInfo
    {
        [JsonPropertyName("version")]
        public string Version { get; set; }

        [JsonPropertyName("file")]
        public string File { get; set; }

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; }
    }

    public interface IAutoUpdaterService
    {
        public void Initialize();
        Task<bool> CheckAndUpdate();
        bool IsAnUpdateAvailable();
        string GetDownloadedVersion();
        public void ApplyUpdateOnExit();
        public bool IsCustomBuild();
        public Task EnsureChangelogExists(string version, string pluginDirectory);
    }

    /// <summary>
    /// Downloads a new version next to the plugins and swaps the files when the game quits.
    /// Done in process, the batch file and powershell of the original updater do not work with Proton.
    /// </summary>
    public class AutoUpdaterService : IAutoUpdaterService
    {
        private const string RELEASE_URL = "https://raw.githubusercontent.com/bvorontsov2323-jpg/megabonk-ffa/release/";
        private const string MAIN_DLL = "MegabonkTogether.dll";
        private static readonly TimeSpan UPDATE_CHECK_COOLDOWN = TimeSpan.FromMinutes(5);

        private static readonly HttpClient httpClient = new() { Timeout = TimeSpan.FromSeconds(60) };

        // Outside of the plugins folder, BepInEx would load a second copy of the mod from there
        private static readonly string workDirectory = Path.Combine(Paths.BepInExRootPath, "ffa-update");
        private static readonly string newDirectory = Path.Combine(workDirectory, "new");
        private static readonly string oldDirectory = Path.Combine(workDirectory, "old");

        private readonly ManualLogSource logger;
        private readonly object checkLock = new();
        private Task<bool> currentCheck;
        private DateTime lastUpdateCheck = DateTime.MinValue;
        private volatile bool isUpdateAvailable;
        private string downloadedVersion = "";

        public AutoUpdaterService(ManualLogSource logger)
        {
            this.logger = logger;
        }

        static AutoUpdaterService()
        {
            httpClient.DefaultRequestHeaders.Add("User-Agent", "MegabonkTogether-AutoUpdater");
        }

        /// <summary>
        /// Remove what the previous update left
        /// </summary>
        public void Initialize()
        {
            try
            {
                if (Directory.Exists(workDirectory)) Directory.Delete(workDirectory, true);
            }
            catch (Exception ex)
            {
                logger.LogWarning($"[Updater] Could not clean up: {ex.Message}");
            }
        }

        public bool IsAnUpdateAvailable() => isUpdateAvailable;

        public bool IsCustomBuild() => false;

        public string GetDownloadedVersion() => downloadedVersion;

        /// <summary>
        /// The check at startup and the one of the main menu share the same download
        /// </summary>
        public Task<bool> CheckAndUpdate()
        {
            lock (checkLock)
            {
                if (isUpdateAvailable || !Configuration.ModConfig.CheckForUpdates.Value)
                {
                    return Task.FromResult(isUpdateAvailable);
                }

                if (currentCheck is { IsCompleted: false })
                {
                    return currentCheck;
                }

                if (DateTime.UtcNow - lastUpdateCheck < UPDATE_CHECK_COOLDOWN)
                {
                    return Task.FromResult(false);
                }

                lastUpdateCheck = DateTime.UtcNow;
                currentCheck = Task.Run(Check);
                return currentCheck;
            }
        }

        private async Task<bool> Check()
        {
            try
            {
                var release = JsonSerializer.Deserialize<ReleaseInfo>(await httpClient.GetStringAsync(RELEASE_URL + "version.json"));
                if (new Version(release.Version) <= new Version(MyPluginInfo.PLUGIN_VERSION))
                {
                    logger.LogInfo($"[Updater] {MyPluginInfo.PLUGIN_VERSION} is the latest version");
                    return false;
                }

                logger.LogInfo($"[Updater] Downloading {release.Version} (current: {MyPluginInfo.PLUGIN_VERSION})");
                var archive = await httpClient.GetByteArrayAsync(RELEASE_URL + Uri.EscapeDataString(release.File));
                if (!Convert.ToHexString(SHA256.HashData(archive)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The downloaded file is damaged");
                }

                if (Directory.Exists(newDirectory)) Directory.Delete(newDirectory, true);
                Directory.CreateDirectory(newDirectory);
                using (var zip = new ZipArchive(new MemoryStream(archive)))
                {
                    zip.ExtractToDirectory(newDirectory); // Refuses paths outside of the folder
                }

                if (!File.Exists(Path.Combine(newDirectory, MAIN_DLL)))
                {
                    throw new InvalidDataException($"{MAIN_DLL} is missing in the update");
                }

                downloadedVersion = release.Version;
                isUpdateAvailable = true;
                logger.LogInfo($"[Updater] {release.Version} is ready, it is installed when the game quits");
                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning($"[Updater] No update: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Loaded files cannot be overwritten but can be moved away. Everything is put back if one of them fails.
        /// </summary>
        public void ApplyUpdateOnExit()
        {
            if (!isUpdateAvailable) return;

            isUpdateAvailable = false;
            var pluginDirectory = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
            var undo = new Stack<Action>();

            try
            {
                foreach (var source in Directory.GetFiles(newDirectory, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(newDirectory, source);
                    var target = Path.Combine(pluginDirectory, relative);
                    var old = Path.Combine(oldDirectory, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    Directory.CreateDirectory(Path.GetDirectoryName(old));

                    if (File.Exists(target))
                    {
                        File.Move(target, old, true);
                        undo.Push(() => File.Move(old, target, true));
                    }

                    File.Move(source, target);
                    undo.Push(() => File.Delete(target));
                }

                logger.LogInfo($"[Updater] Installed {downloadedVersion}");
            }
            catch (Exception ex)
            {
                logger.LogError($"[Updater] Could not install {downloadedVersion}, keeping {MyPluginInfo.PLUGIN_VERSION}: {ex}");
                while (undo.Count > 0)
                {
                    try { undo.Pop()(); }
                    catch (Exception undoException) { logger.LogError($"[Updater] {undoException.Message}"); }
                }

                return;
            }

            try
            {
                Configuration.ModConfig.PreviousVersion.Value = MyPluginInfo.PLUGIN_VERSION;
                Configuration.ModConfig.ShowChangelog.Value = true;
                Configuration.ModConfig.Save();
            }
            catch (Exception ex)
            {
                logger.LogWarning($"[Updater] The changelog will not be shown: {ex.Message}");
            }
        }

        public Task EnsureChangelogExists(string version, string pluginDirectory) => Task.CompletedTask; // Part of every update
    }
}
