using System;
using System.Linq;
using CUMoreNpcMod.Core.Multiplayer;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// 联机互操作门面（架构评估 §B）。对外 API 与旧 KrokMP 版本保持一致，调用方无需改动；
/// 内部委托给 <see cref="TogetherBackend"/>（Together = KrokMP 的继任，GUID "CasualtiesMP"）。
/// KrokMP 4.x 已被 Together 取代，不再支持。
///
/// 约束：
/// - 只有在确认 Together 程序集已加载后才触碰 <see cref="TogetherBackend"/>（未安装时其方法体不会被 JIT）；
/// - 未安装 Together = 单机：本端即权威端，玩家只有 PlayerCamera.main.body；
/// - 装了 Together 时游戏不允许纯单机，主机也处于联机会话（IsNetworkRunning=true）。
/// </summary>
public static class NpcKrokMpCompat
{
    private const string TogetherAssemblyName = "CasualtiesMP";

    private static bool _checked;
    private static bool _authorityErrorLogged;

    /// <summary>Together 已加载并完成绑定。</summary>
    public static bool Available { get; private set; }

    /// <summary>启动时检测联机 Mod。幂等；Together 晚于本 Mod 加载时由 <see cref="RetryInitialize"/> 补检。</summary>
    public static void Initialize()
    {
        if (_checked) return;
        try
        {
            var present = AppDomain.CurrentDomain.GetAssemblies()
                .Any(a => string.Equals(a.GetName().Name, TogetherAssemblyName, StringComparison.Ordinal));
            if (!present) return;
            _checked = true;
            Available = ProbeTogether();
            Plugin.Log.LogInfo($"[NpcKrokMpCompat] Together detected. Available={Available}");
        }
        catch (Exception ex)
        {
            Available = false;
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Together binding failed, multiplayer integration disabled: {ex.GetBaseException().Message}");
        }
    }

    // 单独方法：首次访问 TogetherBackend 时若 Together 版本不兼容（缺成员）会在这里抛出并被捕获。
    private static bool ProbeTogether()
    {
        _ = TogetherBackend.IsRunning;
        return true;
    }

    public static void RetryInitialize()
    {
        if (!_checked) Initialize();
    }

    /// <summary>应用 Together 专属补丁（仅 Together 可用时）。幂等。</summary>
    public static void ApplyPatches(HarmonyLib.Harmony harmony)
    {
        if (!Available) return;
        try { TogetherBackend.ApplyPatches(harmony); }
        catch (Exception ex) { Plugin.Log.LogError($"[NpcKrokMpCompat] Together patching failed: {ex}"); }
    }

    /// <summary>联机会话正在运行。</summary>
    public static bool IsNetworkRunning
    {
        get
        {
            if (!Available) return false;
            try { return TogetherBackend.IsRunning; }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[NpcKrokMpCompat] Failed to read network state; treating as stopped: {ex.GetBaseException().Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// 生成权威判定：单机 / 联机未运行 / 联机中的服务器端（主机或专用服务器）。
    /// 纯客户端返回 false——必须阻止客户端自行生成 NPC（会产生只有自己看得到的幽灵 NPC）。
    /// </summary>
    public static bool IsSpawnAuthority()
    {
        if (!IsNetworkRunning) return true;
        try { return TogetherBackend.IsServerAuthority; }
        catch (Exception ex)
        {
            if (!_authorityErrorLogged)
            {
                _authorityErrorLogged = true;
                Plugin.Log.LogError($"[NpcKrokMpCompat] Server-authority check failed; rejecting NPC operations: {ex.GetBaseException().Message}");
            }
            return false;
        }
    }

    /// <summary>当前是联机会话中的纯客户端。</summary>
    public static bool IsNetworkClient
    {
        get
        {
            if (!IsNetworkRunning) return false;
            try { return TogetherBackend.IsClient; }
            catch { return false; }
        }
    }

    /// <summary>当前进程是专用服务器（无本地玩家）。</summary>
    public static bool IsDedicatedServer
    {
        get
        {
            if (!Available) return false;
            try { return TogetherBackend.IsDedicatedServer; }
            catch { return false; }
        }
    }

    /// <summary>世界已生成（联机语义；专用服务器无 PlayerCamera 时 world-ready 判定回落到此）。</summary>
    public static bool IsWorldGenerated()
    {
        if (!Available) return false;
        try { return TogetherBackend.IsWorldGenerated; }
        catch { return false; }
    }

    public static bool TryGetPlayerPersistentId(Body? body, out string persistentId)
    {
        persistentId = string.Empty;
        if (body == null) return false;
        if (!IsNetworkRunning)
        {
            if (!NpcFeedbackScope.IsLocalPlayer(body)) return false;
            persistentId = "LOCAL";
            return true;
        }
        try { return TogetherBackend.TryGetPersistentId(body, out persistentId); }
        catch { return false; }
    }

    public static bool TryGetReadyPlayerBody(string persistentId, out Body? body)
    {
        body = null;
        if (string.IsNullOrWhiteSpace(persistentId)) return false;
        var local = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (!IsNetworkRunning)
        {
            if (persistentId != "LOCAL" || local == null || !local.alive) return false;
            body = local;
            return true;
        }
        try { return TogetherBackend.TryGetReadyPlayerBody(persistentId, out body); }
        catch { return false; }
    }

    /// <summary>取得当前进程可见的全部存活玩家 Body 快照，自动去重。</summary>
    public static int CaptureAlivePlayerBodies(System.Collections.Generic.List<Body> output)
    {
        output.Clear();
        var local = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (local != null && local.alive) output.Add(local);
        if (!IsNetworkRunning) return output.Count;
        try { TogetherBackend.AddAlivePlayers(output); }
        catch { /* 联机状态抖动，下一 tick 重试 */ }
        return output.Count;
    }

    /// <summary>生成锚点玩家位置：优先本地玩家，其次（专用服务器）随机一名在线玩家。</summary>
    public static bool TryGetAnchorPlayerPos(out Vector2 pos)
    {
        pos = Vector2.zero;
        var local = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (local != null)
        {
            pos = local.transform.position;
            return true;
        }
        if (!IsNetworkRunning) return false;
        try { return TogetherBackend.TryGetAnyPlayerPosition(out pos); }
        catch { return false; }
    }

    /// <summary>服务器权威端创建联网 NPC。返回 NetBody 句柄，失败返回 null。</summary>
    public static object? CreateNetNpc(Vector2 pos, string name)
    {
        if (!IsNetworkRunning) return null;
        try { return TogetherBackend.CreateNpc(pos, name); }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] CreateNewNPC failed: {ex.GetBaseException().Message}");
            return null;
        }
    }

    /// <summary>更新联网 NPC 的本端显示名（Together 不同步 NPC 名字，客户端由快照包还原）。</summary>
    public static void SetNetworkName(object? netBody, string name)
    {
        if (netBody == null || !Available) return;
        try { TogetherBackend.SetLocalName(netBody, name); }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcKrokMpCompat] Rename failed: {ex.GetBaseException().Message}"); }
    }

    /// <summary>将服务器端已写入的 NPC 原生生命状态同步给客户端。单机或纯客户端不执行。</summary>
    public static void QueueNpcHealthSync(object? netBody, bool force = true)
    {
        if (netBody == null || !IsNetworkRunning || !IsSpawnAuthority()) return;
        try { TogetherBackend.QueueHealthSync(netBody, force); }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcKrokMpCompat] Health sync failed: {ex.GetBaseException().Message}"); }
    }

    /// <summary>从 Body 解析其 NetBody，并在服务器端请求生命同步。</summary>
    public static void QueueBodyHealthSync(Body? body, bool force = true)
    {
        if (body == null || !IsNetworkRunning) return;
        QueueNpcHealthSync(GetNetBodyFromBody(body), force);
    }

    /// <summary>联机携带入口是否适用于该 NPC（菜单是否显示），以及当前是否满足携带条件。</summary>
    public static bool CanOfferCarry(Body? body, out bool canCarry)
    {
        canCarry = false;
        if (body == null || !IsNetworkRunning) return false;
        try { return TogetherBackend.CanOfferCarry(body, out canCarry); }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Carry availability check failed: {ex.GetBaseException().Message}");
            return false;
        }
    }

    /// <summary>通过联机 Mod 原生客户端/服务端链请求背起 NPC。</summary>
    public static bool TryCarryNpc(Body? body)
    {
        if (!CanOfferCarry(body, out var canCarry) || !canCarry) return false;
        try { return TogetherBackend.TryCarry(body!); }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Carry request failed: {ex.GetBaseException().Message}");
            return false;
        }
    }

    /// <summary>经联机 Mod 自身的"查看他人背包"焦点打开目标背包（与其面板同一路径，物品移动走网络同步）。</summary>
    public static bool OpenInventory(Body? body)
    {
        if (body == null || !IsNetworkRunning) return false;
        try
        {
            TogetherBackend.OpenInventory(body);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Open inventory failed: {ex.GetBaseException().Message}");
            return false;
        }
    }

    public static object? GetNetBodyFromBody(Body? body)
    {
        if (body == null || !Available) return null;
        try { return TogetherBackend.NetBodyOf(body); }
        catch { return null; }
    }

    public static Body? GetBodyFromNetBody(object? netBody)
    {
        if (netBody == null || !Available) return null;
        try { return TogetherBackend.BodyOf(netBody); }
        catch { return null; }
    }

    /// <summary>联网 NPC 的网络 ID（未联网为 0）。</summary>
    public static ushort GetNetId(object? netBody)
    {
        if (netBody == null || !IsNetworkRunning) return 0;
        try { return TogetherBackend.NetIdOf(netBody); }
        catch { return 0; }
    }

    public static Body? GetBodyFromNetId(ushort netId)
    {
        if (netId == 0 || !IsNetworkRunning) return null;
        try { return TogetherBackend.BodyFromNetId(netId); }
        catch { return null; }
    }

    /// <summary>服务器权威端销毁联网 NPC，客户端经 SyncBody 自动跟随销毁。</summary>
    public static bool DestroyNetNpc(object? netBody)
    {
        if (netBody == null || !Available) return false;
        try { return TogetherBackend.Destroy(netBody); }
        catch { return false; }
    }
}
