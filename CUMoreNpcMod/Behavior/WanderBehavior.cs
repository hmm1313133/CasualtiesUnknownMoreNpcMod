using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 游荡行为：在锚点区域随机游荡，检测到敌人后逃跑（中立阵营）。
/// </summary>
public sealed class WanderBehavior : NpcBehaviorBase
{
    public WanderBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = false;
        FleeWhenLowHealth = false;
        InvestigateLastPos = false;
    }

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.Wander);
    }

    protected override void TickState(float dt)
    {
        switch (State)
        {
            case NpcState.Idle:
            case NpcState.Wander:
                TickWander(dt);
                break;

            case NpcState.Flee:
                TickFlee(dt);
                break;
        }
    }

    private void TickWander(float dt)
    {
        if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
        {
            StateTimer = 0f;
            SetMoveTarget(RandomPointAroundAnchor());
        }
    }

    private void TickFlee(float dt)
    {
        SetMoveTarget(GetFleePosition());

        // 逃跑足够远后恢复游荡
        if (Senses.DistanceToPlayer > Definition.DetectionRange * 2f || StateTimer > 10f)
            ChangeState(NpcState.Wander);
    }

    protected override bool ShouldFleeFromHostile() => true;

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Flee => 1.5f,
        NpcState.Wander => 0.6f,
        _ => 0.6f,
    };
}
