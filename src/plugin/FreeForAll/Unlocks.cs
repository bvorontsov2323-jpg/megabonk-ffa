using Assets.Scripts._Data.ShopItems;
using Assets.Scripts.Inventory__Items__Pickups;
using Assets.Scripts.Managers;
using Assets.Scripts.Saves___Serialization.Progression.Achievements;
using Assets.Scripts.Saves___Serialization.Progression.Unlocks;
using HarmonyLib;
using MegabonkTogether.Configuration;

namespace MegabonkTogether.FreeForAll
{
    /// <summary>
    /// Everything is unlocked and enabled in netplay, whatever the save file and its toggles say.
    /// Nothing is written to the save.
    /// </summary>
    [HarmonyPatch(typeof(MyAchievements))]
    internal static class UnlockPatches
    {
        private static bool IsActive => ModConfig.UnlockEverything.Value && Rules.InLobby;

        /// <summary>
        /// Used to build the pools of a run. isEnabled is false for the unfinished content of the game.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyAchievements.IsAvailable))]
        public static bool IsAvailable_Prefix(UnlockableBase __0, ref bool __result)
        {
            if (__0 == null || !IsActive)
            {
                return true;
            }

            __result = __0.isEnabled;
            return false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(MyAchievements.IsPurchased))]
        public static void IsPurchased_Postfix(UnlockableBase __0, ref bool __result)
        {
            if (__0 != null && IsActive) __result = true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(MyAchievements.IsUnlocked), [typeof(UnlockableBase), typeof(string)], [ArgumentType.Normal, ArgumentType.Ref])]
        public static void IsUnlocked_Postfix(UnlockableBase __0, ref bool __result)
        {
            if (__0 != null && IsActive) __result = true;
        }
    }

    /// <summary>
    /// All the slots are open for everybody. The game gives 2 of each and sells the others in the shop.
    /// </summary>
    [HarmonyPatch(typeof(InventoryUtility))]
    internal static class SlotPatches
    {
        private const int ALL_SLOTS = 4; // GetNumMaxWeaponSlots and GetNumMaxTomeSlots, inlined in the game

        [HarmonyPostfix]
        [HarmonyPatch(nameof(InventoryUtility.GetNumAvailableWeaponSlots))]
        [HarmonyPatch(nameof(InventoryUtility.GetNumAvailableTomeSlots))]
        public static void AvailableSlots_Postfix(ref int __result)
        {
            if (ModConfig.UnlockEverything.Value && Rules.InLobby) __result = ALL_SLOTS;
        }
    }

    /// <summary>
    /// Everybody has all the refreshes, skips and banishes of the shop. Without any, the button is not even there.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory))]
    internal static class ChoiceToolPatches
    {
        [HarmonyPostfix]
        [HarmonyPatch(nameof(PlayerInventory.InitSkipRefreshBanish))]
        public static void InitSkipRefreshBanish_Postfix(PlayerInventory __instance)
        {
            if (!ModConfig.UnlockEverything.Value || !Rules.InLobby)
            {
                return;
            }

            __instance.refreshes += GetNotBought(EShopItem.Refresh);
            __instance.skips += GetNotBought(EShopItem.Skip);
            __instance.banishes += GetNotBought(EShopItem.Banish);
        }

        private static int GetNotBought(EShopItem item)
        {
            var data = DataManager.Instance?.GetShopItemData(item);
            return data == null ? 0 : System.Math.Max(0, data.GetMaxLevel() - data.GetLevel());
        }
    }
}
