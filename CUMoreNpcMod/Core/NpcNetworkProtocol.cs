using System.Collections.Generic;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core.Multiplayer;
using CUMoreNpcMod.Ecology;
using UnityEngine;

namespace CUMoreNpcMod.Core;

internal enum NpcNetworkCommand : byte
{
    Follow = 1,
    Hold = 2,
    Rally = 3,
    Dismiss = 4,
    BeginInteraction = 5,
    EndInteraction = 6,
}

internal enum NpcNetworkResult : byte
{
    Success = 0,
    NotFound = 1,
    NotOwner = 2,
    Busy = 3,
    Invalid = 4,
    Unavailable = 5,
}

internal readonly struct NpcNetworkSnapshot
{
    public NpcNetworkSnapshot(string npcId, uint networkBodyIndex, string npcKey, string skinName, string displayName,
        string ownerPlayerId, bool isAlive, bool isCompanion, bool isHolding, Vector3 position)
    {
        NpcId = npcId;
        NetworkBodyIndex = networkBodyIndex;
        NpcKey = npcKey;
        SkinName = skinName;
        DisplayName = displayName;
        OwnerPlayerId = ownerPlayerId;
        IsAlive = isAlive;
        IsCompanion = isCompanion;
        IsHolding = isHolding;
        Position = position;
    }

    public string NpcId { get; }
    /// <summary>Together NetBody.netId（knetid，ushort 范围）；0 = 未联网。</summary>
    public uint NetworkBodyIndex { get; }
    public string NpcKey { get; }
    public string SkinName { get; }
    public string DisplayName { get; }
    public string OwnerPlayerId { get; }
    public bool IsAlive { get; }
    public bool IsCompanion { get; }
    public bool IsHolding { get; }
    public Vector3 Position { get; }
}

/// <summary>
/// NPC 联机协议（服务器权威）：伙伴命令请求/应答、NPC 状态快照（含类型/皮肤/显示名，
/// Together 不同步 NPC 名字）、移除通知。线格式见 <see cref="NpcNetworkWire"/>。
/// 本类不引用 LiteNetLib/Together 类型，单机下可安全加载。
/// </summary>
internal static class NpcNetworkProtocol
{
    private const float SnapshotInterval = 0.5f;
    private const float InteractionLockTimeout = 15f;
    private const float PendingSnapshotTimeout = 10f;

    private static readonly Dictionary<string, NetworkNpcProxy> Proxies = new(System.StringComparer.Ordinal);
    private static readonly Dictionary<uint, System.Action<NpcNetworkResult>> PendingRequests = new();
    private static readonly Dictionary<string, InteractionLock> InteractionLocks = new(System.StringComparer.Ordinal);
    private static readonly Dictionary<string, NpcNetworkSnapshot> LastSnapshots = new(System.StringComparer.Ordinal);
    // 客户端：快照先于 SyncBody 复制到达时暂存，身体出现后再应用。
    private static readonly Dictionary<string, (NpcNetworkSnapshot Snapshot, float ReceivedAt)> PendingClientSnapshots =
        new(System.StringComparer.Ordinal);

    private static bool _bound;
    private static bool _syncRequested;
    private static uint _nextRequestId = 1;
    private static float _nextBindAttempt;
    private static float _nextSnapshotAt;

    internal static IReadOnlyCollection<NetworkNpcProxy> RemoteNpcs => Proxies.Values;

    internal static void Tick()
    {
        NpcKrokMpCompat.RetryInitialize();
        if (!NpcKrokMpCompat.Available) return;

        if (!_bound && Time.unscaledTime >= _nextBindAttempt)
        {
            _nextBindAttempt = Time.unscaledTime + 1f;
            _bound = NpcNetworkWire.TryRegister();
        }

        if (!_bound || !NpcKrokMpCompat.IsNetworkRunning)
        {
            _syncRequested = false;
            if (Proxies.Count > 0 || PendingClientSnapshots.Count > 0)
            {
                Proxies.Clear();
                PendingClientSnapshots.Clear();
            }
            return;
        }

        if (NpcKrokMpCompat.IsNetworkClient)
        {
            if (!_syncRequested) _syncRequested = NpcNetworkWire.SendSyncRequest();
            RetryPendingSnapshots();
        }

        if (NpcKrokMpCompat.IsSpawnAuthority() && Time.unscaledTime >= _nextSnapshotAt)
        {
            _nextSnapshotAt = Time.unscaledTime + SnapshotInterval;
            BroadcastAllSnapshots();
            ReleaseExpiredLocks();
        }
    }

    internal static string GetNpcId(NpcController npc) => npc.Metadata.SpawnId.ToString("N");

    internal static bool TryGetProxy(Body body, out NetworkNpcProxy? proxy)
    {
        proxy = body != null ? body.GetComponent<NetworkNpcProxy>() : null;
        return proxy != null;
    }

    private static bool CanPublish => _bound && NpcKrokMpCompat.IsNetworkRunning && NpcKrokMpCompat.IsSpawnAuthority();

    internal static void PublishSpawn(NpcController npc)
    {
        if (!CanPublish) return;
        SendSnapshot(BuildSnapshot(npc), null);
    }

    internal static void PublishState(NpcController npc)
    {
        if (!CanPublish) return;
        var snapshot = BuildSnapshot(npc);
        if (LastSnapshots.TryGetValue(snapshot.NpcId, out var previous) && SnapshotEquals(previous, snapshot)) return;
        SendSnapshot(snapshot, null);
    }

    internal static void PublishRemove(NpcController npc)
    {
        if (!CanPublish) return;
        var npcId = GetNpcId(npc);
        LastSnapshots.Remove(npcId);
        InteractionLocks.Remove(npcId);
        NpcNetworkWire.SendRemove(npcId);
    }

    internal static void RequestCommand(string npcId, NpcNetworkCommand command, Vector3 position,
        System.Action<NpcNetworkResult>? callback = null)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            callback?.Invoke(NpcNetworkResult.Invalid);
            return;
        }

        if (!NpcKrokMpCompat.IsNetworkRunning || (NpcKrokMpCompat.IsSpawnAuthority() && !NpcKrokMpCompat.IsNetworkClient))
        {
            var local = FindController(npcId);
            var result = local != null ? ExecuteCommand(local, command, position) : NpcNetworkResult.NotFound;
            callback?.Invoke(result);
            return;
        }

        if (!_bound)
        {
            callback?.Invoke(NpcNetworkResult.Unavailable);
            return;
        }

        var requestId = _nextRequestId++;
        if (callback != null) PendingRequests[requestId] = callback;
        if (!NpcNetworkWire.SendCommandRequest(requestId, npcId, command, position))
        {
            PendingRequests.Remove(requestId);
            callback?.Invoke(NpcNetworkResult.Unavailable);
        }
    }

    internal static void RequestInteraction(INpcCommandTarget target, System.Action<NpcNetworkResult> callback) =>
        RequestCommand(target.NetworkNpcId, NpcNetworkCommand.BeginInteraction, Vector3.zero, callback);

    internal static void EndInteraction(INpcCommandTarget target) =>
        RequestCommand(target.NetworkNpcId, NpcNetworkCommand.EndInteraction, Vector3.zero);

    // ─── 收包（由 NpcNetworkWire 解析后调用） ───

    internal static void OnCommandRequest(ushort clientId, uint requestId, string npcId,
        NpcNetworkCommand command, Vector3 position)
    {
        var result = AuthorizeAndExecute(clientId, npcId, command, position);
        NpcNetworkWire.SendCommandAck(clientId, requestId, result);
    }

    internal static void OnSyncRequest(ushort clientId)
    {
        foreach (var npc in NpcController.Instances)
            if (npc != null && npc.IsAlive) SendSnapshot(BuildSnapshot(npc), clientId);
    }

    internal static void OnCommandAck(uint requestId, NpcNetworkResult result)
    {
        if (!PendingRequests.TryGetValue(requestId, out var callback)) return;
        PendingRequests.Remove(requestId);
        callback(result);
    }

    internal static void OnSnapshot(NpcNetworkSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.NpcId)) return;
        if (!TryApplySnapshot(snapshot))
            PendingClientSnapshots[snapshot.NpcId] = (snapshot, Time.unscaledTime);
        else
            PendingClientSnapshots.Remove(snapshot.NpcId);
    }

    internal static void OnRemove(string npcId)
    {
        PendingClientSnapshots.Remove(npcId);
        if (!Proxies.TryGetValue(npcId, out var proxy) || proxy == null) return;
        Proxies.Remove(npcId);
        Object.Destroy(proxy);
    }

    // ─── 内部 ───

    private static bool TryApplySnapshot(NpcNetworkSnapshot snapshot)
    {
        var body = NpcKrokMpCompat.GetBodyFromNetId((ushort)snapshot.NetworkBodyIndex);
        if (!Proxies.TryGetValue(snapshot.NpcId, out var proxy) || proxy == null)
        {
            if (body == null) return false;
            proxy = body.GetComponent<NetworkNpcProxy>() ?? body.gameObject.AddComponent<NetworkNpcProxy>();
            Proxies[snapshot.NpcId] = proxy;
        }
        proxy.ApplySnapshot(snapshot, body);
        var target = body != null ? body : proxy.NpcBody;
        if (target != null)
        {
            Patches.NpcKrokMpClientPatches.ApplyClientAppearance(target, snapshot.NpcKey, snapshot.SkinName,
                proxy.DisplayName, ref proxy.AppliedSkin, ref proxy.AppliedName);
        }
        return true;
    }

    private static void RetryPendingSnapshots()
    {
        if (PendingClientSnapshots.Count == 0) return;
        var done = new List<string>();
        foreach (var pair in PendingClientSnapshots)
        {
            if (TryApplySnapshot(pair.Value.Snapshot) || Time.unscaledTime - pair.Value.ReceivedAt > PendingSnapshotTimeout)
                done.Add(pair.Key);
        }
        foreach (var id in done) PendingClientSnapshots.Remove(id);
    }

    private static NpcNetworkResult AuthorizeAndExecute(ushort callerClientId, string npcId,
        NpcNetworkCommand command, Vector3 position)
    {
        var npc = FindController(npcId);
        if (npc == null || !npc.IsAlive) return NpcNetworkResult.NotFound;
        var callerId = NpcKrokMpCompat.Available ? TogetherBackend.GetPersistentIdForClient(callerClientId) : string.Empty;
        if (string.IsNullOrWhiteSpace(callerId)) return NpcNetworkResult.Invalid;
        if (npc.Behavior is CompanionBehavior)
        {
            CompanionOwnerResolver.TryAssignNearestOwner(npc);
            if (!string.Equals(npc.Metadata.OwnerPlayerId, callerId, System.StringComparison.Ordinal))
                return NpcNetworkResult.NotOwner;
        }
        else if (command is not NpcNetworkCommand.BeginInteraction and not NpcNetworkCommand.EndInteraction)
        {
            return NpcNetworkResult.Invalid;
        }

        if (command == NpcNetworkCommand.BeginInteraction)
        {
            if (InteractionLocks.TryGetValue(npcId, out var current) && current.ClientId != callerClientId
                && current.ExpiresAt > Time.unscaledTime)
                return NpcNetworkResult.Busy;
            InteractionLocks[npcId] = new InteractionLock(callerClientId, Time.unscaledTime + InteractionLockTimeout);
            return NpcNetworkResult.Success;
        }
        if (command == NpcNetworkCommand.EndInteraction)
        {
            if (InteractionLocks.TryGetValue(npcId, out var current) && current.ClientId == callerClientId)
                InteractionLocks.Remove(npcId);
            return NpcNetworkResult.Success;
        }
        return ExecuteCommand(npc, command, position);
    }

    private static NpcNetworkResult ExecuteCommand(NpcController npc, NpcNetworkCommand command, Vector3 position)
    {
        if (npc.Behavior is not CompanionBehavior companion) return NpcNetworkResult.Invalid;
        switch (command)
        {
            case NpcNetworkCommand.Follow: companion.CommandFollow(); break;
            case NpcNetworkCommand.Hold: companion.CommandHold(); break;
            case NpcNetworkCommand.Rally: companion.CommandRally(); break;
            default: return NpcNetworkResult.Invalid;
        }
        PublishState(npc);
        return NpcNetworkResult.Success;
    }

    private static void BroadcastAllSnapshots()
    {
        foreach (var npc in NpcController.Instances)
            if (npc != null && npc.IsAlive) PublishState(npc);
    }

    private static NpcNetworkSnapshot BuildSnapshot(NpcController npc)
    {
        var netId = NpcKrokMpCompat.GetNetId(NpcKrokMpCompat.GetNetBodyFromBody(npc.Body));
        var companion = npc.Behavior as CompanionBehavior;
        return new NpcNetworkSnapshot(GetNpcId(npc), netId, npc.Definition.Key, npc.SkinName ?? string.Empty,
            npc.GetDisplayName(), npc.Metadata.OwnerPlayerId ?? string.Empty,
            npc.IsAlive, companion != null, companion?.IsHolding ?? false, npc.transform.position);
    }

    private static void SendSnapshot(NpcNetworkSnapshot snapshot, ushort? clientId)
    {
        LastSnapshots[snapshot.NpcId] = snapshot;
        NpcNetworkWire.SendSnapshot(snapshot, clientId);
    }

    private static NpcController? FindController(string npcId)
    {
        foreach (var npc in NpcController.Instances)
            if (npc != null && string.Equals(GetNpcId(npc), npcId, System.StringComparison.Ordinal)) return npc;
        return null;
    }

    private static bool SnapshotEquals(NpcNetworkSnapshot a, NpcNetworkSnapshot b) =>
        a.NetworkBodyIndex == b.NetworkBodyIndex && a.NpcKey == b.NpcKey && a.SkinName == b.SkinName
        && a.DisplayName == b.DisplayName && a.OwnerPlayerId == b.OwnerPlayerId &&
        a.IsAlive == b.IsAlive && a.IsCompanion == b.IsCompanion && a.IsHolding == b.IsHolding &&
        (a.Position - b.Position).sqrMagnitude < 0.04f;

    private static void ReleaseExpiredLocks()
    {
        if (InteractionLocks.Count == 0) return;
        var expired = new List<string>();
        foreach (var pair in InteractionLocks)
            if (pair.Value.ExpiresAt <= Time.unscaledTime) expired.Add(pair.Key);
        foreach (var npcId in expired) InteractionLocks.Remove(npcId);
    }

    private readonly struct InteractionLock
    {
        internal InteractionLock(ushort clientId, float expiresAt)
        {
            ClientId = clientId;
            ExpiresAt = expiresAt;
        }

        internal ushort ClientId { get; }
        internal float ExpiresAt { get; }
    }
}
