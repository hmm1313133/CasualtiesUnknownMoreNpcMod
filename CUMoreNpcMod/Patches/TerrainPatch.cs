using CUMoreNpcMod.Behavior;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// Fix 5.1/5.5: 地形变化自动失效缓存。
/// Harmony patch WorldGeneration.SetBlock/SetBlockNoUpdate，
/// 标记对应TileCache分块为dirty并清除路径缓存。
/// 解决玩家挖洞/建墙后NPC按旧缓存路径移动的问题。
/// </summary>
public static class TerrainPatch
{
    [HarmonyPatch(typeof(WorldGeneration), nameof(WorldGeneration.SetBlock))]
    public static class SetBlock_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Vector2Int pos)
        {
            NpcPathfinder.InvalidateRegion(pos.x, pos.y);
            WorldGrid.InvalidateCell(pos.x, pos.y);
        }
    }

    [HarmonyPatch(typeof(WorldGeneration), nameof(WorldGeneration.SetBlockNoUpdate))]
    public static class SetBlockNoUpdate_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Vector2Int pos)
        {
            NpcPathfinder.InvalidateRegion(pos.x, pos.y);
            WorldGrid.InvalidateCell(pos.x, pos.y);
        }
    }
}
