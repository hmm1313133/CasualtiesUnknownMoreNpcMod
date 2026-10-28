using System;
using LiteNetLib.Utils;
using UnityEngine;

namespace CUMoreNpcMod.Core.Multiplayer;

/// <summary>
/// NPC 协议的线格式层（Together 自定义消息通道）。
///
/// 所有 LiteNetLib/Together 类型只出现在本类中：<see cref="NpcNetworkProtocol"/> 保持不引用这些类型，
/// 未安装 Together 时其方法可以安全 JIT。本类只在 <see cref="NpcKrokMpCompat.Available"/> 为真时被调用。
/// 消息名经 Together 的 StableHash 映射为 uint，与其他 Mod 冲突时注册抛出异常并记录。
/// </summary>
internal static class NpcNetworkWire
{
    private const string CommandRequest = "CUMoreNpc.CommandRequest";
    private const string CommandAck = "CUMoreNpc.CommandAck";
    private const string Snapshot = "CUMoreNpc.Snapshot";
    private const string Remove = "CUMoreNpc.Remove";
    private const string SyncRequest = "CUMoreNpc.SyncRequest";

    private static bool _registered;

    // NetDataWriter.Put 的重载组含 ReadOnlySpan<T> 版本，net48 引用程序集没有 Span，
    // 编译期无法对 w.Put(x) 做重载解析。按精确签名绑定开放实例委托，运行时零反射开销。
    // 绑定放在 TryRegister 的 try 内（不用静态字段初始化器）：签名不符时只禁用联机协议，
    // 不会让类型初始化失败、进而每帧把异常抛进 Plugin.Update。
    private static Action<NetDataWriter, uint> PutUInt = null!;
    private static Action<NetDataWriter, string> PutString = null!;
    private static Action<NetDataWriter, byte> PutByte = null!;
    private static Action<NetDataWriter, float> PutFloat = null!;
    private static Action<NetDataWriter, bool> PutBool = null!;
    private static bool _writersBound;

    private static void BindWriters()
    {
        if (_writersBound) return;
        PutUInt = Bind<uint>();
        PutByte = Bind<byte>();
        PutFloat = Bind<float>();
        PutBool = Bind<bool>();
        // Together 附带的 LiteNetLib 2.1.4 字符串写入是 Put(string value, int maxLength = 0)，没有单参版本。
        var putStringMaxLen = BindExact<Action<NetDataWriter, string, int>>(typeof(string), typeof(int));
        PutString = (w, s) => putStringMaxLen(w, s ?? string.Empty, 0);
        _writersBound = true;
    }

    private static Action<NetDataWriter, T> Bind<T>() => BindExact<Action<NetDataWriter, T>>(typeof(T));

    private static TDelegate BindExact<TDelegate>(params Type[] parameters) where TDelegate : Delegate
    {
        var method = typeof(NetDataWriter).GetMethod("Put", parameters)
            ?? throw new MissingMethodException(nameof(NetDataWriter),
                $"Put({string.Join(", ", Array.ConvertAll(parameters, p => p.Name))})");
        return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), method);
    }

    /// <summary>签名绑定失败（Together/LiteNetLib 版本不兼容）后永久停用，避免每秒重试刷日志。</summary>
    public static bool Disabled { get; private set; }

    /// <summary>注册收包处理（进程内一次；Together 的自定义接收器表不随会话清空）。</summary>
    public static bool TryRegister()
    {
        if (_registered) return true;
        if (Disabled) return false;
        try
        {
            BindWriters();
        }
        catch (Exception ex)
        {
            Disabled = true;
            Plugin.Log.LogError($"[NpcNetworkWire] LiteNetLib writer binding failed, NPC network protocol disabled " +
                $"(Together/LiteNetLib version mismatch?): {ex.GetBaseException().Message}");
            return false;
        }

        try
        {
            TogetherBackend.RegisterServerReceiver(CommandRequest, OnCommandRequest);
            TogetherBackend.RegisterServerReceiver(SyncRequest, (client, _) => NpcNetworkProtocol.OnSyncRequest(client));
            TogetherBackend.RegisterClientReceiver(CommandAck, OnCommandAck);
            TogetherBackend.RegisterClientReceiver(Snapshot, OnSnapshot);
            TogetherBackend.RegisterClientReceiver(Remove, reader => NpcNetworkProtocol.OnRemove(reader.GetString()));
            _registered = true;
            Plugin.Log.LogInfo("[NpcNetworkWire] Together custom messages registered.");
        }
        catch (Exception ex)
        {
            // 重复注册（如热重载）视为已注册；其他异常下次 Tick 重试。
            _registered = ex is System.Data.DuplicateNameException;
            Plugin.Log.LogWarning($"[NpcNetworkWire] Register failed: {ex.GetBaseException().Message}");
        }
        return _registered;
    }

    // ─── 发送 ───

    public static bool SendCommandRequest(uint requestId, string npcId, NpcNetworkCommand command, Vector3 position)
    {
        return TrySend(() =>
        {
            var w = TogetherBackend.CreateWriter(CommandRequest);
            PutUInt(w, requestId);
            PutString(w, npcId);
            PutByte(w, (byte)command);
            PutFloat(w, position.x);
            PutFloat(w, position.y);
            PutFloat(w, position.z);
            TogetherBackend.SendToServer(w);
        }, "command request");
    }

    public static bool SendSyncRequest() =>
        TrySend(() => TogetherBackend.SendToServer(TogetherBackend.CreateWriter(SyncRequest)), "sync request");

    public static void SendCommandAck(ushort clientId, uint requestId, NpcNetworkResult result)
    {
        TrySend(() =>
        {
            var w = TogetherBackend.CreateWriter(CommandAck);
            PutUInt(w, requestId);
            PutByte(w, (byte)result);
            TogetherBackend.SendToClient(w, clientId);
        }, "command ack");
    }

    /// <summary>clientId 为 null 时发给全部远端客户端。</summary>
    public static void SendSnapshot(NpcNetworkSnapshot s, ushort? clientId)
    {
        TrySend(() =>
        {
            var w = TogetherBackend.CreateWriter(Snapshot);
            PutString(w, s.NpcId);
            PutUInt(w, s.NetworkBodyIndex);
            PutString(w, s.NpcKey);
            PutString(w, s.SkinName);
            PutString(w, s.DisplayName);
            PutString(w, s.OwnerPlayerId);
            PutBool(w, s.IsAlive);
            PutBool(w, s.IsCompanion);
            PutBool(w, s.IsHolding);
            PutFloat(w, s.Position.x);
            PutFloat(w, s.Position.y);
            PutFloat(w, s.Position.z);
            if (clientId.HasValue) TogetherBackend.SendToClient(w, clientId.Value);
            else TogetherBackend.SendToRemoteClients(w);
        }, "snapshot");
    }

    public static void SendRemove(string npcId)
    {
        TrySend(() =>
        {
            var w = TogetherBackend.CreateWriter(Remove);
            PutString(w, npcId);
            TogetherBackend.SendToRemoteClients(w);
        }, "remove");
    }

    private static bool TrySend(Action send, string what)
    {
        try
        {
            send();
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcNetworkWire] Send {what} failed: {ex.GetBaseException().Message}");
            return false;
        }
    }

    // ─── 接收 ───

    private static void OnCommandRequest(ushort clientId, NetDataReader r)
    {
        var requestId = r.GetUInt();
        var npcId = r.GetString() ?? string.Empty;
        var command = (NpcNetworkCommand)r.GetByte();
        var position = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
        NpcNetworkProtocol.OnCommandRequest(clientId, requestId, npcId, command, position);
    }

    private static void OnCommandAck(NetDataReader r)
    {
        var requestId = r.GetUInt();
        var result = (NpcNetworkResult)r.GetByte();
        NpcNetworkProtocol.OnCommandAck(requestId, result);
    }

    private static void OnSnapshot(NetDataReader r)
    {
        var snapshot = new NpcNetworkSnapshot(
            npcId: r.GetString() ?? string.Empty,
            networkBodyIndex: r.GetUInt(),
            npcKey: r.GetString() ?? string.Empty,
            skinName: r.GetString() ?? string.Empty,
            displayName: r.GetString() ?? "NPC",
            ownerPlayerId: r.GetString() ?? string.Empty,
            isAlive: r.GetBool(),
            isCompanion: r.GetBool(),
            isHolding: r.GetBool(),
            position: new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()));
        NpcNetworkProtocol.OnSnapshot(snapshot);
    }
}
