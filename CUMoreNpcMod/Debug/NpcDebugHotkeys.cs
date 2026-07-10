using BepInEx.Logging;
using CUMoreNpcMod.Controller;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// 调试热键：F7强制生成NPC，F8清理NPC，F9打印状态。
/// </summary>
public sealed class NpcDebugHotkeys
{
    private readonly ManualLogSource _log;

    public NpcDebugHotkeys(ManualLogSource log) => _log = log;

    public void Tick()
    {
        if (Input.GetKeyDown(KeyCode.F7))
        {
            _log.LogInfo("[Debug] F7 - force spawning NPCs...");
            NpcSpawnManager.ForceSpawn(3);
        }

        if (Input.GetKeyDown(KeyCode.F8))
        {
            _log.LogInfo("[Debug] F8 - clearing all NPCs...");
            NpcSpawnManager.OnWorldUnloaded();
        }

        if (Input.GetKeyDown(KeyCode.F9))
        {
            _log.LogInfo($"[Debug] F9 - Active NPCs: {NpcController.Count}, WorldReady: {NpcSpawnManager.WorldReady}");
            foreach (var npc in NpcController.Instances)
            {
                var pos = npc.Body != null ? npc.Body.transform.position.ToString() : "null";
                _log.LogInfo($"  - {npc.Definition.Key} alive={npc.IsAlive} pos={pos}");
            }
        }
    }
}
