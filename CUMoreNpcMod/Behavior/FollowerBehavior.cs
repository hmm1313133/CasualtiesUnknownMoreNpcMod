using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 跟随行为：友好NPC跟随玩家，检测到敌人时保护玩家。
/// </summary>
public sealed class FollowerBehavior : NpcBehaviorBase
{
    private const float FollowDist = 5f;
    private const float StopDist = 2.5f;

    public FollowerBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        InvestigateLastPos = true;
    }

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.Follow);
    }

    protected override void TickState(float dt)
    {
        switch (State)
        {
            case NpcState.Idle:
            case NpcState.Follow:
                TickFollow(dt);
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

    private void TickFollow(float dt)
    {
        var player = PlayerCamera.main?.body;
        if (player == null)
        {
            NpcBody.moveDir = Vector2.zero;
            return;
        }

        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);

        if (dist > FollowDist)
        {
            SetMoveTarget(player.transform.position);
        }
        else if (dist > StopDist)
        {
            SetMoveTarget(player.transform.position);
        }
        else
        {
            NpcBody.moveDir = Vector2.zero;
            SetLookAt(player.transform.position);
        }
    }

    private void TickChase(float dt)
    {
        if (Senses.CanSeePlayer)
            SetMoveTarget(Senses.LastKnownPlayerPos);

        // 如果玩家太远，回到跟随
        var player = PlayerCamera.main?.body;
        if (player != null && Vector2.Distance(NpcBody.transform.position, player.transform.position) > 15f)
            ChangeState(NpcState.Follow);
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
        if (StateTimer > 5f)
            ChangeState(NpcState.Follow);
    }

    protected override void UpdateStateTransitions(float dt)
    {
        // 友好NPC攻击敌对目标（而非攻击玩家）
        // 由于当前系统只有玩家作为目标，Follower主要跟随而非攻击
        // 未来扩展可检测其他NPC作为目标
        if (Senses.CanSeePlayer && Definition.Faction == NpcFaction.Friendly)
        {
            // 友好NPC不攻击玩家
            if (State == NpcState.Chase || State == NpcState.Attack)
            {
                ChangeState(NpcState.Follow);
            }
            return;
        }

        base.UpdateStateTransitions(dt);
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.3f,
        NpcState.Follow => 1f,
        _ => 1f,
    };
}
