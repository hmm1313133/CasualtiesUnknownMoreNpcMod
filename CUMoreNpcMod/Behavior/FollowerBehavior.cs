using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 跟随行为：友好NPC跟随玩家，检测到敌人时保护玩家。
/// v2重构: Attack/Investigate使用基类共享实现；跟随滞后带与友好逻辑经钩子保留。
/// </summary>
public sealed class FollowerBehavior : NpcBehaviorBase
{
    private const float FollowDist = 5f;
    private const float StopDist = 2.5f;
    private const float ChaseGiveUpDist = 15f;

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

    protected override void TickDefaultState(float dt)
    {
        // Follow/Idle：跟随玩家
        var player = PlayerCamera.main?.body;
        if (player == null)
        {
            NpcBody.moveDir = Vector2.zero;
            return;
        }

        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);

        // B1修复: FollowDist/StopDist滞后带（原两分支相同导致永远贴脸）。
        // >FollowDist 追赶；≤StopDist 停下并清除移动目标；中间带保持现状（防跟随抖动）
        if (dist > FollowDist)
        {
            SetMoveTarget(player.transform.position);
        }
        else if (dist <= StopDist)
        {
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            SetLookAt(player.transform.position);
        }
    }

    /// <summary>追击太远放弃，回到跟随。</summary>
    protected override void TickChaseShared(float dt)
    {
        var player = PlayerCamera.main?.body;
        if (player != null && Vector2.Distance(NpcBody.transform.position, player.transform.position) > ChaseGiveUpDist)
        {
            ChangeState(NpcState.Follow);
            return;
        }
        base.TickChaseShared(dt);
    }

    protected override void UpdateStateTransitions(float dt)
    {
        // 友好NPC攻击敌对目标（而非攻击玩家）
        // 由于当前系统只有玩家作为目标，Follower主要跟随而非攻击
        // 未来扩展可检测其他NPC作为目标
        if (Senses.CanSeePlayer && Definition.Faction == NpcFaction.Friendly)
        {
            if (State == NpcState.Chase || State == NpcState.Attack)
                ChangeState(NpcState.Follow);
            return;
        }

        base.UpdateStateTransitions(dt);
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.3f,
        _ => 1f,
    };
}
