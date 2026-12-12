using System;
using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace CUMoreNpcMod.Core.Multiplayer;

/// <summary>
/// Together（GUID "CasualtiesMP"，KrokMP 的继任）联机后端。架构评估 §B。
///
/// 编译期直接绑定已公开化的 CasualtiesMP.dll，签名漂移在构建时报错，不再依赖字符串反射。
/// 只有 <see cref="NpcKrokMpCompat"/> 在确认 Together 程序集已加载后才会调用本类；
/// 未安装 Together 时本类的方法体永远不会被 JIT，因此不会触发程序集加载失败。
///
/// 已对照 _decompiled_together（Together 5.5.8 反编译）核实的语义：
/// - Net.IsRunning / Multiplayer.IsNetworkActiveAndIsServer/Client/WorldGenerated（Multiplayer.cs:1004-1047）；
/// - NetBody.CreateNewNPC(pos, name, null) 仅服务器可调，客户端经 SyncBody 复制（NetBody.cs:1966, SyncBody.cs:417-426）；
/// - NetBody.DestroyNPC(NetBody) → OnDestroy → syncBody.Destroy() → 客户端 SyncBody.OnDestroy 跟随销毁；
/// - SyncBody.Update 只为 IsLocal 身体写同步变量（SyncBody.cs:677-684），服务器 NPC 需要本后端代写；
/// - NetBody.FixedUpdate 对超过 55ms 未收到同步包的非本地身体清零 moveDir（NetBody.cs:2386）；
/// - Together 不同步 NPC 名字（客户端为 bot_&lt;id&gt;），类型/皮肤/显示名走本 Mod 快照包；
/// - 自定义消息：Multiplayer.RegisterCustomServer/ClientReceiver + CreateNamedWriter（消息号 70 通道）。
/// </summary>
internal static class TogetherBackend
{
    public const string HarmonyId = "CasualtiesMP";

    // ─── 会话状态 ───

    public static bool IsRunning => Together.Net.IsRunning;
    public static bool IsServerAuthority => Together.Multiplayer.IsNetworkActiveAndIsServer();
    public static bool IsClient => Together.Multiplayer.IsNetworkActiveAndIsClient();
    public static bool IsDedicatedServer => Together.Net.IsRunning && Together.Net.IsDedicatedServer;
    public static bool IsWorldGenerated => Together.Multiplayer.IsNetworkActiveAndIsWorldGenerated();

    // ─── 玩家 ───

    public static void AddAlivePlayers(List<Body> output)
    {
        foreach (var player in Together.ScavPlayer.AllLivingPlayers)
        {
            var body = player != null ? player.body : null;
            if (body != null && body.alive && !output.Contains(body))
                output.Add(body);
        }
    }

    public static bool TryGetAnyPlayerPosition(out Vector2 pos)
    {
        pos = Vector2.zero;
        var players = Together.ScavPlayer.AllLivingPlayers;
        if (players.Count == 0) return false;
        var start = UnityEngine.Random.Range(0, players.Count);
        for (var i = 0; i < players.Count; i++)
        {
            var body = players[(start + i) % players.Count]?.body;
            if (body == null) continue;
            pos = body.transform.position;
            return true;
        }
        return false;
    }

    public static bool TryGetPersistentId(Body body, out string persistentId)
    {
        persistentId = string.Empty;
        if (!Together.ScavPlayer.BodyToPlayerDict.TryGetValue(body, out var player) || player == null) return false;
        var id = player.GetPersistentId();
        if (string.IsNullOrWhiteSpace(id)) return false;
        persistentId = id;
        return true;
    }

    /// <summary>按持久 ID 找到已完成世界生成并加载入场的存活玩家身体（远端玩家需握手完成）。</summary>
    public static bool TryGetReadyPlayerBody(string persistentId, out Body? body)
    {
        body = null;
        foreach (var player in Together.ScavPlayer.AllLivingPlayers)
        {
            if (player == null || !string.Equals(player.GetPersistentId(), persistentId, StringComparison.Ordinal))
                continue;
            var candidate = player.body;
            if (candidate == null || !candidate.alive) return false;
            if (!player.IsLocal)
            {
                var state = player.ServerPlayerState;
                if (state != null && (!state.finished_worldgen || !state.is_loaded_in)) return false;
            }
            body = candidate;
            return true;
        }
        return false;
    }

    public static string GetPersistentIdForClient(ushort clientId)
    {
        return Together.ScavPlayer.TryGetPlayerFromClientId(clientId, out var player) && player != null
            ? player.GetPersistentId() ?? string.Empty
            : string.Empty;
    }

    // ─── 联网 NPC ───

    public static object? CreateNpc(Vector2 pos, string name) => Together.NetBody.CreateNewNPC(pos, name, null);

    public static Body? BodyOf(object? netBody) => netBody is Together.NetBody nb && nb != null ? nb.body : null;

    public static object? NetBodyOf(Body body)
    {
        var nb = body.GetComponent<Together.NetBody>();
        return nb != null ? nb : null;
    }

    public static bool Destroy(object? netBody)
    {
        if (netBody is not Together.NetBody nb || nb == null) return false;
        Together.NetBody.DestroyNPC(nb);
        return true;
    }

    /// <summary>仅改本端显示名（Together 不同步 NPC 名字）。</summary>
    public static void SetLocalName(object? netBody, string name)
    {
        if (netBody is Together.NetBody nb && nb != null)
            nb.ApplyNameAndColor(name, nb.color);
    }

    public static ushort NetIdOf(object? netBody)
    {
        if (netBody is not Together.NetBody nb || nb == null || nb.syncBody == null) return 0;
        return nb.netId.id;
    }

    public static Body? BodyFromNetId(ushort netId) =>
        netId != 0 && Together.NetBody.TryGetNetBodyFromId(netId, out var nb) && nb != null ? nb.body : null;

    public static void QueueHealthSync(object? netBody, bool force)
    {
        if (netBody is not Together.NetBody nb || nb == null) return;
        if (!Together.Net.IsRunning || Together.Net.IsClient) return;
        Together.MedicalSync.Server_QueueSendCharacterHealth(nb, force);
    }

    public static bool CanOfferCarry(Body body, out bool canCarry)
    {
        canCarry = false;
        var target = body.GetComponent<Together.NetBody>();
        var local = Together.NetBody.GetLocalNetBodyNullable();
        if (target == null || local == null) return false;
        canCarry = target.CanBeCarriedBySomeone() && local.carrying_person == null;
        return true;
    }

    public static bool TryCarry(Body body)
    {
        var target = body.GetComponent<Together.NetBody>();
        if (target == null) return false;
        Together.ClientMain._PLRINT_Carry(target);
        return true;
    }

    // ─── 背包（复用 Together 自己的"查看他人背包"焦点，与其面板/I 键同一路径） ───

    /// <summary>Together 当前聚焦查看的他人背包身体（null = 自己的背包）。</summary>
    public static Body? FocusedInventoryBody
    {
        get
        {
            var body = Together.InvButton_get_body_MultiplayerPatch.focused_body;
            return body != null ? body : null;
        }
    }

    /// <summary>
    /// 打开目标身体的背包。等价于 Together 的 ClientMain._PLRINT_Inventory，但不受其
    /// "目标清醒且未开 NoInventoryLock 不可查看"规则限制（伙伴背包是本 Mod 的功能；物品移动的
    /// 服务器校验另由 <see cref="CanStealPostfix"/> 按伙伴主人放行）。
    /// </summary>
    public static void OpenInventory(Body target)
    {
        Together.InvButton_get_body_MultiplayerPatch.focused_body = target;
        Together.InvButton_get_body_MultiplayerPatch.focused_body_position_smooth =
            Camera.main.WorldToScreenPoint(target.transform.position);
        PlayerCamera.main.radialOpen = true;
    }

    /// <summary>
    /// Together 禁止从清醒的他人身上拿/放物品（ItemSync.CheckIfBodyCanStealThisItem，客户端 UI 与服务器校验共用）。
    /// 对本 Mod 伙伴：主人（或尚未分配主人时任意玩家）放行。敌对 NPC 保持原规则（昏迷/死亡后才可搜身）。
    /// </summary>
    private static void CanStealPostfix(Item item, Body my_body, ref bool __result)
    {
        if (__result || item == null || my_body == null) return;
        var limb = item.GetComponentInParent<Limb>();
        var owner = limb != null ? limb.body : item.GetComponentInParent<Body>();
        if (owner == null || owner == my_body) return;
        var ctrl = owner.GetComponent<NpcController>();
        if (ctrl == null || ctrl.Behavior is not Behavior.CompanionBehavior) return;
        var ownerId = ctrl.Metadata.OwnerPlayerId;
        if (string.IsNullOrEmpty(ownerId)
            || (TryGetPersistentId(my_body, out var requester) && string.Equals(requester, ownerId, StringComparison.Ordinal)))
            __result = true;
    }

    // ─── 自定义消息（Together 官方 Mod 消息通道） ───

    public static void RegisterServerReceiver(string name, Action<ushort, NetDataReader> handler) =>
        Together.Multiplayer.RegisterCustomServerReceiver(name, (player, reader) => handler(player.playerId.id, reader));

    public static void RegisterClientReceiver(string name, Action<NetDataReader> handler) =>
        Together.Multiplayer.RegisterCustomClientReceiver(name, handler);

    public static NetDataWriter CreateWriter(string name) => Together.Multiplayer.CreateNamedWriter(name);

    // Net.Client_Send 的重载组含 ReadOnlySpan<byte> 版本；net48 引用程序集没有 Span，
    // 编译期无法做重载解析，改为按签名反射调用（低频：仅伙伴命令/同步请求）。
    private static System.Reflection.MethodInfo? _clientSend;

    public static void SendToServer(NetDataWriter writer)
    {
        _clientSend ??= AccessTools.Method(typeof(Together.Net), "Client_Send",
            new[] { typeof(DeliveryMethod).MakeByRefType(), typeof(NetDataWriter).MakeByRefType() });
        if (_clientSend == null) throw new MissingMethodException("Together.Net", "Client_Send(in DeliveryMethod, in NetDataWriter)");
        _clientSend.Invoke(null, new object[] { DeliveryMethod.ReliableOrdered, writer });
    }

    public static void SendToClient(NetDataWriter writer, ushort clientId)
    {
        // Server_SendToClients(in, in NetDataWriter, in knetid) 等价于单发，且其重载组不含 Span 版本。
        var delivery = DeliveryMethod.ReliableOrdered;
        Together.knetid id = clientId;
        Together.Net.Server_SendToClients(in delivery, in writer, in id);
    }

    /// <summary>发给全部远端客户端（不含主机本地回环 id 0：主机持有权威 NpcController，不需要代理）。</summary>
    public static void SendToRemoteClients(NetDataWriter writer)
    {
        var ids = new List<Together.knetid>();
        foreach (var id in Together.ScavPlayer.ClientIdToPlayerDict.Keys)
            if (id.id != 0) ids.Add(id);
        if (ids.Count == 0) return;
        var delivery = DeliveryMethod.ReliableOrdered;
        IEnumerable<Together.knetid> list = ids;
        Together.Net.Server_SendToClients(in delivery, in writer, in list);
    }

    // ─── 补丁 ───

    private static bool _patched;

    public static void ApplyPatches(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var fixedUpdate = AccessTools.Method(typeof(Together.NetBody), "FixedUpdate");
        harmony.Patch(fixedUpdate, prefix: new HarmonyMethod(typeof(TogetherBackend), nameof(NetBodyFixedUpdatePrefix)) { priority = Priority.First });

        var syncUpdate = AccessTools.Method(typeof(Together.SyncBody), "Update");
        harmony.Patch(syncUpdate, postfix: new HarmonyMethod(typeof(TogetherBackend), nameof(SyncBodyUpdatePostfix)));

        var tooltip = AccessTools.Method(typeof(Together.NetBody), nameof(Together.NetBody.DoMouseHoverTooltip));
        harmony.Patch(tooltip, postfix: new HarmonyMethod(typeof(TogetherBackend), nameof(TooltipPostfix)));

        var talk = AccessTools.Method(typeof(Together.Talker_Talk_MultiplayerPatch), "Prefix");
        if (talk != null)
        {
            // Together 联机时屏蔽所有"非本地身体"说话，NPC 台词是核心表现，需要放行。
            var talkerTalk = typeof(Talker).GetMethods();
            foreach (var m in talkerTalk)
            {
                if (m.Name != nameof(Talker.Talk) || m.DeclaringType != typeof(Talker)) continue;
                var prefix = new HarmonyMethod(typeof(TogetherBackend), nameof(TalkerTalkPrefix))
                    { priority = Priority.First, before = new[] { HarmonyId } };
                harmony.Patch(m, prefix: prefix);
            }
        }

        var canSteal = AccessTools.Method(typeof(Together.ItemSync), nameof(Together.ItemSync.CheckIfBodyCanStealThisItem),
            new[] { typeof(Item), typeof(Body), typeof(Together.ItemSync.ItemsContainerInfo) });
        if (canSteal != null)
            harmony.Patch(canSteal, postfix: new HarmonyMethod(typeof(TogetherBackend), nameof(CanStealPostfix)));
        else
            Plugin.Log.LogWarning("[TogetherBackend] ItemSync.CheckIfBodyCanStealThisItem not found; companion inventory may be locked while conscious.");

        var melee = AccessTools.Method(typeof(Together.Body_Attack_MultiplayerPatch),
            nameof(Together.Body_Attack_MultiplayerPatch.DoPVPMeleeDamage));
        if (melee != null)
        {
            harmony.Patch(melee,
                prefix: new HarmonyMethod(typeof(Patches.NpcKrokMpClientPatches), nameof(Patches.NpcKrokMpClientPatches.MeleeDamagePrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(Patches.NpcKrokMpClientPatches), nameof(Patches.NpcKrokMpClientPatches.MeleeDamagePostfix)));
        }

        Plugin.Log.LogInfo("[TogetherBackend] Together patches applied (NPC movement authority, SyncBody replication, tooltip, NPC speech, melee damage, companion inventory lock).");
    }

    /// <summary>
    /// 服务器上本 Mod NPC 由 AI 驱动、不会收到客户端同步包；刷新"最后收包时刻"使 Together 的
    /// 55ms 超时清零 moveDir 分支不生效。携带、肢解冻结、世界暂停等其余逻辑照常运行。
    /// </summary>
    private static void NetBodyFixedUpdatePrefix(Together.NetBody __instance)
    {
        if (!Together.Net.IsRunning || Together.Net.IsClient) return;
        var body = __instance.body;
        if (body != null && NpcFeedbackScope.IsNpc(body))
            __instance._lastSyncPacketReceiveTick = Together.Net.ServerTick;
    }

    private static int _replicationLogged;

    /// <summary>服务器为本 Mod NPC 写入同步变量（Together 只为本地身体写，服务器 NPC 会在客户端冻结在出生点）。</summary>
    private static void SyncBodyUpdatePostfix(Together.SyncBody __instance)
    {
        if (!__instance.IsServer) return;
        var nb = __instance.nb;
        if (nb == null || nb.IsLocal) return;
        var body = nb.body;
        if (body == null || !NpcFeedbackScope.IsNpc(body)) return;
        __instance.WriteBodyData();
        __instance._moveDir.Value = (Together.SByteScalarVec2)body.moveDir;
        if (_replicationLogged < 3)
        {
            _replicationLogged++;
            Plugin.Log.LogInfo($"[TogetherBackend] Replicating server NPC {body.name} (netId {nb.netId.id}).");
        }
    }

    private static void TooltipPostfix(Together.NetBody __instance, ref string tooltipName_text)
    {
        var body = __instance.body;
        if (body == null || !body.TryGetComponent<NetworkNpcProxy>(out var proxy)) return;
        NpcCommandMenu.SetHovered(proxy);
        if (!string.IsNullOrWhiteSpace(proxy.DisplayName) && tooltipName_text.StartsWith(__instance.bodyName, StringComparison.Ordinal))
            tooltipName_text = proxy.DisplayName + tooltipName_text.Substring(__instance.bodyName.Length);
    }

    private static void TalkerTalkPrefix(Talker __instance)
    {
        if (!Together.Net.IsRunning) return;
        var body = __instance.body;
        if (body != null && (NpcFeedbackScope.IsNpc(body) || body.GetComponent<NetworkNpcProxy>() != null))
            Together.Talker_Talk_MultiplayerPatch.force_run = true;
    }
}
