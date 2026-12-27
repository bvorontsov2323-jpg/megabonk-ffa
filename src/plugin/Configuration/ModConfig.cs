using BepInEx.Configuration;
using UnityEngine;

namespace MegabonkTogether.Configuration
{
    public static class ModConfig
    {
        private static ConfigFile configFile;

        // DEV_URL is "ws://127.0.0.1:5000"

        public static ConfigEntry<string> PlayerName { get; private set; }
        public static ConfigEntry<bool> CheckForUpdates { get; private set; }
        public static ConfigEntry<string> ServerUrl { get; private set; }
        public static ConfigEntry<uint> RDVServerPort { get; private set; }
        public static ConfigEntry<bool> ShowChangelog { get; private set; }
        public static ConfigEntry<string> PreviousVersion { get; private set; }
        public static ConfigEntry<bool> AllowSavesDuringNetplay { get; private set; }
        public static ConfigEntry<bool> EnabledSharedExperience { get; private set; }

        public static ConfigEntry<float> ForestSize { get; private set; }
        public static ConfigEntry<bool> UnlockEverything { get; private set; }
        public static ConfigEntry<bool> EndlessRun { get; private set; }
        public static ConfigEntry<float> EndlessGrowth { get; private set; }
        public static ConfigEntry<bool> InstantChests { get; private set; }
        public static ConfigEntry<bool> ChoicesOnTop { get; private set; }
        public static ConfigEntry<float> ChoicesScale { get; private set; }
        public static ConfigEntry<float> ChoicesTopMargin { get; private set; }
        public static ConfigEntry<KeyCode> RefreshKey { get; private set; }
        public static ConfigEntry<KeyCode> SkipKey { get; private set; }
        public static ConfigEntry<KeyCode> BanishKey { get; private set; }
        public static ConfigEntry<KeyCode> FreeMouseKey { get; private set; }

        public static void Initialize(ConfigFile config)
        {
            configFile = config;

            PlayerName = config.Bind(
                "Player",
                "PlayerName",
                "Player",
                "Your display name shown to other players. Please be respectful!"
            );
            CheckForUpdates = config.Bind(
                "Updates",
                "CheckForUpdates",
                true,
                "Check for updates on startup . Recommend leaving this enabled"
            );
            ServerUrl = config.Bind(
                "Network",
                "ServerUrl",
                "wss://megabonk-together-matchmaking.balatro-vs-matchmaking.eu",
                "The URL of the matchmaking server. Do not change this unless you know what you're doing (e.g. for self-hosting). Use ws://127.0.0.1:5000 on localhost for testing purpose"
            );
            RDVServerPort = config.Bind(
                "Network",
                "RDVServerPort",
                (uint)5678,
                "The port of the relay server. Do not change this unless you know what you're doing"
            );
            ShowChangelog = config.Bind(
                "Updates",
                "ShowChangelog",
                false,
                "Internal flag to show changelog after an update. Do not modify manually."
            );
            PreviousVersion = config.Bind(
                "Updates",
                "PreviousVersion",
                "",
                "Internal flag to store the previous version before an update. Do not modify manually."
            );
            AllowSavesDuringNetplay = config.Bind(
                "Gameplay",
                "AllowSavesDuringNetplay",
                false,
                "Allow game saves during netplay sessions."
            );
            EnabledSharedExperience = config.Bind(
                "Gameplay",
                "EnabledSharedExperience",
                false,
                "Enable Host experience (Same XP and pause enabled). Disable for no pause and separate XP."
            );
            EnabledSharedExperience.Value = false; // Free for all only

            ForestSize = config.Bind("FreeForAll", "ForestSize", 1.5f, "Side of the forest compared to the normal one, from 1 to 2.5 (1.5 = 2.25 times more ground). The value of the host is used for everyone.");
            UnlockEverything = config.Bind("FreeForAll", "UnlockEverything", true, "Everything is unlocked during netplay. The save file is not changed.");
            EndlessRun = config.Bind("FreeForAll", "EndlessRun", true, "No final swarm and no final boss, the run goes on until everybody is dead. The value of the host is used for everyone.");
            EndlessGrowth = config.Bind("FreeForAll", "EndlessGrowth", 0.125f, "How fast enemies get stronger after the normal duration of the stage, compared to the final swarm of the game (0 to 1). 0.125 = 8 times slower. The value of the host is used for everyone.");
            InstantChests = config.Bind("FreeForAll", "InstantChests", true, "Get the item of a chest at once, without the opening window.");
            ChoicesOnTop = config.Bind("Choices", "ChoicesOnTop", true, "Show level ups and other choices at the top of the screen, pick with the number keys while running.");
            ChoicesScale = config.Bind("Choices", "Scale", 0.55f, "Size of the choices, from 0.3 to 1.");
            ChoicesTopMargin = config.Bind("Choices", "TopMargin", 10f, "Distance from the top of the screen. Can be negative.");
            RefreshKey = config.Bind("Choices", "RefreshKey", KeyCode.Z, "Refresh the upgrades.");
            SkipKey = config.Bind("Choices", "SkipKey", KeyCode.X, "Skip the level up or leave the shop.");
            BanishKey = config.Bind("Choices", "BanishKey", KeyCode.B, "Banish: press it, then the number of the upgrade.");
            FreeMouseKey = config.Bind("Choices", "FreeMouseKey", KeyCode.LeftAlt, "Hold to get the mouse cursor and click on a choice.");
        }

        public static void Save()
        {
            configFile?.Save();
        }
    }
}
