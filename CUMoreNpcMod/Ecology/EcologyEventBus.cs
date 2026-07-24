using System;
using CUMoreNpcMod.Controller;

namespace CUMoreNpcMod.Ecology;

public enum NpcRemovalReason
{
    Destroyed,
    CorpseExpired,
    EcologyRecycle,
    LayerTransition,
    Dismissed,
    WorldReset
}

public static class EcologyEventBus
{
    public static event Action<NpcController>? NpcSpawned;
    public static event Action<NpcController>? NpcDied;
    public static event Action<NpcController, NpcRemovalReason>? NpcRemoved;

    internal static void PublishSpawned(NpcController npc) => NpcSpawned?.Invoke(npc);
    internal static void PublishDied(NpcController npc) => NpcDied?.Invoke(npc);
    internal static void PublishRemoved(NpcController npc, NpcRemovalReason reason) => NpcRemoved?.Invoke(npc, reason);
}
