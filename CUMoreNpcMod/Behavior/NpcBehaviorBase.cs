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
    // ─── 组件引用（protected internal：伙伴任务类位于独立文件，经行为实例访问） ───
    protected internal readonly NpcDefinition Definition;
    protected internal readonly Body NpcBody;
    protected internal readonly NpcSenses Senses;
    protected internal readonly NpcCombatHandler Combat;
    protected internal readonly NpcDialogueHandler Dialogue;
    protected readonly NpcPathFollower PathFollower;
    /// <summary>输入序列规划导航（路径模式首选；不可用时回退 PathFollower 旧管线）。</summary>
    private readonly SurfaceNavigator _surfaceNav;
    private readonly NpcSelfTreatment _selfTreatment;
    private readonly NpcTrapAwareness _trapAwareness;

    // ─── 阶段 3：黑板（威胁表 + 背包缓存 + 自身视图）与集中冷却表 ───
    /// <summary>威胁表（替代 Senses 的阵营裁决，见 ThreatBook）。</summary>
    protected internal readonly ThreatBook Threats;
    /// <summary>医疗物资缓存（自疗、伙伴急救/救援/递药共用）。</summary>
    protected internal readonly NpcInventoryCache Inventory;
    /// <summary>行为黑板（每帧感知后刷新）。</summary>
    protected internal readonly NpcBlackboard Board;
    /// <summary>集中冷却表：每帧无条件递减（任务冷却与限时状态）。</summary>
    protected internal readonly Arbiter.CooldownTable Cooldowns = new();

    // ─── 状态 ───
    public NpcState State { get; protected set; } = NpcState.Idle;
    public bool IsCombatEngaged =>
        State is NpcState.Chase or NpcState.Attack or NpcState.Investigate or NpcState.Flee ||
        Threats.Current != null || Threats.HasMemory;
    protected internal float StateTimer;
    protected internal Vector2 AnchorPoint;
    protected float WanderRadius;
    protected List<Vector2> PatrolPoints = new();
    protected int PatrolIndex;
    /// <summary>
    /// 行为层唯一输出（阶段 1 Intent 单出口）。子类通过 SetMoveTarget/StopMoving/FaceTarget/
    /// SetLookAt/SetLookDirection 提交，Apply 在 Tick 末尾统一写入 Body。
    /// </summary>
    protected internal readonly NpcIntent Intent;

    /// <summary>当前是否有移动意图（只读；改写请用 SetMoveTarget/StopMoving）。</summary>
    protected internal bool HasMoveTarget => Intent.HasMove;

    /// <summary>当前移动目标（只读）。</summary>
    protected internal Vector2 CurrentMoveTarget => Intent.MoveTarget;

    /// <summary>
    /// 本帧决策走的分支，决定 Apply 的移动门控与默认朝向/蹲姿规则。
    /// Arbiter = 阶段 2 任务仲裁：不再按 Idle/Attack 状态门控移动，任务自行 StopMoving。
    /// </summary>
    private enum DecisionPath { Normal, AnimalOverride, SelfTreatment, Arbiter }
    private DecisionPath _decisionPath;

    // ─── 阶段 2：任务仲裁器（UseArbiter 为 true 时替代旧的抢占管线 + FSM 分发） ───
    private Arbiter.NpcTaskArbiter? _arbiter;
    /// <summary>上一帧所走链路（null = 尚未决策）；切换时重置全部运行态任务。</summary>
    private bool? _arbiterModeLast;

    /// <summary>调试/控制台读取（npcai）。不支持任务的行为为 null。</summary>
    internal Arbiter.NpcTaskArbiter? TaskArbiter => _arbiter;

    /// <summary>
    /// 本行为是否提供任务集（Raider/Companion）。默认 false：停用的 Patrol/Guard/Wander/Defensive 保持旧 FSM。
    /// 提供任务集的行为在旧链路（配置关闭仲裁器）下也复用同一组任务对象，按旧的固定顺序驱动。
    /// </summary>
    protected virtual bool SupportsTasks => false;

    /// <summary>是否走任务仲裁器。</summary>
    protected bool UseArbiter => SupportsTasks && Plugin.UseTaskArbiter;

    /// <summary>仲裁器（任务注册表）。仅 SupportsTasks 时可用；首次访问时构建。</summary>
    protected internal Arbiter.NpcTaskArbiter Tasks
    {
        get
        {
            EnsureTasks();
            return _arbiter!;
        }
    }

    /// <summary>
    /// 构建任务集（惰性，只执行一次）。ConfigureTasks 是虚方法，子类字段在基类构造期间尚未初始化，
    /// 因此不能在基类构造函数中调用；子类可在自身构造末尾或命令入口处提前触发。
    /// </summary>
    protected void EnsureTasks()
    {
        if (_arbiter != null || !SupportsTasks) return;
        _arbiter = new Arbiter.NpcTaskArbiter($"{Definition.Key}#{NpcBody.GetInstanceID()}");
        ConfigureTasks(_arbiter);
        Plugin.Log.LogInfo($"[Behavior] {Definition.Key}#{NpcBody.GetInstanceID()} task set built with {_arbiter.Tasks.Count} tasks.");
    }

    /// <summary>
    /// 外部取消任务（命令、受击、崩溃开始等）：运行中则 Exit(Aborted)，并清除挂起请求。
    /// 新旧链路共用（旧链路下被"冻结"的运行态任务同样会被正确退出）。
    /// </summary>
    protected internal void AbortTask(Arbiter.NpcTask task)
    {
        if (_arbiter != null) _arbiter.Abort(task);
        else task.Cancel();
    }

    /// <summary>注册本行为的任务（首次 Tick 时惰性构建一次）。</summary>
    protected virtual void ConfigureTasks(Arbiter.NpcTaskArbiter arbiter) { }

    /// <summary>
    /// 仲裁前置钩子：返回 false 表示本帧跳过仲裁（当前任务被 Reset）。用于 mindwipe 冻结、无主人等全局门控。
    /// </summary>
    protected virtual bool BeforeArbiter(float dt) => true;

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
        Threats = new ThreatBook(npcBody, def.Faction);
        Inventory = new NpcInventoryCache(npcBody);
        Board = new NpcBlackboard(npcBody, Senses, Combat, Threats, Inventory);
        _selfTreatment = new NpcSelfTreatment(npcBody, Inventory);
        _trapAwareness = new NpcTrapAwareness(npcBody, def.DetectionRange);
        _baseMaxSpeed = npcBody.maxSpeed;
        AnchorPoint = npcBody.transform.position;
        Intent = new NpcIntent(AnchorPoint);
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
            Intent.SetMove(PatrolPoints[0]);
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
    /// NPC 受到伤害时调用（行为层重构方案 §4.3：NpcDamageBridge → NpcController → OnDamaged → ThreatBook）。
    /// 攻击者计入威胁表（阵营过滤在 ThreatBook.AddDamage 内：友好阵营忽略玩家误伤）。
    /// 非友好阵营：玩家攻击者（或攻击者未知时的最近存活玩家）写入玩家记忆，并置 _wasAggro 进入调查/追击；
    /// NPC 攻击者（伙伴）的位置由威胁表记忆承载。
    /// 友好阵营：不进入 Investigate（伙伴跟随/急救逻辑不能被调查状态吞掉）。
    /// </summary>
    public virtual void OnDamaged(in NpcDamageEvent e)
    {
        _selfTreatment.OnHit();
        Dialogue.OnEvent("hit");

        var attacker = e.AttackerBody;
        var attackerController = attacker != null ? attacker.GetComponent<Controller.NpcController>() : null;
        // 同阵营误伤（例如 Raider 流弹）不触发警觉
        if (attackerController != null && attackerController.Definition.Faction == Definition.Faction)
            return;

        Threats.AddDamage(e, toProtectee: false);
        if (Definition.Faction == NpcFaction.Friendly)
            return;

        Vector2? alertPos = attacker != null
            ? (Vector2)attacker.transform.position
            : Senses.NearestAlivePlayer != null
                ? (Vector2)Senses.NearestAlivePlayer.transform.position
                : null;
        // 旧链路只有玩家记忆，NPC 攻击者也写入（与重构前一致）
        if (alertPos.HasValue && (attackerController == null || !UseArbiter))
            Senses.AlertTo(alertPos.Value);

        // 标记为已激怒，使状态机进入 Investigate 而非 ReturnToDefault
        _wasAggro = true;

        // Defensive行为在被攻击时激怒
        if (this is DefensiveBehavior defensive)
            defensive.Provocate(alertPos);
    }

    /// <summary>动物攻击（SpiderHandler.DamageLimb 补丁）：只记入威胁表，不触发受击打断（与原行为一致）。</summary>
    public void OnAnimalAttack(BuildingEntity animal, float amount)
    {
        Threats.AddDamage(new NpcDamageEvent(null, animal, "animal", amount), toProtectee: false);
    }

    /// <summary>被保护者（伙伴的主人）受到伤害。默认无被保护者。</summary>
    public virtual void OnProtecteeDamaged(in NpcDamageEvent e) { }

    /// <summary>本帧额外被保护者位置（自身之外；伙伴返回主人位置）。供威胁表计算距离与动物威胁半径。</summary>
    protected virtual Vector2? ProtecteePosition => null;

    /// <summary>
    /// 接收同类警报广播（NpcTargeting.BroadcastAlert）：同步警觉到目标位置。
    /// </summary>
    public void ReceiveAlert(Vector2 pos)
    {
        Senses.AlertTo(pos);
        _wasAggro = true;
    }

    /// <summary>供 NpcCatchUp 传送后朝向玩家。</summary>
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

    /// <summary>
    /// 是否允许本帧开始/继续自疗（子类可在照护他人时让位，例如伙伴主人正在出血/濒死）。
    /// 返回 false 等同于"有活跃威胁"：取消进行中的自疗并进入中断冷却。
    /// </summary>
    protected virtual bool CanSelfTreatNow => true;

    /// <summary>
    /// 每帧 Tick：感知 → 决策（只写 Intent） → 执行（唯一写 Body 移动/朝向/蹲姿的地方）。
    /// </summary>
    public void Tick(float dt)
    {
        Intent.BeginTick();
        Cooldowns.Tick(dt);
        _selfTreatment.TickCooldown(dt);
        TickExtra(dt);

        // 感知 → 黑板（威胁表以本帧被保护者位置评分）
        Senses.Tick(dt);
        Threats.SetProtectees(ProtecteePosition);
        Threats.Update(dt, Senses);
        Board.Refresh();
        Combat.Tick(dt);
        Dialogue.Tick(dt);
        _trapAwareness.Tick(dt, Definition.Faction == NpcFaction.Friendly, Dialogue);

        _decisionPath = Decide(dt);
        Apply(dt);
    }

    /// <summary>决策阶段：只向 Intent 提交移动/朝向/蹲姿（攻击调用仍直接执行，见方案 §2 阶段 1 范围说明）。</summary>
    private DecisionPath Decide(float dt)
    {
        if (!SupportsTasks)
            return DecideLegacy(dt);

        EnsureTasks();

        var useArbiter = Plugin.UseTaskArbiter;
        if (_arbiterModeLast.HasValue && _arbiterModeLast.Value != useArbiter)
        {
            // 运行时切换新旧链路（npcai arbiter on/off）：两条链路的运行态语义不同（抢占退出 vs 冻结），全部重置
            _arbiter!.ResetAll();
            Plugin.Log.LogInfo($"[Behavior] {Definition.Key}#{NpcBody.GetInstanceID()} switched to {(useArbiter ? "task arbiter" : "legacy chain")}.");
        }
        _arbiterModeLast = useArbiter;

        if (useArbiter)
            return DecideWithArbiter(dt);

        _arbiter!.AdvanceClock(dt);
        return DecideLegacy(dt);
    }

    private DecisionPath DecideWithArbiter(float dt)
    {
        StateTimer += dt;
        if (BeforeArbiter(dt))
            _arbiter!.Tick(dt);
        else
            _arbiter!.Reset();

        TickChaseMeleeOpportunity();
        return DecisionPath.Arbiter;
    }

    private DecisionPath DecideLegacy(float dt)
    {
        if (TickAnimalInteraction(dt))
            return DecisionPath.AnimalOverride;

        // 仅在完全脱离战斗时自疗；仍有威胁记忆或处于追击/调查状态时不能原地施放。
        if (_selfTreatment.Tick(dt, IsCombatEngaged || !CanSelfTreatNow))
        {
            StopMoving();
            Intent.Crouch = false;
            return DecisionPath.SelfTreatment;
        }

        // 检测状态转换
        UpdateStateTransitions(dt);

        // 执行当前状态
        TickState(dt);

        TickChaseMeleeOpportunity();
        return DecisionPath.Normal;
    }

    /// <summary>
    /// Chase/Investigate 中玩家进入近战范围时顺手攻击（提高攻击欲望）。友好 NPC 不攻击玩家。
    /// </summary>
    private void TickChaseMeleeOpportunity()
    {
        if (State is NpcState.Chase or NpcState.Investigate && Definition.Faction != NpcFaction.Friendly)
        {
            var target = GetCombatBody();
            if (target != null && target.alive)
            {
                var dist = Vector2.Distance(NpcBody.transform.position, target.transform.position);
                if (dist <= Definition.AttackRange)
                {
                    LookAt(target.transform.position, LookPriority.Combat);
                    Combat.TryAttack(target);
                }
            }
        }
    }

    /// <summary>
    /// 当前可见的近战/攻击目标 Body（共享 Attack 状态与追击顺手攻击使用）。
    /// 默认 = 可见玩家；Raider 仲裁模式下为威胁表选出的交战目标（玩家或伙伴）。
    /// </summary>
    protected virtual Body? GetCombatBody() => Senses.CanSeePlayer ? Senses.CurrentPlayerBody : null;

    // ─── 阶段 2：基类提供的通用任务与仲裁辅助 ───

    /// <summary>自疗是否被阻止（威胁/战斗中，或子类让位）。</summary>
    private bool SelfTreatBlocked => IsCombatEngaged || !CanSelfTreatNow;

    /// <summary>
    /// 自疗任务（原基类管线第二层）。Score 只检查冷却/威胁/伤情（不扫描背包）；
    /// Enter 选择物资并开始施放（缺物资时 Tick 失败并进入 2s 重试冷却）。被抢占/取消时中断施放。
    /// </summary>
    protected Arbiter.NpcTask CreateSelfTreatTask(int band, int shieldBand) => new Arbiter.DelegateTask(
        "SelfTreat", band, shieldBand,
        score: () => _selfTreatment.IsChanneling || _selfTreatment.CanAttempt(SelfTreatBlocked) ? 1f : 0f,
        tick: dt =>
        {
            if (!_selfTreatment.IsChanneling && !_selfTreatment.TryBegin()) return Arbiter.TaskStatus.Failed;
            StopMoving();
            Intent.Crouch = false;
            return _selfTreatment.TickChannel(dt, SelfTreatBlocked);
        },
        exit: reason =>
        {
            if (reason is not (Arbiter.TaskExitReason.Succeeded or Arbiter.TaskExitReason.Failed))
                _selfTreatment.Interrupt();
        });

    /// <summary>动物应对任务（原基类管线第一层 TickAnimalInteraction；友好阵营恒不适用）。</summary>
    protected Arbiter.NpcTask CreateAnimalDefenseTask(int band, int shieldBand) => new Arbiter.DelegateTask(
        "AnimalDefense", band, shieldBand,
        score: () => AnimalDefenseTarget() != null ? 1f : 0f,
        tick: dt => TickAnimalInteraction(dt) ? Arbiter.TaskStatus.Running : Arbiter.TaskStatus.Succeeded);

    /// <summary>是否已被激怒（失去视线后仍进入调查）。</summary>
    protected bool IsAggro => _wasAggro;

    /// <summary>进入激怒状态；首次激怒播放 alert 台词（与旧 UpdateStateTransitions 一致）。</summary>
    protected void MarkAggro()
    {
        if (_wasAggro) return;
        _wasAggro = true;
        Dialogue.OnEvent("alert");
    }

    /// <summary>解除激怒（记忆消失或调查结束）。</summary>
    protected void ClearAggro() => _wasAggro = false;

    /// <summary>
    /// 执行阶段：按 Intent 一次性写入 Body。
    /// 1. 速度倍率（按本帧决策后的状态）；
    /// 2. 移动：有移动意图且门控允许 → FollowPath（执行层会按移动方向写 targetLookPos/蹲姿）；否则停步 + 蹲姿；
    /// 3. 朝向：无显式意图时，Normal 分支在可见玩家且非 Idle 时补 Ambient 看向玩家；有意图则覆盖执行层朝向。
    /// </summary>
    private void Apply(float dt)
    {
        NpcBody.maxSpeed = _baseMaxSpeed * GetSpeedMultiplier();

        // 动物应急分支不受 Idle/Attack 状态门控（待命中的 NPC 也要能躲/迎击动物，与重构前一致）；
        // 仲裁器模式下由任务自行决定是否移动（待命/近战攻击/投降等任务显式 StopMoving）。
        var allowMove = _decisionPath is DecisionPath.AnimalOverride or DecisionPath.Arbiter ||
                        (State != NpcState.Attack && State != NpcState.Idle);
        if (Intent.HasMove && allowMove)
        {
            FollowPath(dt);
        }
        else
        {
            NpcBody.moveDir = Vector2.zero;
            // 动物应急分支沿用重构前行为：不改写蹲姿请求
            if (_decisionPath != DecisionPath.AnimalOverride)
                NpcNativeSuppressor.SetCrouchRequested(NpcBody, Intent.Crouch ?? KeepCrouchWhenStationary);
        }

        if (_decisionPath is DecisionPath.Normal or DecisionPath.Arbiter && Senses.CanSeePlayer && State is not NpcState.Idle)
            LookAt(Senses.LastKnownPlayerPos, LookPriority.Ambient);

        if (Intent.LookPriority != LookPriority.None)
            ApplyLook();
    }

    /// <summary>把朝向意图写入 Body（FaceTarget 语义的翻转带 ±1 格死区；Y 差限制 ±1.5 格）。</summary>
    private void ApplyLook()
    {
        var pos = (Vector2)NpcBody.transform.position;
        var target = Intent.LookPoint;
        if (Intent.LookFlip)
        {
            // v2: 朝向死区——目标近正上方(±1格)时不翻转朝向，
            // 防驻守守望/攻击时玩家水平微移导致NPC左右甩头（横跳观感来源之一）
            var dx = target.x - pos.x;
            if (Mathf.Abs(dx) >= 1f)
            {
                var dir = Mathf.Sign(dx);
                // 直接翻转朝向：dir>0需要isRight=true，dir<0需要isRight=false
                // （不依赖 moveDir 触发 HandleVisuals 中的 SwitchDir：停步时 moveDir 为 0）
                if ((dir > 0 && !NpcBody.isRight) || (dir < 0 && NpcBody.isRight))
                    NpcBody.SwitchDir();
            }
        }
        // 限制Y差在±1.5格内，避免大幅仰视/俯视（游戏用targetLookPos.y旋转躯干和手臂）
        var clampedY = Mathf.Clamp(target.y, pos.y - 1.5f, pos.y + 1.5f);
        NpcBody.targetLookPos = new Vector3(target.x, clampedY, 0f);
    }

    /// <summary>当前应由基类动物应对处理的动物（友好阵营恒 null；敌对阵营与可见 Body 目标交战时为 null）。</summary>
    private BuildingEntity? AnimalDefenseTarget()
    {
        // 友好 NPC 的动物威胁由子类自卫任务处理（CompanionBehavior Defend），不能在此抢占急救/救援/待命/崩溃等全部逻辑。
        if (Definition.Faction == NpcFaction.Friendly) return null;
        var animal = Threats.CurrentAnimal?.Animal;
        if (!NpcTargeting.IsAnimalAlive(animal)) return null;
        // 敌对 NPC 正在与可见玩家/伙伴交战时维持原阵营主目标。
        // （旧链路的状态机只追玩家，因此只看玩家可见性）
        if (Definition.Faction == NpcFaction.Hostile && (UseArbiter ? Threats.CurrentBody != null : Senses.CanSeePlayer))
            return null;
        return animal;
    }

    private bool TickAnimalInteraction(float dt)
    {
        var animal = AnimalDefenseTarget();
        if (animal == null) return false;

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
            // 逃离时不提交朝向：由执行层按逃跑方向朝向（重构前此处的 SetLookAt 会被 FollowPath 覆盖，效果相同）
            SetMoveTarget(npcPos + away * Mathf.Max(10f, Definition.DetectionRange * 0.75f));
            return true;
        }

        LookAt(targetPos, LookPriority.Combat);
        if (hasGun && distance <= NpcCombatHandler.ShootRange)
        {
            StopMoving();
            Combat.TryShoot(targetPos);
        }
        else if (distance <= Definition.AttackRange)
        {
            StopMoving();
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
        var target = GetCombatBody();
        if (target != null && target.alive)
        {
            FaceTarget(target.transform.position);
            Combat.TryAttack(target);
        }
        // 目标丢失：Attack 状态由 Apply 门控停步，无需在此写 moveDir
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
        // 状态切换清除移动意图：旧状态的目标对新状态无意义。需要在新状态立即移动的调用方
        // 必须先 ChangeState 再 SetMoveTarget（CommandRally 即按此顺序）。
        Intent.ClearMove();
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
    /// 面向目标并翻转身体朝向（Task 优先级意图；Apply 中翻转带 ±1 格死区）。
    /// 有移动意图时同样生效：后撤射击/佯动时保持面向目标。
    /// </summary>
    protected internal void FaceTarget(Vector2 target, LookPriority priority = LookPriority.Task)
    {
        Intent.Look(target, priority, flip: true);
    }

    /// <summary>
    /// 朝水平方向看（Task 优先级意图，不翻转身体）。游戏原生用 targetLookPos 旋转躯干/手臂。
    /// </summary>
    protected internal void SetLookDirection(float horizontalDir)
    {
        var pos = (Vector2)NpcBody.transform.position;
        Intent.Look(new Vector2(pos.x + horizontalDir * 5f, pos.y), LookPriority.Task, flip: false);
    }

    /// <summary>
    /// 视线朝向目标位置（Task 优先级意图，不翻转身体）。Apply 中 Y 差限制 ±1.5 格。
    /// </summary>
    protected internal void SetLookAt(Vector2 target) => LookAt(target, LookPriority.Task);

    /// <summary>按指定优先级提交视线意图（不翻转身体）。</summary>
    protected internal void LookAt(Vector2 target, LookPriority priority)
    {
        Intent.Look(target, priority, flip: false);
    }

    /// <summary>取消移动意图（停步由 Apply 统一写 moveDir）。</summary>
    protected internal void StopMoving()
    {
        Intent.ClearMove();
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
            _surfaceNav.RiskTolerance = FallRiskTolerance;
            float speedMult = GetSpeedMultiplier();
            _surfaceNav.PlanSpeedScale = speedMult > 1f ? 1f / speedMult : 1f; // 冲刺不换能力档
            var ns = _surfaceNav.Tick(target, dt, GetPathTargetDriftThreshold(), repathInterval);
            switch (ns)
            {
                case NavStatus.Driving:
                    if (!PathFollower.IsFinished) PathFollower.Clear();
                    return;
                case NavStatus.Arrived:
                    if (Vector2.Distance(npcPos, target) < Intent.ArriveRadius)
                    {
                        StopMoving();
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
            if (distToTarget < Intent.ArriveRadius)
            {
                StopMoving();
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
    /// 落地受伤容忍度（输入序列规划用）：1=默认，与玩家相近——能接受摔得疼的落差，但越疼需要的绕路收益越大；
    /// 硬上限始终是按腿部肌肉算出的脱臼起点。子类可按状态调整（例如紧急追赶时调高）。
    /// </summary>
    protected virtual float FallRiskTolerance => 1f;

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
    /// 提交移动意图（跨帧持久，直到到达/StopMoving/状态切换）并触发寻路。
    /// </summary>
    /// <param name="arriveRadius">到达判定半径，默认 2 格。</param>
    protected internal void SetMoveTarget(Vector2 target, float arriveRadius = NpcIntent.DefaultArriveRadius)
    {
        var movedDist = HasMoveTarget ? Vector2.Distance(target, CurrentMoveTarget) : float.MaxValue;
        Intent.SetMove(target, arriveRadius);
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
    protected internal Vector2 RandomPointAroundAnchor() => RandomPointAround(AnchorPoint, WanderRadius);

    /// <summary>在任意中心附近生成经可站立 + 连通性验证的随机点（规则同 RandomPointAroundAnchor）。</summary>
    protected internal Vector2 RandomPointAround(Vector2 center, float wanderRadius)
    {
        var world = WorldGeneration.world;
        if (world == null) return center;

        Vector2 firstStandable = default, firstPending = default;
        var hasStandable = false;
        var hasPending = false;
        var budgetLeft = true;
        var from = (Vector2)NpcBody.transform.position;
        // v2架构: 两轮搜索（B5修复）——正常半径6次失败后半径×2再来6次，
        // 蜂窝层可站立点稀疏时NPC不再轻易原地站桩
        for (var round = 0; round < 2; round++)
        {
            var radius = wanderRadius * (round == 0 ? 1f : 2f);
            for (var i = 0; i < 6; i++)
            {
                var a = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
                var r = UnityEngine.Random.Range(2f, radius);
                var raw = center + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);

                // P3：吸附到最近的可站立点（Body 中心口径）；旧版直接拿 Body 中心当站立格，几乎总是落在空气里
                if (!NavQuery.TryFindStandableNear(raw, 2, out var candidate)) continue;
                if (!hasStandable) { firstStandable = candidate; hasStandable = true; }
                if (!budgetLeft) continue;

                // 能力可达验证：与路径跟随同一规划器；本帧预算用完后不再发起新查询
                switch (NavQuery.CanReach(NpcBody, from, candidate, 2f))
                {
                    case NavQuery.Reach.Yes:
                        return candidate;
                    case NavQuery.Reach.Pending:
                        if (!hasPending) { firstPending = candidate; hasPending = true; }
                        budgetLeft = false;
                        break;
                }
            }
        }
        // 未验证的点交给移动层：真不可达时由不可达协议处理
        return hasPending ? firstPending : hasStandable ? firstStandable : center;
    }

    /// <summary>
    /// 朝远离玩家的方向逃跑。
    /// v2架构: 逃跑目标3s内固定（B7修复：每帧重算导致目标点抖动+repath抽搐）。
    /// </summary>
    protected internal Vector2 GetFleePosition() => GetFleePosition(Senses.LastKnownPlayerPos);

    /// <summary>朝远离指定威胁位置的方向逃跑（目标 3s 内固定，同 GetFleePosition）。</summary>
    protected internal Vector2 GetFleePosition(Vector2 threatPos)
    {
        if (Time.time < _fleeTargetExpire) return _fleeTarget;
        var pos = (Vector2)NpcBody.transform.position;
        var fleeDir = (pos - threatPos).normalized;
        if (fleeDir == Vector2.zero) fleeDir = UnityEngine.Random.insideUnitCircle.normalized;
        _fleeTarget = pos + fleeDir * 15f;
        _fleeTargetExpire = Time.time + 3f;
        return _fleeTarget;
    }
}
