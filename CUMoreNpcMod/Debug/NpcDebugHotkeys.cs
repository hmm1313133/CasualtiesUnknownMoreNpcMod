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
    private float _heartbeatTimer;

    public NpcDebugHotkeys(ManualLogSource log) => _log = log;

    public void Tick()
    {
        // 心跳日志：每5秒打印一次，确认Tick在运行
        _heartbeatTimer += Time.deltaTime;
        if (_heartbeatTimer >= 5f)
        {
            _heartbeatTimer = 0f;
            _log.LogInfo($"[Debug] Heartbeat - Tick running. WorldReady={NpcSpawnManager.WorldReady}, NPCs={NpcController.Count}");
        }

        if (Input.GetKeyDown(KeyCode.F7))
        {
            _log.LogInfo($"[Debug] F7 pressed! WorldReady={NpcSpawnManager.WorldReady}, NPCs={NpcController.Count}, FrameworkInit={Core.NpcFrameworkApi.IsInitialized}");
            NpcSpawnManager.ForceSpawn(3);
            _log.LogInfo($"[Debug] F7 done. NPCs={NpcController.Count}");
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
