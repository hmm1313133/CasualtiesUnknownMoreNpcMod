using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// KrokMP（KrokoshaCasualtiesMP）互操作反射收口层。
/// 所有反射点集中在 Initialize 一次性解析并缓存，全部可空降级：
/// KrokMP 缺失/签名漂移时单机行为完全不受影响。
///
/// 已核实的反射点（_decompiled_krokmp）：
/// - Net.is_server/is_client/is_dedicated_server       public static 属性   (Net.cs:48-56)
/// - Net.network_system_is_running                     public static 字段   (Net.cs:41)
/// - Net.IsNetworkActiveAndIsServer()                  public static 方法   (Net.cs:1022)
/// - Net.IsNetworkActiveAndIsWorldGenerated()          public static 方法   (Net.cs:1067)
/// - NetBody.CreateNewNPC(Vector2, string)             public static 方法   (NetBody.cs:736)
/// - NetBody.DestroyNPC(NetBody)                       public static 方法   (NetBody.cs:762)
/// - NetBody.body                                      public 属性          (NetBody.cs:46)
/// - NetPlayer.AllLivingPlayers                        public static 字段   (NetPlayer.cs:40)
/// - NetPlayer.body                                    public 字段          (NetPlayer.cs:120)
/// </summary>
public static class NpcKrokMpCompat
{
    private static bool _checked;

    private static FieldInfo? _networkRunningField;    // Net.network_system_is_running
    private static PropertyInfo? _isDedicatedProp;     // Net.is_dedicated_server
    private static MethodInfo? _isActiveServerMethod;  // Net.IsNetworkActiveAndIsServer()
    private static MethodInfo? _isActiveClientMethod;  // Net.IsNetworkActiveAndIsClient()
    private static MethodInfo? _isWorldGeneratedMethod;// Net.IsNetworkActiveAndIsWorldGenerated()
    private static MethodInfo? _createNpcMethod;       // NetBody.CreateNewNPC(Vector2, string)
    private static MethodInfo? _destroyNpcMethod;      // NetBody.DestroyNPC(NetBody)
    private static PropertyInfo? _netBodyProp;         // NetBody.body
    private static FieldInfo? _allLivingPlayersField;  // NetPlayer.AllLivingPlayers
    private static FieldInfo? _netPlayerBodyField;     // NetPlayer.body
    private static MethodInfo? _queueHealthSyncMethod; // MedicalSync.Server_QueueSendCharacterHealth(NetBody, bool)

    internal static MethodInfo? ServerMeleeDamageMethod { get; private set; }

    /// <summary>KrokMP 程序集存在且核心类型已解析。</summary>
    public static bool Available { get; private set; }

    // ─── 供客户端补丁使用的反射点（NetBody.cs 已核实） ───

    /// <summary>KrokoshaCasualtiesMP.NetBody 类型（手动 Harmony 补丁用）。</summary>
    public static Type? NetBodyType { get; private set; }

    /// <summary>NetBody.bodyname 字段（NetBody.cs:52，public string 字段）。</summary>
    public static FieldInfo? BodyNameField { get; private set; }

    /// <summary>NetBody.ApplyNameAndColor(string, string)（NetBody.cs:708）。</summary>
    public static MethodInfo? ApplyNameMethod { get; private set; }

    /// <summary>NetBody.DoMouseHoverTooltip(string)（NetBody.cs:446）。</summary>
    public static MethodInfo? TooltipMethod { get; private set; }

    /// <summary>
    /// 启动时解析并缓存全部反射点。幂等。
    /// </summary>
    public static void Initialize()
    {
        if (_checked) return;
        _checked = true;

        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                (a.GetName().Name ?? "").IndexOf("KrokoshaCasualtiesMP", StringComparison.OrdinalIgnoreCase) >= 0);
            if (asm == null)
            {
                Plugin.Log.LogInfo("[NpcKrokMpCompat] KrokMP not found, single-player mode.");
                return;
            }

            const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static;

            var netType = asm.GetType("KrokoshaCasualtiesMP.Net");
            var netBodyType = asm.GetType("KrokoshaCasualtiesMP.NetBody");
            var netPlayerType = asm.GetType("KrokoshaCasualtiesMP.NetPlayer");
            var medicalSyncType = asm.GetType("KrokoshaCasualtiesMP.MedicalSync");
            var attackPatchType = asm.GetType("KrokoshaCasualtiesMP.Body_Attack_MultiplayerPatch");

            if (netType != null)
            {
                _networkRunningField = netType.GetField("network_system_is_running", PublicStatic);
                _isDedicatedProp = netType.GetProperty("is_dedicated_server", PublicStatic);
                _isActiveServerMethod = netType.GetMethod("IsNetworkActiveAndIsServer", PublicStatic);
                _isActiveClientMethod = netType.GetMethod("IsNetworkActiveAndIsClient", PublicStatic);
                _isWorldGeneratedMethod = netType.GetMethod("IsNetworkActiveAndIsWorldGenerated", PublicStatic);
            }

            if (netBodyType != null)
            {
                NetBodyType = netBodyType;
                _createNpcMethod = netBodyType.GetMethod("CreateNewNPC", PublicStatic);
                _destroyNpcMethod = netBodyType.GetMethod("DestroyNPC", PublicStatic, null, new[] { netBodyType }, null);
                _netBodyProp = netBodyType.GetProperty("body");
                BodyNameField = netBodyType.GetField("bodyname", BindingFlags.Public | BindingFlags.Instance);
                ApplyNameMethod = netBodyType.GetMethod("ApplyNameAndColor", BindingFlags.Public | BindingFlags.Instance);
                TooltipMethod = netBodyType.GetMethod("DoMouseHoverTooltip", BindingFlags.Public | BindingFlags.Instance);
            }

            if (netPlayerType != null)
            {
                _allLivingPlayersField = netPlayerType.GetField("AllLivingPlayers", PublicStatic);
                _netPlayerBodyField = netPlayerType.GetField("body", BindingFlags.Public | BindingFlags.Instance);
            }

            if (medicalSyncType != null && netBodyType != null)
                _queueHealthSyncMethod = medicalSyncType.GetMethod(
                    "Server_QueueSendCharacterHealth", PublicStatic, null, new[] { netBodyType, typeof(bool) }, null);

            ServerMeleeDamageMethod = attackPatchType?.GetMethod(
                "DoPVPMeleeDamage", PublicStatic, null,
                new[] { typeof(Body), typeof(Limb), typeof(AttackInfo), typeof(float), typeof(Item), typeof(Vector2).MakeByRefType() },
                null);

            Available = _createNpcMethod != null && _netBodyProp != null;
            Plugin.Log.LogInfo(
                $"[NpcKrokMpCompat] KrokMP detected. Available={Available}, " +
                $"Net=({(_networkRunningField != null ? "running" : "-")},{(_isActiveServerMethod != null ? "auth" : "-")},{(_isWorldGeneratedMethod != null ? "worldgen" : "-")}), " +
                $"NetBody=({(_createNpcMethod != null ? "create" : "-")},{(_destroyNpcMethod != null ? "destroy" : "-")}), " +
                $"NetPlayer=({(_allLivingPlayersField != null ? "list" : "-")}), " +
                $"Damage=({(ServerMeleeDamageMethod != null ? "melee" : "-")},{(_queueHealthSyncMethod != null ? "health" : "-")})");
        }
        catch (Exception ex)
        {
            Available = false;
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Initialize failed: {ex.Message}");
        }
    }

    /// <summary>KrokMP 网络系统正在运行（联机会话中）。</summary>
    public static bool IsNetworkRunning
    {
        get
        {
            try { return _networkRunningField != null && (bool)(_networkRunningField.GetValue(null) ?? false); }
            catch { return false; }
        }
    }

    /// <summary>
    /// 生成权威判定：单机 / KrokMP 未运行联机 / 联机中的服务器端（host 或专用服务器）。
    /// 纯客户端返回 false——必须阻止客户端自行生成 NPC（会 netId 冲突产生重复 NPC）。
    /// </summary>
    public static bool IsSpawnAuthority()
    {
        if (!Available || !IsNetworkRunning)
            return true;

        try { return _isActiveServerMethod != null && (bool)(_isActiveServerMethod.Invoke(null, null) ?? false); }
        catch { return false; }
    }

    /// <summary>当前是联机会话中的纯客户端（非服务器）。</summary>
    public static bool IsNetworkClient
    {
        get
        {
            if (!Available || !IsNetworkRunning)
                return false;
            try { return _isActiveClientMethod != null && (bool)(_isActiveClientMethod.Invoke(null, null) ?? false); }
            catch { return false; }
        }
    }

    /// <summary>当前进程是 KrokMP 专用服务器。</summary>
    public static bool IsDedicatedServer
    {
        get
        {
            if (!Available)
                return false;
            try { return _isDedicatedProp != null && (bool)(_isDedicatedProp.GetValue(null) ?? false); }
            catch { return false; }
        }
    }

    /// <summary>
    /// 世界已生成（联机语义）。专用服务器无 PlayerCamera，world-ready 判定回落到此。
    /// </summary>
    public static bool IsWorldGenerated()
    {
        if (!Available)
            return false;
        try { return _isWorldGeneratedMethod != null && (bool)(_isWorldGeneratedMethod.Invoke(null, null) ?? false); }
        catch { return false; }
    }

    /// <summary>
    /// 取生成锚点玩家位置：优先本地玩家，其次（专用服务器）随机一名在线玩家。
    /// </summary>
    public static bool TryGetAnchorPlayerPos(out Vector2 pos)
    {
        pos = Vector2.zero;

        try
        {
            var local = PlayerCamera.main != null ? PlayerCamera.main.body : null;
            if (local != null)
            {
                pos = local.transform.position;
                return true;
            }
        }
        catch { /* PlayerCamera 未就绪 */ }

        if (_allLivingPlayersField == null || _netPlayerBodyField == null)
            return false;

        try
        {
            if (_allLivingPlayersField.GetValue(null) is not IList players || players.Count == 0)
                return false;

            var start = UnityEngine.Random.Range(0, players.Count);
            for (var i = 0; i < players.Count; i++)
            {
                var player = players[(start + i) % players.Count];
                if (player == null)
                    continue;
                if (_netPlayerBodyField.GetValue(player) is Body body && body != null)
                {
                    pos = body.transform.position;
                    return true;
                }
            }
        }
        catch { /* 联机状态抖动，下一 tick 重试 */ }

        return false;
    }

    /// <summary>
    /// 经 KrokMP 创建联机 NPC（服务器权威端调用）。返回 NetBody 对象，失败返回 null。
    /// </summary>
    public static object? CreateNetNpc(Vector2 pos, string name)
    {
        if (_createNpcMethod == null)
            return null;
        try { return _createNpcMethod.Invoke(null, new object[] { pos, name }); }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] CreateNewNPC failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 将服务器端已写入的 NPC 原生生命状态同步给 KrokMP 客户端。单机或纯客户端不执行。
    /// </summary>
    public static void QueueNpcHealthSync(object? netBody, bool force = true)
    {
        if (netBody == null || !IsNetworkRunning || !IsSpawnAuthority() || _queueHealthSyncMethod == null)
            return;

        try { _queueHealthSyncMethod.Invoke(null, new object[] { netBody, force }); }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcKrokMpCompat] Health sync failed: {ex.Message}"); }
    }

    /// <summary>从 Body 解析其 NetBody，并在服务器端请求生命同步。</summary>
    public static void QueueBodyHealthSync(Body? body, bool force = true)
    {
        if (body == null || NetBodyType == null)
            return;
        QueueNpcHealthSync(body.GetComponent(NetBodyType), force);
    }

    /// <summary>从 NetBody 对象取游戏 Body。</summary>
    public static Body? GetBodyFromNetBody(object? netBody)
    {
        if (netBody == null || _netBodyProp == null)
            return null;
        try { return _netBodyProp.GetValue(netBody) as Body; }
        catch { return null; }
    }

    /// <summary>销毁联机 NPC（服务器权威端调用），客户端经 CharSync 自动跟随销毁。</summary>
    public static bool DestroyNetNpc(object? netBody)
    {
        if (netBody == null || _destroyNpcMethod == null)
            return false;
        try
        {
            _destroyNpcMethod.Invoke(null, new[] { netBody });
            return true;
        }
        catch { return false; }
    }
}
