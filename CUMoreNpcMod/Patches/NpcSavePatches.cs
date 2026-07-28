using CUMoreNpcMod.Ecology;
using HarmonyLib;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 原生存档桥接：SaveSystem 只保存玩家，NPC 由 Mod 侧 save.npcs.sv 补齐。
/// SaveGame 后捕获全部存活 NPC；TryLoadGame 成功消费原生存档后接管 NPC 快照，
/// 待世界就绪（EcologyRuntime.OnWorldReady）时重建。
/// </summary>
public static class NpcSavePatches
{
    [HarmonyPatch(typeof(SaveSystem), nameof(SaveSystem.SaveGame))]
    public static class SaveGame_Patch
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            NpcSaveService.CaptureAndSave();
        }
    }

    [HarmonyPatch(typeof(SaveSystem), nameof(SaveSystem.TryLoadGame))]
    public static class TryLoadGame_Patch
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            NpcSaveService.OnGameLoaded();
        }
    }
}
