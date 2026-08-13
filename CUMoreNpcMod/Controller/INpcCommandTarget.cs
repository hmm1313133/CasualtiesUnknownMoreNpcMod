using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Ecology;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

internal interface INpcCommandTarget
{
    string NetworkNpcId { get; }
    string DisplayName { get; }
    string OwnerPlayerId { get; }
    bool IsRemote { get; }
    bool IsAlive { get; }
    bool IsCompanion { get; }
    bool IsHolding { get; }
    Transform TargetTransform { get; }
    Body? NpcBody { get; }
    NpcDefinition? Definition { get; }
    NpcBehaviorBase? Behavior { get; }
    NpcSpawnMetadata? Metadata { get; }

    void RequestFollow();
    void RequestHold();
    void RequestRally(Vector3 position);
    void RequestDismiss();
}
