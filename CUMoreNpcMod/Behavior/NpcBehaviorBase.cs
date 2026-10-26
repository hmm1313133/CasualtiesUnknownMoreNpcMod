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
    /// <summary>输入序列规划导航（路径模式首选；不可用时回退 PathFollower 旧管线）。</summary>
    private readonly SurfaceNavigator _surfaceNav;
    private readonly NpcSelfTreatment _selfTreatment;
    private readonly NpcTrapAwareness _trapAwareness;

    // ─── 状态 ───
    public NpcState State { get; protected set; } = NpcState.Idle;
    public bool IsCombatEngaged =>
        State is NpcState.Chase or NpcState.Attack or NpcState.Investigate or NpcState.Flee ||
        Senses.CurrentTarget != null || Senses.HasThreatMemory;
    protected float StateTimer;
    protected Vector2 AnchorPoint;
    protected float WanderRadius;
    protected List<Vector2> PatrolPoints = new();
    protected int PatrolIndex;
    protected Vector2 CurrentMoveTarget;
    protected bool HasMoveTarget;

    // ─── 配置（子类设置） ───
    /// <summary>静止时是否维持子类请求的蹲下状态。</summary>
    protected virtual bool KeepCrouchWhenStationary => false;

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
    private float _pathSearchNotBefore;
    private const float RepathInterval = 1.5f;
    private const float ChasePathWarmup = 0.35f;
    private const float TeleportPathWarmup = 0.2f;
    private bool _wasAggro;

    // ─── CanReachDirectly节流（避免每帧调用Physics2D） ───
    private float _directReachTimer;
    private const float DirectReachCheckInterval = 0.3f;

    // ─── 速度控制 ───
    private float _baseMaxSpeed;

    // ─── v2架构: 直扑/路径模式与不可达协议状态（移动执行已统一收敛到NpcMotor） ───
    private bool _directMode;                 // 当前是否直扑模式
    private int _modeDesireCount;             // 模式切换驻留计数（切直扑2次/切路径3次0.3s评估）
    private float _directCooldownUntil;       // v2.2: 直扑冷却截止时刻（直扑无进展切路径后3s内禁切回，防模式振荡）
    private bool _targetUnreachable;          // 目标不可达驻守状态
    private float _unreachableRecheckTimer;   // 不可达复查计时
    private Vector2 _unreachableTarget;       // 不可达锚点（2s复查节奏更新，直扑目标）
    private int _pathFailCount;               // 连续寻路失败次数
    private int _execFailCount;               // 连续执行失败轮数（ForceRepath触发）
    private const float UnreachableRecheckInterval = 2f;

    // ─── v2架构: Flee目标离散化缓存（B7: 不再每帧重算15格外点导致repath抖动） ───
    private Vector2 _fleeTarget;
    private float _fleeTargetExpire = -1f;

    // ─── 视线滞后（Hysteresis） ───
    private float _lostSightTimer;
    private const float LostSightDelay = 0.3f;

    protected NpcBehaviorBase(NpcDefinition def, Body npcBody)
    {
        Definition = def;
        NpcBody = npcBody;
        Senses = new NpcSenses(npcBody, def.DetectionRange, def.Faction);
        Combat = new NpcCombatHandler(npcBody, def.AttackRange, def.AttackDamage);
        Dialogue = new NpcDialogueHandler(npcBody, def.Key);
        PathFollower = new NpcPathFollower(npcBody);
        _surfaceNav = new SurfaceNavigator(npcBody);
        _selfTreatment = new NpcSelfTreatment(npcBody);
        _trapAwareness = new NpcTrapAwareness(npcBody, def.DetectionRange);
        _baseMaxSpeed = npcBody.maxSpeed;
        AnchorPoint = npcBody.transform.position;
        CurrentMoveTarget = AnchorPoint;
    }

    // ─── 公共接口 ───

    /// <summary>存档捕获弹药状态（备用弹匣/弹尽标记，NpcSaveService 用）。</summary>
    internal (int ReserveMags, bool OutOfAmmo) CaptureAmmoState() => Combat.CaptureAmmoState();

    /// <summary>存档恢复弹药状态（NpcSaveService 用）。</summary>
    internal void RestoreAmmoState(int reserveMags, bool outOfAmmo) =>
        Combat.RestoreAmmoState(reserveMags, outOfAmmo);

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
        _selfTreatment.OnHit();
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
    /// 接收同类警报广播（NpcTargeting.BroadcastAlert）：同步警觉到目标位置。
    /// </summary>
    public void ReceiveAlert(Vector2 pos)
    {
        Senses.AlertTo(pos);
        _wasAggro = true;
    }

    /// <summary>供 NpcCatchUp 传送后朝向玩家（FaceTarget 是 protected）。</summary>
    internal void FaceTowards(Vector2 target) => FaceTarget(target);

    /// <summary>
    /// 击杀确认钩子（P4-1）：本 NPC 的攻击命中后目标死亡时由行为层调用。
    /// 动物目标死判定 health&lt;0.5f（与 NpcSenses 存活过滤一致）；NPC 目标死判定 alive==false。
    /// 默认空实现，CompanionBehavior 覆写接入情感反馈（§6.4）。
    /// </summary>
    protected virtual void OnTargetKilled(Body? npcTarget, BuildingEntity? animalTarget) { }

    /// <summary>
    /// 传送后清理寻路状态，并短暂直达移动后再建图，避免落点筛选和完整寻路挤在同一帧。
    /// </summary>
    internal void ResetPathState()
    {
        _pathFailCount = 0;
        _execFailCount = 0;
        _targetUnreachable = false;
        _repathTimer = RepathInterval;
        _pathSearchNotBefore = Time.time + TeleportPathWarmup;
        PathFollower.Clear();
    }

    /// <summary>
    /// 每帧Tick：更新感知、战斗冷却、对话，然后执行状态逻辑。
    /// </summary>
    /// <summary>子类扩展钩子：每帧 Tick 最前调用（Companion 情绪模型等）。</summary>
    protected virtual void TickExtra(float dt) { }

    public void Tick(float dt)
    {
        TickExtra(dt);

        // 应用速度倍率（状态相关）
        NpcBody.maxSpeed = _baseMaxSpeed * GetSpeedMultiplier();

        Senses.Tick(dt);
        Combat.Tick(dt);
        Dialogue.Tick(dt);
        _trapAwareness.Tick(dt, Definition.Faction == NpcFaction.Friendly, Dialogue);

        if (TickAnimalInteraction(dt))
        {
            if (HasMoveTarget)
                FollowPath(dt);
            else
                NpcBody.moveDir = Vector2.zero;
            return;
        }

        // 仅在完全脱离战斗时自疗；仍有威胁记忆或处于追击/调查状态时不能原地施放。
        if (_selfTreatment.Tick(dt, IsCombatEngaged))
        {
            HasMoveTarget = false;
            NpcNativeSuppressor.SetCrouchRequested(NpcBody, false);
            return;
        }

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
            NpcNativeSuppressor.SetCrouchRequested(NpcBody, KeepCrouchWhenStationary);
        }

        // 看向玩家：FollowPath会设置targetLookPos为移动方向，
        // 如果能看到玩家则覆盖为玩家位置（ Chase/Investigate/Patrol等状态均适用）
        if (Senses.CanSeePlayer && State is not NpcState.Idle)
            SetLookAt(Senses.LastKnownPlayerPos);

        // Chase状态中如果玩家在攻击范围内，也尝试攻击（提高攻击欲望）
        // 友好NPC不攻击玩家
        if (State is NpcState.Chase or NpcState.Investigate && Definition.Faction != NpcFaction.Friendly)
        {
            var player = Senses.CurrentPlayerBody;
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

    private bool TickAnimalInteraction(float dt)
    {
        var animal = Senses.CurrentAnimalThreat;
        if (animal == null || animal.health < 0.5f) return false;

        // 敌对 NPC 正在与可见玩家交战时维持原阵营主目标。
        if (Definition.Faction == NpcFaction.Hostile && Senses.CanSeePlayer) return false;

        var npcPos = (Vector2)NpcBody.transform.position;
        var targetPos = (Vector2)animal.transform.position;
        var distance = Vector2.Distance(npcPos, targetPos);
        var kind = NpcAnimalAwareness.Classify(animal);
        var hasGun = Combat.HasUsableGun();

        if (kind == NpcAnimalKind.ElderThornback && !hasGun)
        {
            var away = (npcPos - targetPos).normalized;
            if (away == Vector2.zero)
                away = NpcBody.transform.right.x >= 0f ? Vector2.right : Vector2.left;
            SetMoveTarget(npcPos + away * Mathf.Max(10f, Definition.DetectionRange * 0.75f));
            SetLookAt(targetPos);
            return true;
        }

        SetLookAt(targetPos);
        if (hasGun && distance <= NpcCombatHandler.ShootRange)
        {
            HasMoveTarget = false;
            Combat.TryShoot(targetPos);
        }
        else if (distance <= Definition.AttackRange)
        {
            HasMoveTarget = false;
            if (Combat.TryAttackAnimal(animal) && animal.health < 0.5f)
                OnTargetKilled(null, animal);
        }
        else
        {
            SetMoveTarget(targetPos);
        }
        return true;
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

    // ─── v2重构: 共享状态逻辑（模板方法，消除6子类TickChase/TickAttack/TickInvestigate复制粘贴） ───

    /// <summary>调查参数：到达最后已知位置后的搜索停留时长。</summary>
    protected virtual float InvestigateSearchTime => 5f;
    /// <summary>调查参数：最大调查时长（超时放弃返回默认行为）。</summary>
    protected virtual float InvestigateMaxTime => 8f;
    /// <summary>逃跑参数：最大逃跑时长。</summary>
    protected virtual float FleeMaxTime => 8f;

    /// <summary>子类实现的默认行为（Idle/Patrol/Wander/Follow/ReturnToAnchor等无威胁状态）。</summary>
    protected abstract void TickDefaultState(float dt);

    /// <summary>
    /// v2重构: 状态分发默认实现。Chase/Attack/Investigate/Flee为共享逻辑，
    /// 其余状态委托子类TickDefaultState。子类一般不重写本方法（Defensive因激怒计时重写）。
    /// </summary>
    protected virtual void TickState(float dt)
    {
        switch (State)
        {
            case NpcState.Chase: TickChaseShared(dt); break;
            case NpcState.Attack: TickAttackShared(dt); break;
            case NpcState.Investigate: TickInvestigateShared(dt); break;
            case NpcState.Flee: TickFleeShared(dt); break;
            default: TickDefaultState(dt); break;
        }
    }

    /// <summary>共享追击：可见玩家时更新目标（直扑/路径/不可达协议由FollowPath统一处理）。</summary>
    protected virtual void TickChaseShared(float dt)
    {
        if (Senses.CanSeePlayer)
            SetMoveTarget(Senses.LastKnownPlayerPos);
    }

    /// <summary>共享攻击：面向+尝试攻击（FaceTarget带±1格死区不甩头）。</summary>
    protected virtual void TickAttackShared(float dt)
    {
        var player = Senses.CurrentPlayerBody;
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

    /// <summary>共享调查：前往最后已知位置，到达后搜索片刻或超时返回默认行为。</summary>
    protected virtual void TickInvestigateShared(float dt)
    {
        SetMoveTarget(Senses.LastKnownPlayerPos);
        var arrived = Vector2.Distance(NpcBody.transform.position, Senses.LastKnownPlayerPos) < 3f;
        if ((arrived && StateTimer > InvestigateSearchTime) || StateTimer > InvestigateMaxTime)
            ReturnToDefaultBehavior();
    }

    /// <summary>共享逃跑：朝离散撤离点逃跑，超时或不再该逃时返回默认行为。</summary>
    protected virtual void TickFleeShared(float dt)
    {
        SetMoveTarget(GetFleePosition());
        if (StateTimer > FleeMaxTime || !ShouldKeepFleeing())
            ReturnToDefaultBehavior();
    }

    /// <summary>是否应继续逃跑。默认跟随低血量逻辑；Wander等"见玩家就逃"类型重写为距离判定。</summary>
    protected virtual bool ShouldKeepFleeing() => ShouldFlee();

    /// <summary>
    /// 是否应该逃跑（低血量）。
    /// </summary>
    protected virtual bool ShouldFlee()
    {
        if (!FleeWhenLowHealth) return false;
        var combatFitness = NpcHealthState.GetCombatFitness(NpcBody);
        return combatFitness < FleeHealthPercent;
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
        DebugTools.NpcDbg.Log($"[Behavior] {Definition.Key}#{NpcBody.GetInstanceID()} {State} -> {newState} pos={NpcBody.transform.position}");
        State = newState;
        StateTimer = 0f;
        HasMoveTarget = false;
        if (newState == NpcState.Chase)
        {
            // 先给直达模式一次确认机会；按实例错开警报扩散后多个 Raider 的首次建图。
            var stagger = (NpcBody.GetInstanceID() & 3) * 0.04f;
            _pathSearchNotBefore = Time.time + ChasePathWarmup + stagger;
        }
        PathFollower.Clear();
        if (!_surfaceNav.IsCommitted) _surfaceNav.Clear(); // 空中回放中不打断，落地后按新目标重规划
        _surfaceNav.ResetCounters();
        // v2架构: 状态切换时重置寻路/直扑/不可达状态
        _targetUnreachable = false;
        _pathFailCount = 0;
        _execFailCount = 0;
        _directMode = false;
        _modeDesireCount = 0;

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
        var dx = target.x - pos.x;

        // v2: 朝向死区——目标近正上方(±1格)时不翻转朝向，
        // 防驻守守望/攻击时玩家水平微移导致NPC左右甩头（横跳观感来源之一）
        if (Mathf.Abs(dx) >= 1f)
        {
            var dir = Mathf.Sign(dx);
            // 直接翻转朝向：dir>0需要isRight=true，dir<0需要isRight=false
            if ((dir > 0 && !NpcBody.isRight) || (dir < 0 && NpcBody.isRight))
                NpcBody.SwitchDir();
        }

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
    /// v2架构: 沿路径跟随移动。所有移动状态统一策略：
    /// LOS可直扑（双向0.9s驻留防振荡）→ Motor直扑；否则 L2/L1寻路 → PathFollower；
    /// 寻路连续失败 → 目标不可达协议（Motor自然停在最近点+面向目标+2s复查，根除横跳）。
    /// 移动执行（跳跃/蹬墙/翻越/坠落保护）全部经由NpcMotor反应式处理。
    /// </summary>
    protected void FollowPath(float dt)
    {
        _repathTimer += dt;
        _directReachTimer += dt;

        var npcPos = (Vector2)NpcBody.transform.position;
        var target = CurrentMoveTarget;

        // ── 目标不可达协议：固定锚点直扑，不再原地罚站 ──
        // Motor 反应层在障碍前自然停下（Blocked）并持续尝试翻越（障碍跳/蹬墙），
        // 视觉上是"在墙根/崖边尝试突破"而非僵死驻守（旧版 moveDir=0 是"NPC经常不动"的根因）。
        // 锚点只在 2s 复查节奏上更新为最新目标，避免每帧追踪玩家水平位置的横跳抖动。
        // 输入序列回放中（空中/绳上）：任何模式切换都等这段脚本播完
        if (_surfaceNav.IsCommitted)
        {
            _surfaceNav.Tick(target, dt, float.MaxValue, float.MaxValue);
            return;
        }

        if (_targetUnreachable)
        {
            _unreachableRecheckTimer -= dt;
            PathFollower.DriveDirect(_unreachableTarget, dt);
            FaceTarget(target); // 带±1格朝向死区，玩家水平微移不再甩头
            if (_unreachableRecheckTimer <= 0f)
            {
                _unreachableRecheckTimer = UnreachableRecheckInterval;
                if (SurfaceNavigator.Enabled && NpcBody.grounded && !NpcBody.inWater && NpcBody.currentClimbable == null
                    && SurfacePlanner.GoalSpanFor(target) != null)
                {
                    // 新规划器的搜索是增量的且边已缓存：直接退出不可达协议，让路径模式重新搜一次。
                    // 真的不可达时它会在 NoPathLimit 次后再报 Unreachable 回到这里，不会原地冻结。
                    _targetUnreachable = false;
                    _pathFailCount = 0;
                    _execFailCount = 0;
                    _surfaceNav.Clear();
                    _surfaceNav.ResetCounters();
                    _unreachableTarget = target;
                }
                else if (NpcPathfinder.CanReachDirectly(npcPos, target, NpcBody))
                {
                    _targetUnreachable = false;
                    _pathFailCount = 0;
                }
                else
                {
                    var path = NpcPathfinder.FindPath(npcPos, target, NpcBody);
                    if (path.Count > 0)
                    {
                        _targetUnreachable = false;
                        _pathFailCount = 0;
                        PathFollower.SetPath(path);
                        _repathTimer = 0f;
                    }
                    else
                    {
                        _unreachableTarget = target; // 2s节奏更新锚点
                    }
                }
            }
            return;
        }

        // ── 直扑/路径模式裁决（0.3s评估 + 双向驻留） ──
        // 修横跳根因D：玩家反复跳沟/上下高台时，"切直扑立即"会诱导NPC反复掉头；
        // 切直扑需连续2次确认（0.6s），切路径需连续3次（0.9s），双方向防抖。
        // v2.2: 冷却期内跳过（直扑刚因无进展让位给路径模式）。
        if (_directReachTimer >= DirectReachCheckInterval && !PathFollower.IsCommittedMobilityAction &&
            Time.time >= _directCooldownUntil)
        {
            _directReachTimer = 0f;
            var canDirect = NpcPathfinder.CanReachDirectly(npcPos, target, NpcBody);
            // 有高差（下跳/上跳）时交给输入序列规划：直扑走 NpcMotor 反应式崖边保护，常在崖边犹豫不下
            if (canDirect && SurfaceNavigator.Enabled && Mathf.Abs(target.y - npcPos.y) >= 1.5f
                && SurfacePlanner.GoalSpanFor(target) != null)
                canDirect = false;
            if (canDirect != _directMode)
            {
                var needConfirm = canDirect ? 2 : 3;
                if (++_modeDesireCount >= needConfirm)
                {
                    _directMode = canDirect;
                    _modeDesireCount = 0;
                    if (_directMode) { PathFollower.Clear(); _surfaceNav.Clear(); }
                    else _repathTimer = RepathInterval; // 切路径模式立即寻路
                }
            }
            else _modeDesireCount = 0;
        }

        if (_directMode || Time.time < _pathSearchNotBefore)
        {
            PathFollower.DriveDirect(target, dt);
            // v2.2: 直扑无进展（LOS过但身体过不去的窄缝/障碍前反复尝试）-> 切路径模式重规划；
            // 3s直扑冷却防止「路径走两步又切回直扑」的模式振荡（canDirect射线判定仍true）
            if (PathFollower.ForceRepath && !PathFollower.IsCommittedMobilityAction)
            {
                PathFollower.ClearForceRepath();
                _directMode = false;
                _directCooldownUntil = Time.time + 3f;
                _repathTimer = RepathInterval;
            }
            return;
        }

        var repathInterval = State is NpcState.Chase or NpcState.Investigate ? 0.5f : RepathInterval;

        // ── 路径模式首选：输入序列规划（规划层与执行层共用同一仿真器，执行层只回放脚本） ──
        if (SurfaceNavigator.Enabled && !PathFollower.IsCommittedMobilityAction)
        {
            var ns = _surfaceNav.Tick(target, dt, GetPathTargetDriftThreshold(), repathInterval);
            switch (ns)
            {
                case NavStatus.Driving:
                    if (!PathFollower.IsFinished) PathFollower.Clear();
                    return;
                case NavStatus.Arrived:
                    if (Vector2.Distance(npcPos, target) < 2f)
                    {
                        HasMoveTarget = false;
                        _execFailCount = 0;
                    }
                    return;
                case NavStatus.Unreachable:
                    _surfaceNav.Clear();
                    _surfaceNav.ResetCounters();
                    if (OnTargetUnreachable())
                    {
                        _targetUnreachable = true;
                        _unreachableTarget = target;
                        _unreachableRecheckTimer = UnreachableRecheckInterval;
                        DebugTools.NpcDbg.Log($"[FollowPath] {Definition.Key} UNREACHABLE(surface) pos={npcPos} target={target}");
                    }
                    return;
                // Unavailable：落到下方旧管线（绳上/不在地面段/目标附近无段）
            }
        }

        // ── 旧管线：L2 RegionGraph全局 + L1局部A* + PathFollower/NpcMotor ──
        var targetDrift = PathFollower.IsFinished
            ? float.MaxValue
            : Vector2.Distance(target, PathFollower.PathEnd);
        var needsRepath = PathFollower.IsFinished || PathFollower.ForceRepath ||
            (_repathTimer >= repathInterval && targetDrift > GetPathTargetDriftThreshold());
        if (needsRepath && !PathFollower.IsCommittedMobilityAction)
        {
            _repathTimer = 0f;
            // 修横跳根因C：执行层失败（卡住修正耗尽ForceRepath）也要计数——
            // 乐观边（LEDGE_JUMP）规划成功但Motor实际跳不上时，同一条LRU缓存路径会让
            // NPC无限"跳-掉-走回-跳"鬼畜循环；连续3轮执行失败进不可达协议
            if (PathFollower.ForceRepath && ++_execFailCount >= 3)
            {
                _execFailCount = 0;
                PathFollower.ClearForceRepath();
                if (OnTargetUnreachable())
                {
                    _targetUnreachable = true;
                    _unreachableTarget = target;
                    _unreachableRecheckTimer = UnreachableRecheckInterval;
                    DebugTools.NpcDbg.Log($"[FollowPath] {Definition.Key} UNREACHABLE(exec x3) pos={npcPos} target={target}");
                }
                return;
            }
            PathFollower.ClearForceRepath();
            var path = NpcPathfinder.FindPath(npcPos, target, NpcBody);
            if (NpcPathfinder.LastFindPathBudgetLimited)
            {
                // 帧预算不足：下帧重试，不计入失败次数
            }
            else if (path.Count > 0)
            {
                PathFollower.SetPath(path);
                _pathFailCount = 0;
            }
            else
            {
                // 寻路失败：Motor直扑兜底（自然停在障碍前）；连续3次进入不可达协议
                // v2.4: 清掉旧失败路径。否则_path残留（IsFinished=false且无ForceRepath），
                // 下帧若targetDrift小不触发repath，PathFollower.Tick会恢复执行刚失败的
                // 路点，与TIMEOUT死锁同构（寻路失败一次后就一直失败）。
                PathFollower.Clear();
                _pathFailCount++;
                DebugTools.NpcDbg.Log($"[FollowPath] {Definition.Key} pathfail #{_pathFailCount} pos={npcPos} target={target}");
                if (_pathFailCount >= 3)
                {
                    _pathFailCount = 0;
                    if (OnTargetUnreachable())
                    {
                        _targetUnreachable = true;
                        _unreachableTarget = target;
                        _unreachableRecheckTimer = UnreachableRecheckInterval;
                        DebugTools.NpcDbg.Log($"[FollowPath] {Definition.Key} UNREACHABLE(path x3) pos={npcPos} target={target}");
                    }
                }
                PathFollower.DriveDirect(target, dt);
                return;
            }
        }

        if (!PathFollower.Tick(dt))
        {
            // Fix 5.3: 路径完成 - 检查是否到达最终目标（部分路径支持）
            var distToTarget = Vector2.Distance(NpcBody.transform.position, target);
            if (distToTarget < 2f)
            {
                HasMoveTarget = false;
                _execFailCount = 0; // 路径成功执行到底，清零执行失败计数
            }
            else
            {
                // 未到达最终目标（部分路径完成），强制下帧repath到原目标
                _repathTimer = repathInterval;
            }
        }
    }

    /// <summary>
    /// v2架构: 目标不可达钩子。返回true=进入默认驻守协议（Motor停在最近点+面向目标+2s复查）；
    /// 子类重写返回false自行处理（如PatrolBehavior跳过不可达巡逻点）。
    /// </summary>
    protected virtual bool OnTargetUnreachable() => true;

    /// <summary>
    /// 获取当前速度倍率（由子类重写以实现不同速度）。
    /// </summary>
    protected virtual float GetSpeedMultiplier() => 1f;

    private float GetPathTargetDriftThreshold()
    {
        return State switch
        {
            NpcState.Chase or NpcState.Attack => 4f,
            NpcState.Follow => 6f,
            _ => 3f,
        };
    }

    /// <summary>
    /// 设置移动目标并触发寻路。
    /// </summary>
    protected void SetMoveTarget(Vector2 target)
    {
        var movedDist = HasMoveTarget ? Vector2.Distance(target, CurrentMoveTarget) : float.MaxValue;
        CurrentMoveTarget = target;
        HasMoveTarget = true;
        // 仅在目标显著移动或路径已完成时触发重算，避免每帧寻路
        // 双向直扑驻留已抑制近距离反转；2格位移即重算以保持追赶响应。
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
        // v2架构: 两轮搜索（B5修复）——正常半径6次失败后半径×2再来6次，
        // 蜂窝层可站立点稀疏时NPC不再轻易原地站桩
        for (var round = 0; round < 2; round++)
        {
            var radius = WanderRadius * (round == 0 ? 1f : 2f);
            for (var i = 0; i < 6; i++)
            {
                var a = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
                var r = UnityEngine.Random.Range(2f, radius);
                var candidate = AnchorPoint + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);

                if (!NpcPathfinder.IsStandable(world.WorldToBlockPos(candidate))) continue;
                if (!hasStandable) { firstStandable = candidate; hasStandable = true; }

                // 连通性验证：从当前位置能寻路到才采用（WanderRadius内局部图开销小）
                if (NpcPathfinder.FindPath(NpcBody.transform.position, candidate, NpcBody).Count > 0)
                    return candidate;
            }
        }
        return hasStandable ? firstStandable : AnchorPoint;
    }

    /// <summary>
    /// 朝远离玩家的方向逃跑。
    /// v2架构: 逃跑目标3s内固定（B7修复：每帧重算导致目标点抖动+repath抽搐）。
    /// </summary>
    protected Vector2 GetFleePosition()
    {
        if (Time.time < _fleeTargetExpire) return _fleeTarget;
        var pos = (Vector2)NpcBody.transform.position;
        var playerPos = Senses.LastKnownPlayerPos;
        var fleeDir = (pos - playerPos).normalized;
        if (fleeDir == Vector2.zero) fleeDir = UnityEngine.Random.insideUnitCircle.normalized;
        _fleeTarget = pos + fleeDir * 15f;
        _fleeTargetExpire = Time.time + 3f;
        return _fleeTarget;
    }
}
