using System;
using System.Collections.Generic;
using CUMoreNpcMod.Controller;

namespace CUMoreNpcMod.Ecology;

public sealed class CompanionRoster : IDisposable
{
    private sealed class Entry
    {
        public NpcController? Controller;
        public CompanionSnapshot? PendingSnapshot;
    }

    private readonly Dictionary<Guid, Entry> _entries = new();

    public CompanionRoster()
    {
        EcologyEventBus.NpcSpawned += OnSpawned;
        EcologyEventBus.NpcDied += OnDied;
        EcologyEventBus.NpcRemoved += OnRemoved;
    }

    public int Count => _entries.Count;
    public int ActiveCount
    {
        get
        {
            var count = 0;
            foreach (var entry in _entries.Values)
                if (entry.Controller != null && entry.Controller.IsAlive) count++;
            return count;
        }
    }
    public int PendingCount
    {
        get
        {
            var count = 0;
            foreach (var entry in _entries.Values)
                if (entry.PendingSnapshot != null) count++;
            return count;
        }
    }

    public void RegisterSnapshot(CompanionSnapshot snapshot)
    {
        if (!_entries.TryGetValue(snapshot.CompanionId, out var entry))
        {
            entry = new Entry();
            _entries[snapshot.CompanionId] = entry;
        }
        entry.Controller = null;
        entry.PendingSnapshot = snapshot;
    }

    public void CopyPending(List<CompanionSnapshot> output)
    {
        output.Clear();
        foreach (var entry in _entries.Values)
            if (entry.PendingSnapshot != null) output.Add(entry.PendingSnapshot);
    }

    public int RetokenPending(Guid transitionToken)
    {
        var count = 0;
        foreach (var entry in _entries.Values)
        {
            if (entry.PendingSnapshot == null) continue;
            entry.PendingSnapshot.TransitionToken = transitionToken;
            count++;
        }
        return count;
    }

    public void MarkRestoreFailed(CompanionSnapshot snapshot)
    {
        RegisterSnapshot(snapshot);
    }

    public bool TryCommitRestore(CompanionSnapshot snapshot, NpcController controller)
    {
        if (!_entries.TryGetValue(snapshot.CompanionId, out var entry) ||
            entry.PendingSnapshot == null ||
            entry.PendingSnapshot.TransitionToken != snapshot.TransitionToken)
            return false;

        entry.Controller = controller;
        entry.PendingSnapshot = null;
        return true;
    }

    public void MarkRestored(Guid companionId, NpcController controller)
    {
        if (!_entries.TryGetValue(companionId, out var entry))
        {
            entry = new Entry();
            _entries[companionId] = entry;
        }
        // 创建事件先关联实体，但恢复中的快照只能由 token 校验后的提交清除。
        entry.Controller = controller;
    }

    public void Clear()
    {
        _entries.Clear();
    }

    public void Dispose()
    {
        EcologyEventBus.NpcSpawned -= OnSpawned;
        EcologyEventBus.NpcDied -= OnDied;
        EcologyEventBus.NpcRemoved -= OnRemoved;
        Clear();
    }

    private void OnSpawned(NpcController npc)
    {
        if (npc.Metadata.Ledger != PopulationLedgerKind.Companion) return;
        if (!CompanionOwnerResolver.TryAssignNearestOwner(npc) || !npc.Metadata.CompanionId.HasValue) return;
        MarkRestored(npc.Metadata.CompanionId.Value, npc);
    }

    private void OnDied(NpcController npc)
    {
        if (npc.Metadata.CompanionId.HasValue)
            _entries.Remove(npc.Metadata.CompanionId.Value);
    }

    private void OnRemoved(NpcController npc, NpcRemovalReason reason)
    {
        if (!npc.Metadata.CompanionId.HasValue || reason == NpcRemovalReason.LayerTransition) return;
        _entries.Remove(npc.Metadata.CompanionId.Value);
    }
}
