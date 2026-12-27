using Assets.Scripts.Game.Spawning.New.Summoners;
using HarmonyLib;
using MegabonkTogether.FreeForAll;

/// <summary>
/// Everything changed since the last version. Sent into the running games by live.sh, Load and Unload are optional.
/// </summary>
internal static class LivePatch
{
    public static void Load() => LiveTuning.Override(enemies: 2f);

    public static void Unload() => LiveTuning.Override(enemies: 1f);
}

[HarmonyPatch(typeof(StageSummoner), nameof(StageSummoner.GetSummonInterval))]
internal static class SummonIntervalPatch
{
    public static void Postfix(ref float __result) => __result = 1.25f;
}
