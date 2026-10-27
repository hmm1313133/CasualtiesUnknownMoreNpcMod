using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 防御行为：不主动攻击，被攻击后激怒并反击，激怒持续一段时间后恢复。
/// v2重构: Chase/Attack/Investigate/Flee使用基类共享实现，激怒机制经重写保留。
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
    /// <param name="attackerPos">攻击者位置（基类 OnHit 已解析；未知时为 null，且基类已完成 AlertTo）。</param>
    public void Provocate(Vector2? attackerPos = null)
    {
        _provoked = true;
        _provTimer = 0f;
        if (attackerPos.HasValue)
            Senses.AlertTo(attackerPos.Value);
        Dialogue.OnEvent("provoked");
    }

    protected override bool WasProvoked() => _provoked;

    protected override void ReturnToDefaultBehavior()
    {
        _provoked = false;
        ChangeState(NpcState.ReturnToAnchor);
    }

    /// <summary>激怒计时每Tick执行（故重写TickState），其余状态走基类共享分发。</summary>
    protected override void TickState(float dt)
    {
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
        base.TickState(dt);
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

    protected override void TickDefaultState(float dt)
    {
        switch (State)
        {
            case NpcState.ReturnToAnchor:
                if (Vector2.Distance(NpcBody.transform.position, AnchorPoint) < 2f)
                {
                    ChangeState(NpcState.Idle);
                    return;
                }
                SetMoveTarget(AnchorPoint);
                break;

            default: // Idle/Wander
                if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
                {
                    StateTimer = 0f;
                    SetMoveTarget(RandomPointAroundAnchor());
                }
                break;
        }
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1f,
        NpcState.Flee => 1.4f,
        NpcState.ReturnToAnchor => 0.6f,
        _ => 0.3f,
    };
}
