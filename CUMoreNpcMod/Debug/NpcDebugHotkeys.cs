using BepInEx.Logging;
using CUMoreNpcMod.Controller;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// 调试热键：F10 切换详细诊断日志。
/// NPC 生成/清理/状态查看已由控制台命令（npcspawn/npcremove/npclist）与设置菜单替代。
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

        if (Input.GetKeyDown(KeyCode.F10))
        {
            NpcDbg.Enabled = !NpcDbg.Enabled;
            if (Plugin.VerboseLogsEntry != null)
                Plugin.VerboseLogsEntry.Value = NpcDbg.Enabled;
            _log.LogInfo($"[Debug] F10 - VerboseNpcLogs={(NpcDbg.Enabled ? "ON" : "OFF")}");
        }
    }
}
