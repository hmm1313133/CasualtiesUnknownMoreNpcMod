using System;

namespace CUMoreNpcMod.Ecology;

/// <summary>为同一帧内的多个生成来源提供严格上限预留。</summary>
public sealed class SpawnBudgetService
{
    private readonly PopulationLedger _ledger;
    private readonly Func<int>? _protectedSlotsProvider;
    private int _reserved;

    public SpawnBudgetService(PopulationLedger ledger, Func<int>? protectedSlotsProvider = null)
    {
        _ledger = ledger;
        _protectedSlotsProvider = protectedSlotsProvider;
    }

    public int Reserved => _reserved;

    public SpawnReservation Reserve(int requested, int hardCap, int protectedSlotsToIgnore = 0)
    {
        if (requested <= 0 || hardCap <= 0) return SpawnReservation.Empty;
        var protectedSlots = Math.Max(0, (_protectedSlotsProvider?.Invoke() ?? 0) - Math.Max(0, protectedSlotsToIgnore));
        var available = Math.Max(0, hardCap - _ledger.LiveCount - protectedSlots - _reserved);
        var granted = Math.Min(requested, available);
        _reserved += granted;
        return granted > 0 ? new SpawnReservation(this, granted) : SpawnReservation.Empty;
    }

    internal void Release(int count)
    {
        _reserved = Math.Max(0, _reserved - Math.Max(0, count));
    }

    public void Reset() => _reserved = 0;
}

public sealed class SpawnReservation : IDisposable
{
    internal static readonly SpawnReservation Empty = new SpawnReservation(null, 0);
    private SpawnBudgetService? _owner;
    private int _remaining;

    internal SpawnReservation(SpawnBudgetService? owner, int count)
    {
        _owner = owner;
        _remaining = count;
    }

    public int Granted => _remaining;

    /// <summary>实体已成功进入账本后提交一个预留名额。</summary>
    public bool CommitOne()
    {
        if (_remaining <= 0) return false;
        _remaining--;
        _owner?.Release(1);
        return true;
    }

    /// <summary>本次找点或创建失败，释放一个未使用名额。</summary>
    public bool ReleaseOne()
    {
        if (_remaining <= 0) return false;
        _remaining--;
        _owner?.Release(1);
        return true;
    }

    public void Dispose()
    {
        if (_remaining > 0) _owner?.Release(_remaining);
        _remaining = 0;
        _owner = null;
    }
}
