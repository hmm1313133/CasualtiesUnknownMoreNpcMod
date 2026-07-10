using System.Collections.Generic;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// NPC行为基类：基于游戏原生 Body.moveDir 驱动2D移动。
/// 不直接修改Transform，而是设置 Body 的 moveDir/targetLookPos，
/// 由 Body.Update() 自动处理物理移动和动画。
/// </summary>
public abstract class NpcBehaviorBase
{
    protected readonly NpcDefinition Definition;
    protected readonly Body NpcBody;
    protected readonly Body? PlayerBody;

    protected Vector2 CurrentTarget;
    protected float StateTimer;
    protected int PathIndex;
    protected List<Vector2> PathPoints = new();
    protected Vector2 AnchorPoint;
    protected float WanderRadius = 10f;
    protected float AttackCooldown;

    protected NpcBehaviorBase(NpcDefinition def, Body npcBody, Body? playerBody)
    {
        Definition = def;
        NpcBody = npcBody;
        PlayerBody = playerBody;
        AnchorPoint = npcBody.transform.position;
        CurrentTarget = AnchorPoint;
    }

    public void SetPathPoints(IEnumerable<Vector2> pts)
    {
        PathPoints = new List<Vector2>(pts);
        if (PathPoints.Count > 0) { PathIndex = 0; CurrentTarget = PathPoints[0]; }
    }

    public void SetAnchor(Vector2 anchor, float radius)
    {
        AnchorPoint = anchor;
        WanderRadius = radius;
    }

    public abstract void Tick(float dt);

    protected void MoveTowards(Vector2 target, float speedMult = 1f)
    {
        var pos = (Vector2)NpcBody.transform.position;
        var dir = target - pos;
        var dist = dir.magnitude;
        if (dist < 0.5f) { NpcBody.moveDir = Vector2.zero; return; }
        dir.Normalize();
        NpcBody.moveDir = dir;
        NpcBody.targetLookPos = target;
        NpcBody.maxSpeed = Definition.MoveSpeed * speedMult;
    }

    protected void StopMove() => NpcBody.moveDir = Vector2.zero;

    protected bool IsPlayerInRange(float range)
        => PlayerBody != null && Vector2.Distance(NpcBody.transform.position, PlayerBody.transform.position) <= range;

    protected float DistanceToPlayer => PlayerBody != null
        ? Vector2.Distance(NpcBody.transform.position, PlayerBody.transform.position)
        : float.MaxValue;

    protected Vector2 RandomPointAroundAnchor()
    {
        var a = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
        var r = UnityEngine.Random.Range(1f, WanderRadius);
        return AnchorPoint + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);
    }

    protected void TryAttackPlayer(float damage)
    {
        if (PlayerBody == null || AttackCooldown > 0) return;
        AttackCooldown = 2f;
        var limb = PlayerBody.limbs[UnityEngine.Random.Range(0, PlayerBody.limbs.Length)];
        var armor = limb.GetArmorReduction();
        limb.DamageWearables(0.4f);
        limb.skinHealth -= damage / armor;
        limb.muscleHealth -= damage / armor;
        limb.pain += damage * 0.6f / armor;
        limb.bleedAmount += damage * 0.2f / armor;
        PlayerBody.adrenaline += 60f;
        PlayerBody.stamina = 100f;
        PlayerBody.Ragdoll();
        Sound.Play("gore3", NpcBody.transform.position);
    }
}

public sealed class PatrolBehavior : NpcBehaviorBase
{
    private const float WpThreshold = 1.5f;
    public PatrolBehavior(NpcDefinition d, Body n, Body? p) : base(d, n, p) { }

    public override void Tick(float dt)
    {
        AttackCooldown -= dt;
        if (PathPoints.Count == 0) { StopMove(); return; }

        if (IsPlayerInRange(Definition.DetectionRange) && Definition.Faction == NpcFaction.Hostile)
        {
            CurrentTarget = PlayerBody!.transform.position;
            MoveTowards(CurrentTarget, 1.5f);
            if (DistanceToPlayer <= Definition.AttackRange) TryAttackPlayer(Definition.AttackDamage);
            return;
        }

        if (Vector2.Distance(NpcBody.transform.position, CurrentTarget) < WpThreshold)
        {
            PathIndex = (PathIndex + 1) % PathPoints.Count;
            CurrentTarget = PathPoints[PathIndex];
        }
        MoveTowards(CurrentTarget, 1f);
    }
}

public sealed class GuardBehavior : NpcBehaviorBase
{
    private bool _returning;
    public GuardBehavior(NpcDefinition d, Body n, Body? p) : base(d, n, p) { }

    public override void Tick(float dt)
    {
        AttackCooldown -= dt;
        if (IsPlayerInRange(Definition.DetectionRange) && Definition.Faction == NpcFaction.Hostile)
        {
            _returning = false;
            CurrentTarget = PlayerBody!.transform.position;
            MoveTowards(CurrentTarget, 1f);
            if (DistanceToPlayer <= Definition.AttackRange) TryAttackPlayer(Definition.AttackDamage);
            return;
        }

        var distToAnchor = Vector2.Distance(NpcBody.transform.position, AnchorPoint);
        if (distToAnchor > WanderRadius * 0.5f || _returning)
        {
            _returning = true;
            MoveTowards(AnchorPoint, 0.8f);
            if (distToAnchor < 1f) _returning = false;
        }
        else
        {
            StateTimer -= dt;
            if (StateTimer <= 0 || Vector2.Distance(NpcBody.transform.position, CurrentTarget) < 1f)
            {
                CurrentTarget = RandomPointAroundAnchor();
                StateTimer = UnityEngine.Random.Range(3f, 6f);
            }
            MoveTowards(CurrentTarget, 0.5f);
        }
    }
}

public sealed class WanderBehavior : NpcBehaviorBase
{
    public WanderBehavior(NpcDefinition d, Body n, Body? p) : base(d, n, p) { }
    public override void Tick(float dt)
    {
        StateTimer -= dt;
        if (StateTimer <= 0 || Vector2.Distance(NpcBody.transform.position, CurrentTarget) < 1.5f)
        {
            CurrentTarget = RandomPointAroundAnchor();
            StateTimer = UnityEngine.Random.Range(2f, 5f);
        }
        MoveTowards(CurrentTarget, 0.7f);
    }
}

public sealed class HunterBehavior : NpcBehaviorBase
{
    public HunterBehavior(NpcDefinition d, Body n, Body? p) : base(d, n, p) { }
    public override void Tick(float dt)
    {
        AttackCooldown -= dt;
        if (PlayerBody == null || DistanceToPlayer > Definition.DetectionRange)
        {
            StateTimer -= dt;
            if (StateTimer <= 0 || Vector2.Distance(NpcBody.transform.position, CurrentTarget) < 1f)
            {
                CurrentTarget = RandomPointAroundAnchor();
                StateTimer = UnityEngine.Random.Range(2f, 4f);
            }
            MoveTowards(CurrentTarget, 0.6f);
            return;
        }
        CurrentTarget = PlayerBody.transform.position;
        MoveTowards(CurrentTarget, 1.2f);
        if (DistanceToPlayer <= Definition.AttackRange) TryAttackPlayer(Definition.AttackDamage);
    }
}

public sealed class DefensiveBehavior : NpcBehaviorBase
{
    private bool _provoked;
    private float _provTimer;
    public DefensiveBehavior(NpcDefinition d, Body n, Body? p) : base(d, n, p) { }

    public void Provocate(float dur = 10f) { _provoked = true; _provTimer = dur; }

    public override void Tick(float dt)
    {
        AttackCooldown -= dt;
        if (_provoked)
        {
            _provTimer -= dt;
            if (_provTimer <= 0) { _provoked = false; return; }
            if (PlayerBody != null && DistanceToPlayer <= Definition.DetectionRange * 1.5f)
            {
                CurrentTarget = PlayerBody.transform.position;
                MoveTowards(CurrentTarget, 1f);
                if (DistanceToPlayer <= Definition.AttackRange) TryAttackPlayer(Definition.AttackDamage);
            }
        }
        else
        {
            StateTimer -= dt;
            if (StateTimer <= 0 || Vector2.Distance(NpcBody.transform.position, CurrentTarget) < 1f)
            {
                CurrentTarget = RandomPointAroundAnchor();
                StateTimer = UnityEngine.Random.Range(5f, 10f);
            }
            MoveTowards(CurrentTarget, 0.3f);
        }
    }
}

public sealed class FollowerBehavior : NpcBehaviorBase
{
    private const float FollowDist = 4f;
    private const float StopDist = 2.5f;
    public FollowerBehavior(NpcDefinition d, Body n, Body? p) : base(d, n, p) { }

    public override void Tick(float dt)
    {
        if (PlayerBody == null) { StopMove(); return; }
        var d = DistanceToPlayer;
        if (d > FollowDist) MoveTowards(PlayerBody.transform.position, 1f);
        else if (d > StopDist) MoveTowards(PlayerBody.transform.position, 0.5f);
        else StopMove();
    }
}

public static class NpcBehaviorFactory
{
    public static NpcBehaviorBase Create(NpcDefinition def, Body npc, Body? player)
    {
        return def.Behavior switch
        {
            NpcBehaviorType.Patrol => new PatrolBehavior(def, npc, player),
            NpcBehaviorType.Guard => new GuardBehavior(def, npc, player),
            NpcBehaviorType.Wander => new WanderBehavior(def, npc, player),
            NpcBehaviorType.Hunter => new HunterBehavior(def, npc, player),
            NpcBehaviorType.Defensive => new DefensiveBehavior(def, npc, player),
            NpcBehaviorType.Follower => new FollowerBehavior(def, npc, player),
            _ => new WanderBehavior(def, npc, player),
        };
    }
}
