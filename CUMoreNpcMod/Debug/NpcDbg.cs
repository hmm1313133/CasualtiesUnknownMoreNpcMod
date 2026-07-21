using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// 开发期详细诊断日志开关。由 BepInEx 配置 Debug.VerboseNpcLogs 控制（默认开），
/// 运行时 F10 切换。正式 release 前应默认关闭。
/// </summary>
public static class NpcDbg
{
    public static bool Enabled = true;

    private static readonly Dictionary<string, float> _throttle = new();

    public static void Log(string msg)
    {
        if (Enabled) Plugin.Log.LogInfo(msg);
    }

    /// <summary>按 key 节流的高频日志（同一 key 间隔 interval 秒最多一条）。</summary>
    public static void LogThrottled(string key, float interval, string msg)
    {
        if (!Enabled) return;
        var now = Time.time;
        if (_throttle.TryGetValue(key, out var t) && now - t < interval) return;
        _throttle[key] = now;
        Plugin.Log.LogInfo(msg);
    }
}
