using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 猎手行为：主动搜索并追击玩家，检测范围大，低血量时逃跑。
/// </summary>
public sealed class HunterBehavior : NpcBehaviorBase
{
    public HunterBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = true;
        FleeHealthPercent = 0.25f;
        InvestigateLastPos = true;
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

            case NpcState.Chase:
                TickChase(dt);
                break;

            case NpcState.Attack:
                TickAttack(dt);
                break;

            case NpcState.Flee:
                TickFlee(dt);
                break;

            case NpcState.Investigate:
                TickInvestigate(dt);
                break;
        }
    }

    private void TickWander(float dt)
    {
        // 猎手主动朝玩家方向游荡（比普通游荡更积极）
        if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
        {
            // 50%概率朝玩家方向游荡
            var player = PlayerCamera.main?.body;
            if (player != null && UnityEngine.Random.value < 0.5f)
            {
                var dir = ((Vector2)player.transform.position - (Vector2)NpcBody.transform.position).normalized;
                SetMoveTarget((Vector2)NpcBody.transform.position + dir * UnityEngine.Random.Range(8f, 15f));
            }
            else
            {
                SetMoveTarget(RandomPointAroundAnchor());
            }
        }
    }

    private void TickChase(float dt)
    {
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

    private void TickFlee(float dt)
    {
        SetMoveTarget(GetFleePosition());
        if (StateTimer > 8f || !ShouldFlee())
            ChangeState(NpcState.Wander);
    }

    private void TickInvestigate(float dt)
    {
        SetMoveTarget(Senses.LastKnownPlayerPos);
        if (StateTimer > 8f)
            ChangeState(NpcState.Wander);
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.3f,
        NpcState.Flee => 1.6f,
        NpcState.Wander => 0.7f,
        _ => 1f,
    };
}
