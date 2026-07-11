using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 防御行为：不主动攻击，被攻击后激怒并反击，激怒持续一段时间后恢复。
/// </summary>
public sealed class DefensiveBehavior : NpcBehaviorBase
{
    private bool _provoked;
    private float _provTimer;
    private const float ProvokedDuration = 15f;

    public DefensiveBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = false;
        FleeWhenLowHealth = true;
        FleeHealthPercent = 0.2f;
        InvestigateLastPos = true;
    }

    /// <summary>
    /// 被攻击时调用，激怒NPC。
    /// </summary>
    public void Provocate()
    {
        _provoked = true;
        _provTimer = 0f;
        var player = PlayerCamera.main?.body;
        if (player != null)
            Senses.AlertTo(player.transform.position);
        Dialogue.OnEvent("provoked");
    }

    protected override bool WasProvoked() => _provoked;

    protected override void ReturnToDefaultBehavior()
    {
        _provoked = false;
        ChangeState(NpcState.ReturnToAnchor);
    }

    protected override void TickState(float dt)
    {
        // 激怒计时
        if (_provoked)
        {
            _provTimer += dt;
            if (_provTimer > ProvokedDuration)
            {
                _provoked = false;
                ChangeState(NpcState.ReturnToAnchor);
                return;
            }
        }

        switch (State)
        {
            case NpcState.Idle:
            case NpcState.Wander:
                TickWander(dt);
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

            case NpcState.Flee:
                TickFlee(dt);
                break;

            case NpcState.Investigate:
                TickInvestigate(dt);
                break;
        }
    }

    protected override void UpdateStateTransitions(float dt)
    {
        StateTimer += dt;

        // 视线滞后
        var canSee = CanSeePlayerWithHysteresis(dt, _provoked);

        // 只有被激怒后才追击
        if (canSee && _provoked)
        {
            if (ShouldFlee())
            {
                ChangeState(NpcState.Flee);
                return;
            }
            TransitionToCombatState(Senses.DistanceToPlayer);
            return;
        }

        if (canSee && !_provoked)
        {
            // 未激怒时看到玩家不主动攻击
            return;
        }

        // 失去视线
        if (_provoked && Senses.HasMemory)
            ChangeState(NpcState.Investigate);
        else if (!_provoked || !Senses.HasMemory)
            ReturnToDefaultBehavior();
    }

    private void TickWander(float dt)
    {
        if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
        {
            StateTimer = 0f;
            SetMoveTarget(RandomPointAroundAnchor());
        }
    }

    private void TickReturnToAnchor(float dt)
    {
        if (Vector2.Distance(NpcBody.transform.position, AnchorPoint) < 2f)
        {
            ChangeState(NpcState.Idle);
            return;
        }
        SetMoveTarget(AnchorPoint);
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
        if (StateTimer > 5f)
            ChangeState(NpcState.ReturnToAnchor);
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1f,
        NpcState.Flee => 1.4f,
        NpcState.ReturnToAnchor => 0.6f,
        _ => 0.3f,
    };
}
