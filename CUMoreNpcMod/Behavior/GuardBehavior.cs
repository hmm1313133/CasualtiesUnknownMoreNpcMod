using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 守卫行为：在固定区域守卫，检测到敌人后追击，追击距离有限，失去目标后返回守卫点。
/// v2重构: Attack/Investigate使用基类共享实现，追击限制经TickChaseShared钩子保留。
/// </summary>
public sealed class GuardBehavior : NpcBehaviorBase
{
    private const float MaxPursuitDist = 20f;

    // B3修复: Idle随机阈值进入状态时固定一次（原每帧Random.Range → 触发过频小碎步）
    private float _nextIdleWanderTime = 5f;

    public GuardBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        InvestigateLastPos = true;
    }

    // 守卫调查轻快：到达后短暂搜索3s（默认5s），最大6s（默认8s）——职责是守点不是搜索
    protected override float InvestigateSearchTime => 3f;
    protected override float InvestigateMaxTime => 6f;

    protected override void ChangeState(NpcState newState)
    {
        base.ChangeState(newState);
        if (newState == NpcState.Idle)
            _nextIdleWanderTime = UnityEngine.Random.Range(4f, 8f);
    }

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.ReturnToAnchor);
    }

    protected override void TickDefaultState(float dt)
    {
        switch (State)
        {
            case NpcState.Idle:
                // Idle 状态由 Apply 门控停步（停用行为，仅保持可编译与原语义）
                // 在锚点附近小范围巡逻（阈值进入Idle时固定）
                if (StateTimer > _nextIdleWanderTime)
                {
                    StateTimer = 0f;
                    _nextIdleWanderTime = UnityEngine.Random.Range(4f, 8f);
                    SetMoveTarget(RandomPointAroundAnchor());
                }
                break;

            case NpcState.ReturnToAnchor:
                if (Vector2.Distance(NpcBody.transform.position, AnchorPoint) < 2f)
                {
                    ChangeState(NpcState.Idle);
                    return;
                }
                SetMoveTarget(AnchorPoint);
                break;
        }
    }

    /// <summary>追击距离限制：离锚点过远放弃追击返回守卫点。</summary>
    protected override void TickChaseShared(float dt)
    {
        if (Vector2.Distance(NpcBody.transform.position, AnchorPoint) > MaxPursuitDist)
        {
            ChangeState(NpcState.ReturnToAnchor);
            return;
        }
        base.TickChaseShared(dt);
    }

    protected override void UpdateStateTransitions(float dt)
    {
        // 追击距离超限时强制返回
        if (State == NpcState.Chase || State == NpcState.Attack)
        {
            var distFromAnchor = Vector2.Distance(NpcBody.transform.position, AnchorPoint);
            if (distFromAnchor > MaxPursuitDist && !Senses.CanSeePlayer)
            {
                ChangeState(NpcState.ReturnToAnchor);
                return;
            }
        }
        base.UpdateStateTransitions(dt);
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.2f,
        NpcState.ReturnToAnchor => 0.8f,
        _ => 0.5f,
    };
}
