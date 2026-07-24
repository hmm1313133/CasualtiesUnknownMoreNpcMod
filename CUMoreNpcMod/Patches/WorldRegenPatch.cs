using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using HarmonyLib;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 世界重建（钻舱下楼/控制台 skiplayer 调 RegenerateWorld，同场景不重载，
/// 见 DrillPod.cs:24 / WorldGeneration.cs:1072）时清理全部 NPC 与寻路缓存。
/// 缺失此补丁的后果（运行时日志实证）：NPC 滞留旧层坐标被埋进新生成的岩层、
/// TileCache/RegionGraph 数据陈旧 → 全图寻路失败（5格也 pathfail）→ 全员锚定鬼畜。
/// Prefix 在协程创建时触发（地形尚未改动），随后 Plugin 重新武装 world-ready 检测，
/// 等 generatingWorld=false 后重新初始生成。
/// </summary>
[HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
internal static class WorldRegenPatch
{
    private static void Prefix()
    {
        global::CUMoreNpcMod.Plugin.Log.LogInfo("[WorldRegen] RegenerateWorld detected: freezing ecology and cleaning old world state.");
        global::CUMoreNpcMod.Plugin.NotifyWorldRegenerationStarted();
        NpcSpawnManager.OnWorldUnloaded();
        NpcPathfinder.ClearAllCaches();
    }
}
