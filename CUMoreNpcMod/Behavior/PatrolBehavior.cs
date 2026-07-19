using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 巡逻行为：沿预设路径巡逻，检测到敌人后追击攻击，失去目标后搜索最后位置再返回巡逻。
/// v2重构: Chase/Attack/Investigate使用基类共享实现，本类仅保留巡逻点逻辑与差异化参数。
/// </summary>
public sealed class PatrolBehavior : NpcBehaviorBase
{
    public PatrolBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        InvestigateLastPos = true;
    }

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.Patrol);
    }

    /// <summary>v2架构: 巡逻点不可达时跳过该点（而非驻守发呆），防止单个坏点卡死整个巡逻循环。</summary>
    protected override bool OnTargetUnreachable()
    {
        if (State == NpcState.Patrol && PatrolPoints.Count > 0)
        {
            PatrolIndex = (PatrolIndex + 1) % PatrolPoints.Count;
            SetMoveTarget(PatrolPoints[PatrolIndex]);
            return false;
        }
        return true;
    }

    protected override void TickDefaultState(float dt)
    {
        if (State == NpcState.Idle)
        {
            if (PatrolPoints.Count > 0)
                ChangeState(NpcState.Patrol);
            return;
        }

        if (PatrolPoints.Count == 0)
        {
            NpcBody.moveDir = Vector2.zero;
            return;
        }

        var target = PatrolPoints[PatrolIndex];
        var dist = Vector2.Distance(NpcBody.transform.position, target);

        if (dist < 2f)
        {
            PatrolIndex = (PatrolIndex + 1) % PatrolPoints.Count;
            target = PatrolPoints[PatrolIndex];
        }

        SetMoveTarget(target);
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.5f,
        NpcState.Patrol => 1f,
        NpcState.Investigate => 1.2f,
        _ => 1f,
    };
}
