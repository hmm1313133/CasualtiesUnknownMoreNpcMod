using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 守卫行为：在固定区域守卫，检测到敌人后追击，追击距离有限，失去目标后返回守卫点。
/// </summary>
public sealed class GuardBehavior : NpcBehaviorBase
{
    private const float MaxPursuitDist = 20f;

    public GuardBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        InvestigateLastPos = true;
    }

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.ReturnToAnchor);
    }

    protected override void TickState(float dt)
    {
        switch (State)
        {
            case NpcState.Idle:
                TickIdle(dt);
                break;

            case NpcState.ReturnToAnchor:
                TickReturnToAnchor(dt);
                break;

            case NpcState.Chase:
                TickChase(dt);
                break;

            case NpcState.Attack:
                TickAttack(dt);
                break;

            case NpcState.Investigate:
                TickInvestigate(dt);
                break;
        }
    }

    private void TickIdle(float dt)
    {
        NpcBody.moveDir = Vector2.zero;

        // 在锚点附近小范围巡逻
        if (StateTimer > UnityEngine.Random.Range(4f, 8f))
        {
            StateTimer = 0f;
            SetMoveTarget(RandomPointAroundAnchor());
        }
    }

    private void TickReturnToAnchor(float dt)
    {
        var dist = Vector2.Distance(NpcBody.transform.position, AnchorPoint);
        if (dist < 2f)
        {
            ChangeState(NpcState.Idle);
            return;
        }
        SetMoveTarget(AnchorPoint);
    }

    private void TickChase(float dt)
    {
        // 追击距离限制
        var distFromAnchor = Vector2.Distance(NpcBody.transform.position, AnchorPoint);
        if (distFromAnchor > MaxPursuitDist)
        {
            ChangeState(NpcState.ReturnToAnchor);
            return;
        }

        if (Senses.CanSeePlayer)
            SetMoveTarget(Senses.LastKnownPlayerPos);
    }

    private void TickAttack(float dt)
    {
        var player = PlayerCamera.main?.body;
        if (player != null && player.alive)
        {
            FaceTarget(player.transform.position);
            Combat.TryAttack(player);
        }
        else
        {
            NpcBody.moveDir = Vector2.zero;
        }
    }

    private void TickInvestigate(float dt)
    {
        SetMoveTarget(Senses.LastKnownPlayerPos);
        if (StateTimer > 5f || Vector2.Distance(NpcBody.transform.position, Senses.LastKnownPlayerPos) < 3f)
            ChangeState(NpcState.ReturnToAnchor);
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
