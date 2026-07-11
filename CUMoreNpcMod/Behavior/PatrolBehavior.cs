using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 巡逻行为：沿预设路径巡逻，检测到敌人后追击攻击，失去目标后搜索最后位置再返回巡逻。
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

    protected override void TickState(float dt)
    {
        switch (State)
        {
            case NpcState.Idle:
                if (PatrolPoints.Count > 0)
                    ChangeState(NpcState.Patrol);
                break;

            case NpcState.Patrol:
                TickPatrol(dt);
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

    private void TickPatrol(float dt)
    {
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

    private void TickChase(float dt)
    {
        if (Senses.CanSeePlayer)
        {
            SetMoveTarget(Senses.LastKnownPlayerPos);
            SetLookAt(Senses.LastKnownPlayerPos);
        }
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

        // 到达最后已知位置后搜索一会
        if (Vector2.Distance(NpcBody.transform.position, Senses.LastKnownPlayerPos) < 3f)
        {
            if (StateTimer > 5f)
                ChangeState(NpcState.Patrol);
        }
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.5f,
        NpcState.Patrol => 1f,
        NpcState.Investigate => 1.2f,
        _ => 1f,
    };
}
