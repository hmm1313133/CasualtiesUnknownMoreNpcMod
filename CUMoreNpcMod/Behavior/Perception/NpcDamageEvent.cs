using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 伤害事件（行为层重构方案 §4.3）：伤害桥接层观察到一次权威伤害后构造，
/// 经 NpcController 分发给受害 NPC 的行为层（OnDamaged），或分发给以受害玩家为主人的伙伴（OnProtecteeDamaged）。
/// </summary>
public readonly struct NpcDamageEvent
{
    public NpcDamageEvent(Body? attackerBody, BuildingEntity? attackerAnimal, string source, float amount)
    {
        AttackerBody = attackerBody;
        AttackerAnimal = attackerAnimal;
        Source = source;
        Amount = amount;
        Time = UnityEngine.Time.time;
    }

    /// <summary>攻击者 Body（玩家或 NPC；未知为 null）。</summary>
    public Body? AttackerBody { get; }

    /// <summary>攻击者动物（蜘蛛等；非动物为 null）。</summary>
    public BuildingEntity? AttackerAnimal { get; }

    /// <summary>伤害来源标签（melee / gunshot / krokmp-melee / animal）。</summary>
    public string Source { get; }

    /// <summary>伤害量（伤害点，见 NpcDamageBridge.DamageStamp.Severity）。</summary>
    public float Amount { get; }

    public float Time { get; }

    public bool HasAttacker => AttackerBody != null || AttackerAnimal != null;

    public Vector2? AttackerPosition =>
        AttackerBody != null ? (Vector2)AttackerBody.transform.position
        : AttackerAnimal != null ? (Vector2)AttackerAnimal.transform.position
        : null;
}
