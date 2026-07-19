using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 游荡行为：在锚点区域随机游荡，检测到敌人后逃跑（中立阵营）。
/// v2重构: Flee使用基类共享实现，逃跑退出条件经ShouldKeepFleeing改为距离判定。
/// </summary>
public sealed class WanderBehavior : NpcBehaviorBase
{
    public WanderBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = false;
        FleeWhenLowHealth = false;
        InvestigateLastPos = false;
    }

    protected override float FleeMaxTime => 10f;

    /// <summary>"见玩家就逃"类型：玩家仍在附近则继续逃（低血量逻辑对本类恒false不能用作退出条件）。</summary>
    protected override bool ShouldKeepFleeing() => Senses.DistanceToPlayer < Definition.DetectionRange * 2f;

    protected override bool ShouldFleeFromHostile() => true;

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.Wander);
    }

    protected override void TickDefaultState(float dt)
    {
        if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
        {
            StateTimer = 0f;
            SetMoveTarget(RandomPointAroundAnchor());
        }
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Flee => 1.5f,
        _ => 0.6f,
    };
}
