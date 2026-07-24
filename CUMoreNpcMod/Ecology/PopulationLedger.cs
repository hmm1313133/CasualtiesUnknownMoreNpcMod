using System;
using System.Collections.Generic;
using CUMoreNpcMod.Controller;

namespace CUMoreNpcMod.Ecology;

/// <summary>Raider、Companion 与尸体的权威端运行时账本。</summary>
public sealed class PopulationLedger : IDisposable
{
    private const int MaxCorpses = 6;
    private readonly Dictionary<Guid, NpcController> _live = new();
    private readonly Dictionary<Guid, NpcController> _corpses = new();
    private readonly Queue<Guid> _corpseOrder = new();

    public PopulationLedger()
    {
        EcologyEventBus.NpcSpawned += OnSpawned;
        EcologyEventBus.NpcDied += OnDied;
        EcologyEventBus.NpcRemoved += OnRemoved;
    }

    public int RaiderCount => CountLive(PopulationLedgerKind.Raider);
    public int CompanionCount => CountLive(PopulationLedgerKind.Companion);
    public int LiveCount => _live.Count;
    public int CorpseCount => _corpses.Count;

    public bool Contains(Guid spawnId) => _live.ContainsKey(spawnId) || _corpses.ContainsKey(spawnId);

    public void CopyLiveRaiders(List<NpcController> output)
    {
        output.Clear();
        foreach (var pair in _live)
        {
            var npc = pair.Value;
            if (npc != null && npc.Metadata.Ledger == PopulationLedgerKind.Raider)
                output.Add(npc);
        }
    }

    public void Reconcile(IReadOnlyList<NpcController> instances)
    {
        _live.Clear();
        _corpses.Clear();
        _corpseOrder.Clear();
        for (var i = 0; i < instances.Count; i++)
        {
            var npc = instances[i];
            if (npc == null || npc.Metadata == null) continue;
            if (npc.IsAlive)
                _live[npc.Metadata.SpawnId] = npc;
            else
            {
                _corpses[npc.Metadata.SpawnId] = npc;
                _corpseOrder.Enqueue(npc.Metadata.SpawnId);
            }
        }
    }

    public void Clear()
    {
        _live.Clear();
        _corpses.Clear();
        _corpseOrder.Clear();
    }

    public void Dispose()
    {
        EcologyEventBus.NpcSpawned -= OnSpawned;
        EcologyEventBus.NpcDied -= OnDied;
        EcologyEventBus.NpcRemoved -= OnRemoved;
        Clear();
    }

    private int CountLive(PopulationLedgerKind kind)
    {
        var count = 0;
        foreach (var pair in _live)
            if (pair.Value.Metadata.Ledger == kind) count++;
        return count;
    }

    private void OnSpawned(NpcController npc)
    {
        _live[npc.Metadata.SpawnId] = npc;
        _corpses.Remove(npc.Metadata.SpawnId);
    }

    private void OnDied(NpcController npc)
    {
        _live.Remove(npc.Metadata.SpawnId);
        _corpses[npc.Metadata.SpawnId] = npc;
        _corpseOrder.Enqueue(npc.Metadata.SpawnId);
        TrimOldestCorpses();
    }

    private void TrimOldestCorpses()
    {
        while (_corpses.Count > MaxCorpses && _corpseOrder.Count > 0)
        {
            var oldestId = _corpseOrder.Dequeue();
            if (!_corpses.TryGetValue(oldestId, out var oldest)) continue;
            oldest.DestroyNpc(NpcRemovalReason.CorpseExpired);
        }
    }

    private void OnRemoved(NpcController npc, NpcRemovalReason reason)
    {
        _live.Remove(npc.Metadata.SpawnId);
        _corpses.Remove(npc.Metadata.SpawnId);
    }
}
