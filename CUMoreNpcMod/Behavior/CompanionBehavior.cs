using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 伙伴行为（Companion，由 FollowerBehavior 更名改造，NPC_REDESIGN §5）。
/// 生存辅助优先：跟随玩家、命令系统（跟随/待命/集合/急救/给予物品）、
/// 战场急救、自卫近战（弱化）、分级追赶/离屏传送（NpcCatchUp）。
///
/// 情感系统（伙伴NPC情感与功能重设计.md）：双量情绪模型 Mood/Trauma 驱动行为变化，
/// 含主动安慰、拥抱、自残干预、崩溃进程（P2）、mindwipe（P3）。
/// </summary>
public sealed class CompanionBehavior : NpcBehaviorBase, IOutOfBodyTick
{
    private const float FollowDist = 15f;

    private const float StopDist = 7f;
    private const float ChaseGiveUpDist = 30f;

    /// <summary>分级追赶/离屏传送模块（§5.6）</summary>
    private readonly NpcCatchUp _catchUp;

    /// <summary>待命模式：锚定当前位置不跟随（§5.1 待命命令）</summary>
    public bool IsHolding { get; private set; }

    /// <summary>急救请求标记（命令菜单/bark 设置，由急救逻辑消费）</summary>
    public bool FirstAidRequested { get; private set; }

    // ─── 战场急救状态（按原生绷带机制） ───
    private const float FirstAidTriggerRange = 15f;
    private const float FirstAidApplyRange = 2.5f;
    private const float FirstAidChannelTime = 2.5f;
    private const float FirstAidRetryCooldown = 4f;
    private const float FirstAidInterruptedCooldown = 8f;
    private const float FirstAidMinBleed = 0.02f;
    private const float FirstAidMinSkinDamage = 2f;
    private const float BandageDosePerWrap = 1f / 12f;

    /// <summary>医疗任务类型（P4-7 §6.2：绷带之外扩展夹板/消毒）。</summary>
    private enum MedTask { Bandage, Splint, Disinfect }

    private const float DisinfectDoseMl = 10f;       // 原生 disinfectant useLimbAction 单剂 10ml
    private float _firstAidChannel = -1f;   // <0 = 未在施放
    private float _firstAidAppliedDose;
    private float _firstAidCooldown;
    private float _noBandageCooldown;
    private Body? _firstAidTarget;
    private Limb? _firstAidLimb;
    private Item? _firstAidBandage;
    private MedTask _firstAidTask = MedTask.Bandage;
    private WaterContainerItem? _firstAidFluid;      // Disinfect 任务的消毒剂容器

    private const float RescueBloodVolumeThreshold = 35f;
    private const float RescueInfusionMl = 80f;
    private const float RescueChannelTime = 3f;
    private const float RescueRetryCooldown = 6f;
    private float _rescueChannel = -1f;
    private float _rescueCooldown;
    private WaterContainerItem? _rescueFluid;
    private Limb? _rescueLimb;

    // ─── 情感系统（情感重设计 §2/§3） ───
    /// <summary>情绪模型：Mood/Trauma 两轴，由本类每帧驱动、事件注入。</summary>
    public CompanionEmotion Emotion { get; } = new();

    // ── 主动安慰（§3.1，伙伴→玩家，被动触发） ──
    private const float ComfortTriggerMood = -30f;     // 玩家 totalHappiness 门槛
    private const float ComfortTriggerRange = 8f;      // 触发距离
    private const float ComfortAffectionGate = 10f;    // 好感度门槛
    private const float ComfortRange = 1.5f;
    private const float ComfortChannelTime = 2f;
    private const float ComfortCooldown = 90f;
    private const float ComfortHappiness = 6f;         // 对标 plushie(+5) 略高
    private float _comfortChannel = -1f;               // <0 = 未在施放
    private float _comfortCooldown;

    // ── 拥抱（§3.2A 玩家主动 / §3.2B 伙伴主动） ──
    private const float HugAffectionGate = 10f;
    // 两个 Body 的胶囊碰撞体宽度均约 1.6；低于该值时 NPC 会被物理碰撞挡住，永远无法开始动画。
    private const float HugRange = 1.85f;
    private const float HugChannelTime = 1.5f;
    private const float HugCooldown = 120f;
    private const float HugHappiness = 8f;             // 对标原生商人拥抱(+2.5)，伙伴更亲密
    private const float HugOfferHappiness = 12f;       // §3.2B 伙伴主动（更强的干预）
    private const float HugOfferTriggerMood = -50f;    // 明显低落即邀请，不再要求先进入安慰冷却
    private const float HugDirtyRejectChance = 0.3f;   // 玩家 dirtyness>50 时被嫌弃概率
    private const float HugInviteRange = 12f;
    private const float HugInviteTimeout = 12f;
    private const float HugApproachTimeout = 15f;
    private const float HugPullStrength = 4f;
    private float _hugChannel = -1f;
    private float _hugCooldown;
    private float _hugApproachTimer;
    private bool _hugByCompanion;                      // 本次拥抱由伙伴发起（B 路径）
    private bool _hugPoseActive;
    private bool _hugInvitePending;
    private float _hugInviteTimer;
    private float _hugInviteRetryCooldown;

    // ── 自残干预（§4，由 CompanionEmotionPatches.SelfHarmerIntervenePatch 设置目标） ──
    private const float InterveneRange = 1.5f;
    private const float InterveneHugTime = 3f;
    private const float InterveneHappiness = 15f;
    private const float InterveneTimeout = 30f;        // 奔赴超时放弃（防永久卡死）
    private const float InterveneSprintMult = 1.6f;    // 紧急奔赴冲刺（复用追赶第一级倍率）
    private const float GuardDuration = 300f;          // 自杀档干预后的守护时长
    private const float GuardFollowDist = 3f;          // 守护状态跟随距离
    private Body? _interveneTarget;                    // 非 null = 干预任务激活
    private float _interveneChannel = -1f;
    private float _interveneTimer;
    private bool _interveneBarked;
    private bool _interveneSuicideGrade;               // 触发时 totalHappiness<=-90（自杀档）
    private bool _interveneCensored;                   // Body.censorMood 开启 → 温和化
    private float _guardTimer;                         // >0 = 守护状态

    // ── 守夜（§6.1，Affection ≥ 25） ──
    private const float WatchAffectionGate = 25f;
    private const float WatchAnchorDist = 3f;          // 锚定玩家 3 格内
    private const float WatchScanInterval = 0.5f;      // 威胁扫描节流（仅玩家睡眠期间）
    private const float WatchSenseMultiplier = 1.5f;   // 守夜感知范围倍率
    private const float WatchWakeHappiness = 5f;       // 被守护的睡眠醒来奖励
    private bool _watching;
    private bool _watchThreatWake;                     // 本次醒来由威胁惊醒（无安眠奖励）
    private float _watchScanTimer;

    // ── 陪伴光环（§3.3）：负心情回归减速 20%（lonely 台词抑制已确认不可实现——
    //    原生孤独台词混入 Talker 的 sad/gloomy 公共台词池，无独立分支可 patch） ──
    private const float AuraRange = 8f;
    private const float AuraSlowFraction = 0.2f;
    private float _auraSyncTimer;

    // ── 目睹玩家受击/濒死（开发方案 §7 备选：原生伤害无统一入口——伤害由数十处调用点
    //    直接写字段（Limb.ImpactDamage 仅覆盖摔落/撞击），改为 0.5s 健康签名差分轮询） ──
    private const float OwnerHealthPollInterval = 0.5f;
    private const float OwnerHitSignatureDrop = 3f;    // 签名降幅阈值（过滤自然恢复抖动）
    private float _ownerHealthPollTimer;
    private float _ownerDamageSignature = float.NaN;
    private bool _ownerWasCriticallyDying;

    // ── 崩溃进程表现（§5.1，Crisis/Despair 接管默认行为） ──
    private const float CrisisComfortAmount = 10f;     // 玩家安慰 Mood 回升
    private const float CrisisComfortCooldown = 60f;
    private const float DespairToMindwipeTime = 30f;   // §5.2：Despair 30s 后自行服用 mindwipe
    private CompanionCrisisStage _lastCrisisStage;
    private float _breakdownBarkTimer;
    private float _crisisComfortCooldown;

    // ── P4 外围增益（伙伴NPC情感系统补全开发方案） ──
    // P4-1 战斗情绪反馈（§6.4）：击杀后 5-10s 延迟概率性 safe bark
    private float _safeBarkTimer = -1f;              // <0 = 无待播 bark

    // P4-2 台词补全（§7）：lonely_together / hearttalk 节流随机 bark
    private float _lonelyTogetherTimer = 30f;        // 开局 30s 后才可能触发
    private float _hearttalkTimer = 120f;
    private int _hearttalkIndex;                     // 0..3 → hearttalk_1..4 逐条解锁

    // P4-3 濒死遗言（§2.3，Affection 50+，一生一次，快照持久化）
    private bool _farewellDone;
    private bool _selfWasCriticallyDying;

    // P4-4 共同生存缓慢降 Trauma（§5.3）：8 格内共处每满 1 小时 Soothe(3)
    private const float CoSurviveInterval = 3600f;
    private const float CoSurviveTraumaRelief = 3f;
    private float _coSurviveTimer;

    // P4-5 舒缓水晶碎片强化光环（§5.3）：携带时光环回归减速 20%→30%，1s 节流刷新
    private const float AuraSlowFractionWithCrystal = 0.3f;
    private float _crystalScanTimer;
    private bool _hasSoothingCrystal;

    // P4-6 抗抑郁药分享（§6.2）：原生语义 = WaterContainerItem.Drink(player, 20, "pills")
    // → TakeDose(100) + happiness+1（Liquids "antidepressants" onDrink，反编译核实）
    private const float MedShareTriggerMood = -40f;  // 玩家 totalHappiness 门槛
    private const float MedShareDoseMl = 20f;        // 原生单剂 20ml（140ml 瓶）
    private const float MedShareRange = 1.5f;
    private const float MedShareChannelTime = 2f;
    private const float MedShareCooldown = 600f;     // 防过量（原生过量阈值 currentAmount≥250≈2.5剂）
    private float _medShareChannel = -1f;
    private float _medShareCooldown;
    private WaterContainerItem? _medShareFluid;

    /// <summary>社交任务进行中（供菜单/外部查询）。</summary>
    public bool InSocialTask => _comfortChannel >= 0f || _hugChannel >= 0f || _hugInvitePending ||
                                _interveneTarget != null || _medShareChannel >= 0f;

    /// <summary>拥抱冷却剩余（菜单置灰判定）。</summary>
    public float HugCooldownRemaining => Mathf.Max(0f, _hugCooldown);

    /// <summary>伙伴是否正在等待玩家回应主动拥抱邀请。</summary>
    public bool HugInvitePending => _hugInvitePending;

    /// <summary>濒死遗言已说（P4-3，快照持久化）。</summary>
    public bool FarewellDone => _farewellDone;

    /// <summary>Crisis 安慰冷却剩余（菜单置灰判定）。</summary>
    public float CrisisComfortCooldownRemaining => Mathf.Max(0f, _crisisComfortCooldown);

    /// <summary>玩家死亡事件边沿检测（OwnerDied 只触发一次）。</summary>
    private bool _ownerWasAlive;


    // ─── mindwipe 流程（§5.2，P3） ───
    private readonly CompanionMindwipe _mindwipe;

    /// <summary>mindwipe 演出进行中（菜单/干预等据此禁用情感交互）。</summary>
    public bool MindwipeInProgress => _mindwipe.InProgress;

    public CompanionBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        InvestigateLastPos = true;
        _catchUp = new NpcCatchUp(npcBody, this, Dialogue);
        _mindwipe = new CompanionMindwipe(npcBody, Emotion, Dialogue);
        ChangeState(NpcState.Follow);
    }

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
        // 中断当前一切主动行为，进入 Preparation（遗言 → 抽搐 → 昏睡）
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
        CancelComfort();
        CancelHug();
        CancelMedShare();
        CancelIntervention();
        return _mindwipe.Begin(Affection);
    }

    // ─── 命令系统（§5.1） ───

    /// <summary>命令：跟随玩家。</summary>
    public void CommandFollow()
    {
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
        CancelComfort();
        CancelHug();
        CancelMedShare();
        IsHolding = false;
        ChangeState(NpcState.Follow);
        if (GetOwnerBody() == null)
            Plugin.Log.LogWarning($"[Companion] Follow command has no ready owner for NPC {NpcBody.GetInstanceID()}; assignment will retry while ticking.");
    }

    /// <summary>命令：待命——锚定当前位置（复用 Guard 锚点机制）。</summary>
    public void CommandHold()
    {
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
        CancelComfort();
        CancelHug();
        CancelMedShare();
        IsHolding = true;
        SetAnchor(NpcBody.transform.position, WanderRadius);
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
        ChangeState(NpcState.Idle);
        Dialogue.OnEvent("hold");
    }

    /// <summary>命令：集合——立即寻路到玩家身边（打断当前任务，bark 集结同此）。</summary>
    public void CommandRally()
    {
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
        CancelComfort();
        CancelHug();
        CancelMedShare();
        IsHolding = false;
        var player = GetOwnerBody();
        if (player != null && player.alive)
            SetMoveTarget(player.transform.position);
        ChangeState(NpcState.Follow);
        Dialogue.OnEvent("rally");
    }

    /// <summary>命令：请求急救（由急救状态机消费，§5.2）。</summary>
    public void CommandFirstAid()
    {
        FirstAidRequested = true;
    }

    /// <summary>消费急救请求标记。</summary>
    public void ClearFirstAidRequest()
    {
        FirstAidRequested = false;
    }

    /// <summary>好感度（长期羁绊，只增不减；门槛解锁情感行为档位，§2.3）</summary>
    public int Affection { get; private set; }

    /// <summary>调试命令设置好感度（解锁档位测试）。</summary>
    internal void DebugSetAffection(int value) => Affection = Mathf.Max(0, value);

    /// <summary>好感度积累（§5.2：mindwipe 麻木后清零锁定，不再积累）。</summary>
    private void GainAffection()
    {
        if (!Emotion.IsMindwiped) Affection++;
    }

    internal void RestoreStableState(bool isHolding, int affection, in EmotionSnapshot emotion,
        bool farewellDone = false)
    {
        Affection = Mathf.Max(0, affection);
        Emotion.Restore(emotion);
        _farewellDone = farewellDone; // P4-3：遗言一生一次，跨层延续
        _ownerWasAlive = false; // 跨层恢复后重新建立死亡边沿
        _comfortChannel = -1f;
        _hugChannel = -1f;
        _hugInvitePending = false;
        _hugPoseActive = false;
        // P2 过渡态不跨层延续：干预/守护/守夜/健康签名全部重建
        _interveneTarget = null;
        _interveneChannel = -1f;
        _guardTimer = 0f;
        _watching = false;
        _watchThreatWake = false;
        _ownerDamageSignature = float.NaN;
        _ownerWasCriticallyDying = false;
        _lastCrisisStage = CompanionCrisisStage.None;
        // P4 过渡态不跨层延续：给药/延迟 bark/计时器全部重建（P4-4 共处计数器有意不持久化）
        _medShareChannel = -1f;
        _medShareFluid = null;
        _safeBarkTimer = -1f;
        _selfWasCriticallyDying = false;
        _coSurviveTimer = 0f;
        _lonelyTogetherTimer = 30f;
        _hearttalkTimer = 120f;
        // P3：mindwipe 演出不跨层延续；若快照已麻木则恢复麻木台词池
        _mindwipe.Reset();
        Dialogue.IdleEventOverride = Emotion.IsMindwiped ? "mindwiped_idle" : null;
        if (isHolding) CommandHold();
        else CommandFollow();
        FirstAidRequested = false;
    }

    // ─── 情感系统驱动 ───

    protected override void TickExtra(float dt)
    {
        if (_comfortCooldown > 0f) _comfortCooldown -= dt;
        if (_hugCooldown > 0f) _hugCooldown -= dt;
        if (_hugInviteRetryCooldown > 0f) _hugInviteRetryCooldown -= dt;
        if (_hugInvitePending && (_hugInviteTimer -= dt) <= 0f)
        {
            _hugInvitePending = false;
            _hugInviteRetryCooldown = 30f;
            global::CUMoreNpcMod.Controller.NpcCommandMenu.CloseHugInvite(this);
        }
        if (_crisisComfortCooldown > 0f) _crisisComfortCooldown -= dt;
        if (_guardTimer > 0f) _guardTimer -= dt;
        if (_medShareCooldown > 0f) _medShareCooldown -= dt;

        var owner = GetOwnerBody();
        var ownerAlive = owner != null && owner.alive;
        var distToOwner = owner != null
            ? Vector2.Distance(NpcBody.transform.position, owner.transform.position)
            : float.MaxValue;

        // 玩家死亡边沿：owner 断联/死亡 → 情绪重击（§2.1，跨层携带者快照恢复豁免）
        // P4-2：grieve 台词（麻木躯壳无悲恸，§5.2）
        if (_ownerWasAlive && !ownerAlive)
        {
            Emotion.Notify(EmotionEventKind.OwnerDied);
            if (!Emotion.IsMindwiped && !MindwipeInProgress)
                Dialogue.OnEvent("grieve");
        }
        _ownerWasAlive = ownerAlive;

        TickOwnerWitness(dt, owner, ownerAlive);
        TickCompanionAura(dt, owner, ownerAlive, distToOwner);
        TickPeripheralEmotion(dt, owner, ownerAlive, distToOwner);

        var ctx = new EmotionContext
        {
            OwnerValid = owner != null,
            OwnerAlive = ownerAlive,
            DistToOwner = distToOwner,
            Dt = dt,
        };
        Emotion.Tick(ctx);

        // §5.2 自动分支：Despair 持续 30s 无人理会 → 伙伴自行服用 mindwipe 自我了断
        if (Emotion.Crisis == CompanionCrisisStage.Despair && Emotion.DespairElapsed >= DespairToMindwipeTime)
            BeginVoluntaryMindwipe();
    }

    /// <summary>
    /// P4 外围情感驱动（补全方案 P4-1~P4-5）：击杀安抚 bark、深夜互伴、心里话、
    /// 濒死遗言、共同生存降创伤、舒缓水晶扫描。全部为节流 O(1) 逻辑。
    /// </summary>
    private void TickPeripheralEmotion(float dt, Body? owner, bool ownerAlive, float distToOwner)
    {
        // ── P4-1：击杀后 5-10s 延迟 safe bark；玩家低心情时额外 happiness+2（"有人在保护你"） ──
        if (_safeBarkTimer >= 0f)
        {
            _safeBarkTimer -= dt;
            if (_safeBarkTimer < 0f)
            {
                if (!Emotion.IsMindwiped && !MindwipeInProgress)
                    Dialogue.OnEvent("safe");
                if (ownerAlive && owner != null && owner.totalHappiness < -30f)
                    ApplyPlayerHappiness(owner, 2f);
            }
        }

        // ── P4-3：自身濒死边沿 → 遗言（Affection ≥ 50，一生一次，快照持久化） ──
        var selfCritical = NpcBody.isCriticallyDying;
        if (selfCritical && !_selfWasCriticallyDying && !_farewellDone &&
            Affection >= 50 && !Emotion.IsMindwiped && !MindwipeInProgress)
        {
            _farewellDone = true;
            Dialogue.OnEvent("farewell"); // once-only："别管我了……往前走。别回头。"
        }
        _selfWasCriticallyDying = selfCritical;

        // ── P4-5：舒缓水晶碎片携带扫描（1s 节流，物品变动低频） ──
        _crystalScanTimer += dt;
        if (_crystalScanTimer >= 1f)
        {
            _crystalScanTimer = 0f;
            // Body.FindByIdThorough(string, out Item)（反编译核实签名）
            _hasSoothingCrystal = NpcBody.FindByIdThorough("soothingcrystalshard", out _);
        }

        if (!ownerAlive || owner == null) return;

        // ── P4-4：共同生存缓慢降 Trauma（§5.3，复用光环 8 格判定；不进快照，跨层重置可接受） ──
        if (distToOwner <= AuraRange)
        {
            _coSurviveTimer += dt;
            if (_coSurviveTimer >= CoSurviveInterval)
            {
                _coSurviveTimer = 0f;
                Emotion.Soothe(CoSurviveTraumaRelief);
            }
        }

        if (Emotion.IsMindwiped || MindwipeInProgress) return; // 麻木躯壳不说话（§5.2）

        // ── P4-2：lonely_together（玩家低心情且伙伴在身边，60-120s 随机，可重复） ──
        if (owner.happiness < -15f && distToOwner <= AuraRange &&
            Emotion.Crisis == CompanionCrisisStage.None)
        {
            _lonelyTogetherTimer -= dt;
            if (_lonelyTogetherTimer <= 0f)
            {
                _lonelyTogetherTimer = UnityEngine.Random.Range(60f, 120f);
                Dialogue.OnEvent("lonely_together");
            }
        }

        // ── P4-2：hearttalk_1..4（Affection ≥ 25、Mood ≥ -20、跟随/待命空闲无威胁，
        //    120-300s 随机，once-only 语义天然逐条解锁） ──
        if (_hearttalkIndex < 4 && Affection >= 25 && Emotion.Mood >= -20f &&
            Senses.CurrentTarget == null && !InSocialTask &&
            Emotion.Crisis == CompanionCrisisStage.None)
        {
            _hearttalkTimer -= dt;
            if (_hearttalkTimer <= 0f)
            {
                _hearttalkTimer = UnityEngine.Random.Range(120f, 300f);
                Dialogue.OnEvent($"hearttalk_{_hearttalkIndex + 1}");
                _hearttalkIndex++;
            }
        }
    }

    /// <summary>
    /// 目睹玩家受击/濒死（§2.1）：0.5s 健康签名差分轮询。
    /// 原生伤害无统一入口（数十处调用点直接写 limb 字段），差分轮询是唯一全覆盖手段；
    /// 签名=Σ(skin+muscle) - Σ(bleed×0.5) - Σ(pain×0.1)，自然恢复只会抬升签名，不会误报。
    /// </summary>
    private void TickOwnerWitness(float dt, Body? owner, bool ownerAlive)
    {
        _ownerHealthPollTimer += dt;
        if (_ownerHealthPollTimer < OwnerHealthPollInterval) return;
        _ownerHealthPollTimer = 0f;

        if (!ownerAlive || owner == null)
        {
            _ownerDamageSignature = float.NaN;
            _ownerWasCriticallyDying = false;
            return;
        }

        var signature = 0f;
        foreach (var limb in owner.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            signature += limb.skinHealth + limb.muscleHealth - limb.bleedAmount * 0.5f - limb.pain * 0.1f;
        }
        if (!float.IsNaN(_ownerDamageSignature) && _ownerDamageSignature - signature > OwnerHitSignatureDrop)
            Emotion.Notify(EmotionEventKind.OwnerHit);
        _ownerDamageSignature = signature;

        var critical = owner.isCriticallyDying;
        if (critical && !_ownerWasCriticallyDying)
            Emotion.Notify(EmotionEventKind.OwnerCritical);
        _ownerWasCriticallyDying = critical;
    }

    /// <summary>
    /// 陪伴光环（§3.3）：伙伴 8 格内时，玩家负心情向 0 回归减速 20%——"有人在，痛苦没那么难熬"。
    /// 补偿量对齐原生回归公式（Body:3142：dt×0.01×moodnormalizationrate，负值区间），只减速不改方向。
    /// P4-5（§5.3）：伙伴携带舒缓水晶碎片（soothingcrystalshard）时减速强化为 30%。
    /// </summary>
    private void TickCompanionAura(float dt, Body? owner, bool ownerAlive, float distToOwner)
    {
        if (Emotion.IsMindwiped) return; // §5.2：麻木躯壳不再提供陪伴光环
        if (!ownerAlive || owner == null || distToOwner > AuraRange || owner.happiness >= 0f) return;
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;

        var slowFraction = _hasSoothingCrystal ? AuraSlowFractionWithCrystal : AuraSlowFraction;
        owner.happiness = Mathf.Min(0f, owner.happiness +
            dt * 0.01f * slowFraction * WorldGeneration.GetRunSettingFloat("moodnormalizationrate"));
        _auraSyncTimer += dt;
        if (_auraSyncTimer >= 1f)
        {
            _auraSyncTimer = 0f;
            NpcKrokMpCompat.QueueBodyHealthSync(owner, false);
        }
    }

    private Body? GetOwnerBody() =>
        global::CUMoreNpcMod.Ecology.CompanionOwnerResolver.Resolve(NpcBody);

    /// <summary>
    /// 玩家喂食手中食物（P3 §5.1）：食物/药品类可用，伙伴吃掉恢复肢体健康并积累好感。
    /// </summary>
    public bool FeedWithHeldItem()
    {
        var player = GetOwnerBody();
        if (player == null || !player.alive) return false;
        if (!player.HoldingItem(player.handSlot)) return false;

        var item = player.GetItem(player.handSlot);
        var category = item != null && item.Stats != null ? item.Stats.category : null;
        if (category != "food" && category != "drug") return false;

        GainAffection();
        Emotion.Notify(EmotionEventKind.Fed);
        foreach (var limb in NpcBody.limbs)
        {
            if (limb == null) continue;
            limb.skinHealth = Mathf.Min(100f, limb.skinHealth + 15f);
            limb.muscleHealth = Mathf.Min(100f, limb.muscleHealth + 15f);
        }
        UnityEngine.Object.Destroy(item!.gameObject); // 吃掉
        Dialogue.OnEvent("thanks");
        return true;
    }

    /// <summary>
    /// 玩家给予手中物品（§5.1）：武器/绷带/食物均可，进伙伴工具槽（1/2）。
    /// PickUpItem 内部 SetParent 自动将物品从玩家手中摘下（Body.cs:1699）。
    /// </summary>
    public bool GiveHeldItem()
    {
        var player = GetOwnerBody();
        if (player == null || !player.alive) return false;
        if (!player.HoldingItem(player.handSlot)) return false;

        var item = player.GetItem(player.handSlot);
        if (item == null) return false;

        // 游戏原生 Body.UseItemInHand 从 handSlot 读取物品；枪和 tool 类近战武器必须进主手。
        var isWeapon = item.GetComponent<GunScript>() != null
            || (item.Stats != null && item.Stats.category == "tool" && item.Stats.usableWithLMB);
        var slot = isWeapon
            ? 0
            : (!NpcBody.HoldingItem(1) ? 1 : (!NpcBody.HoldingItem(2) ? 2 : -1));
        if (slot < 0)
        {
            // 负重提示（§6.3）：工具槽满时 bark
            Dialogue.OnEvent("cantcarry");
            return false;
        }

        Item? oldItem = null;
        if (isWeapon && NpcBody.HoldingItem(0))
        {
            // 事务式替换：新枪接收失败时恢复伙伴原主手，成功后才销毁旧物品。
            oldItem = NpcBody.GetItem(0);
            NpcBody.DropItem(0);
        }

        NpcBody.PickUpItem(item, slot, force: true);
        if (NpcBody.GetItem(slot) != item)
        {
            if (oldItem != null)
                NpcBody.PickUpItem(oldItem, 0, force: true);
            return false;
        }

        if (isWeapon)
        {
            NpcBody.handSlot = 0;
            if (oldItem != null)
                UnityEngine.Object.Destroy(oldItem.gameObject);
        }
        Emotion.Notify(EmotionEventKind.GivenItem);

        // 智能接取（§6.3）：给予绷带/药物时 bark 确认当前库存（信息透明化）
        var category = item.Stats != null ? item.Stats.category : null;
        if (item.id == "bandage")
        {
            Dialogue.SayFormatted("stock_bandage", CountItem("bandage"));
        }
        else if (category == "drug")
        {
            Dialogue.SayFormatted("stock_drug", CountItem(item.id));
        }
        else
        {
            Dialogue.OnEvent("thanks");
        }
        return true;
    }

    /// <summary>统计全 inventory 中某物品 id 的数量。</summary>
    private int CountItem(string itemId)
    {
        var count = 0;
        foreach (var it in NpcBody.GetAllItemsThorough())
            if (it != null && it.id == itemId)
                count++;
        return count;
    }

    // ─── 社交任务：主动安慰（§3.1）与拥抱（§3.2A），与急救同构：接近→引导→结算→冷却 ───

    /// <summary>玩家主动拥抱（命令菜单调用）。返回 false = 被拒/不可用。</summary>
    public bool TryHugByPlayer()
    {
        if (Emotion.IsMindwiped || _mindwipe.InProgress) return false;
        if (Affection < HugAffectionGate || _hugCooldown > 0f || _hugChannel >= 0f || _hugInvitePending) return false;

        var player = GetOwnerBody();
        if (player == null || !player.alive) return false;

        // 致敬原生商人 dirtyness 判定：太脏小概率被嫌弃（无惩罚无 buff，不进冷却）
        if (player.dirtyness > 50f && UnityEngine.Random.value < HugDirtyRejectChance)
        {
            Dialogue.OnEvent("hugdirty");
            return false;
        }

        _hugByCompanion = false;
        return StartHug();
    }

    /// <summary>玩家明显低落、无威胁且存在完整路径时，由伙伴发起邀抱。</summary>
    private bool TickHugOffer(Body player)
    {
        if (_hugChannel >= 0f || _hugInvitePending || _hugInviteRetryCooldown > 0f) return false;
        if (global::CUMoreNpcMod.Controller.NpcCommandMenu.IsOpen) return false;
        if (Emotion.IsMindwiped || _mindwipe.InProgress || _hugCooldown > 0f || !player.alive) return false;
        if (player.totalHappiness > HugOfferTriggerMood || Senses.CurrentTarget != null) return false;

        var npcPos = (Vector2)NpcBody.transform.position;
        var playerPos = (Vector2)player.transform.position;
        if (Vector2.Distance(npcPos, playerPos) > HugInviteRange) return false;
        if (!NpcPathfinder.CanReachDirectly(npcPos, playerPos, NpcBody) &&
            !NpcPathfinder.HasCompletePath(npcPos, playerPos, NpcBody, out _)) return false;

        _hugInvitePending = true;
        _hugInviteTimer = HugInviteTimeout;
        global::CUMoreNpcMod.Controller.NpcCommandMenu.OpenHugInvite(this);
        return false;
    }

    /// <summary>玩家回应伙伴的主动拥抱邀请。</summary>
    public bool RespondToHugInvite(bool accept)
    {
        if (!_hugInvitePending) return false;
        _hugInvitePending = false;
        _hugInviteTimer = 0f;
        if (!accept)
        {
            _hugInviteRetryCooldown = 30f;
            return true;
        }

        var player = GetOwnerBody();
        if (player == null || !player.alive || Senses.CurrentTarget != null)
        {
            Plugin.Log.LogWarning("[CompanionHug] Invite accepted but hug could not start: player unavailable or threat active.");
            return false;
        }
        _hugByCompanion = true;
        Plugin.Log.LogInfo($"[CompanionHug] Invite accepted; starting approach. dist={Vector2.Distance(NpcBody.transform.position, player.transform.position):F2}");
        return StartHug();
    }

    private bool StartHug()
    {
        IsHolding = false;
        ChangeState(NpcState.Follow);
        _hugApproachTimer = HugApproachTimeout;
        _hugChannel = 0f;
        return true;
    }

    private void CancelHug()
    {
        if (_hugChannel < 0f && !_hugPoseActive) return;
        EndHugPose();
        _hugChannel = -1f;
        _hugByCompanion = false;
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
    }

    private bool TickHug(float dt, Body player)
    {
        if (_hugChannel < 0f) return false;
        var npcPos = (Vector2)NpcBody.transform.position;
        var playerPos = (Vector2)player.transform.position;
        var dist = Vector2.Distance(npcPos, playerPos);

        if (!player.alive || !NpcBody.alive || Senses.CurrentTarget != null)
        {
            CancelHug();
            return true;
        }

        if (!_hugPoseActive && dist > HugRange)
        {
            _hugApproachTimer -= dt;
            if (_hugApproachTimer <= 0f)
            {
                Plugin.Log.LogWarning($"[CompanionHug] Approach timed out. dist={dist:F2}, npc={npcPos}, player={playerPos}");
                CancelHug();
                return true;
            }
            SetMoveTarget(playerPos);
            FaceTarget(playerPos);
            return true;
        }

        if (!_hugPoseActive) BeginHugPose(player);
        if (!_hugPoseActive) return true;

        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
        player.moveDir = Vector2.zero;
        if (NpcBody.rb != null) NpcBody.rb.velocity = Vector2.zero;
        if (player.rb != null) player.rb.velocity = Vector2.zero;
        // 避免 ArmsSwing 状态或角色重叠触发原生下蹲视觉。
        NpcBody.Stand(true);
        player.Stand(true);
        NpcBody.crouching = false;
        player.crouching = false;
        NpcBody.crouchAmount = 0f;
        player.crouchAmount = 0f;
        FaceBodiesTowardsEachOther(player);

        var dx = player.transform.position.x - NpcBody.transform.position.x;
        var side = Mathf.Sign(Mathf.Abs(dx) > 0.01f ? dx : (NpcBody.isRight ? 1f : -1f));
        // 保留约一个碰撞体宽度，不能拉到 0.7 格造成胶囊体重叠和挤压蹲姿。
        var correction = (dx - 1.6f * side) * Mathf.Clamp01(dt * HugPullStrength) * 0.5f;
        NpcBody.transform.position += new Vector3(correction, 0f, 0f);
        player.transform.position -= new Vector3(correction, 0f, 0f);

        _hugChannel += dt;
        if (_hugChannel >= HugChannelTime)
        {
            var byCompanion = _hugByCompanion;
            EndHugPose();
            _hugChannel = -1f;
            _hugByCompanion = false;
            _hugCooldown = HugCooldown;
            ApplyPlayerHappiness(player, byCompanion ? HugOfferHappiness : HugHappiness);
            ClearSelfHarmBuildup(player);
            Emotion.Notify(EmotionEventKind.Hugged);
            GainAffection();
            Dialogue.OnEvent(byCompanion ? "hugcomfort" : "hug");
            Sound.Play("combine", player.transform.position);
            Plugin.Log.LogInfo($"[CompanionHug] Completed. initiator={(byCompanion ? "companion" : "player")}, happiness+={(byCompanion ? HugOfferHappiness : HugHappiness):F0}");
        }
        return true;
    }

    private void BeginHugPose(Body player)
    {
        if (Mathf.Abs(player.transform.position.y - NpcBody.transform.position.y) > 1.25f)
        {
            CancelHug();
            return;
        }
        _hugPoseActive = true;
        Plugin.Log.LogInfo($"[CompanionHug] Pose started. dist={Vector2.Distance(NpcBody.transform.position, player.transform.position):F2}");
        FaceBodiesTowardsEachOther(player);
        PlayHugArms(NpcBody);
        PlayHugArms(player);
    }

    private void EndHugPose()
    {
        _hugPoseActive = false;
        if (NpcBody.armsAnimator != null) NpcBody.armsAnimator.speed = 1f;
        var player = GetOwnerBody();
        if (player != null && player.armsAnimator != null) player.armsAnimator.speed = 1f;
    }

    private void FaceBodiesTowardsEachOther(Body player)
    {
        var dx = player.transform.position.x - NpcBody.transform.position.x;
        if (Mathf.Abs(dx) < 0.01f) dx = NpcBody.isRight ? 1f : -1f;

        // 不使用 FaceTarget：它带 ±1 格死区；拥抱时必须每帧精确锁定相反朝向。
        var npcShouldFaceRight = dx > 0f;
        if (NpcBody.isRight != npcShouldFaceRight) NpcBody.SwitchDir();
        var playerShouldFaceRight = !npcShouldFaceRight;
        if (player.isRight != playerShouldFaceRight) player.SwitchDir();
        NpcBody.targetLookPos = player.transform.position;
        player.targetLookPos = NpcBody.transform.position;
    }

    private static void PlayHugArms(Body body)
    {
        if (body.armsAnimator == null) return;
        // 复用 ArmsSwing 中段形成可见的抬臂环抱；蹲姿实际由碰撞体重叠导致，现已通过 1.6 格间距修复。
        body.armsAnimator.speed = 1f;
        body.armsAnimator.Play("ArmsSwing", 0, 0.42f);
        body.armsAnimator.Update(0f); // 立即采样该姿势，随后定格
        body.armsAnimator.speed = 0f;
    }

    /// <summary>调试命令强制触发安慰（跳过触发条件，保留结算路径）。</summary>
    internal void DebugForceComfort()
    {
        CancelComfort();
        _comfortCooldown = 0f;
        _comfortChannel = 0f;
        IsHolding = false;
        ChangeState(NpcState.Follow);
    }

    /// <summary>调试命令强制触发拥抱。</summary>
    internal void DebugForceHug()
    {
        CancelHug();
        _hugCooldown = 0f;
        StartHug();
    }

    /// <summary>调试命令强制触发自残干预（走正常 RequestIntervention 路径）。</summary>
    internal void DebugForceIntervention(Body player) => RequestIntervention(player, Body.censorMood);

    private void CancelComfort()
    {
        if (_comfortChannel < 0f) return;
        _comfortChannel = -1f;
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
    }

    private bool TickComfort(float dt, Body player)
    {
        // ── 引导中 ──
        if (_comfortChannel >= 0f)
        {
            if (!player.alive)
            {
                CancelComfort();
                return true;
            }
            var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
            if (dist > ComfortRange)
            {
                SetMoveTarget(player.transform.position);
                return true;
            }
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            FaceTarget(player.transform.position);
            _comfortChannel += dt;
            if (_comfortChannel >= ComfortChannelTime)
            {
                _comfortChannel = -1f;
                _comfortCooldown = ComfortCooldown;
                ApplyPlayerHappiness(player, ComfortHappiness);
                ClearSelfHarmBuildup(player); // §3.1：安慰清零 timeWasStill，打断自残倒计时
                Dialogue.OnEvent("comfort");
            }
            return true;
        }

        // ── 触发判定（§3.1 全部满足）──
        if (Emotion.IsMindwiped || Affection < ComfortAffectionGate || _comfortCooldown > 0f)
            return false;
        if (!player.alive || player.totalHappiness > ComfortTriggerMood) return false;
        if (Senses.CurrentTarget != null) return false; // 有活跃威胁不安慰
        var triggerDist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
        if (triggerDist > ComfortTriggerRange) return false;

        IsHolding = false;
        ChangeState(NpcState.Follow);
        _comfortChannel = 0f;
        return true;
    }

    /// <summary>修改玩家 happiness（主机权威 + 健康同步，沿用医疗结算通道）。</summary>
    private static void ApplyPlayerHappiness(Body player, float amount)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;
        try
        {
            player.happiness = Mathf.Clamp(player.happiness + amount, -100f, 100f);
            NpcKrokMpCompat.QueueBodyHealthSync(player);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplyPlayerHappiness failed: {ex.Message}");
        }
    }

    /// <summary>清零玩家 SelfHarmer 的 timeWasStill（§3.1：伙伴的存在本身就是自残机制的对抗面）。</summary>
    private static void ClearSelfHarmBuildup(Body player)
    {
        try
        {
            var harmer = player.GetComponent<SelfHarmer>();
            if (harmer != null) harmer.timeWasStill = 0f;
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogDebug($"[Companion] ClearSelfHarmBuildup failed: {ex.Message}");
        }
    }

    // ─── 抗抑郁药分享（§6.2，P4-6：玩家深度抑郁时伙伴走近递药，与安慰/拥抱同段柔性干预） ───

    /// <summary>查找伙伴携带的抗抑郁药容器（需含 ≥ 单剂 20ml 的 antidepressants 液体）。</summary>
    private WaterContainerItem? FindAntidepressants()
    {
        foreach (var item in NpcBody.GetAllItemsThorough())
        {
            if (item == null || !item.TryGetComponent<WaterContainerItem>(out var fluid) || fluid.stack == null)
                continue;
            if (fluid.AmountOf("antidepressants") >= MedShareDoseMl)
                return fluid;
        }
        return null;
    }

    private void CancelMedShare()
    {
        if (_medShareChannel < 0f) return;
        _medShareChannel = -1f;
        _medShareFluid = null;
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
    }

    private bool TickMedShare(float dt, Body player)
    {
        // ── 引导中：走向玩家 → 1.5 格内 2s 结算 ──
        if (_medShareChannel >= 0f)
        {
            if (!player.alive || _medShareFluid == null)
            {
                CancelMedShare();
                return true;
            }
            var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
            if (dist > MedShareRange)
            {
                SetMoveTarget(player.transform.position);
                return true;
            }
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            FaceTarget(player.transform.position);
            _medShareChannel += dt;
            if (_medShareChannel >= MedShareChannelTime)
            {
                var fluid = _medShareFluid;
                CancelMedShare();
                _medShareCooldown = MedShareCooldown;
                if (NpcKrokMpCompat.IsSpawnAuthority())
                {
                    try
                    {
                        // 原生一剂语义（GlobalItems "antidepressants" useAction 反编译核实）：
                        // Drink 扣 20ml → onDrink: TakeDose(ml×0.05×100=100) + happiness+=1 + "pills" 音效
                        fluid.Drink(player, MedShareDoseMl, "pills");
                        NpcKrokMpCompat.QueueBodyHealthSync(player);
                    }
                    catch (System.Exception ex)
                    {
                        Plugin.Log.LogWarning($"[Companion] MedShare failed: {ex.Message}");
                    }
                }
                Dialogue.OnEvent("comfort_request");
            }
            return true;
        }

        // ── 触发判定（§6.2：低心情 + 持药 + 冷却 + 无威胁，不自动投喂于战斗中） ──
        if (Emotion.IsMindwiped || Affection < ComfortAffectionGate || _medShareCooldown > 0f)
            return false;
        if (!player.alive || player.totalHappiness > MedShareTriggerMood) return false;
        if (Senses.CurrentTarget != null) return false;
        var fluid2 = FindAntidepressants();
        if (fluid2 == null) return false;

        IsHolding = false;
        ChangeState(NpcState.Follow);
        _medShareFluid = fluid2;
        _medShareChannel = 0f;
        return true;
    }

    // ─── 自残干预执行器（§4：紧急奔赴 → 3s 抱住 → 结算，最高情感优先级） ───

    /// <summary>由 SelfHarmerIntervenePatch 调用：请求伙伴立即奔赴干预玩家自残。</summary>
    internal void RequestIntervention(Body player, bool censored)
    {
        if (Emotion.IsMindwiped || _mindwipe.InProgress) return; // 麻木躯壳/演出中不再干预（§5.2）
        if (player == null || !player.alive) return;
        if (_interveneTarget != null) return; // 已在奔赴

        _interveneTarget = player;
        _interveneCensored = censored;
        _interveneSuicideGrade = player.totalHappiness <= -90f;
        _interveneTimer = 0f;
        _interveneChannel = -1f;
        _interveneBarked = false;

        // 强制打断当前一切行为（含医疗/社交，§4"拼死阻拦"）
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
        CancelComfort();
        CancelHug();
        CancelMedShare();
        IsHolding = false;
        ChangeState(NpcState.Follow);
    }

    private void CancelIntervention()
    {
        _interveneTarget = null;
        _interveneChannel = -1f;
        _interveneBarked = false;
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
    }

    private bool TickIntervention(float dt)
    {
        if (_interveneTarget == null) return false;
        var player = _interveneTarget;
        _interveneTimer += dt;

        if (!player.alive || _interveneTimer > InterveneTimeout)
        {
            CancelIntervention();
            return true;
        }

        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
        if (dist > InterveneRange)
        {
            // 玩家移动/尚未到达：继续奔赴（引导进度作废重贴）
            _interveneChannel = -1f;
            _interveneBarked = false;
            SetMoveTarget(player.transform.position);
            return true;
        }

        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
        FaceTarget(player.transform.position);
        if (!_interveneBarked)
        {
            _interveneBarked = true;
            // censorMood 开启时干预退化为普通安慰台词（§4 尊重审查设置）
            Dialogue.OnEvent(_interveneCensored ? "comfort" : (_interveneSuicideGrade ? "dontdie2" : "dontdie"));
        }
        _interveneChannel += dt;
        if (_interveneChannel >= InterveneHugTime)
        {
            ApplyPlayerHappiness(player, InterveneHappiness);
            ClearSelfHarmBuildup(player);
            Emotion.Notify(EmotionEventKind.OwnerSelfHarm); // 伙伴最恐惧的事：Mood-25/Trauma+30
            if (_interveneSuicideGrade)
                _guardTimer = GuardDuration; // 自杀档：事后 300s 守护（§4）
            CancelIntervention();
        }
        return true;
    }

    // ─── 崩溃进程接管（§5.1：Crisis/Despair 时蜷缩原地，只响应安慰/拥抱） ───

    private bool TickCrisis(float dt)
    {
        var crisis = Emotion.Crisis;
        if (crisis == CompanionCrisisStage.None)
        {
            _lastCrisisStage = CompanionCrisisStage.None;
            return false;
        }

        // §5.1 例外：Crisis/Despair 只响应安慰/拥抱——玩家在崩溃期间发起的拥抱通道照常进行
        if (_hugChannel >= 0f)
        {
            var hugPlayer = GetOwnerBody();
            if (hugPlayer != null && TickHug(dt, hugPlayer)) return true;
        }

        if (_lastCrisisStage == CompanionCrisisStage.None)
        {
            // 刚进入崩溃：中断一切主动行为（不急救、不跟随，§5.1）
            if (_firstAidChannel >= 0f)
                CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
            if (_rescueChannel >= 0f)
                CancelRescue(FirstAidInterruptedCooldown);
            CancelComfort();
            CancelHug();
            CancelMedShare();
            Dialogue.OnEvent("breakdown");
            _breakdownBarkTimer = UnityEngine.Random.Range(20f, 40f);
        }
        _lastCrisisStage = crisis;

        // 原地蜷缩（KeepCrouchWhenStationary 复用蹲姿演出），每 20-40s 崩溃自语
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
        _breakdownBarkTimer -= dt;
        if (_breakdownBarkTimer <= 0f)
        {
            _breakdownBarkTimer = UnityEngine.Random.Range(20f, 40f);
            Dialogue.OnEvent("breakdown");
        }
        return true;
    }

    /// <summary>玩家在 Crisis/Despair 时通过菜单安慰伙伴（§5.1：Mood +10，冷却 60s）。</summary>
    public bool ComfortByPlayer()
    {
        if (Emotion.IsMindwiped || _mindwipe.InProgress) return false;
        if (Emotion.Crisis == CompanionCrisisStage.None) return false;
        if (_crisisComfortCooldown > 0f) return false;

        _crisisComfortCooldown = CrisisComfortCooldown;
        Emotion.ComfortedByOwner(CrisisComfortAmount);
        Dialogue.OnEvent("comforted");
        return true;
    }

    // ─── 守夜（§6.1：玩家睡眠时锚定 3 格、感知 ×1.5、发现威胁即唤醒） ───

    private bool TickNightWatch(float dt, Body player)
    {
        var canWatch = !Emotion.IsMindwiped && Affection >= WatchAffectionGate &&
                       Emotion.Crisis == CompanionCrisisStage.None && !InSocialTask;
        if (!canWatch || !player.alive || !player.sleeping)
        {
            EndWatch(player);
            return false;
        }

        _watching = true;

        _watchScanTimer -= dt;
        if (_watchScanTimer <= 0f)
        {
            _watchScanTimer = WatchScanInterval;
            var threat = ScanWatchThreat();
            if (threat.HasValue)
            {
                _watchThreatWake = true;
                try { player.WakeUp(); } // 原生惊醒方法（噩梦惊醒同款，Body.WakeUp）
                catch (System.Exception ex) { Plugin.Log.LogWarning($"[Companion] Watch wake failed: {ex.Message}"); }
                Dialogue.OnEvent("danger");
                Senses.AlertThreat(threat.Value); // 进入自卫（威胁进入感知范围后由 TickSelfDefense 接管）
                EndWatch(player);
                return true;
            }
        }

        // 锚定玩家 3 格内，面向外围警戒
        var npcPos = (Vector2)NpcBody.transform.position;
        var playerPos = (Vector2)player.transform.position;
        if (Vector2.Distance(npcPos, playerPos) > WatchAnchorDist)
        {
            SetMoveTarget(playerPos);
        }
        else
        {
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            var outward = npcPos.x - playerPos.x;
            SetLookDirection(Mathf.Abs(outward) > 0.5f ? Mathf.Sign(outward) : (NpcBody.isRight ? 1f : -1f));
        }
        return true;
    }

    /// <summary>守夜结束结算：在被守护的睡眠中自然醒来 → 玩家 happiness+5、伙伴 Mood+3（§6.1）。</summary>
    private void EndWatch(Body? player)
    {
        if (!_watching) return;
        _watching = false;

        if (!_watchThreatWake && player != null && player.alive && !player.sleeping)
        {
            ApplyPlayerHappiness(player, WatchWakeHappiness); // "睡了个安稳觉"
            Emotion.ComfortedByOwner(3f);
            Dialogue.OnEvent("morning");
        }
        _watchThreatWake = false;
    }

    /// <summary>
    /// 守夜威胁扫描（感知范围 ×1.5，仅玩家睡眠期间 0.5s 节流，性能可忽略）。
    /// 过滤规则与 NpcSenses.ScanEntities 一致：动物 BuildingEntity.animal 且 health≥0.5 + LOS，
    /// 以及可视敌对 NPC。
    /// </summary>
    private Vector2? ScanWatchThreat()
    {
        var npcPos = (Vector2)NpcBody.transform.position;
        var radius = Definition.DetectionRange * WatchSenseMultiplier;

        var hits = Physics2D.OverlapCircleAll(npcPos, radius, NpcSenses.AnimalThreatMask);
        foreach (var hit in hits)
        {
            if (!hit.TryGetComponent<BuildingEntity>(out var b)) continue;
            if (!b.animal || b.health < 0.5f) continue; // 死亡阈值与原生一致
            if (NpcPathfinder.HasLineOfSight(npcPos, (Vector2)b.transform.position))
                return b.transform.position;
        }

        foreach (var ctrl in Controller.NpcController.Instances)
        {
            if (!ctrl.IsAlive || ctrl.Body == NpcBody) continue;
            if (ctrl.Definition.Faction != NpcFaction.Hostile) continue;
            var pos = (Vector2)ctrl.Body.transform.position;
            if (Vector2.Distance(npcPos, pos) > radius) continue;
            if (NpcPathfinder.HasLineOfSight(npcPos, pos))
                return pos;
        }
        return null;
    }

    // ─── 行为状态 ───

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(IsHolding ? NpcState.Idle : NpcState.Follow);
    }

    protected override bool KeepCrouchWhenStationary =>
        _firstAidChannel >= 0f || _rescueChannel >= 0f || _comfortChannel >= 0f || _hugChannel >= 0f ||
        _interveneChannel >= 0f || _medShareChannel >= 0f ||
        Emotion.Crisis != CompanionCrisisStage.None; // 干预抱住/崩溃蜷缩

    private void CancelFirstAid(float cooldown, bool consumeProgress = false)
    {
        if (consumeProgress && _firstAidTask == MedTask.Bandage && _firstAidBandage != null)
            ApplyFirstAidProgress(_firstAidLimb, _firstAidBandage, _firstAidAppliedDose);
        _firstAidChannel = -1f;
        _firstAidAppliedDose = 0f;
        _firstAidTarget = null;
        _firstAidLimb = null;
        _firstAidBandage = null;
        _firstAidFluid = null;
        _firstAidTask = MedTask.Bandage;
        _firstAidCooldown = Mathf.Max(_firstAidCooldown, cooldown);
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
    }

    private void CancelRescue(float cooldown)
    {
        _rescueChannel = -1f;
        _rescueFluid = null;
        _rescueLimb = null;
        _rescueCooldown = Mathf.Max(_rescueCooldown, cooldown);
        HasMoveTarget = false;
        NpcBody.moveDir = Vector2.zero;
        ReturnToDefaultBehavior();
    }

    /// <summary>
    /// 受击打断急救施放（§5.2：绷带已消耗不返还）。
    /// </summary>
    public override void OnHit()
    {
        base.OnHit();
        Emotion.Notify(EmotionEventKind.SelfHit);
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
        // 受击打断社交任务（引导进度作废，不设冷却）
        CancelComfort();
        CancelHug();
        CancelMedShare();
    }

    // ─── 自卫近战（§5.4，战斗弱化：迎击攻击者，不主动猎杀） ───
    private const float EngageRange = 12f;      // 交战范围限制（不追出玩家身边）
    private const float FleeToPlayerHp = 30f;   // 低血逃向玩家身后阈值
    private float _helpBarkCooldown;

    /// <summary>
    /// 自卫迎击（§5.4）：目标是威胁玩家/自身的动物或敌对 NPC（由 Senses 阵营裁决）。
    /// 血量 &lt;30% 逃到玩家身后寻求保护（台词"救命！"）。
    /// </summary>
    private bool TickSelfDefense()
    {
        if (_helpBarkCooldown > 0f) _helpBarkCooldown -= Time.deltaTime;

        var target = Senses.CurrentTarget;
        if (target == null || !target.IsAlive) return false;

        var npcPos = (Vector2)NpcBody.transform.position;
        var dist = Vector2.Distance(npcPos, target.Position);
        if (dist > EngageRange) return false;

        // 战斗能力过低时逃向玩家身后（§5.4）
        if (NpcHealthState.Capture(NpcBody).CombatFitness < FleeToPlayerHp / 100f)
        {
            var player = GetOwnerBody();
            if (player != null && player.alive)
            {
                var awayFromThreat = ((Vector2)player.transform.position - target.Position).normalized;
                if (awayFromThreat == Vector2.zero) awayFromThreat = Vector2.right;
                SetMoveTarget((Vector2)player.transform.position + awayFromThreat * 1.5f);
                if (_helpBarkCooldown <= 0f)
                {
                    _helpBarkCooldown = 15f;
                    Dialogue.OnEvent("help");
                }
                return true;
            }
        }

        FaceTarget(target.Position);
        var hasGun = Combat.HasUsableGun();
        var combatRange = hasGun ? NpcCombatHandler.ShootRange : Definition.AttackRange;
        if (hasGun && dist <= NpcCombatHandler.ShootRange)
        {
            HasMoveTarget = false;
            if (target.TargetBody != null)
                Combat.TryShoot(target.Position);
            else if (target.Animal != null)
                Combat.TryShoot(target.Position);
        }
        else if (dist > combatRange)
        {
            SetMoveTarget(target.Position);
        }
        else
        {
            HasMoveTarget = false;
            // 有枪但目标进入近身距离时切换到原生武器近战；无枪使用徒手。
            // 动物/敌对NPC 分流
            // P4-1：命中后检查目标死亡（动物 health<0.5 / NPC alive==false，与感知过滤同阈值）
            if (target.Animal != null)
            {
                var animal = target.Animal;
                if (Combat.TryAttackAnimal(animal) && animal.health < 0.5f)
                    OnTargetKilled(null, animal);
            }
            else if (target.TargetBody != null)
            {
                var targetBody = target.TargetBody;
                if (Combat.TryAttack(targetBody) && !targetBody.alive)
                    OnTargetKilled(targetBody, null);
            }
        }
        return true;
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
        if (UnityEngine.Random.value < 0.5f)
            _safeBarkTimer = UnityEngine.Random.Range(5f, 10f);
    }

    // ─── 战场急救（§5.2，核心特色） ───

    private static Limb? FindInjuredLimb(Body player)
    {
        Limb? best = null;
        var bestScore = 0f;
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            var score = limb.bleedAmount * 10f + Mathf.Max(0f, 100f - limb.skinHealth);
            if (limb.bleedAmount < FirstAidMinBleed &&
                limb.skinHealth >= 100f - FirstAidMinSkinDamage)
                continue;
            if (score > bestScore)
            {
                bestScore = score;
                best = limb;
            }
        }
        return best;
    }

    private static Limb? FindEmergencyBleedingLimb(Body player)
    {
        Limb? best = null;
        var bestBleed = 0.02f;
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered || limb.bleedAmount <= bestBleed) continue;
            bestBleed = limb.bleedAmount;
            best = limb;
        }
        return best;
    }

    private Item? FindBandage()
    {
        foreach (var item in NpcBody.GetAllItemsThorough())
            if (item != null && item.id == "bandage" && item.condition > 0f)
                return item;
        return null;
    }

    // ─── P4-7 医疗扩展物资/目标检索（§6.2） ───

    /// <summary>骨折未固定肢体（排除头/要害——原生 splint useLimbAction 同款过滤）。</summary>
    private static Limb? FindBrokenUnsplintedLimb(Body player)
    {
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            if (limb.broken && !limb.splinted && !limb.isHead && !limb.isVital)
                return limb;
        }
        return null;
    }

    /// <summary>感染肢体（原生 infected 标志，Limb.infectionAmount 累积致病）。</summary>
    private static Limb? FindInfectedLimb(Body player)
    {
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            if (limb.infected && limb.disinfectionTime <= 0f)
                return limb;
        }
        return null;
    }

    /// <summary>夹板物资（splint / carcasssplint，原生均为一次性消耗品）。</summary>
    private Item? FindSplint()
    {
        Item? carcass = null;
        foreach (var item in NpcBody.GetAllItemsThorough())
        {
            if (item == null || item.condition <= 0f) continue;
            if (item.id == "splint") return item;               // 制式夹板优先（condition 衰减慢）
            if (item.id == "carcasssplint") carcass ??= item;
        }
        return carcass;
    }

    /// <summary>消毒剂容器（含 ≥10ml disinfectant 液体的容器，原生单剂 10ml）。</summary>
    private WaterContainerItem? FindDisinfectant()
    {
        foreach (var item in NpcBody.GetAllItemsThorough())
        {
            if (item == null || !item.TryGetComponent<WaterContainerItem>(out var fluid) ||
                fluid.stack == null || fluid.stack.Count != 1 || fluid.stack[0].liquidId != "disinfectant")
                continue;
            if (fluid.AmountOf("disinfectant") >= DisinfectDoseMl)
                return fluid;
        }
        return null;
    }

    private WaterContainerItem? FindRescueFluid()
    {
        foreach (var item in NpcBody.GetAllItemsThorough())
        {
            if (item == null || !item.TryGetComponent<WaterContainerItem>(out var fluid) ||
                fluid.stack == null || fluid.stack.Count != 1)
                continue;
            var liquid = fluid.stack[0].liquidId;
            if ((liquid == "saline" || liquid == "ringersolution" || liquid == "blood") &&
                fluid.AmountOf(liquid) >= RescueInfusionMl)
                return fluid;
        }
        return null;
    }

    private bool HasEmergencySupplies(Body player)
    {
        if (player.totalBleedSpeed > 0.02f && FindEmergencyBleedingLimb(player) != null && FindBandage() != null)
            return true;
        return player.bloodVolume < RescueBloodVolumeThreshold && FindRescueFluid() != null;
    }

    /// <summary>急救只处理一个真实肢体伤口，并沿用原生绷带的 2.5 秒施放与效果字段。</summary>
    private bool TickFirstAid(float dt, Body player)
    {
        if (_noBandageCooldown > 0f) _noBandageCooldown -= dt;
        if (_firstAidCooldown > 0f) _firstAidCooldown -= dt;

        if (_firstAidChannel >= 0f)
        {
            if (!player.alive || _firstAidTarget != player || _firstAidLimb == null ||
                _firstAidLimb.dismembered ||
                Vector2.Distance(NpcBody.transform.position, player.transform.position) > FirstAidApplyRange + 0.5f ||
                TickSelfDefense())
            {
                CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
                return true;
            }

            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            FaceTarget(player.transform.position);
            _firstAidChannel += dt;
            if (_firstAidTask == MedTask.Bandage)
            {
                // 绷带任务：效果随引导进度按比例施加（夹板/消毒为完成时一次性结算）
                var dose = Mathf.Min(BandageDosePerWrap,
                    BandageDosePerWrap * Mathf.Clamp01(_firstAidChannel / FirstAidChannelTime));
                ApplyFirstAidProgress(_firstAidLimb, _firstAidBandage, dose - _firstAidAppliedDose);
                _firstAidAppliedDose = dose;
            }
            if (_firstAidChannel >= FirstAidChannelTime)
            {
                var doneTask = _firstAidTask;
                var treatedLimb = _firstAidLimb;
                var doneSupply = _firstAidBandage;
                var doneFluid = _firstAidFluid;
                CancelFirstAid(FirstAidRetryCooldown);
                if (treatedLimb != null)
                {
                    var completed = doneTask switch
                    {
                        MedTask.Splint => ApplySplintTo(treatedLimb, doneSupply),
                        MedTask.Disinfect => ApplyDisinfectTo(treatedLimb, doneFluid),
                        _ => true, // Bandage 效果已在引导中按剂量施加
                    };
                    if (completed)
                    {
                        GainAffection();
                        Emotion.Notify(EmotionEventKind.FirstAidDone);
                    }
                }
            }
            return true;
        }

        if (State is not (NpcState.Follow or NpcState.Idle) || _firstAidCooldown > 0f || !player.alive)
            return false;

        // P4-7 任务选择（§6.2）：出血绷带（生存优先）→ 骨折夹板 → 感染消毒 → 小擦伤绷带
        var bandageLimb = FindInjuredLimb(player);
        var urgentBleed = bandageLimb != null && bandageLimb.bleedAmount >= FirstAidMinBleed;

        Limb? limbToTreat = null;
        Item? supply = null;
        WaterContainerItem? fluidSupply = null;
        var task = MedTask.Bandage;

        if (urgentBleed)
        {
            var bandage = FindBandage();
            if (bandage == null)
            {
                if (_noBandageCooldown <= 0f)
                {
                    _noBandageCooldown = 10f;
                    Dialogue.OnEvent("needbandage");
                }
                ClearFirstAidRequest();
                return false;
            }
            limbToTreat = bandageLimb;
            supply = bandage;
        }
        else
        {
            var splintLimb = FindBrokenUnsplintedLimb(player);
            var splintItem = splintLimb != null ? FindSplint() : null;
            if (splintLimb != null && splintItem != null)
            {
                limbToTreat = splintLimb;
                supply = splintItem;
                task = MedTask.Splint;
            }
            else
            {
                var infectedLimb = FindInfectedLimb(player);
                var disinfectant = infectedLimb != null ? FindDisinfectant() : null;
                if (infectedLimb != null && disinfectant != null)
                {
                    limbToTreat = infectedLimb;
                    fluidSupply = disinfectant;
                    task = MedTask.Disinfect;
                }
                else if (bandageLimb != null)
                {
                    var bandage = FindBandage();
                    if (bandage == null)
                    {
                        if (_noBandageCooldown <= 0f)
                        {
                            _noBandageCooldown = 10f;
                            Dialogue.OnEvent("needbandage");
                        }
                        ClearFirstAidRequest();
                        return false;
                    }
                    limbToTreat = bandageLimb;
                    supply = bandage;
                }
            }
        }

        if (limbToTreat == null)
        {
            ClearFirstAidRequest();
            return false;
        }

        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
        if (dist > FirstAidTriggerRange) return false;
        // 自动触发门槛（原逻辑）：无菜单请求时小擦伤绷带不自动施放；夹板/消毒/出血自动处理
        if (!FirstAidRequested && task == MedTask.Bandage &&
            limbToTreat.bleedAmount < FirstAidMinBleed &&
            limbToTreat.skinHealth >= 100f - FirstAidMinSkinDamage)
            return false;

        if (dist > FirstAidApplyRange)
        {
            if (IsHolding) return false;
            SetMoveTarget(player.transform.position);
            return true;
        }

        _firstAidTarget = player;
        _firstAidLimb = limbToTreat;
        _firstAidBandage = supply;
        _firstAidFluid = fluidSupply;
        _firstAidTask = task;
        _firstAidAppliedDose = 0f;
        _firstAidChannel = 0f;
        Dialogue.OnEvent("firstaid");
        ClearFirstAidRequest();
        return true;
    }

    private bool TickEmergencyRescue(float dt, Body player)
    {
        if (_rescueCooldown > 0f) _rescueCooldown -= dt;
        _catchUp.TickEmergencyCooldown(dt);

        if (_rescueChannel >= 0f)
        {
            if (!player.alive || _rescueFluid == null || _rescueLimb == null ||
                Vector2.Distance(NpcBody.transform.position, player.transform.position) > FirstAidApplyRange + 0.5f ||
                TickSelfDefense())
            {
                CancelRescue(FirstAidInterruptedCooldown);
                return true;
            }
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            FaceTarget(player.transform.position);
            _rescueChannel += dt;
            if (_rescueChannel >= RescueChannelTime)
            {
                try
                {
                    if (!NpcKrokMpCompat.IsSpawnAuthority())
                    {
                        CancelRescue(RescueRetryCooldown);
                        return true;
                    }
                    _rescueFluid.Inject(_rescueLimb, RescueInfusionMl);
                    NpcKrokMpCompat.QueueBodyHealthSync(_rescueLimb.body);
                    Sound.Play("syringe", player.transform.position);
                    GainAffection();
                    Emotion.Notify(EmotionEventKind.FirstAidDone);
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogWarning($"[Companion] Emergency infusion failed: {ex.Message}");
                }
                CancelRescue(RescueRetryCooldown);
            }
            return true;
        }

        if (!player.alive || !player.isCriticallyDying || _rescueCooldown > 0f ||
            !HasEmergencySupplies(player))
            return false;

        IsHolding = false;
        ChangeState(NpcState.Follow);
        _catchUp.TryEmergencyRescueTeleport(player);
        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
        if (dist > FirstAidApplyRange)
        {
            SetMoveTarget(player.transform.position);
            return true;
        }

        if (player.totalBleedSpeed > 0.02f &&
            FindEmergencyBleedingLimb(player) != null && FindBandage() != null)
            return false;

        var fluid = FindRescueFluid();
        if (player.bloodVolume >= RescueBloodVolumeThreshold || fluid == null)
            return false;
        var limb = player.limbs.Length > 1 ? player.limbs[1] : null;
        if (limb == null || limb.dismembered) return false;
        _rescueFluid = fluid;
        _rescueLimb = limb;
        _rescueChannel = 0f;
        Dialogue.OnEvent("firstaid");
        return true;
    }

    private static void ApplyFirstAidProgress(Limb? limb, Item? bandage, float dose)
    {
        if (limb == null || bandage == null || dose <= 0f || bandage.condition <= 0f ||
            !NpcKrokMpCompat.IsSpawnAuthority()) return;
        try
        {
            var actualDose = Mathf.Min(dose, bandage.condition);
            bandage.condition -= actualDose;
            limb.skinHealAmount += actualDose * 30f;
            limb.bandageSlowAmount += actualDose * 45f;
            limb.pain = Mathf.Max(0f, limb.pain - actualDose * 60f);
            limb.boneHealTimer -= actualDose * 20f;
            limb.dislocationTimer -= actualDose * 20f;
            if (limb.bleedAmount > 0f && limb.bandageSlowAmount > 0f)
                limb.bleedAmount = Mathf.Min(limb.bleedAmount, 1f);
            NpcKrokMpCompat.QueueBodyHealthSync(limb.body);

        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplyFirstAid failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 上夹板（P4-7）：字段初始化 1:1 镜像原生 splint/carcasssplint 的 useLimbAction
    /// （GlobalItems 反编译核实）：conditionLossMinute 0.015/0.036、condition 取自物品、
    /// item 记录来源 id（TakeOff 脱落返还用）、临时贴图旋转 -90°/0°、物品整体消耗。
    /// </summary>
    private static bool ApplySplintTo(Limb limb, Item? splintItem)
    {
        if (splintItem == null || limb.isHead || limb.isVital ||
            limb.GetComponent<SplintLimb>() != null || !NpcKrokMpCompat.IsSpawnAuthority())
            return false;
        try
        {
            Sound.Play("splint", limb.body.transform.position);
            var splint = limb.gameObject.AddComponent<SplintLimb>();
            var isCarcass = splintItem.id == "carcasssplint";
            splint.conditionLossMinute = isCarcass ? 0.036f : 0.015f;
            splint.condition = splintItem.condition;
            splint.item = splintItem.id;
            var sprite = splintItem.GetComponent<SpriteRenderer>() != null
                ? splintItem.GetComponent<SpriteRenderer>().sprite : null;
            if (sprite != null)
                limb.CreateTemporarySprite(sprite, isCarcass ? 0f : -90f, null, scaleLimb: false,
                    1000f, (Limb x) => !x.GetComponent<SplintLimb>());
            UnityEngine.Object.Destroy(splintItem.gameObject); // 原生：夹板物品整体消耗
            NpcKrokMpCompat.QueueBodyHealthSync(limb.body);
            return true;
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplySplint failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 感染消毒（P4-7）：复刻原生 disinfectant 的 useLimbAction——"spray" 音效 +
    /// ApplyToLimb(10ml)（内部扣减液体并执行 onHealthUse：SetDisinfect(240)+疼痛，反编译核实）。
    /// </summary>
    private static bool ApplyDisinfectTo(Limb limb, WaterContainerItem? fluid)
    {
        if (fluid == null || !NpcKrokMpCompat.IsSpawnAuthority()) return false;
        try
        {
            Sound.Play("spray", limb.transform.position);
            fluid.ApplyToLimb(limb, DisinfectDoseMl);
            NpcKrokMpCompat.QueueBodyHealthSync(limb.body);
            return true;
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplyDisinfect failed: {ex.Message}");
            return false;
        }
    }

    protected override void TickDefaultState(float dt)
    {
        // mindwipe 演出进行中（§5.2）：接管一切，原地等待 Preparation 结束进入抽搐
        // （抽搐/昏睡阶段由 NpcController.Update 经 IOutOfBodyTick 驱动，此处仅 Preparation 站立阶段）
        if (_mindwipe.InProgress)
        {
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            return;
        }

        // Follow/Idle：跟随玩家（待命时原地驻守）
        var player = GetOwnerBody();
        if (player == null)
        {
            NpcBody.moveDir = Vector2.zero;
            return;
        }

        // 已开始的医疗任务先完成或由距离、死亡、威胁检查中断。
        if (_rescueChannel >= 0f && TickEmergencyRescue(dt, player)) return;
        if (_firstAidChannel >= 0f && TickFirstAid(dt, player)) return;

        // 濒死救援覆盖待命，但只在携带物资能处理当前危险时启动。
        if (TickEmergencyRescue(dt, player)) return;

        // ★ 自残干预奔赴中（§9.3 优先级 3：最高情感优先级，打断一切，仅让位于生存急救）
        if (TickIntervention(dt)) return;

        // 活跃威胁优先于启动普通医疗任务与社交任务。
        if (TickSelfDefense()) return;

        // ★ 崩溃状态（§9.3 优先级 5：Crisis/Despair 接管一切，只响应安慰/拥抱）
        if (TickCrisis(dt)) return;

        // ★ 情感任务（§9.3 优先级链：位于自卫之后、普通急救之前——情感危机优先级低于生存危机）
        if (TickHug(dt, player)) return;
        if (TickComfort(dt, player)) return;
        if (TickHugOffer(player)) return;
        // ★ 抗抑郁药分享（§6.2：与拥抱主动技同段的柔性干预区）
        if (TickMedShare(dt, player)) return;

        if (TickFirstAid(dt, player)) return;

        // ★ 守夜（§6.1：玩家睡眠时自动进入，位于跟随/待命默认行为之前）
        if (TickNightWatch(dt, player)) return;

        // 待命模式：原地驻守，看向玩家（待命伙伴不追赶不传送，§5.1）
        if (IsHolding)
        {
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            SetLookAt(player.transform.position);
            return;
        }

        // 分级追赶/离屏传送（§5.6）
        _catchUp.Tick(dt, player);

        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);

        // §4 守护状态（自杀档干预后 300s）：跟随距离缩至 3 格，视线不离开玩家；
        // 否则 §2.2：Anxious（焦虑）时跟随距离缩短 30%（贴得更紧）
        float followDist, stopDist;
        if (_guardTimer > 0f)
        {
            followDist = GuardFollowDist;
            stopDist = GuardFollowDist * 0.6f;
        }
        else if (Emotion.Tier == CompanionMoodTier.Anxious)
        {
            followDist = FollowDist * 0.7f;
            stopDist = StopDist * 0.7f;
        }
        else
        {
            followDist = FollowDist;
            stopDist = StopDist;
        }

        // B1修复: FollowDist/StopDist滞后带（原两分支相同导致永远贴脸）。
        // >FollowDist 追赶；≤StopDist 停下并清除移动目标；中间带保持现状（防跟随抖动）
        if (dist > followDist)
        {
            SetMoveTarget(player.transform.position);
        }
        else if (dist <= stopDist)
        {
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            SetLookAt(player.transform.position);
        }
    }

    /// <summary>追击太远放弃，回到跟随。</summary>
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

        // 友好NPC攻击敌对目标（而非攻击玩家）
        // 由于当前系统只有玩家作为目标，Follower主要跟随而非攻击
        // 未来扩展可检测其他NPC作为目标
        if (Senses.CanSeePlayer && Definition.Faction == NpcFaction.Friendly)
        {
            if (State == NpcState.Chase || State == NpcState.Attack)
                ChangeState(IsHolding ? NpcState.Idle : NpcState.Follow);
            return;
        }

        base.UpdateStateTransitions(dt);
    }

    protected override float GetSpeedMultiplier()
    {
        // §4 自残干预：紧急奔赴冲刺（复用追赶第一级倍率 ×1.6）
        if (_interveneTarget != null)
            return InterveneSprintMult;
        // §5.6 第一级冲刺：跟随状态 20-45 格 ×1.6（玩家看得见时的主要追赶手段）
        if (State == NpcState.Follow && !IsHolding)
            return _catchUp.GetSpeedMultiplier(Senses.DistanceToPlayer);
        return State == NpcState.Chase ? 1.3f : 1f;
    }
}
