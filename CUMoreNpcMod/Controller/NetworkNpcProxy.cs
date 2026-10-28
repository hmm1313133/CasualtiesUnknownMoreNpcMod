using System;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Ecology;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

internal sealed class NetworkNpcProxy : MonoBehaviour, INpcCommandTarget
{
    public string NetworkNpcId { get; private set; } = string.Empty;
    public string DisplayName { get; private set; } = "NPC";
    public string OwnerPlayerId { get; private set; } = string.Empty;
    public bool IsRemote => true;
    public bool IsAlive { get; private set; } = true;
    public bool IsCompanion { get; private set; }
    public bool IsHolding { get; private set; }
    public Transform TargetTransform => transform;
    public Body? NpcBody { get; private set; }
    public NpcDefinition? Definition => null;
    public NpcBehaviorBase? Behavior => null;
    public NpcSpawnMetadata? Metadata => null;
    internal uint NetworkBodyIndex { get; private set; }
    internal Vector3 AuthoritativePosition { get; private set; }
    internal float LastSnapshotTime { get; private set; }

    // 客户端已应用的外观（快照重复到达时避免重放皮肤/改名）。
    internal string? AppliedSkin;
    internal string? AppliedName;

    internal void ApplySnapshot(NpcNetworkSnapshot snapshot, Body? body)
    {
        NetworkNpcId = snapshot.NpcId;
        DisplayName = string.IsNullOrWhiteSpace(snapshot.DisplayName) ? "NPC" : snapshot.DisplayName;
        OwnerPlayerId = snapshot.OwnerPlayerId ?? string.Empty;
        IsAlive = snapshot.IsAlive;
        IsCompanion = snapshot.IsCompanion;
        IsHolding = snapshot.IsHolding;
        NetworkBodyIndex = snapshot.NetworkBodyIndex;
        AuthoritativePosition = snapshot.Position;
        LastSnapshotTime = Time.unscaledTime;
        if (body != null)
        {
            NpcBody = body;
        }
    }

    public void RequestFollow() => NpcNetworkProtocol.RequestCommand(NetworkNpcId, NpcNetworkCommand.Follow, Vector3.zero);
    public void RequestHold() => NpcNetworkProtocol.RequestCommand(NetworkNpcId, NpcNetworkCommand.Hold, Vector3.zero);
    public void RequestRally(Vector3 position) => NpcNetworkProtocol.RequestCommand(NetworkNpcId, NpcNetworkCommand.Rally, position);
    public void RequestDismiss() => NpcNetworkProtocol.RequestCommand(NetworkNpcId, NpcNetworkCommand.Dismiss, Vector3.zero);
}
