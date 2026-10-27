using CUMoreNpcMod.Core;

namespace CUMoreNpcMod.Behavior;

/// <summary>自身状态的逐帧只读视图（行为层重构方案 §4.1 Self）。</summary>
public readonly struct NpcSelfView
{
    internal NpcSelfView(Body body, NpcCombatHandler combat)
    {
        var health = NpcHealthState.Capture(body);
        CombatFitness = health.CombatFitness;
        CanFight = health.CanFight;
        HasUsableGun = combat.HasUsableGun();
        IsReloading = combat.IsReloading;
        OutOfAmmo = combat.OutOfAmmo;
        OnRope = body.currentClimbable != null;
        InWater = body.inWater;
    }

    public float CombatFitness { get; }
    public bool CanFight { get; }
    public bool HasUsableGun { get; }
    public bool IsReloading { get; }
    public bool OutOfAmmo { get; }
    public bool OnRope { get; }
    public bool InWater { get; }
}

/// <summary>
/// 行为黑板（行为层重构方案 §4.1）：每帧由感知阶段刷新一次，任务只读。
/// - Self：战斗适应度、持枪/换弹/弹尽、绳上/水中；
/// - Players：Senses 的可见玩家列表与最后目击点；
/// - Threats：威胁表；
/// - Inventory：医疗物资缓存（1s 节流 + 消耗/给予置脏）。
/// 伙伴额外持有主人视图（CompanionOwnerView）。
/// </summary>
public sealed class NpcBlackboard
{
    private readonly Body _body;
    private readonly NpcCombatHandler _combat;

    internal NpcBlackboard(Body body, NpcSenses senses, NpcCombatHandler combat, ThreatBook threats,
        NpcInventoryCache inventory)
    {
        _body = body;
        _combat = combat;
        Senses = senses;
        Threats = threats;
        Inventory = inventory;
    }

    public NpcSenses Senses { get; }
    public ThreatBook Threats { get; }
    public NpcInventoryCache Inventory { get; }
    public NpcSelfView Self { get; private set; }

    /// <summary>主人视图（仅伙伴；其余行为为 null）。由伙伴在 TickExtra 中刷新。</summary>
    public CompanionOwnerView? Owner { get; internal set; }

    internal void Refresh() => Self = new NpcSelfView(_body, _combat);
}
