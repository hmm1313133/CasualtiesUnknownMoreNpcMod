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
        // 心跳日志：降级为 LogDebug（默认不刷屏，需排查时开 Debug 日志级别）
        _heartbeatTimer += Time.deltaTime;
        if (_heartbeatTimer >= 5f)
        {
            _heartbeatTimer = 0f;
            _log.LogDebug($"[Debug] Heartbeat - Tick running. WorldReady={NpcSpawnManager.WorldReady}, NPCs={NpcController.Count}");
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

        if (Input.GetKeyDown(KeyCode.F10))
        {
            NpcDbg.Enabled = !NpcDbg.Enabled;
            if (Plugin.VerboseLogsEntry != null)
                Plugin.VerboseLogsEntry.Value = NpcDbg.Enabled;
            _log.LogInfo($"[Debug] F10 - VerboseNpcLogs={(NpcDbg.Enabled ? "ON" : "OFF")}");
        }
    }
}
