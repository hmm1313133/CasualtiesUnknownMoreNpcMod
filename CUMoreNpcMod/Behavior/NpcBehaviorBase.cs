using System.Collections.Generic;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Patches;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// NPC行为FSM状态枚举。
/// </summary>
public enum NpcState
{
    Idle,
    Patrol,
    Wander,
    Follow,
    Chase,
    Attack,
    Flee,
    Investigate,
    ReturnToAnchor,
}

/// <summary>
/// NPC行为基类：集成寻路、感知、战斗、对话系统。
/// 通过有限状态机(FSM)驱动行为，子类通过重写ConfigureFsm和TickState实现差异化行为。
/// 
/// 移动通过 NpcPathFollower + A*寻路设置 Body.moveDir，由游戏原生Body.FixedUpdate处理物理移动。
/// 感知通过 NpcSenses 的 OverlapCircle + Linecast 检测玩家。
/// 战斗通过 NpcCombatHandler 对玩家Limb造成伤害。
/// 对话通过 NpcDialogueHandler 调用原生 Talker 组件。
/// </summary>
public abstract class NpcBehaviorBase
{
    // ─── 组件引用 ───
    protected readonly NpcDefinition Definition;
    protected readonly Body NpcBody;
    protected readonly NpcSenses Senses;
    protected readonly NpcCombatHandler Combat;
    protected readonly NpcDialogueHandler Dialogue;
    protected readonly NpcPathFollower PathFollower;

    // ─── 状态 ───
    public NpcState State { get; protected set; } = NpcState.Idle;
    protected float StateTimer;
    protected Vector2 AnchorPoint;
    protected float WanderRadius;
    protected List<Vector2> PatrolPoints = new();
    protected int PatrolIndex;
    protected Vector2 CurrentMoveTarget;
    protected bool HasMoveTarget;

    // ─── 配置（子类设置） ───
    /// <summary>是否在检测到敌人时主动追击</summary>
    protected bool AggressiveOnDetect = true;
    /// <summary>是否在低血量时逃跑</summary>
    protected bool FleeWhenLowHealth;
    /// <summary>逃跑的血量阈值百分比</summary>
    protected float FleeHealthPercent = 0.3f;
    /// <summary>是否在失去目标后搜索最后位置</summary>
    protected bool InvestigateLastPos = true;
    /// <summary>是否返回锚点</summary>
    protected bool ReturnToAnchor = true;

    private float _repathTimer;
    private const float RepathInterval = 1.5f;
    private bool _wasAggro;

    // ─── CanReachDirectly节流（避免每帧调用Physics2D） ───
    private float _directReachTimer;
    private bool _cachedDirectReach;
    private const float DirectReachCheckInterval = 0.3f;

    // ─── 速度控制 ───
    private float _baseMaxSpeed;

    // ─── 蹬墙跳等待计时器（Fix 4.2: MoveDirectly中先贴墙建立sliding状态再Jump） ───
    private float _directWallClimbTimer;
    private const float DirectWallClimbDelay = 0.28f;  // Fix 10.1: 对齐原生jumpCooldown=0.25s节奏
    private const float DirectWallPushOff = 2.5f;      // Fix 10.1: 蹬墙弹离水平速度（格/s），配合moveDir回贴锯齿爬升

    // ─── Fix 10.3/10.4: MoveDirectly无进展跳跃抑制 + 方向死区 ───
    private float _lastDirectDir = 1f;       // 上次水平移动方向（|dir.x|<0.3死区内保持，防正上方目标Sign抖动左右来回跳）
    private Vector2 _lastDirectJumpPos;      // 上次起跳位置
    private bool _directJumpAirborne;        // 上次跳跃后尚未落地评估
    private int _directJumpFailCount;        // 连续跳跃无进展次数（≥3抑制3s）
    private float _directJumpSuppressTimer;  // 跳跃抑制剩余时间

    // ─── 视线滞后（Hysteresis） ───
    private float _lostSightTimer;
    private const float LostSightDelay = 0.3f;

    protected NpcBehaviorBase(NpcDefinition def, Body npcBody)
    {
        Definition = def;
        NpcBody = npcBody;
        Senses = new NpcSenses(npcBody, def.DetectionRange);
        Combat = new NpcCombatHandler(npcBody, def.AttackRange, def.AttackDamage);
        Dialogue = new NpcDialogueHandler(npcBody, def.Key);
        PathFollower = new NpcPathFollower(npcBody);
        _baseMaxSpeed = npcBody.maxSpeed;
        AnchorPoint = npcBody.transform.position;
        CurrentMoveTarget = AnchorPoint;
    }

    // ─── 公共接口 ───

    public void SetPathPoints(IEnumerable<Vector2> pts)
    {
        PatrolPoints = new List<Vector2>(pts);
        if (PatrolPoints.Count > 0)
        {
            PatrolIndex = 0;
            CurrentMoveTarget = PatrolPoints[0];
            HasMoveTarget = true;
        }
    }

    public void SetAnchor(Vector2 anchor, float radius)
    {
        AnchorPoint = anchor;
        WanderRadius = radius;
    }

    /// <summary>
    /// NPC生成时调用，触发生成对话。
    /// </summary>
    public void OnSpawn()
    {
        Dialogue.OnEvent("spawn");
    }

    /// <summary>
    /// NPC被玩家攻击时调用。触发被击对话和防御行为激怒。
    /// 关键：设置 _wasAggro=true 使状态机进入 Investigate/Chase 流程。
    /// </summary>
    public virtual void OnHit()
    {
        Dialogue.OnEvent("hit");

        // 被攻击时获取玩家位置
        var player = PlayerCamera.main?.body;
        if (player != null)
            Senses.AlertTo(player.transform.position);

        // 标记为已激怒，使状态机进入 Investigate 而非 ReturnToDefault
        _wasAggro = true;

        // Defensive行为在被攻击时激怒
        if (this is DefensiveBehavior defensive)
            defensive.Provocate();
    }

    /// <summary>
    /// 每帧Tick：更新感知、战斗冷却、对话，然后执行状态逻辑。
    /// </summary>
    public void Tick(float dt)
    {
        // 应用速度倍率（状态相关）
        NpcBody.maxSpeed = _baseMaxSpeed * GetSpeedMultiplier();

        Senses.Tick(dt);
        Combat.Tick(dt);
        Dialogue.Tick(dt);

        // 检测状态转换
        UpdateStateTransitions(dt);

        // 执行当前状态
        TickState(dt);

        // 沿路径移动（Attack/Idle状态停止移动）
        if (HasMoveTarget && State != NpcState.Attack && State != NpcState.Idle)
            FollowPath(dt);
        else
        {
            NpcBody.moveDir = Vector2.zero;
            NpcNativeSuppressor.SetCrouchRequested(NpcBody, false);
        }

        // 看向玩家：FollowPath会设置targetLookPos为移动方向，
        // 如果能看到玩家则覆盖为玩家位置（ Chase/Investigate/Patrol等状态均适用）
        if (Senses.CanSeePlayer && State is not NpcState.Idle)
            SetLookAt(Senses.LastKnownPlayerPos);

        // Chase状态中如果玩家在攻击范围内，也尝试攻击（提高攻击欲望）
        // 友好NPC不攻击玩家
        if (State is NpcState.Chase or NpcState.Investigate && Definition.Faction != NpcFaction.Friendly)
        {
            var player = PlayerCamera.main?.body;
            if (player != null && player.alive && Senses.CanSeePlayer)
            {
                var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
                if (dist <= Definition.AttackRange)
                {
                    SetLookAt(player.transform.position);
                    Combat.TryAttack(player);
                }
            }
        }
    }

    // ─── 状态转换逻辑 ───

    protected virtual void UpdateStateTransitions(float dt)
    {
        StateTimer += dt;

        // 视线滞后：失去视线后短暂延迟，防止视线边缘频繁切状态
        var canSee = CanSeePlayerWithHysteresis(dt, _wasAggro);
        var dist = Senses.DistanceToPlayer;

        // 被激怒后即使看不到玩家，只要有记忆就追击
        var aggroRange = _wasAggro ? Definition.DetectionRange * 1.5f : Definition.DetectionRange;

        // 检测到玩家
        if (canSee && dist < aggroRange)
        {
            if (!_wasAggro)
            {
                _wasAggro = true;
                Dialogue.OnEvent("alert");
            }

            if (ShouldFlee())
            {
                ChangeState(NpcState.Flee);
            }
            else if (AggressiveOnDetect && Definition.Faction == NpcFaction.Hostile)
            {
                // 敌对NPC：追击+攻击（带攻击范围滞后）
                TransitionToCombatState(dist);
            }
            else if (_wasAggro && WasProvoked())
            {
                // 被激怒的中立NPC（如Defensive被攻击后）也会追击
                TransitionToCombatState(dist);
            }
            else if (Definition.Faction != NpcFaction.Friendly)
            {
                // 非攻击性非友好NPC：逃跑
                if (ShouldFleeFromHostile())
                    ChangeState(NpcState.Flee);
            }
        }
        else
        {
            // 失去视线但有记忆 -> 调查最后已知位置
            if (_wasAggro && Senses.HasMemory && InvestigateLastPos)
            {
                ChangeState(NpcState.Investigate);
            }
            else if (!Senses.HasMemory)
            {
                // 记忆也消失了，返回默认行为
                _wasAggro = false;
                ReturnToDefaultBehavior();
            }
        }
    }

    /// <summary>
    /// 带滞后的视线检查。失去视线后短暂延迟，防止视线边缘频繁切状态。
    /// </summary>
    protected bool CanSeePlayerWithHysteresis(float dt, bool aggro)
    {
        var canSee = Senses.CanSeePlayer;
        if (!canSee && aggro)
        {
            _lostSightTimer += dt;
            if (_lostSightTimer < LostSightDelay)
                canSee = true;
        }
        else
        {
            _lostSightTimer = 0f;
        }
        return canSee;
    }

    /// <summary>
    /// 进入战斗状态（Attack/Chase），带攻击范围滞后防止边界抖动。
    /// 在Attack状态时需要更远才退出到Chase，避免冲刺-急停循环。
    /// </summary>
    protected void TransitionToCombatState(float dist)
    {
        var attackEnterRange = Definition.AttackRange;
        var attackExitRange = Definition.AttackRange * 1.4f;

        if (State == NpcState.Attack)
        {
            if (dist > attackExitRange)
                ChangeState(NpcState.Chase);
        }
        else
        {
            if (dist <= attackEnterRange)
                ChangeState(NpcState.Attack);
            else
                ChangeState(NpcState.Chase);
        }
    }

    /// <summary>
    /// 返回默认行为状态（由子类实现）。
    /// </summary>
    protected abstract void ReturnToDefaultBehavior();

    /// <summary>
    /// 子类实现的状态特定逻辑。
    /// </summary>
    protected abstract void TickState(float dt);

    /// <summary>
    /// 是否应该逃跑（低血量）。
    /// </summary>
    protected virtual bool ShouldFlee()
    {
        if (!FleeWhenLowHealth) return false;
        var healthPercent = NpcBody.brainHealth / 100f;
        return healthPercent < FleeHealthPercent;
    }

    /// <summary>
    /// 是否被激怒（由Defensive等子类重写）。
    /// </summary>
    protected virtual bool WasProvoked() => false;

    /// <summary>
    /// 中立NPC是否应该从敌对玩家逃跑。
    /// </summary>
    protected virtual bool ShouldFleeFromHostile() => false;

    /// <summary>
    /// 状态切换。
    /// </summary>
    protected virtual void ChangeState(NpcState newState)
    {
        if (State == newState) return;
        State = newState;
        StateTimer = 0f;
        HasMoveTarget = false;
        PathFollower.Clear();

        switch (newState)
        {
            case NpcState.Chase:
                Dialogue.OnEvent("chase");
                break;
            case NpcState.Attack:
                Dialogue.OnEvent("attack");
                break;
            case NpcState.Flee:
                Dialogue.OnEvent("flee");
                break;
        }
    }

    // ─── 移动辅助 ───

    /// <summary>
    /// 让NPC面向目标方向并翻转朝向。
    /// 直接调用SwitchDir()确保立即翻转，不依赖moveDir触发HandleVisuals中的SwitchDir
    /// （因为Tick()会在TickState后将moveDir清零，导致HandleVisuals的SwitchDir条件不满足）。
    /// </summary>
    protected void FaceTarget(Vector2 target)
    {
        var pos = (Vector2)NpcBody.transform.position;
        var dir = Mathf.Sign(target.x - pos.x);
        if (dir == 0f) dir = 1f;

        // 直接翻转朝向：dir>0需要isRight=true，dir<0需要isRight=false
        if ((dir > 0 && !NpcBody.isRight) || (dir < 0 && NpcBody.isRight))
            NpcBody.SwitchDir();

        SetLookAt(target);
    }

    /// <summary>
    /// 设置NPC视线方向。游戏原生用targetLookPos旋转躯干/手臂和决定朝向(SwitchDir)。
    /// </summary>
    protected void SetLookDirection(float horizontalDir)
    {
        var pos = (Vector2)NpcBody.transform.position;
        NpcBody.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
    }

    /// <summary>
    /// 设置NPC视线朝向目标位置（如玩家）。用于攻击/追击时精确瞄准。
    /// 限制Y差值避免极端仰视/俯视 - 游戏用targetLookPos.y旋转躯干和手臂。
    /// </summary>
    protected void SetLookAt(Vector2 target)
    {
        var pos = (Vector2)NpcBody.transform.position;
        // 限制Y差在±1.5格内，避免大幅仰视/俯视
        var clampedY = Mathf.Clamp(target.y, pos.y - 1.5f, pos.y + 1.5f);
        NpcBody.targetLookPos = new Vector3(target.x, clampedY, 0f);
    }

    /// <summary>
    /// 沿路径跟随移动。优先LOS直扑，其次A*路点寻路，最后fallback直接移动。
    /// </summary>
    protected void FollowPath(float dt)
    {
        _repathTimer += dt;

        // Chase/Investigate状态：优先LOS直扑（节流到每0.3s检查1次）
        if (State is NpcState.Chase or NpcState.Investigate && HasMoveTarget)
        {
            _directReachTimer += dt;
            if (_directReachTimer >= DirectReachCheckInterval)
            {
                _directReachTimer = 0f;
                var npcPos = (Vector2)NpcBody.transform.position;
                _cachedDirectReach = NpcPathfinder.CanReachDirectly(npcPos, CurrentMoveTarget, NpcBody);
            }

            if (_cachedDirectReach)
            {
                // LOS无遮挡且可达 -> 直接冲
                PathFollower.Clear();
                MoveDirectly(CurrentMoveTarget, GetSpeedMultiplier());
                return;
            }
        }

        // 路径完成或需要重算
        var repathInterval = State is NpcState.Chase or NpcState.Investigate ? 0.5f : RepathInterval;
        // Fix 6.2: 路径跟随器卡住且位置修正策略耗尽时强制重寻路
        if (PathFollower.IsFinished || _repathTimer >= repathInterval || PathFollower.ForceRepath)
        {
            _repathTimer = 0f;
            PathFollower.ClearForceRepath();
            if (HasMoveTarget)
            {
                var path = NpcPathfinder.FindPath(NpcBody.transform.position, CurrentMoveTarget, NpcBody);
                if (path.Count > 0)
                    PathFollower.SetPath(path);
                else
                {
                    // 寻路失败，直接朝目标移动（fallback）
                    MoveDirectly(CurrentMoveTarget, GetSpeedMultiplier());
                    return;
                }
            }
        }

        if (!PathFollower.Tick(dt))
        {
            // Fix 5.3: 路径完成 - 检查是否到达最终目标（部分路径支持）
            var distToTarget = Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget);
            if (distToTarget < 2f)
            {
                HasMoveTarget = false;
            }
            else
            {
                // 未到达最终目标（部分路径完成），强制下帧repath到原目标
                _repathTimer = repathInterval;
            }
        }
    }

    /// <summary>
    /// 直接朝目标移动（无寻路，用于短距离或fallback）。
    /// 包含卡墙跳跃和蹬墙攀爬检测。
    /// </summary>
    protected void MoveDirectly(Vector2 target, float speedMult = 1f)
    {
        var pos = (Vector2)NpcBody.transform.position;
        var dir = target - pos;
        var dist = dir.magnitude;
        if (dist < 0.5f)
        {
            NpcBody.moveDir = Vector2.zero;
            return;
        }
        dir.Normalize();
        // Fix 10.4: 方向死区 - 目标接近正上方/正下方时保持上次方向，
        // 避免Sign(dir.x)在±1间抖动导致左右来回跳（不可达高台目标的典型表现）
        float horizontalDir;
        if (Mathf.Abs(dir.x) < 0.3f)
            horizontalDir = _lastDirectDir;
        else
            horizontalDir = Mathf.Sign(dir.x);
        _lastDirectDir = horizontalDir;
        var currentX = NpcBody.moveDir.x;
        var newX = Mathf.Lerp(currentX, horizontalDir, Time.deltaTime * 10f);
        if (Mathf.Abs(newX) < 0.05f) newX = horizontalDir;
        NpcBody.moveDir = new Vector2(newX, 0f);
        SetLookDirection(horizontalDir);

        // Fix 8.4: 冰面防冲崖 - 冰面推力x0.2且摩擦失效（无法刹车），
        // 站在冰面上且前缘外无地面时停止推挤，避免滑行冲下悬崖
        if (NpcBody.grounded && NpcPathfinder.IsSlipperyGround(pos))
        {
            var frontFoot = pos + new Vector2(horizontalDir * 1.2f, -2f);
            if (!Physics2D.Raycast(frontFoot, Vector2.down, 3.5f, NpcPathfinder.GroundMask))
                NpcBody.moveDir = new Vector2(0f, NpcBody.moveDir.y);
        }

        var heightDiff = target.y - pos.y;
        var wantJump = false;

        var mask = NpcPathfinder.GroundMask;
        // Fix 6.5: 三段式蹲下检测，统一与NpcPathfinder的5格/3格标准
        // 站立碰撞体半高2.5+edgeRadius*2=2.7，蹲下碰撞体半高1.25+0.25=1.5
        const float StandHeadroom = 2.7f;
        const float CrouchHeadroom = 1.5f;

        // 1. 当前位置站立检测：上方2.7格内有遮挡 -> 天花板低
        var hasHeadroom = !Physics2D.Raycast(pos, Vector2.up, StandHeadroom, mask);
        // 2. 前方预蹲检测：前方2格处天花板低 -> 提前蹲下
        //    crouchAmount lerp速率6/s，NPC约6格/s行走，2格≈0.33s lerp到0.83足够通过
        var frontPos = pos + Vector2.right * horizontalDir * 2f;
        var frontHeadroom = !Physics2D.Raycast(frontPos, Vector2.up, StandHeadroom, mask);

        var ceilingLow = !hasHeadroom || !frontHeadroom;

        // 3. 蹲下可行性验证：需蹲下时检查蹲下后能否通过（1.5格空间）
        //    蹲下也过不去则不强制蹲下，让跳跃/fallback逻辑处理
        if (ceilingLow)
        {
            var canCrouchHere = !Physics2D.Raycast(pos, Vector2.up, CrouchHeadroom, mask);
            var canCrouchFront = !Physics2D.Raycast(frontPos, Vector2.up, CrouchHeadroom, mask);
            if (!canCrouchHere && !canCrouchFront)
                ceilingLow = false;
        }

        NpcNativeSuppressor.SetCrouchRequested(NpcBody, ceilingLow);

        // Fix 10.3: 跳跃无进展抑制 - 上次跳跃落地后评估净位移，连续3次<0.8格则抑制跳跃3s。
        // 目标不可达（高台/深坑/封顶竖井）时NPC不再无限原地/来回跳；抑制期后重试（环境可能已变化）。
        // 有效爬墙每次净上升>0.8格会重置计数，不会误抑制。
        if (_directJumpSuppressTimer > 0f)
            _directJumpSuppressTimer -= Time.deltaTime;
        if (_directJumpAirborne && NpcBody.grounded)
        {
            _directJumpAirborne = false;
            if (Vector2.Distance(pos, _lastDirectJumpPos) < 0.8f)
            {
                _directJumpFailCount++;
                if (_directJumpFailCount >= 3)
                {
                    _directJumpFailCount = 0;
                    _directJumpSuppressTimer = 3f;
                }
            }
            else _directJumpFailCount = 0;
        }
        var jumpSuppressed = _directJumpSuppressTimer > 0f;

        // 卡墙检测（蹲下时不跳，避免撞天花板）
        // Fix 9.4: 旧版0.7格中心射线 < 碰撞体半宽0.9，射线在体内结束打不到墙，
        // 凹陷凸沿/高墙根前不触发跳跃 → NPC原地顶墙卡死。
        // 改为前缘外探测（半宽0.9+0.05起、探0.4格），高度对齐ProbeRayMicroJump（脚下1.5格处，
        // 高于1格台阶顶、低于2格墙顶 - ≤1格台阶信任原生TryStepUp，只响应≥2格墙）
        if (!jumpSuppressed && NpcBody.grounded && Mathf.Abs(NpcBody.rb.velocity.x) < 0.3f && hasHeadroom && !ceilingLow)
        {
            var probeOrigin = pos + new Vector2(horizontalDir * 0.95f, -1.0f);
            var wallCheck = Physics2D.Raycast(probeOrigin, Vector2.right * horizontalDir, 0.4f, mask);
            if (wallCheck)
                wantJump = true;
        }

        // 目标更高（蹲下时不跳，避免撞天花板）
        if (!jumpSuppressed && heightDiff > 0.5f && NpcBody.grounded && hasHeadroom && !ceilingLow)
            wantJump = true;

        // 蹬墙攀爬（Fix 10.1: 旧版0.8格中心射线 < 碰撞体半宽0.9，贴墙时射线在体内结束恒false，
        // fallback下蹬墙跳从不触发 → 高台/墙顶目标前只能地面普通跳原地循环 = 贴墙原地跳跃。
        // 改前缘外双高度探测；蹬墙速度手动合成vy=jumpSpeed+vx弹离2.5，不依赖原生蹬墙分支）
        if (!jumpSuppressed && !NpcBody.grounded && heightDiff > 0.5f)
        {
            var rightWall = DirectWallProbe(pos, 1f, mask);
            var leftWall = DirectWallProbe(pos, -1f, mask);
            if (rightWall || leftWall)
            {
                var wallDir = rightWall ? 1f : -1f;
                NpcBody.moveDir = new Vector2(wallDir, 0f);
                _directWallClimbTimer += Time.deltaTime;
                if (_directWallClimbTimer >= DirectWallClimbDelay && NpcBody.standing)
                {
                    // 连续蹬墙无净上升检测（封顶竖井场景：蹬到顶撞回，位置不再上升）
                    if (_directJumpAirborne && pos.y - _lastDirectJumpPos.y < 0.5f)
                    {
                        _directJumpFailCount++;
                        if (_directJumpFailCount >= 3)
                        {
                            _directJumpFailCount = 0;
                            _directJumpSuppressTimer = 3f;
                            _directWallClimbTimer = 0f;
                            return;
                        }
                    }
                    else if (!_directJumpAirborne) { _directJumpFailCount = 0; }
                    try { NpcBody.Jump(); } catch { }
                    NpcBody.rb.velocity = new Vector2(-wallDir * DirectWallPushOff, NpcBody.jumpSpeed);
                    _directWallClimbTimer = 0f;
                    _directJumpAirborne = true;
                    _lastDirectJumpPos = pos;
                }
            }
            else
            {
                _directWallClimbTimer = 0f;
            }
        }
        else
        {
            _directWallClimbTimer = 0f;
        }

        if (wantJump)
        {
            try { NpcBody.Jump(); }
            catch { }
            _directJumpAirborne = true;
            _lastDirectJumpPos = pos;
        }
    }

    /// <summary>
    /// Fix 10.1: MoveDirectly蹬墙贴墙探测。前缘外0.05起探0.5格，
    /// 中心/腰下1.2格双高度任一命中即true（与NpcPathFollower.GetWallChecks同款，覆盖墙面小凹陷）。
    /// </summary>
    private static bool DirectWallProbe(Vector2 pos, float dirX, int mask)
    {
        var dir = new Vector2(dirX, 0f);
        var origin = pos + new Vector2(dirX * 0.95f, 0f);
        return Physics2D.Raycast(origin, dir, 0.5f, mask)
            || Physics2D.Raycast(origin + new Vector2(0f, -1.2f), dir, 0.5f, mask);
    }

    /// <summary>
    /// 获取当前速度倍率（由子类重写以实现不同速度）。
    /// </summary>
    protected virtual float GetSpeedMultiplier() => 1f;

    /// <summary>
    /// 设置移动目标并触发寻路。
    /// </summary>
    protected void SetMoveTarget(Vector2 target)
    {
        var movedDist = HasMoveTarget ? Vector2.Distance(target, CurrentMoveTarget) : float.MaxValue;
        CurrentMoveTarget = target;
        HasMoveTarget = true;
        // 仅在目标显著移动或路径已完成时触发重算，避免每帧寻路
        if (movedDist > 2f || PathFollower.IsFinished)
            _repathTimer = RepathInterval;
    }

    /// <summary>
    /// 在锚点附近生成随机点。
    /// Fix 8.5: 候选点验证 - 先IsStandable排除墙内点（O(1)查询），再FindPath验证连通性，
    /// 避免目标不可达导致寻路失败、NPC对墙跑2.5s。全部失败时退回首个可站立点或锚点。
    /// </summary>
    protected Vector2 RandomPointAroundAnchor()
    {
        var world = WorldGeneration.world;
        if (world == null) return AnchorPoint;

        Vector2 firstStandable = default;
        var hasStandable = false;
        for (var i = 0; i < 6; i++)
        {
            var a = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
            var r = UnityEngine.Random.Range(2f, WanderRadius);
            var candidate = AnchorPoint + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);

            if (!NpcPathfinder.IsStandable(world.WorldToBlockPos(candidate))) continue;
            if (!hasStandable) { firstStandable = candidate; hasStandable = true; }

            // 连通性验证：从当前位置能寻路到才采用（WanderRadius内局部图开销小）
            if (NpcPathfinder.FindPath(NpcBody.transform.position, candidate, NpcBody).Count > 0)
                return candidate;
        }
        return hasStandable ? firstStandable : AnchorPoint;
    }

    /// <summary>
    /// 朝远离玩家的方向逃跑。
    /// </summary>
    protected Vector2 GetFleePosition()
    {
        var pos = (Vector2)NpcBody.transform.position;
        var playerPos = Senses.LastKnownPlayerPos;
        var fleeDir = (pos - playerPos).normalized;
        if (fleeDir == Vector2.zero) fleeDir = UnityEngine.Random.insideUnitCircle.normalized;
        return pos + fleeDir * 15f;
    }
}
