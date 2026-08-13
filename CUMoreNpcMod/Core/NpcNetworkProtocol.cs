using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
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
    public NpcNetworkSnapshot(string npcId, uint networkBodyIndex, string displayName, string ownerPlayerId,
        bool isAlive, bool isCompanion, bool isHolding, Vector3 position)
    {
        NpcId = npcId;
        NetworkBodyIndex = networkBodyIndex;
        DisplayName = displayName;
        OwnerPlayerId = ownerPlayerId;
        IsAlive = isAlive;
        IsCompanion = isCompanion;
        IsHolding = isHolding;
        Position = position;
    }

    public string NpcId { get; }
    public uint NetworkBodyIndex { get; }
    public string DisplayName { get; }
    public string OwnerPlayerId { get; }
    public bool IsAlive { get; }
    public bool IsCompanion { get; }
    public bool IsHolding { get; }
    public Vector3 Position { get; }
}

internal static class NpcNetworkProtocol
{
    private const ushort CommandRequestMessage = 0xCE10;
    private const ushort CommandAckMessage = 0xCE11;
    private const ushort SnapshotMessage = 0xCE12;
    private const ushort RemoveMessage = 0xCE13;
    private const ushort SyncRequestMessage = 0xCE14;
    private const float SnapshotInterval = 0.5f;
    private const float InteractionLockTimeout = 15f;

    private static readonly Dictionary<string, NetworkNpcProxy> Proxies = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, Action<NpcNetworkResult>> PendingRequests = new();
    private static readonly Dictionary<string, InteractionLock> InteractionLocks = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, NpcNetworkSnapshot> LastSnapshots = new(StringComparer.Ordinal);

    private static Assembly? _assembly;
    private static Type? _netType;
    private static Type? _readerType;
    private static Type? _writerType;
    private static Type? _deliveryType;
    private static Type? _netBodyType;
    private static Type? _netPlayerType;
    private static MethodInfo? _createWriter;
    private static MethodInfo? _clientSend;
    private static MethodInfo? _serverSendTo;
    private static MethodInfo? _serverSendToClients;
    private static MethodInfo? _registerServer;
    private static MethodInfo? _registerClient;
    private static MethodInfo? _getNetBodyFromId;
    private static MethodInfo? _getPersistentId;
    private static PropertyInfo? _netIdProperty;
    private static PropertyInfo? _clientPlayersProperty;
    private static object? _reliableOrdered;
    private static bool _bound;
    private static bool _syncRequested;
    private static uint _nextRequestId = 1;
    private static float _nextBindAttempt;
    private static float _nextSnapshotAt;

    internal static IReadOnlyCollection<NetworkNpcProxy> RemoteNpcs => Proxies.Values;

    internal static void Tick()
    {
        NpcKrokMpCompat.RetryInitialize();
        if (!_bound && Time.unscaledTime >= _nextBindAttempt)
        {
            _nextBindAttempt = Time.unscaledTime + 1f;
            TryBind();
        }

        if (!_bound || !NpcKrokMpCompat.IsNetworkRunning)
        {
            _syncRequested = false;
            return;
        }

        if (NpcKrokMpCompat.IsNetworkClient && !_syncRequested)
        {
            _syncRequested = SendToServer(SyncRequestMessage, null);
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

    internal static void PublishSpawn(NpcController npc)
    {
        if (!_bound || !NpcKrokMpCompat.IsNetworkRunning || !NpcKrokMpCompat.IsSpawnAuthority()) return;
        SendSnapshot(BuildSnapshot(npc), null);
    }

    internal static void PublishState(NpcController npc)
    {
        if (!_bound || !NpcKrokMpCompat.IsNetworkRunning || !NpcKrokMpCompat.IsSpawnAuthority()) return;
        var snapshot = BuildSnapshot(npc);
        if (LastSnapshots.TryGetValue(snapshot.NpcId, out var previous) && SnapshotEquals(previous, snapshot)) return;
        SendSnapshot(snapshot, null);
    }

    internal static void PublishRemove(NpcController npc)
    {
        if (!_bound || !NpcKrokMpCompat.IsNetworkRunning || !NpcKrokMpCompat.IsSpawnAuthority()) return;
        var npcId = GetNpcId(npc);
        LastSnapshots.Remove(npcId);
        InteractionLocks.Remove(npcId);
        SendToClients(RemoveMessage, writer => Put(writer, npcId), null);
    }

    internal static void RequestCommand(string npcId, NpcNetworkCommand command, Vector3 position,
        Action<NpcNetworkResult>? callback = null)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            callback?.Invoke(NpcNetworkResult.Invalid);
            return;
        }

        if (!NpcKrokMpCompat.IsNetworkRunning)
        {
            var local = FindController(npcId);
            var result = local != null ? ExecuteCommand(local, command, position) : NpcNetworkResult.NotFound;
            callback?.Invoke(result);
            return;
        }

        if (NpcKrokMpCompat.IsSpawnAuthority() && !NpcKrokMpCompat.IsNetworkClient)
        {
            var local = FindController(npcId);
            var result = local != null ? ExecuteCommand(local, command, position) : NpcNetworkResult.NotFound;
            callback?.Invoke(result);
            return;
        }

        var requestId = _nextRequestId++;
        if (callback != null) PendingRequests[requestId] = callback;
        if (!SendToServer(CommandRequestMessage, writer =>
            {
                Put(writer, requestId);
                Put(writer, npcId);
                Put(writer, (byte)command);
                Put(writer, position.x);
                Put(writer, position.y);
                Put(writer, position.z);
            }))
        {
            PendingRequests.Remove(requestId);
            callback?.Invoke(NpcNetworkResult.Unavailable);
        }
    }

    internal static void RequestInteraction(INpcCommandTarget target, Action<NpcNetworkResult> callback) =>
        RequestCommand(target.NetworkNpcId, NpcNetworkCommand.BeginInteraction, Vector3.zero, callback);

    internal static void EndInteraction(INpcCommandTarget target) =>
        RequestCommand(target.NetworkNpcId, NpcNetworkCommand.EndInteraction, Vector3.zero);

    private static void TryBind()
    {
        try
        {
            Assembly? found = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name == "KrokoshaCasualtiesMP") { found = assembly; break; }
            }
            if (found == null) return;
            _assembly = found;
            _netType = found.GetType("KrokoshaCasualtiesMP.Net");
            _netBodyType = found.GetType("KrokoshaCasualtiesMP.NetBody");
            _netPlayerType = found.GetType("KrokoshaCasualtiesMP.NetPlayer");
            _readerType = Type.GetType("LiteNetLib.Utils.NetDataReader, LiteNetLib");
            _writerType = Type.GetType("LiteNetLib.Utils.NetDataWriter, LiteNetLib");
            _deliveryType = Type.GetType("LiteNetLib.DeliveryMethod, LiteNetLib");
            if (_netType == null || _readerType == null || _writerType == null || _deliveryType == null) return;

            const BindingFlags allStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            _createWriter = _netType.GetMethod("CreateWriter", allStatic, null, new[] { typeof(ushort) }, null);
            _registerServer = _netType.GetMethod("RegisterServerReciever", allStatic);
            _registerClient = _netType.GetMethod("RegisterClientReciever", allStatic);
            _clientSend = _netType.GetMethod("Client_Send", allStatic);
            _serverSendTo = FindMethod(_netType, "Server_SendTo", p => p.Length == 3 && p[2].ParameterType.GetElementType() == typeof(uint));
            _serverSendToClients = FindMethod(_netType, "Server_SendToClients", p => p.Length == 3 && p[2].ParameterType.GetElementType() == typeof(uint));
            _getNetBodyFromId = _netBodyType?.GetMethod("GetNetBodyFromId", allStatic, null, new[] { typeof(uint) }, null);
            _netIdProperty = _netBodyType?.GetProperty("netId", BindingFlags.Public | BindingFlags.Instance);
            _getPersistentId = _netPlayerType?.GetMethod("GetPersistentId", BindingFlags.Public | BindingFlags.Instance);
            _clientPlayersProperty = _netPlayerType?.GetProperty("ClientIdToPlayerDict", allStatic);
            _reliableOrdered = Enum.Parse(_deliveryType, "ReliableOrdered");
            if (_createWriter == null || _registerServer == null || _registerClient == null || _clientSend == null) return;

            Register(_registerServer, CommandRequestMessage, nameof(OnCommandRequest));
            Register(_registerServer, SyncRequestMessage, nameof(OnSyncRequest));
            Register(_registerClient, CommandAckMessage, nameof(OnCommandAck));
            Register(_registerClient, SnapshotMessage, nameof(OnSnapshot));
            Register(_registerClient, RemoveMessage, nameof(OnRemove));
            _bound = true;
            Plugin.Log.LogInfo("[NpcNetworkProtocol] KrokMP protocol registered.");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcNetworkProtocol] Bind deferred: {ex.GetBaseException().Message}");
        }
    }

    private static MethodInfo? FindMethod(Type type, string name, Func<ParameterInfo[], bool> predicate)
    {
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            if (method.Name == name && predicate(method.GetParameters())) return method;
        return null;
    }

    private static void Register(MethodInfo registerMethod, ushort messageId, string bridgeName)
    {
        var delegateType = registerMethod.GetParameters()[1].ParameterType;
        var invoke = delegateType.GetMethod("Invoke")!;
        var parameters = invoke.GetParameters();
        var dynamic = new DynamicMethod("CUMoreNpc_" + bridgeName, invoke.ReturnType,
            new[] { parameters[0].ParameterType, parameters[1].ParameterType }, typeof(NpcNetworkProtocol).Module, true);
        var il = dynamic.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldind_Ref);
        il.Emit(OpCodes.Call, typeof(NpcNetworkProtocol).GetMethod(bridgeName, BindingFlags.NonPublic | BindingFlags.Static)!);
        il.Emit(OpCodes.Ret);
        var handler = dynamic.CreateDelegate(delegateType);
        registerMethod.Invoke(null, new object[] { messageId, handler });
    }

    private static void OnCommandRequest(uint callerClientId, object reader)
    {
        var requestId = Get<uint>(reader, "GetUInt");
        var npcId = Get<string>(reader, "GetString") ?? string.Empty;
        var command = (NpcNetworkCommand)Get<byte>(reader, "GetByte");
        var position = new Vector3(Get<float>(reader, "GetFloat"), Get<float>(reader, "GetFloat"), Get<float>(reader, "GetFloat"));
        var result = AuthorizeAndExecute(callerClientId, npcId, command, position);
        SendToClient(CommandAckMessage, writer => { Put(writer, requestId); Put(writer, (byte)result); }, callerClientId);
    }

    private static void OnSyncRequest(uint callerClientId, object reader)
    {
        foreach (var npc in NpcController.Instances)
            if (npc != null && npc.IsAlive) SendSnapshot(BuildSnapshot(npc), callerClientId);
    }

    private static void OnCommandAck(uint callerClientId, object reader)
    {
        var requestId = Get<uint>(reader, "GetUInt");
        var result = (NpcNetworkResult)Get<byte>(reader, "GetByte");
        if (!PendingRequests.TryGetValue(requestId, out var callback)) return;
        PendingRequests.Remove(requestId);
        callback(result);
    }

    private static void OnSnapshot(uint callerClientId, object reader)
    {
        var snapshot = new NpcNetworkSnapshot(
            Get<string>(reader, "GetString") ?? string.Empty,
            Get<uint>(reader, "GetUInt"),
            Get<string>(reader, "GetString") ?? "NPC",
            Get<string>(reader, "GetString") ?? string.Empty,
            Get<bool>(reader, "GetBool"),
            Get<bool>(reader, "GetBool"),
            Get<bool>(reader, "GetBool"),
            new Vector3(Get<float>(reader, "GetFloat"), Get<float>(reader, "GetFloat"), Get<float>(reader, "GetFloat")));
        ApplySnapshot(snapshot);
    }

    private static void OnRemove(uint callerClientId, object reader)
    {
        var npcId = Get<string>(reader, "GetString") ?? string.Empty;
        if (!Proxies.TryGetValue(npcId, out var proxy) || proxy == null) return;
        Proxies.Remove(npcId);
        UnityEngine.Object.Destroy(proxy);
    }

    private static NpcNetworkResult AuthorizeAndExecute(uint callerClientId, string npcId,
        NpcNetworkCommand command, Vector3 position)
    {
        var npc = FindController(npcId);
        if (npc == null || !npc.IsAlive) return NpcNetworkResult.NotFound;
        var callerId = GetPersistentId(callerClientId);
        if (string.IsNullOrWhiteSpace(callerId)) return NpcNetworkResult.Invalid;
        if (npc.Behavior is CompanionBehavior)
        {
            CompanionOwnerResolver.TryAssignNearestOwner(npc);
            if (!string.Equals(npc.Metadata.OwnerPlayerId, callerId, StringComparison.Ordinal))
                return NpcNetworkResult.NotOwner;
        }
        else if (command is not NpcNetworkCommand.BeginInteraction and not NpcNetworkCommand.EndInteraction)
        {
            return NpcNetworkResult.Invalid;
        }

        if (command == NpcNetworkCommand.BeginInteraction)
        {
            if (InteractionLocks.TryGetValue(npcId, out var current) && current.ClientId != callerClientId && current.ExpiresAt > Time.unscaledTime)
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
            case NpcNetworkCommand.Dismiss: return NpcNetworkResult.Invalid;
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
        var netId = 0u;
        var netBody = NpcKrokMpCompat.GetNetBodyFromBody(npc.Body);
        try { if (netBody != null && _netIdProperty != null) netId = (uint)(_netIdProperty.GetValue(netBody) ?? 0u); } catch { }
        var companion = npc.Behavior as CompanionBehavior;
        return new NpcNetworkSnapshot(GetNpcId(npc), netId, npc.GetDisplayName(), npc.Metadata.OwnerPlayerId ?? string.Empty,
            npc.IsAlive, companion != null, companion?.IsHolding ?? false, npc.transform.position);
    }

    private static void SendSnapshot(NpcNetworkSnapshot snapshot, uint? clientId)
    {
        LastSnapshots[snapshot.NpcId] = snapshot;
        Action<object> payload = writer =>
        {
            Put(writer, snapshot.NpcId); Put(writer, snapshot.NetworkBodyIndex); Put(writer, snapshot.DisplayName);
            Put(writer, snapshot.OwnerPlayerId); Put(writer, snapshot.IsAlive); Put(writer, snapshot.IsCompanion);
            Put(writer, snapshot.IsHolding); Put(writer, snapshot.Position.x); Put(writer, snapshot.Position.y); Put(writer, snapshot.Position.z);
        };
        if (clientId.HasValue) SendToClient(SnapshotMessage, payload, clientId.Value);
        else SendToClients(SnapshotMessage, payload, null);
    }

    private static void ApplySnapshot(NpcNetworkSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.NpcId)) return;
        Body? body = null;
        try
        {
            var netBody = snapshot.NetworkBodyIndex != 0 ? _getNetBodyFromId?.Invoke(null, new object[] { snapshot.NetworkBodyIndex }) : null;
            body = NpcKrokMpCompat.GetBodyFromNetBody(netBody);
        }
        catch { }
        if (!Proxies.TryGetValue(snapshot.NpcId, out var proxy) || proxy == null)
        {
            if (body == null) return;
            proxy = body.GetComponent<NetworkNpcProxy>() ?? body.gameObject.AddComponent<NetworkNpcProxy>();
            Proxies[snapshot.NpcId] = proxy;
        }
        proxy.ApplySnapshot(snapshot, body);
    }

    private static NpcController? FindController(string npcId)
    {
        foreach (var npc in NpcController.Instances)
            if (npc != null && string.Equals(GetNpcId(npc), npcId, StringComparison.Ordinal)) return npc;
        return null;
    }

    private static string GetPersistentId(uint clientId)
    {
        try
        {
            if (_clientPlayersProperty?.GetValue(null) is not IDictionary players || !players.Contains(clientId)) return string.Empty;
            var player = players[clientId];
            return player != null ? (_getPersistentId?.Invoke(player, null) as string ?? string.Empty) : string.Empty;
        }
        catch { return string.Empty; }
    }

    private static bool SendToServer(ushort messageId, Action<object>? payload)
    {
        if (!_bound || _createWriter == null || _clientSend == null || _reliableOrdered == null) return false;
        try
        {
            var writer = _createWriter.Invoke(null, new object[] { messageId })!;
            payload?.Invoke(writer);
            _clientSend.Invoke(null, new[] { _reliableOrdered, writer });
            return true;
        }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcNetworkProtocol] Client send failed: {ex.GetBaseException().Message}"); return false; }
    }

    private static void SendToClient(ushort messageId, Action<object> payload, uint clientId)
    {
        if (_createWriter == null || _serverSendTo == null || _reliableOrdered == null) return;
        try
        {
            var writer = _createWriter.Invoke(null, new object[] { messageId })!;
            payload(writer);
            _serverSendTo.Invoke(null, new object[] { _reliableOrdered, writer, clientId });
        }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcNetworkProtocol] Server send failed: {ex.GetBaseException().Message}"); }
    }

    private static void SendToClients(ushort messageId, Action<object> payload, uint? exceptClientId)
    {
        if (_createWriter == null || _serverSendToClients == null || _reliableOrdered == null) return;
        try
        {
            var writer = _createWriter.Invoke(null, new object[] { messageId })!;
            payload(writer);
            var except = exceptClientId ?? uint.MaxValue;
            _serverSendToClients.Invoke(null, new object[] { _reliableOrdered, writer, except });
        }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcNetworkProtocol] Broadcast failed: {ex.GetBaseException().Message}"); }
    }

    private static void Put(object writer, object value)
    {
        _writerType!.GetMethod("Put", BindingFlags.Public | BindingFlags.Instance, null, new[] { value.GetType() }, null)!.Invoke(writer, new[] { value });
    }

    private static T Get<T>(object reader, string method) => (T)_readerType!.GetMethod(method, Type.EmptyTypes)!.Invoke(reader, null)!;

    private static bool SnapshotEquals(NpcNetworkSnapshot a, NpcNetworkSnapshot b) =>
        a.NetworkBodyIndex == b.NetworkBodyIndex && a.DisplayName == b.DisplayName && a.OwnerPlayerId == b.OwnerPlayerId &&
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
        internal InteractionLock(uint clientId, float expiresAt) { ClientId = clientId; ExpiresAt = expiresAt; }
        internal uint ClientId { get; }
        internal float ExpiresAt { get; }
    }
}
