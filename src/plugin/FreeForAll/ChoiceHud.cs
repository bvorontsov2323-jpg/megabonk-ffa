using Assets.Scripts.Inventory__Items__Pickups.Chests;
using Assets.Scripts.Inventory__Items__Pickups.Interactables;
using Assets.Scripts.Inventory__Items__Pickups.Items;
using Assets.Scripts.Managers;
using Assets.Scripts.UI.InGame.Levelup;
using Assets.Scripts.UI.InGame.Rewards;
using HarmonyLib;
using MegabonkTogether.Configuration;
using MegabonkTogether.Helpers;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using NativeInput = BepInEx.Unity.IL2CPP.UnityEngine.Input;
using NativeKeyCode = BepInEx.Unity.IL2CPP.UnityEngine.KeyCode;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// Every choice (level up, shrines, moai, shady guy, microwave) is a small panel at the top of the screen.
    /// The player keeps running and aiming, and picks with the number keys.
    /// </summary>
    internal static class ChoiceHud
    {
        private const float OPEN_DELAY = 0.25f; // Prevent picking by accident when several choices are chained

        private static readonly KeyCode[] numberKeys =
        [
            KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4, KeyCode.Alpha5,
            KeyCode.Alpha6, KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9, KeyCode.Alpha0
        ];

        private static readonly HashSet<KeyCode> heldKeys = [];
        private static int currentWindow = 0;
        private static float openedAt;
        private static bool isPicking;
        private static bool navigationDisabled;
        private static bool isOverlayHidden;

        /// <summary>
        /// The hud is used in netplay with keyboard and mouse. A controller keeps the normal windows, it has no number keys.
        /// </summary>
        public static bool IsEnabled =>
            ModConfig.ChoicesOnTop.Value
            && Rules.InRun
            && !MyInputManager.IsUsingController();

        public static KeyCode SimulatedKey { get; set; } = KeyCode.None; // SelfTest

        private static bool IsMouseFree => IsHeld(ModConfig.FreeMouseKey.Value);

        /// <summary>
        /// Space and Enter also press the focused button, but they are used to play here
        /// </summary>
        public static bool CanPick => isPicking || IsMouseFree || !IsShown();

        /// <summary>
        /// A choice is on screen and nothing else (pause, map...) is opened over it
        /// </summary>
        public static bool IsShown()
        {
            if (!IsEnabled)
            {
                return false;
            }

            var windows = UiManager.Instance?.encounterWindows;
            if (windows == null || !windows.encounterInProgress || windows.activeEncounterWindow == null)
            {
                return false;
            }

            var active = WindowManager.activeWindow;
            return active == null || active.transform.IsChildOf(windows.activeEncounterWindow.transform) || active.transform.IsChildOf(windows.transform);
        }

        public static bool WantsLockedCursor() => IsShown() && !IsMouseFree;

        public static void Tick(EncounterWindows windows)
        {
            if (!IsShown())
            {
                if (isOverlayHidden && !IsEnabled) SetOverlay(windows, true); // Normal windows with a controller
                Leave();
                return;
            }

            var window = windows.activeEncounterWindow;
            if (window.GetInstanceID() != currentWindow)
            {
                currentWindow = window.GetInstanceID();
                openedAt = Time.unscaledTime;
                HideBackground(window);
            }

            SetNavigation(false);
            RefreshCursor();
            SetOverlay(windows, false);
            SetSelectionFrame(IsMouseFree);

            if (!IsMouseFree && ButtonManager.GetCurrentButton() != null)
            {
                ButtonManager.SetNull(); // Remove the selection frame, there is nothing to focus with number keys
            }

            var levelup = window.GetComponent<LevelupScreen>();
            var generic = window.GetComponent<EncounterUi>();
            var microwave = window.GetComponent<MicrowaveUi>();

            MoveToTop(levelup != null ? levelup.window.transform : window.transform);

            var canPick = Time.unscaledTime - openedAt > OPEN_DELAY;
            if (levelup != null) TickLevelup(levelup, canPick);
            else if (generic != null) TickGeneric(generic, canPick);
            else if (microwave != null) TickMicrowave(microwave, canPick);
        }

        private static void TickLevelup(LevelupScreen screen, bool canPick)
        {
            var hint = "";
            if (IsVisible(screen.b_refresh)) hint += $"  [{ModConfig.RefreshKey.Value}] refresh";
            if (IsVisible(screen.b_banish)) hint += $"  [{ModConfig.BanishKey.Value}] banish";
            if (IsVisible(screen.b_skip) || IsVisible(screen.b_leave)) hint += $"  [{ModConfig.SkipKey.Value}] skip";
            AddHint(screen.t_title, hint);

            var buttons = screen.upgradePicker.buttons;
            var picked = -1;
            for (var i = 0; i < buttons.Length && i < numberKeys.Length; i++)
            {
                var button = buttons[i];
                if (!IsVisible(button)) continue;

                AddNumber(button.t_name, i);
                if (IsPressed(numberKeys[i])) picked = i;
            }

            var refresh = IsPressed(ModConfig.RefreshKey.Value);
            var banish = IsPressed(ModConfig.BanishKey.Value);
            var skip = IsPressed(ModConfig.SkipKey.Value);
            if (!canPick) return;

            if (picked >= 0)
            {
                Pick(() => buttons[picked].SelectUpgrade());
            }
            else if (refresh && IsVisible(screen.b_refresh))
            {
                Pick(screen.Refresh);
            }
            else if (banish && IsVisible(screen.b_banish))
            {
                if (screen.upgradePicker.banishMode) Pick(screen.upgradePicker.StopBanishMode);
                else Pick(screen.StartBanish);
            }
            else if (skip && IsVisible(screen.b_leave))
            {
                Pick(screen.Leave);
            }
            else if (skip && IsVisible(screen.b_skip))
            {
                Pick(screen.Skip);
            }
        }

        private static void TickGeneric(EncounterUi ui, bool canPick)
        {
            EncounterButton picked = null;
            var number = 0;

            // Only one of the two lists is visible, the decline button is in it too
            foreach (var list in new[] { ui.rarityButtons, ui.genericButtons })
            {
                if (list == null) continue;

                foreach (var button in list)
                {
                    if (!IsVisible(button) || number >= numberKeys.Length) continue;

                    AddNumber(button.t_description, number);
                    if (IsPressed(numberKeys[number])) picked = button;
                    number++;
                }
            }

            if (canPick && picked != null)
            {
                Pick(picked.OnClick);
            }
        }

        private static void TickMicrowave(MicrowaveUi ui, bool canPick)
        {
            MicrowaveItemButton picked = null;
            var number = 0;

            foreach (var button in ui.itemPrefabs)
            {
                if (!IsVisible(button) || number >= numberKeys.Length) continue;
                if (IsPressed(numberKeys[number])) picked = button;
                number++;
            }

            var close = IsPressed(ModConfig.SkipKey.Value);
            AddHint(ui.t_price, $"  [1-{Math.Max(number, 1) % 10}] pick  [{ModConfig.SkipKey.Value}] close");
            if (!canPick) return;

            if (picked != null) Pick(picked.SelectUpgrade);
            else if (close) Pick(ui.CloseScreen);
        }

        private static void Pick(Action action)
        {
            isPicking = true;
            try
            {
                action();
            }
            finally
            {
                isPicking = false;
                openedAt = Time.unscaledTime; // The next choice of the queue may reuse the same window
            }
        }

        private static void Leave()
        {
            currentWindow = 0;
            if (navigationDisabled)
            {
                SetNavigation(true);
                SetSelectionFrame(true);
                WindowManager.RefreshCursor();
            }
        }

        private static void SetNavigation(bool isEnabled)
        {
            var eventSystem = EventSystem.current;
            if (eventSystem != null)
            {
                eventSystem.sendNavigationEvents = isEnabled;
            }

            navigationDisabled = !isEnabled;
        }

        /// <summary>
        /// The game only turns the camera while the cursor is locked
        /// </summary>
        private static void RefreshCursor()
        {
            var isLocked = WantsLockedCursor();
            var lockState = isLocked ? CursorLockMode.Locked : CursorLockMode.None;
            if (Cursor.lockState != lockState)
            {
                Cursor.lockState = lockState;
                Cursor.visible = !isLocked;
            }
        }

        /// <summary>
        /// Disable the fullscreen images darkening the game
        /// </summary>
        private static void HideBackground(BaseEncounterWindow window)
        {
            var root = window.transform.root.GetComponentInChildren<RectTransform>();
            if (root == null) return;

            var screen = root.rect.size;
            foreach (var graphic in Il2CppFindHelper.RuntimeGetComponentsInChildren<Graphic>(window))
            {
                var size = graphic.rectTransform.rect.size;
                if (size.x >= screen.x * 0.9f && size.y >= screen.y * 0.9f && graphic.GetComponent<MyButton>() == null)
                {
                    Plugin.Log.LogDebug($"[ChoiceHud] Hiding background {graphic.name} of {window.name}");
                    graphic.enabled = false;
                }
            }

            var levelup = window.GetComponent<LevelupScreen>();
            if (levelup != null)
            {
                levelup.effects?.SetActive(false);
                levelup.upgradeInventoryUi?.gameObject.SetActive(false);
            }

            window.GetComponent<EncounterUi>()?.particles?.SetActive(false);
        }

        /// <summary>
        /// Inventory and stats on both sides, too big to run with them on screen. The pause menu has them too.
        /// </summary>
        private static void SetOverlay(EncounterWindows windows, bool isVisible)
        {
            var overlay = windows.transform.Find("InventoryOverlay");
            if (overlay != null && overlay.gameObject.activeSelf != isVisible)
            {
                overlay.gameObject.SetActive(isVisible);
            }

            isOverlayHidden = !isVisible;
        }

        /// <summary>
        /// The white corners around the focused button, useless with number keys
        /// </summary>
        private static void SetSelectionFrame(bool isVisible)
        {
            var arrow = SelectionArrow.Instance;
            if (arrow != null && arrow.gameObject.activeSelf != isVisible)
            {
                arrow.gameObject.SetActive(isVisible);
            }
        }

        private static void MoveToTop(Transform transform)
        {
            var rect = transform.GetComponent<RectTransform>();
            var parent = transform.parent?.GetComponent<RectTransform>();
            if (rect == null || parent == null) return;

            var scale = Mathf.Clamp(ModConfig.ChoicesScale.Value, 0.3f, 1f);
            rect.localScale = new Vector3(scale, scale, 1f);

            // Pivot and anchors are unknown, so move by the difference between the wanted and the current place
            var local = rect.rect;
            var center = rect.localPosition.x + local.center.x * scale;
            var top = rect.localPosition.y + local.yMax * scale;
            var wantedTop = parent.rect.yMax - ModConfig.ChoicesTopMargin.Value;
            rect.localPosition += new Vector3(parent.rect.center.x - center, wantedTop - top, 0f);
        }

        private static void AddNumber(TMPro.TextMeshProUGUI text, int index)
        {
            if (text == null) return;

            var prefix = $"[{(index + 1) % 10}] ";
            var current = text.text ?? "";
            if (!current.StartsWith(prefix)) text.text = prefix + current;
        }

        private static void AddHint(TMPro.TextMeshProUGUI text, string hint)
        {
            if (text == null || hint.Length == 0) return;

            const string marker = "<size=60%>";
            var current = text.text ?? "";
            var start = current.IndexOf(marker, StringComparison.Ordinal);
            var wanted = (start >= 0 ? current[..start] : current) + marker + hint + "</size>";
            if (current != wanted) text.text = wanted;
        }

        private static bool IsVisible(Component component)
        {
            return component != null && component.gameObject.activeInHierarchy;
        }

        private static bool IsHeld(KeyCode key)
        {
            return key != KeyCode.None && (key == SimulatedKey || NativeInput.GetKeyInt((NativeKeyCode)(int)key));
        }

        /// <summary>
        /// Only true on the first frame, BepInEx has no GetKeyDown
        /// </summary>
        private static bool IsPressed(KeyCode key)
        {
            if (!IsHeld(key))
            {
                heldKeys.Remove(key);
                return false;
            }

            return heldKeys.Add(key);
        }
    }

    [HarmonyPatch(typeof(WindowManager))]
    internal static class ChoiceHudCursorPatches
    {
        [HarmonyPrefix]
        [HarmonyPatch(nameof(WindowManager.RefreshCursor))]
        public static bool RefreshCursor_Prefix()
        {
            if (!ChoiceHud.WantsLockedCursor())
            {
                return true;
            }

            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
            return false;
        }
    }

    /// <summary>
    /// Ignore picks which do not come from the number keys or a free mouse
    /// </summary>
    [HarmonyPatch]
    internal static class ChoiceHudPickPatches
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(UpgradeButton), nameof(UpgradeButton.SelectUpgrade));
            yield return AccessTools.Method(typeof(LevelupScreen), nameof(LevelupScreen.Refresh));
            yield return AccessTools.Method(typeof(LevelupScreen), nameof(LevelupScreen.Skip));
            // Not LevelupScreen.Leave: it is the same native function as CloseLevelupScreen
            yield return AccessTools.Method(typeof(LevelupScreen), nameof(LevelupScreen.StartBanish));
            yield return AccessTools.Method(typeof(EncounterUi), nameof(EncounterUi.ChooseOffer));
        }

        [HarmonyPrefix]
        public static bool Pick_Prefix()
        {
            return ChoiceHud.CanPick;
        }
    }

    /// <summary>
    /// Chests give their item at once, the item feed of the game shows it on the side
    /// </summary>
    internal static class InstantChests
    {
        public static bool IsEnabled =>
            ModConfig.InstantChests.Value
            && Rules.InRun;

        public static bool TryOpen(EEncounter encounter)
        {
            if (!IsEnabled)
            {
                return false;
            }

            switch (encounter)
            {
                case EEncounter.ChestNormal:
                case EEncounter.ChestFree:
                case EEncounter.ChestEvil:
                case EEncounter.ChestFreeCrypt:
                case EEncounter.ChestGhost:
                    ChestUtility.OpenChestNoAnimation(ChestUtility.EncounterToChestType(encounter));
                    return true;
                default:
                    return false;
            }
        }
    }

    [HarmonyPatch(typeof(InteractableChest))]
    internal static class InstantChestPatches
    {
        /// <summary>
        /// Same thing the game does when "skip chest animation" is on in the settings
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(nameof(InteractableChest.OpenChestImplementation))]
        public static bool OpenChestImplementation_Prefix(InteractableChest __instance)
        {
            if (!InstantChests.IsEnabled)
            {
                return true;
            }

            ChestUtility.OpenChestNoAnimation(__instance.chestType);
            __instance.OnChestWindowClose();
            return false;
        }
    }

    /// <summary>
    /// Write the name of every item we get on the side, even if the item feed is off in the settings of the game
    /// </summary>
    [HarmonyPatch(typeof(ServerFeed))]
    internal static class ItemFeedPatches
    {
        [HarmonyPrefix]
        [HarmonyPatch(nameof(ServerFeed.OnItemAdded))]
        public static bool OnItemAdded_Prefix(ServerFeed __instance, EItem __0)
        {
            if (!Rules.InRun)
            {
                return true;
            }

            if (Plugin.CAN_SEND_MESSAGES) // False when the item goes to another player
            {
                var item = DataManager.Instance.GetItem(__0);
                __instance.SetFeed($"+ {item.GetName()}", 5f, item.GetIcon());
            }

            return false;
        }
    }
}
