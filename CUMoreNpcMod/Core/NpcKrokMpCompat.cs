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
/// - Net.running/is_server/is_client/is_dedicated_server public static 属性 (Net.cs:44-56)
/// - KrokoshaScavMultiplayer.IsNetworkActiveAndIsServer() public static 方法 (KrokoshaScavMultiplayer.cs:1022)
/// - KrokoshaScavMultiplayer.IsNetworkActiveAndIsWorldGenerated() public static 方法 (KrokoshaScavMultiplayer.cs:1067)
/// - NetBody.CreateNewNPC(Vector2, string)             public static 方法   (NetBody.cs:736)
/// - NetBody.DestroyNPC(NetBody)                       public static 方法   (NetBody.cs:762)
/// - NetBody.body/bodyname                             public 属性          (NetBody.cs:46/105)
/// - NetPlayer.AllLivingPlayers                        public static 字段   (NetPlayer.cs:40)
/// - NetPlayer.body                                    public 字段          (NetPlayer.cs:120)
/// </summary>
public static class NpcKrokMpCompat
{
    private static bool _checked;
    private static bool _authorityBindingErrorLogged;

    private static PropertyInfo? _networkRunningProp;  // Net.running
    private static FieldInfo? _legacyNetworkRunningField;
    private static PropertyInfo? _isDedicatedProp;     // Net.is_dedicated_server
    private static MethodInfo? _isActiveServerMethod;  // KrokoshaScavMultiplayer.IsNetworkActiveAndIsServer()
    private static MethodInfo? _isActiveClientMethod;  // KrokoshaScavMultiplayer.IsNetworkActiveAndIsClient()
    private static MethodInfo? _isWorldGeneratedMethod;// KrokoshaScavMultiplayer.IsNetworkActiveAndIsWorldGenerated()
    private static MethodInfo? _createNpcMethod;       // NetBody.CreateNewNPC(Vector2, string)
    private static MethodInfo? _destroyNpcMethod;      // NetBody.DestroyNPC(NetBody)
    private static PropertyInfo? _netBodyProp;         // NetBody.body
    private static FieldInfo? _bodyToNetBodyField;
    private static FieldInfo? _allLivingPlayersField;  // NetPlayer.AllLivingPlayers
    private static FieldInfo? _bodyToPlayerField;      // NetPlayer.BodyToPlayerDict
    private static FieldInfo? _netPlayerBodyField;     // NetPlayer.body
    private static PropertyInfo? _netPlayerIsLocalProp;// NetPlayer.is_local
    private static FieldInfo? _serverPlayerStateField; // NetPlayer.server_plrstate
    private static FieldInfo? _finishedWorldgenField;  // Server_PlayerState.finished_worldgen
    private static FieldInfo? _isLoadedInField;        // Server_PlayerState.is_loaded_in
    private static MethodInfo? _getPersistentIdMethod; // NetPlayer.GetPersistentId()
    private static MethodInfo? _queueHealthSyncMethod; // MedicalSync.Server_QueueSendCharacterHealth(NetBody, bool)
    private static MethodInfo? _getLocalNetBodyMethod; // NetPlayer.GetLocalNetBodyNullable()
    private static MethodInfo? _canBeCarriedMethod;    // NetBody.CanBeCarriedBySomeone()
    private static FieldInfo? _carryingPersonField;    // NetBody.carrying_person
    private static MethodInfo? _carryMethod;           // ClientMain._PLRINT_Carry(NetBody)

    internal static MethodInfo? ServerMeleeDamageMethod { get; private set; }

    /// <summary>KrokMP 程序集存在且核心类型已解析。</summary>
    public static bool Available { get; private set; }

    // ─── 供客户端补丁使用的反射点（NetBody.cs 已核实） ───

    /// <summary>KrokoshaCasualtiesMP.NetBody 类型（手动 Harmony 补丁用）。</summary>
    public static Type? NetBodyType { get; private set; }

    /// <summary>NetBody.bodyname 属性（NetBody.cs:105）。</summary>
    public static PropertyInfo? BodyNameProperty { get; private set; }

    /// <summary>NetBody.ApplyNameAndColor(string, Color)（NetBody.cs:708）。</summary>
    public static MethodInfo? ApplyNameMethod { get; private set; }

    /// <summary>NetBody.DoMouseHoverTooltip(string)（NetBody.cs:446）。</summary>
    public static MethodInfo? TooltipMethod { get; private set; }

    /// <summary>NetBody.FixedUpdate()（服务器权威 NPC 移动兼容补丁用）。</summary>
    public static MethodInfo? NetBodyFixedUpdateMethod { get; private set; }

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
                _checked = false;
                return;
            }

            const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static;

            var netType = asm.GetType("KrokoshaCasualtiesMP.Net");
            var multiplayerType = asm.GetType("KrokoshaCasualtiesMP.KrokoshaScavMultiplayer");
            var netBodyType = asm.GetType("KrokoshaCasualtiesMP.NetBody");
            var netPlayerType = asm.GetType("KrokoshaCasualtiesMP.NetPlayer");
            var serverPlayerStateType = asm.GetType("KrokoshaCasualtiesMP.Server_PlayerState");
            var medicalSyncType = asm.GetType("KrokoshaCasualtiesMP.MedicalSync");
            var attackPatchType = asm.GetType("KrokoshaCasualtiesMP.Body_Attack_MultiplayerPatch");
            var clientMainType = asm.GetType("KrokoshaCasualtiesMP.ClientMain");

            if (netType != null)
            {
                _networkRunningProp = netType.GetProperty("running", PublicStatic);
                _legacyNetworkRunningField = netType.GetField("network_system_is_running", PublicStatic);
                _isDedicatedProp = netType.GetProperty("is_dedicated_server", PublicStatic);
            }

            if (multiplayerType != null)
            {
                _isActiveServerMethod = multiplayerType.GetMethod("IsNetworkActiveAndIsServer", PublicStatic);
                _isActiveClientMethod = multiplayerType.GetMethod("IsNetworkActiveAndIsClient", PublicStatic);
                _isWorldGeneratedMethod = multiplayerType.GetMethod("IsNetworkActiveAndIsWorldGenerated", PublicStatic);
            }

            if (netBodyType != null)
            {
                NetBodyType = netBodyType;
                _createNpcMethod = netBodyType.GetMethod("CreateNewNPC", PublicStatic);
                _destroyNpcMethod = netBodyType.GetMethod("DestroyNPC", PublicStatic, null, new[] { netBodyType }, null);
                _netBodyProp = netBodyType.GetProperty("body");
                BodyNameProperty = netBodyType.GetProperty("bodyname", BindingFlags.Public | BindingFlags.Instance);
                ApplyNameMethod = netBodyType.GetMethod(
                    "ApplyNameAndColor", BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { typeof(string), typeof(Color) }, null);
                TooltipMethod = netBodyType.GetMethod("DoMouseHoverTooltip", BindingFlags.Public | BindingFlags.Instance);
                NetBodyFixedUpdateMethod = netBodyType.GetMethod(
                    "FixedUpdate", BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _canBeCarriedMethod = netBodyType.GetMethod(
                    "CanBeCarriedBySomeone", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _carryingPersonField = netBodyType.GetField("carrying_person", BindingFlags.Public | BindingFlags.Instance);
            }

            if (netPlayerType != null)
            {
                _allLivingPlayersField = netPlayerType.GetField("AllLivingPlayers", PublicStatic);
                _bodyToPlayerField = netPlayerType.GetField("BodyToPlayerDict", PublicStatic);
                _bodyToNetBodyField = netBodyType?.GetField("_PRIV_NetIdToNetBody", PublicStatic);
                _netPlayerBodyField = netPlayerType.GetField("body", BindingFlags.Public | BindingFlags.Instance);
                _netPlayerIsLocalProp = netPlayerType.GetProperty("is_local", BindingFlags.Public | BindingFlags.Instance);
                _serverPlayerStateField = netPlayerType.GetField("server_plrstate", BindingFlags.Public | BindingFlags.Instance);
                _getPersistentIdMethod = netPlayerType.GetMethod("GetPersistentId", BindingFlags.Public | BindingFlags.Instance);
                _getLocalNetBodyMethod = netPlayerType.GetMethod(
                    "GetLocalNetBodyNullable", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            }

            if (clientMainType != null && netBodyType != null)
                _carryMethod = clientMainType.GetMethod(
                    "_PLRINT_Carry", PublicStatic, null, new[] { netBodyType }, null);

            if (serverPlayerStateType != null)
            {
                _finishedWorldgenField = serverPlayerStateType.GetField("finished_worldgen", BindingFlags.Public | BindingFlags.Instance);
                _isLoadedInField = serverPlayerStateType.GetField("is_loaded_in", BindingFlags.Public | BindingFlags.Instance);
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
                $"Net=({(_networkRunningProp != null || _legacyNetworkRunningField != null ? "running" : "-")},{(_isActiveServerMethod != null ? "auth" : "-")},{(_isWorldGeneratedMethod != null ? "worldgen" : "-")}), " +
                $"NetBody=({(_createNpcMethod != null ? "create" : "-")},{(_destroyNpcMethod != null ? "destroy" : "-")}), " +
                $"NetPlayer=({(_allLivingPlayersField != null ? "list" : "-")}), " +
                $"Damage=({(ServerMeleeDamageMethod != null ? "melee" : "-")},{(_queueHealthSyncMethod != null ? "health" : "-")})");
        }
        catch (Exception ex)
        {
            Available = false;
            _checked = false;
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Initialize failed: {ex.Message}");
        }
    }

    public static bool TryGetPlayerPersistentId(Body? body, out string persistentId)
    {
        persistentId = string.Empty;
        if (body == null) return false;
        if (!Available || !IsNetworkRunning)
        {
            try
            {
                if (PlayerCamera.main != null && PlayerCamera.main.body == body)
                {
                    persistentId = "LOCAL";
                    return true;
                }
            }
            catch { }
            return false;
        }

        try
        {
            if (_bodyToPlayerField?.GetValue(null) is not IDictionary map || !map.Contains(body)) return false;
            var netPlayer = map[body];
            var value = netPlayer != null ? _getPersistentIdMethod?.Invoke(netPlayer, null) as string : null;
            if (string.IsNullOrWhiteSpace(value)) return false;
            persistentId = value!;
            return true;
        }
        catch { return false; }
    }

    public static bool TryGetReadyPlayerBody(string persistentId, out Body? body)
    {
        body = null;
        if (string.IsNullOrWhiteSpace(persistentId)) return false;
        if (!Available || !IsNetworkRunning)
        {
            try
            {
                var local = PlayerCamera.main != null ? PlayerCamera.main.body : null;
                if (persistentId == "LOCAL" && local != null && local.alive)
                {
                    body = local;
                    return true;
                }
            }
            catch { }
            return false;
        }

        try
        {
            // Host 本地玩家不经过远端客户端的 worldgen 完成握手，优先按其实际 Body 解析。
            var localBody = PlayerCamera.main != null ? PlayerCamera.main.body : null;
            if (localBody != null && localBody.alive &&
                TryGetPlayerPersistentId(localBody, out var localId) &&
                string.Equals(localId, persistentId, StringComparison.Ordinal))
            {
                body = localBody;
                return true;
            }

            if (_allLivingPlayersField?.GetValue(null) is not IList players) return false;
            for (var i = 0; i < players.Count; i++)
            {
                var netPlayer = players[i];
                if (netPlayer == null) continue;
                var id = _getPersistentIdMethod?.Invoke(netPlayer, null) as string;
                if (!string.Equals(id, persistentId, StringComparison.Ordinal)) continue;
                var candidate = _netPlayerBodyField?.GetValue(netPlayer) as Body;
                if (candidate == null || !candidate.alive) return false;

                var isLocal = _netPlayerIsLocalProp?.GetValue(netPlayer, null) is true;
                if (!isLocal)
                {
                    var state = _serverPlayerStateField?.GetValue(netPlayer);
                    var finished = state == null || _finishedWorldgenField == null ||
                        (bool)(_finishedWorldgenField.GetValue(state) ?? false);
                    var loaded = state == null || _isLoadedInField == null ||
                        (bool)(_isLoadedInField.GetValue(state) ?? false);
                    if (!finished || !loaded) return false;
                }

                body = candidate;
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>KrokMP 网络系统正在运行（联机会话中）。</summary>
    public static void RetryInitialize()
    {
        if (!_checked) Initialize();
    }

    public static bool IsNetworkRunning
    {
        get
        {
            try
            {
                if (_networkRunningProp?.GetValue(null, null) is bool running) return running;
                return _legacyNetworkRunningField?.GetValue(null) is true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[NpcKrokMpCompat] Failed to read network state; treating as stopped: {ex.GetBaseException().Message}");
                return false;
            }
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

        if (_isActiveServerMethod == null)
        {
            if (!_authorityBindingErrorLogged)
            {
                _authorityBindingErrorLogged = true;
                Plugin.Log.LogError("[NpcKrokMpCompat] Network is running but server-authority binding is missing; rejecting NPC spawn/destruction to prevent client ghosts.");
            }
            return false;
        }

        try { return (bool)(_isActiveServerMethod.Invoke(null, null) ?? false); }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[NpcKrokMpCompat] Server-authority check failed; rejecting NPC operation: {ex.GetBaseException().Message}");
            return false;
        }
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

    /// <summary>取得当前进程可见的全部存活玩家 Body 快照，自动去重。</summary>
    public static int CaptureAlivePlayerBodies(System.Collections.Generic.List<Body> output)
    {
        output.Clear();

        try
        {
            var local = PlayerCamera.main != null ? PlayerCamera.main.body : null;
            if (local != null && local.alive)
                output.Add(local);
        }
        catch { /* PlayerCamera 未就绪 */ }

        if (_allLivingPlayersField == null || _netPlayerBodyField == null)
            return output.Count;

        try
        {
            if (_allLivingPlayersField.GetValue(null) is not IList players)
                return output.Count;

            for (var i = 0; i < players.Count; i++)
            {
                var player = players[i];
                if (player == null || _netPlayerBodyField.GetValue(player) is not Body body || body == null || !body.alive)
                    continue;
                if (!output.Contains(body)) output.Add(body);
            }
        }
        catch { /* 联机状态抖动，下一 tick 重试 */ }

        return output.Count;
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

    /// <summary>
    /// KrokMP 携带入口是否适用于该 NPC，并返回当前是否满足其原生携带条件。
    /// 返回 false 时菜单不显示；返回 true 且 canCarry=false 时显示为禁用。
    /// </summary>
    public static bool CanOfferCarry(Body? body, out bool canCarry)
    {
        canCarry = false;
        if (body == null || !Available || !IsNetworkRunning || NetBodyType == null ||
            _getLocalNetBodyMethod == null || _canBeCarriedMethod == null ||
            _carryingPersonField == null || _carryMethod == null)
            return false;

        try
        {
            var target = body.GetComponent(NetBodyType);
            var local = _getLocalNetBodyMethod.Invoke(null, null);
            if (target == null || local == null)
                return false;

            canCarry = _canBeCarriedMethod.Invoke(target, null) is true &&
                       _carryingPersonField.GetValue(local) == null;
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Carry availability check failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>通过 KrokMP 原生客户端/服务端链请求背起 NPC。</summary>
    public static bool TryCarryNpc(Body? body)
    {
        if (!CanOfferCarry(body, out var canCarry) || !canCarry || NetBodyType == null || _carryMethod == null)
            return false;

        try
        {
            var target = body!.GetComponent(NetBodyType);
            if (target == null) return false;
            _carryMethod.Invoke(null, new[] { target });
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpCompat] Carry request failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>从 Body 解析其 NetBody，并在服务器端请求生命同步。</summary>
    public static void QueueBodyHealthSync(Body? body, bool force = true)
    {
        if (body == null || NetBodyType == null)
            return;
        QueueNpcHealthSync(body.GetComponent(NetBodyType), force);
    }

    /// <summary>从 Body 查找 KrokMP NetBody。</summary>
    public static object? GetNetBodyFromBody(Body? body)
    {
        if (body == null || _bodyToNetBodyField == null) return null;
        try
        {
            if (_bodyToNetBodyField.GetValue(null) is not IDictionary map) return null;
            foreach (DictionaryEntry entry in map)
            {
                if (GetBodyFromNetBody(entry.Value) == body) return entry.Value;
            }
        }
        catch { }
        return null;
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
