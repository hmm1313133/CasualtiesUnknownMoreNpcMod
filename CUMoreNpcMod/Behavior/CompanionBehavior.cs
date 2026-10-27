using CUMoreNpcMod.Behavior.Arbiter;
using CUMoreNpcMod.Behavior.CompanionTasks;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>伙伴命令（行为层重构方案 §3.4 Order 层）。</summary>
public enum CompanionOrderKind
{
    Follow,
    Hold,
    /// <summary>限时集合：走到主人 2.5 格内或 10s 后自动降级为 Follow（不持久化）。</summary>
    Rally,
}

/// <summary>
/// 伙伴行为（Companion，由 FollowerBehavior 更名改造，NPC_REDESIGN §5）。
/// 生存辅助优先：跟随玩家、命令系统（跟随/待命/集合/急救/给予物品）、
/// 战场急救、自卫近战（弱化）、分级追赶/离屏传送（NpcCatchUp）。
///
/// 决策（行为层重构方案 §3）：任务集位于 Behavior/Companion/Tasks，由仲裁器按档位/护盾/滞后选择；
/// 配置 Behavior.TaskArbiter 关闭时，TickDefaultState 按重构前的固定顺序驱动同一组任务（旧链路，用于对照）。
/// 本类只保留命令入口、情绪驱动（CompanionBehavior.Emotion.cs）、物品交互（CompanionBehavior.Items.cs）与任务装配。
///
/// 情感系统（伙伴NPC情感与功能重设计.md）：双量情绪模型 Mood/Trauma 驱动行为变化，
/// 含主动安慰、拥抱、自残干预、崩溃进程（P2）、mindwipe（P3）。
/// </summary>
public sealed partial class CompanionBehavior : NpcBehaviorBase, IOutOfBodyTick
{
    private const float ChaseGiveUpDist = 30f;
    private const float InterveneSprintMult = 1.6f;    // 自残干预紧急奔赴（复用追赶第一级倍率）
    private const float RallyDuration = 10f;
    private const float CrisisComfortAmount = 10f;     // 玩家安慰 Mood 回升
    private const float CrisisComfortCooldown = 60f;
    private const float DespairToMindwipeTime = 30f;   // §5.2：Despair 30s 后自行服用 mindwipe
    /// <summary>待命时 40–70 档任务可离开锚点的距离上限（目标距锚点）。</summary>
    private const float HoldLeash = 8f;

    /// <summary>分级追赶/离屏传送模块（§5.6）</summary>
    private readonly NpcCatchUp _catchUp;

    /// <summary>mindwipe 流程（§5.2，P3）。</summary>
    private readonly CompanionMindwipe _mindwipe;

    // ─── 任务（行为层重构方案 §3.3 档位表） ───
    private readonly FirstAidPlanner _firstAid;
    private readonly RescueTask _rescue;
    private readonly FirstAidTask _bleedAid;
    private readonly InterventionTask _intervention;
    private readonly DefendTask _defend;
    private readonly BreakdownTask _breakdown;
    private readonly FirstAidTask _careAid;
    private readonly HugTask _hug;
    private readonly ComfortTask _comfort;
    private readonly HugOfferTask _hugOffer;
    private readonly MedShareTask _medShare;
    private readonly NightWatchTask _nightWatch;
    private readonly OrderTask _order;

    // ─── 命令层限时状态（集中冷却表，每帧无条件递减） ───
    private readonly Cooldown _rally;
    private readonly Cooldown _guard;
    private readonly Cooldown _crisisComfort;

    /// <summary>
    /// 待命被自动任务临时挂起（安慰/拥抱/递药/干预/救援/自卫需要离开锚点）。
    /// 任务结束后 OrderTask 自动走回 AnchorPoint 并恢复驻守。
    /// </summary>
    private bool _holdSuspended;

    public CompanionBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        // 伙伴不进入 Investigate：该状态会跳过 TickDefaultState（急救/自卫/待命/追赶全部停摆）
        InvestigateLastPos = false;
        OwnerView = new CompanionOwnerView(npcBody);
        Board.Owner = OwnerView;
        _catchUp = new NpcCatchUp(npcBody, this, Dialogue);
        _mindwipe = new CompanionMindwipe(npcBody, Emotion, Dialogue);

        _rally = Cooldowns.Create("order.rally");
        _guard = Cooldowns.Create("order.guard");
        _crisisComfort = Cooldowns.Create("crisisComfort");

        _firstAid = new FirstAidPlanner(this);
        _rescue = new RescueTask(this);
        _bleedAid = new FirstAidTask(this, _firstAid, urgent: true);
        _intervention = new InterventionTask(this);
        _defend = new DefendTask(this);
        _breakdown = new BreakdownTask(this);
        _careAid = new FirstAidTask(this, _firstAid, urgent: false);
        _hug = new HugTask(this);
        _comfort = new ComfortTask(this);
        _hugOffer = new HugOfferTask(this, _hug);
        _medShare = new MedShareTask(this);
        _nightWatch = new NightWatchTask(this);
        _order = new OrderTask(this);

        ChangeState(NpcState.Follow);
    }

    // ─── 对外状态 ───

    /// <summary>主人视图（0.5s 缓存解析，每帧刷新距离/视线/伤情）。</summary>
    internal CompanionOwnerView OwnerView { get; }

    /// <summary>本帧主人 Body（伤害分发用；不可解析为 null）。</summary>
    internal Body? OwnerBody => OwnerView.Body;

    /// <summary>情绪模型：Mood/Trauma 两轴，由本类每帧驱动、事件注入。</summary>
    public CompanionEmotion Emotion { get; } = new();

    /// <summary>
    /// 命令层（行为层重构方案 §3.4）：玩家下达的 Follow/Hold/Rally 命令，任务不得改写。
    /// Rally 为限时命令，到达或超时后自动降级为 Follow（不持久化）。
    /// </summary>
    public CompanionOrderKind Order { get; private set; } = CompanionOrderKind.Follow;

    /// <summary>待命命令（只读派生：Order == Hold）。快照/存档/网络同步读取的是命令语义，签名保持不变。</summary>
    public bool IsHolding => Order == CompanionOrderKind.Hold;

    /// <summary>急救请求标记（命令菜单/bark 设置，由急救计划器消费）</summary>
    public bool FirstAidRequested { get; private set; }

    /// <summary>好感度（长期羁绊，只增不减；门槛解锁情感行为档位，§2.3）</summary>
    public int Affection { get; private set; }

    /// <summary>社交任务进行中（供菜单/外部查询；守夜与自疗据此让位）。</summary>
    public bool InSocialTask => _comfort.IsActive || _hug.IsRequested || _hug.InvitePending ||
                                _intervention.Pending || _medShare.IsActive;

    /// <summary>拥抱冷却剩余（菜单置灰判定）。</summary>
    public float HugCooldownRemaining => _hug.CooldownRemaining;

    /// <summary>伙伴是否正在等待玩家回应主动拥抱邀请。</summary>
    public bool HugInvitePending => _hug.InvitePending;

    /// <summary>Crisis 安慰冷却剩余（菜单置灰判定）。</summary>
    public float CrisisComfortCooldownRemaining => _crisisComfort.Remaining;

    /// <summary>mindwipe 演出进行中（菜单/干预等据此禁用情感交互）。</summary>
    public bool MindwipeInProgress => _mindwipe.InProgress;

    // ─── 任务访问（同程序集任务类使用） ───
    internal NpcCatchUp CatchUp => _catchUp;
    internal DefendTask Defend => _defend;
    internal HugTask Hug => _hug;
    internal bool HoldSuspended => _holdSuspended;
    internal bool GuardActive => !_guard.Ready;
    internal void StartGuard(float seconds) => _guard.Set(seconds);
    internal void EnterState(NpcState state) => ChangeState(state);
    internal void ReturnToDefaultState() => ReturnToDefaultBehavior();
    internal void NotifyKilled(Body? npcTarget, BuildingEntity? animalTarget) => OnTargetKilled(npcTarget, animalTarget);

    /// <summary>当前是否处于驻守（命令为待命且未被任务挂起）。</summary>
    private bool HoldActive => IsHolding && !_holdSuspended;

    /// <summary>无任务时应处的默认状态。</summary>
    private NpcState DefaultState => HoldActive ? NpcState.Idle : NpcState.Follow;

    private Body? GetOwnerBody()
    {
        if (OwnerView.Body == null) OwnerView.Refresh();
        return OwnerView.Body;
    }

    // ─── mindwipe ───

    /// <summary>
    /// 失去意识/倒地期间的推进（NpcController.Update 驱动）：
    /// mindwipe 演出跨越 Ragdoll/昏迷，不能放在需要 conscious&&standing 的行为 Tick 里。
    /// </summary>
    void IOutOfBodyTick.TickOutOfBody(float dt)
    {
        if (!_mindwipe.InProgress) return;
        _mindwipe.Tick(dt);
        if (_mindwipe.ConsumeCompleted())
        {
            // §5.2 后果：Affection 清零（此后 GainAffection 锁定不再积累）；台词池切换麻木低语
            Affection = 0;
            Dialogue.IdleEventOverride = "mindwiped_idle";
        }
    }

    /// <summary>玩家在 Crisis/Despair 时通过菜单"让它解脱"触发 mindwipe（§5.2 手动分支）。</summary>
    public bool BeginVoluntaryMindwipe()
    {
        if (Emotion.IsMindwiped) return false;
        if (_mindwipe.InProgress) return false; // Despair 自动分支每帧调用：已在演出中不重复取消
        // 中断当前一切主动行为，进入 Preparation（遗言 → 抽搐 → 昏睡）
        CancelAllTasks(includeIntervention: true);
        return _mindwipe.Begin(Affection);
    }

    // ─── 命令系统（§5.1） ───

    /// <summary>
    /// 取消全部医疗/社交任务（命令、mindwipe、干预、崩溃开始、受击共用）。运行中的任务收到 Exit(Aborted)，
    /// 挂起请求（拥抱/干预/强制安慰）被清除。
    /// </summary>
    internal void CancelAllTasks(bool includeIntervention)
    {
        AbortTask(_rescue);
        AbortTask(_bleedAid);
        AbortTask(_careAid);
        AbortTask(_comfort);
        AbortTask(_hug);
        AbortTask(_medShare);
        if (includeIntervention)
            AbortTask(_intervention);
    }

    /// <summary>命令：跟随玩家。</summary>
    public void CommandFollow()
    {
        CancelAllTasks(includeIntervention: false);
        Order = CompanionOrderKind.Follow;
        _holdSuspended = false;
        _rally.Clear();
        ChangeState(NpcState.Follow);
        if (GetOwnerBody() == null)
            Plugin.Log.LogWarning($"[Companion] Follow command has no ready owner for NPC {NpcBody.GetInstanceID()}; assignment will retry while ticking.");
    }

    /// <summary>命令：待命——锚定当前位置（复用 Guard 锚点机制）。</summary>
    public void CommandHold()
    {
        CancelAllTasks(includeIntervention: false);
        Order = CompanionOrderKind.Hold;
        _holdSuspended = false;
        _rally.Clear();
        SetAnchor(NpcBody.transform.position, WanderRadius);
        StopMoving();
        ChangeState(NpcState.Idle);
        Dialogue.OnEvent("hold");
    }

    /// <summary>命令：集合——立即寻路到玩家身边（打断当前任务，bark 集结同此）。</summary>
    public void CommandRally()
    {
        CancelAllTasks(includeIntervention: false);
        Order = CompanionOrderKind.Rally;
        _holdSuspended = false;
        // 先切状态再设目标：ChangeState 会清除移动意图（从待命 Idle 切换时原顺序导致集合无效）
        ChangeState(NpcState.Follow);
        _rally.Set(RallyDuration);
        var player = GetOwnerBody();
        if (player != null && player.alive)
            SetMoveTarget(player.transform.position);
        Dialogue.OnEvent("rally");
    }

    /// <summary>命令：请求急救（由急救计划器消费，§5.2）。</summary>
    public void CommandFirstAid() => FirstAidRequested = true;

    /// <summary>消费急救请求标记。</summary>
    public void ClearFirstAidRequest() => FirstAidRequested = false;

    /// <summary>集合结束（到达或超时）：命令降级为跟随。</summary>
    internal void EndRally(string reason)
    {
        if (Order != CompanionOrderKind.Rally) return;
        Order = CompanionOrderKind.Follow;
        _rally.Clear();
        DebugTools.NpcDbg.Log($"[Companion] #{NpcBody.GetInstanceID()} rally ended ({reason}) -> Follow");
    }

    /// <summary>
    /// 自动任务需要移动时调用：待命命令保持不变，仅临时挂起驻守，任务结束后由 OrderTask 走回锚点恢复。
    /// 替代旧的 "IsHolding = false"（会永久丢失待命）。
    /// </summary>
    internal void SuspendHoldForTask()
    {
        if (IsHolding && !_holdSuspended)
        {
            _holdSuspended = true;
            DebugTools.NpcDbg.Log($"[Companion] #{NpcBody.GetInstanceID()} hold suspended for task, anchor={AnchorPoint}");
        }
        ChangeState(NpcState.Follow);
    }

    /// <summary>回到锚点：恢复驻守。</summary>
    internal void ResumeHold()
    {
        if (!_holdSuspended) return;
        _holdSuspended = false;
        ChangeState(NpcState.Idle);
        DebugTools.NpcDbg.Log($"[Companion] #{NpcBody.GetInstanceID()} hold resumed at anchor={AnchorPoint}");
    }

    /// <summary>
    /// 命令层约束（§3.4 AllowLeaveAnchor）：非待命恒允许；待命时 ≥85 档（救援/出血包扎/干预/自保撤离）允许，
    /// 40–70 档仅当目标距锚点 ≤ 8 格，其余（守夜）不允许。
    /// </summary>
    internal bool CanLeaveAnchorFor(Vector2 target, int band)
    {
        if (!IsHolding) return true;
        if (band >= CompanionBands.Intervention) return true;
        if (band >= CompanionBands.Social) return Vector2.Distance(target, AnchorPoint) <= HoldLeash;
        return false;
    }

    // ─── 情感交互入口（命令菜单/补丁/调试） ───

    /// <summary>玩家主动拥抱（命令菜单调用）。返回 false = 被拒/不可用。</summary>
    public bool TryHugByPlayer() => _hug.TryByPlayer();

    /// <summary>玩家回应伙伴的主动拥抱邀请。</summary>
    public bool RespondToHugInvite(bool accept) => _hug.RespondToInvite(accept);

    /// <summary>由 SelfHarmerIntervenePatch 调用：请求伙伴立即奔赴干预玩家自残。</summary>
    internal void RequestIntervention(Body player, bool censored)
    {
        if (Emotion.IsMindwiped || _mindwipe.InProgress) return; // 麻木躯壳/演出中不再干预（§5.2）
        if (!_intervention.Request(player, censored)) return;
        // 强制打断当前一切行为（含医疗/社交，§4"拼死阻拦"）
        CancelAllTasks(includeIntervention: false);
        SuspendHoldForTask();
    }

    /// <summary>玩家在 Crisis/Despair 时通过菜单安慰伙伴（§5.1：Mood +10，冷却 60s）。</summary>
    public bool ComfortByPlayer()
    {
        if (Emotion.IsMindwiped || _mindwipe.InProgress) return false;
        if (Emotion.Crisis == CompanionCrisisStage.None) return false;
        if (!_crisisComfort.Ready) return false;

        _crisisComfort.Set(CrisisComfortCooldown);
        Emotion.ComfortedByOwner(CrisisComfortAmount);
        Dialogue.OnEvent("comforted");
        return true;
    }

    /// <summary>调试命令强制触发安慰（跳过触发条件，保留结算路径）。</summary>
    internal void DebugForceComfort()
    {
        _comfort.DebugForce();
        SuspendHoldForTask();
    }

    /// <summary>调试命令强制触发拥抱。</summary>
    internal void DebugForceHug() => _hug.DebugForce();

    /// <summary>调试命令强制触发自残干预（走正常 RequestIntervention 路径）。</summary>
    internal void DebugForceIntervention(Body player) => RequestIntervention(player, Body.censorMood);

    /// <summary>调试命令设置好感度（解锁档位测试）。</summary>
    internal void DebugSetAffection(int value) => Affection = Mathf.Max(0, value);

    /// <summary>好感度积累（§5.2：mindwipe 麻木后清零锁定，不再积累）。</summary>
    internal void GainAffection()
    {
        if (!Emotion.IsMindwiped) Affection++;
    }

    // ─── 任务装配与决策 ───

    protected override bool SupportsTasks => true;

    protected override void ConfigureTasks(NpcTaskArbiter a)
    {
        // 同档按注册顺序决胜：救援先于出血包扎（救援到达且主人在出血时 Score=0 让出）
        a.Add(_rescue);
        a.Add(_bleedAid);
        a.Add(_intervention);
        a.Add(_defend);
        a.Add(CreateSelfTreatTask(CompanionBands.SelfTreat, CompanionBands.Defend));
        a.Add(_breakdown);
        a.Add(_careAid);
        a.Add(_hug);
        a.Add(_comfort);
        a.Add(_hugOffer);
        a.Add(_medShare);
        a.Add(_nightWatch);
        a.Add(_order);
    }

    protected override bool BeforeArbiter(float dt)
    {
        // mindwipe 演出进行中（§5.2）：接管一切，原地等待 Preparation 结束进入抽搐
        // （抽搐/昏睡阶段由 NpcController.Update 经 IOutOfBodyTick 驱动）
        if (_mindwipe.InProgress || OwnerView.Body == null)
        {
            StopMoving();
            return false;
        }
        _firstAid.Refresh(advise: !_bleedAid.IsActive && !_careAid.IsActive);
        return true;
    }

    /// <summary>
    /// 旧链路（配置 Behavior.TaskArbiter=false / npcai arbiter off）：按重构前 TickDefaultState 的早退顺序
    /// 驱动同一组任务；未被执行到的运行态任务保持"冻结"（旧语义）。
    /// </summary>
    protected override void TickDefaultState(float dt)
    {
        if (_mindwipe.InProgress || OwnerView.Body == null)
        {
            StopMoving();
            return;
        }
        _firstAid.Refresh(advise: !_bleedAid.IsActive && !_careAid.IsActive);

        var t = Tasks;
        // 已开始的医疗任务先完成（或由距离、死亡、威胁检查中断）
        if (_rescue.IsActive && t.RunStandalone(_rescue, dt)) return;
        if (_bleedAid.IsActive && t.RunStandalone(_bleedAid, dt)) return;
        if (_careAid.IsActive && t.RunStandalone(_careAid, dt)) return;
        if (t.RunStandalone(_rescue, dt)) return;
        if (t.RunStandalone(_intervention, dt)) return;
        if (t.RunStandalone(_defend, dt)) return;
        if (t.RunStandalone(_breakdown, dt)) return;
        if (t.RunStandalone(_bleedAid, dt))
        {
            // 出血包扎属于生存需求，先于安慰/拥抱/递药
            AbortTask(_comfort);
            AbortTask(_hug);
            AbortTask(_medShare);
            return;
        }
        if (t.RunStandalone(_hug, dt)) return;
        if (t.RunStandalone(_comfort, dt)) return;
        if (t.RunStandalone(_hugOffer, dt)) return;
        if (t.RunStandalone(_medShare, dt)) return;
        if (t.RunStandalone(_careAid, dt)) return;
        if (t.RunStandalone(_nightWatch, dt)) return;
        t.RunStandalone(_order, dt);
    }

    protected override void ReturnToDefaultBehavior() => ChangeState(DefaultState);

    /// <summary>威胁表的额外被保护者：存活主人。</summary>
    protected override Vector2? ProtecteePosition => OwnerView.IsAlive ? OwnerView.Position : null;

    /// <summary>
    /// 自疗让位（B12）：mindwipe 演出、自身医疗/社交任务进行中、或主人正在出血/濒死且伙伴带着
    /// 能处理的物资时，不给自己包扎——先救主人。
    /// </summary>
    protected override bool CanSelfTreatNow
    {
        get
        {
            if (_mindwipe.InProgress) return false;
            if (_rescue.IsChanneling || _bleedAid.IsChanneling || _careAid.IsChanneling || InSocialTask) return false;

            if (!OwnerView.IsAlive || OwnerView.Distance > FirstAidPlanner.TriggerRange) return true;
            var owner = OwnerView.Body!;
            if (owner.isCriticallyDying && _rescue.HasSuppliesFor(owner)) return false;
            if (OwnerView.IsBleeding && Inventory.Bandage != null) return false;
            return true;
        }
    }

    protected override bool KeepCrouchWhenStationary =>
        _rescue.IsChanneling || _bleedAid.IsChanneling || _careAid.IsChanneling || _comfort.IsChanneling ||
        _hug.IsChanneling || _intervention.IsChanneling || _medShare.IsChanneling ||
        Emotion.Crisis != CompanionCrisisStage.None; // 干预抱住/崩溃蜷缩

    /// <summary>受击（§5.2）：打断急救与社交任务（绷带已消耗不返还，社交不设冷却）；自残干预不因受击放弃。</summary>
    public override void OnDamaged(in NpcDamageEvent e)
    {
        base.OnDamaged(e);
        Emotion.Notify(EmotionEventKind.SelfHit);
        CancelAllTasks(includeIntervention: false);
    }

    /// <summary>主人受击：攻击者计入威胁表的 DamageToProtectee（自卫优先迎击伤害主人的目标）。</summary>
    public override void OnProtecteeDamaged(in NpcDamageEvent e)
    {
        Threats.AddDamage(e, toProtectee: true);
        DebugTools.NpcDbg.LogThrottled($"companion-protectee-{NpcBody.GetInstanceID()}", 1f,
            $"[Companion] #{NpcBody.GetInstanceID()} owner damaged by {(e.AttackerBody != null ? e.AttackerBody.name : e.AttackerAnimal != null ? e.AttackerAnimal.name : "unknown")} ({e.Source}, {e.Amount:F0})");
    }

    /// <summary>
    /// 击杀情绪反馈（§6.4，P4-1）：首次击杀 Mood-10/Trauma+15 + firstkill 台词（每存档一次）；
    /// 后续击杀 50% 概率 5-10s 后 safe bark（玩家 totalHappiness&lt;-30 时额外 happiness+2， bark 时结算）。
    /// </summary>
    protected override void OnTargetKilled(Body? npcTarget, BuildingEntity? animalTarget)
    {
        if (Emotion.IsMindwiped || MindwipeInProgress) return; // 麻木躯壳无情绪波动（§5.2）
        if (!Emotion.FirstKillDone)
        {
            Emotion.Notify(EmotionEventKind.FirstKill);
            Dialogue.OnEvent("firstkill"); // once-only："我……我杀了它。我的手在抖。"
            return;
        }
        if (Random.value < 0.5f)
            _safeBarkTimer = Random.Range(5f, 10f);
    }

    /// <summary>追击太远放弃，回到跟随（旧链路）。</summary>
    protected override void TickChaseShared(float dt)
    {
        var player = GetOwnerBody();
        if (player != null && Vector2.Distance(NpcBody.transform.position, player.transform.position) > ChaseGiveUpDist)
        {
            ChangeState(NpcState.Follow);
            return;
        }
        base.TickChaseShared(dt);
    }

    protected override void UpdateStateTransitions(float dt)
    {
        if (_mindwipe.InProgress) return; // mindwipe 演出期间不做状态迁移/警觉 bark

        // 友好 NPC 不追击玩家：看见玩家时退出 Chase/Attack
        if (Senses.CanSeePlayer && Definition.Faction == NpcFaction.Friendly)
        {
            if (State == NpcState.Chase || State == NpcState.Attack)
                ChangeState(DefaultState);
            return;
        }

        base.UpdateStateTransitions(dt);
    }

    protected override float GetSpeedMultiplier()
    {
        // §4 自残干预：紧急奔赴冲刺（复用追赶第一级倍率 ×1.6，被救援抢占期间同样保持）
        if (_intervention.Pending)
            return InterveneSprintMult;
        // §5.6 第一级冲刺：跟随状态距主人 ≥20 格 ×1.6（玩家看得见时的主要追赶手段）
        if (State == NpcState.Follow && !IsHolding)
            return _catchUp.GetSpeedMultiplier(OwnerView.Distance);
        return State == NpcState.Chase ? 1.3f : 1f;
    }

    /// <summary>调试描述（npcai status）。</summary>
    internal string DescribeCompanion() =>
        $"order={Order}{(_holdSuspended ? "(suspended)" : "")} {OwnerView.Describe()} " +
        $"crisis={Emotion.Crisis} guard={(GuardActive ? _guard.Remaining.ToString("F0") + "s" : "-")} " +
        $"firstAidPlan={(_firstAid.Plan.IsValid ? $"{_firstAid.Plan.Task}{(_firstAid.Plan.Urgent ? "!" : "")}" : "-")}";
}
