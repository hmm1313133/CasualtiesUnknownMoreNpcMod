using CUMoreNpcMod.Behavior.Arbiter;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 掠袭者行为（Raider，由 HunterBehavior 更名改造，NPC_REDESIGN §4）。
/// 主动搜刮追猎玩家；按层装备近战/持枪（§4.2，装备阶梯由 NpcEquipment 按 biomeDepth 分配）：
/// - 近战型：沿用基类 Chase/Attack 近战逻辑；
/// - 持枪型：不进入近战 Attack 状态，Chase 中保持 8-18 格射程带（过近后撤/过远逼近/带内停射），
///   LOS 断则逼近最后目击点；换弹窗口边退边走+台词可读（§3.2）；弹尽永久转近战。
/// 接敌吼叫 + 25 格同类警报扩散（§4.1）；低血按层概率撤离/弹尽劣势撤离（§4.1）；
/// 被动物近身攻击时反击（§4.3，蜘蛛对任何 Body 均敌对）。
///
/// 任务仲裁器模式（行为层重构方案 §3.5/§4.2）：交战目标取自威胁表（玩家或伙伴，配置 Behavior.RaiderTargetCompanions），
/// 调查点取威胁表与警报记忆中较新的一个。旧链路（UpdateStateTransitions + TickState）只追玩家，配置关闭时使用。
/// </summary>
public sealed class RaiderBehavior : NpcBehaviorBase
{
    // ─── 射程带（§4.1 理想射程 8-18 格） ───
    private const float ShootMinDist = 8f;
    private const float ShootMaxDist = 18f;
    private const float ReloadKeepAwayDist = 10f;

    private static readonly System.Random _rng = new();
    private readonly int _depth;
    private bool _fleeDecided;
    private bool _fleeChosen;

    // ─── 投降（P3） ───
    private bool _surrendered;
    private bool _surrenderRolled;
    private float _surrenderReleaseTimer;
    private const float SurrenderReleaseDist = 15f;   // 最近玩家超过该距离……
    private const float SurrenderReleaseTime = 3f;    // ……连续该时长才重新敌对（防视线抖动立即解除）

    // ─── 近战佯动（P3）：横版中"侧向包抄"无意义，改为接近途中短暂后撤再压上 ───
    private float _feintCycleTimer = 2f;
    private float _feintTimer;
    private const float FeintDuration = 0.6f;
    private const float FeintBackoff = 1.5f;
    private const float FeintMaxDist = 6f;

    // ─── 搜刮游荡：最后目击记忆有效期（超过后不再偏向玩家方向） ───
    private const float HuntMemoryTime = 90f;

    /// <summary>是否已投降（搜身菜单与 hover 提示用）</summary>
    public bool IsSurrendered => _surrendered;

    public RaiderBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = true;
        FleeHealthPercent = 0.25f;
        InvestigateLastPos = true;

        try { _depth = WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : 0; }
        catch { _depth = 0; }

        // 射击伤害系数：深层精锐 0.6-0.8（§7 风险2 平衡，避免一枪爆头秒杀的挫败感）
        Combat.GunDamageMultiplier = _depth >= 3
            ? 0.6f + (float)_rng.NextDouble() * 0.2f
            : 0.75f;
    }

    // 掠袭者调查更执着：最大调查10s（默认8s）
    protected override float InvestigateMaxTime => 10f;

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.Wander);
    }

    /// <summary>
    /// 接敌吼叫 + 警报扩散（§4.1）：进入 Chase 时广播 25 格内同类同步警觉。
    /// 吼叫台词由基类 ChangeState 的 "chase" 事件承担。
    /// </summary>
    protected override void ChangeState(NpcState newState)
    {
        var wasChase = State == NpcState.Chase;
        base.ChangeState(newState);
        if (newState == NpcState.Chase && !wasChase)
        {
            var ctrl = NpcTargeting.FindController(NpcBody);
            if (ctrl != null)
                NpcTargeting.BroadcastAlert(ctrl, UseArbiter && _engage != null ? _engage.Position : Senses.LastKnownPlayerPos, 25f);
        }
    }

    /// <summary>低血撤离的一次性按层掷骰（深层老兵概率降低）。每帧在决策前调用，使 ShouldFlee 无副作用。</summary>
    private void UpdateFleeDecision()
    {
        if (_fleeDecided) return;
        if (NpcHealthState.GetCombatFitness(NpcBody) >= FleeHealthPercent) return;
        _fleeDecided = true;
        _fleeChosen = _rng.NextDouble() < (_depth >= 3 ? 0.35 : 0.7);
    }

    /// <summary>
    /// 分层撤离（§4.1）：血量&lt;25% 按层概率逃跑（深层老兵概率降低）；
    /// 弹尽且近战劣势（交战目标血量明显高于自己）也撤离。
    /// </summary>
    protected override bool ShouldFlee()
    {
        UpdateFleeDecision();
        var fitness = NpcHealthState.GetCombatFitness(NpcBody);
        if (_fleeChosen && fitness < FleeHealthPercent)
            return true;

        if (Combat.OutOfAmmo)
        {
            var target = GetCombatBody();
            if (target != null && target.alive &&
                NpcHealthState.GetCombatFitness(target) > fitness * 1.3f)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 持枪型不进入近战 Attack 状态（避免贴脸站桩），射程带管理全在 Chase 中；
    /// 近战型/弹尽后走基类默认转换。投降判定优先于一切战斗转换（P3）。旧链路专用。
    /// </summary>
    protected override void UpdateStateTransitions(float dt)
    {
        if (HandleSurrender(dt)) return;
        base.UpdateStateTransitions(dt);
        if (State == NpcState.Attack && Combat.HasUsableGun())
            ChangeState(NpcState.Chase);
    }

    /// <summary>
    /// 投降（P3 §4.1）：血量&lt;20% 概率投降丢武器（深层老兵不投降）；
    /// 投降期间原地不动不反抗；最近存活玩家连续 3s 远于 15 格才重新敌对（追砍背刺目标）。
    /// 距离按全部存活玩家计算而非"当前可见玩家"：玩家蹲到掩体后视线中断不应立即解除投降。
    /// 每帧调用一次（旧链路在状态转换中，仲裁器在 BeforeArbiter 中）。返回 true=投降状态生效中。
    /// </summary>
    private bool HandleSurrender(float dt)
    {
        if (_surrendered)
        {
            if (Senses.NearestAlivePlayerDistance > SurrenderReleaseDist)
                _surrenderReleaseTimer += dt;
            else
                _surrenderReleaseTimer = 0f;

            if (_surrenderReleaseTimer >= SurrenderReleaseTime)
            {
                _surrendered = false; // 玩家离开：重新敌对
                _surrenderReleaseTimer = 0f;
                DebugTools.NpcDbg.Log($"[Raider] #{NpcBody.GetInstanceID()} surrender released (players > {SurrenderReleaseDist} for {SurrenderReleaseTime}s)");
                return false;
            }
            return true;
        }

        if (_surrenderRolled) return false;
        if (!NpcHealthState.Capture(NpcBody).ShouldSurrender) return false;

        _surrenderRolled = true;
        if (_depth >= 3 || _rng.NextDouble() >= 0.15) return false; // 深层老兵不投降

        _surrendered = true;
        _surrenderReleaseTimer = 0f;
        if (NpcBody.HoldingItem(0)) NpcBody.DropItem(0); // 丢下武器
        ChangeState(NpcState.Idle);
        Dialogue.OnEvent("surrender");
        Plugin.Log.LogInfo($"[Raider] #{NpcBody.GetInstanceID()} surrendered.");
        return true;
    }

    /// <summary>投降中：原地不动，面向最近的玩家。</summary>
    private void HoldSurrenderPose()
    {
        StopMoving();
        var player = Senses.CurrentPlayerBody != null ? Senses.CurrentPlayerBody : Senses.NearestAlivePlayer;
        if (player != null) FaceTarget(player.transform.position);
    }

    /// <summary>
    /// 搜刮游荡：50% 概率朝最后目击方向游荡 8-15 格（候选点经可站立+连通验证）。投降时原地不动。
    /// 进入本状态时玩家已不可见（可见会直接进入 Chase），因此方向只能取自最后目击记忆，
    /// 记忆超过 HuntMemoryTime 后退化为锚点随机游荡。
    /// </summary>
    protected override void TickDefaultState(float dt)
    {
        if (_surrendered)
        {
            HoldSurrenderPose();
            return;
        }

        if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
        {
            var npcPos = (Vector2)NpcBody.transform.position;
            var hasLead = Senses.HasEverSeenPlayer && Senses.TimeSinceLastSeen < HuntMemoryTime;
            var dir = hasLead ? (Senses.LastKnownPlayerPos - npcPos).normalized : Vector2.zero;
            if (dir != Vector2.zero && UnityEngine.Random.value < 0.5f)
            {
                var center = npcPos + dir * UnityEngine.Random.Range(8f, 15f);
                SetMoveTarget(RandomPointAround(center, 4f));
            }
            else
            {
                SetMoveTarget(RandomPointAroundAnchor());
            }
        }
    }

    /// <summary>旧链路追击：目标恒为可见玩家。</summary>
    protected override void TickChaseShared(float dt) =>
        TickChaseTarget(dt, Senses.CurrentPlayerBody, Senses.CanSeePlayer, Senses.LastKnownPlayerPos);

    /// <summary>
    /// 持枪型射程带保持（§4.1）：过近后撤、过远逼近、带内停步点射；
    /// LOS 断则逼近最后目击点；换弹窗口边退边走（§3.2 反制时机可读）。无枪/弹尽走近战追击。
    /// 移动统一走 SetMoveTarget → FollowPath → NpcMotor（v2 不变量），不旁路写 moveDir。
    /// </summary>
    private void TickChaseTarget(float dt, Body? target, bool visible, Vector2 lastKnown)
    {
        if (target == null || !target.alive || !Combat.HasUsableGun())
        {
            TickMeleeChase(dt, target, visible, lastKnown);
            return;
        }

        // 换弹窗口台词（玩家可读的反制时机）
        if (Combat.ReloadStarted)
        {
            Combat.ClearReloadStarted();
            Dialogue.OnEvent("reload");
        }

        // LOS 断：逼近最后目击点（§4.1）
        if (!visible)
        {
            SetMoveTarget(lastKnown);
            return;
        }

        var npcPos = (Vector2)NpcBody.transform.position;
        var targetPos = (Vector2)target.transform.position;
        var dist = Vector2.Distance(npcPos, targetPos);
        FaceTarget(targetPos, LookPriority.Combat);

        // 换弹窗口：边退边走
        if (Combat.IsReloading)
        {
            if (dist < ReloadKeepAwayDist)
            {
                var awayDir = (npcPos - targetPos).normalized;
                if (awayDir == Vector2.zero) awayDir = Vector2.right;
                SetMoveTarget(npcPos + awayDir * 6f);
            }
            else
            {
                StopMoving();
            }
            return;
        }

        if (dist < ShootMinDist)
        {
            // 过近后撤
            var awayDir = (npcPos - targetPos).normalized;
            if (awayDir == Vector2.zero) awayDir = Vector2.right;
            SetMoveTarget(npcPos + awayDir * (ShootMinDist - dist + 3f));
        }
        else if (dist > ShootMaxDist)
        {
            // 过远逼近
            SetMoveTarget(targetPos);
        }
        else
        {
            // 带内停步点射（TryShoot 内部管理点射节奏/弹药/换弹）
            StopMoving();
            var targetSpeed = target.rb != null ? target.rb.velocity.magnitude : 0f;
            Combat.TryShoot(targetPos, targetSpeed);
        }
    }

    /// <summary>
    /// 近战追击 + 佯动（P3）：每 2-4s 在 6 格内短暂水平后撤 1.5 格再压上，
    /// 避免"直线冲脸变靶子"；贴脸/无视线时直接走向目标（贴脸攻击由基类追击顺手攻击处理）。
    /// 旧实现用 2D 垂线 (-dir.y, dir.x) 做"侧向包抄"，横版中等于目标上下 2.5 格，
    /// 目标点常落在地里/空中触发不可达协议，已废弃。
    /// </summary>
    private void TickMeleeChase(float dt, Body? target, bool visible, Vector2 lastKnown)
    {
        if (target == null || !target.alive || !visible)
        {
            // 旧链路：不可见即无目标（与重构前 base.TickChaseShared 一致）；仲裁器：视线滞后期内继续压向最后位置
            if (visible || UseArbiter) SetMoveTarget(lastKnown);
            return;
        }

        var npcPos = (Vector2)NpcBody.transform.position;
        var targetPos = (Vector2)target.transform.position;
        var dist = Vector2.Distance(npcPos, targetPos);

        // 贴脸直接走向目标（基类 TickChaseMeleeOpportunity 负责攻击）
        if (dist <= Definition.AttackRange + 1f)
        {
            SetMoveTarget(targetPos);
            return;
        }

        _feintCycleTimer -= dt;
        if (_feintCycleTimer <= 0f)
        {
            _feintCycleTimer = 2f + (float)_rng.NextDouble() * 2f;
            _feintTimer = FeintDuration;
        }

        if (_feintTimer > 0f)
        {
            _feintTimer -= dt;
            if (dist < FeintMaxDist)
            {
                // 水平后撤（保持当前高度，不制造空中/地下目标点）
                var side = npcPos.x >= targetPos.x ? 1f : -1f;
                SetMoveTarget(new Vector2(npcPos.x + side * FeintBackoff, npcPos.y));
                FaceTarget(targetPos, LookPriority.Combat);
                return;
            }
        }

        SetMoveTarget(targetPos);
        FaceTarget(targetPos, LookPriority.Combat);
    }

    // ─── 任务仲裁（行为层重构方案 §3.5）。旧链路 = UpdateStateTransitions + TickState，配置关闭时使用 ───

    private const int BandSurrender = 100;
    private const int BandFlee = 90;
    private const int BandEngage = 70;
    private const int BandAnimal = 60;
    private const int BandInvestigate = 50;
    private const int BandSelfTreat = 30;
    private const int BandWander = 10;

    /// <summary>交战目标视线滞后（与旧链路 CanSeePlayerWithHysteresis 相同的 0.3s）。</summary>
    private const float EngageLostSightDelay = 0.3f;

    /// <summary>本帧交战目标（威胁表中得分最高的可见 Body，失去视线后保留 0.3s）。BeforeArbiter 刷新。</summary>
    private ThreatEntry? _engage;

    protected override bool SupportsTasks => true;

    /// <summary>仲裁器模式下的交战目标 = 威胁表选出的玩家或伙伴（可见时）；旧链路仍为可见玩家。</summary>
    protected override Body? GetCombatBody() =>
        UseArbiter ? (_engage is { Visible: true } e ? e.Body : null) : base.GetCombatBody();

    protected override bool BeforeArbiter(float dt)
    {
        HandleSurrender(dt);
        UpdateFleeDecision();

        var current = Threats.CurrentBody;
        if (current != null)
            _engage = current;
        else if (_engage != null && !(_engage.IsAlive && Threats.Contains(_engage) &&
                                      Time.time - _engage.LastSeenTime < EngageLostSightDelay))
            _engage = null;

        if (_engage == null && !TryGetInvestigatePoint(out _))
            ClearAggro(); // 记忆消失
        return true;
    }

    /// <summary>调查点：威胁表 Body 记忆（含伙伴攻击者）与 Senses 玩家记忆（含同类警报）中较新的一个。</summary>
    private bool TryGetInvestigatePoint(out Vector2 point)
    {
        var hasThreat = Threats.TryGetBodyMemory(out var threatPos, out var threatAge);
        var hasSense = Senses.HasMemory && Senses.HasEverSeenPlayer;
        if (hasSense && (!hasThreat || Senses.TimeSinceLastSeen <= threatAge))
        {
            point = Senses.LastKnownPlayerPos;
            return true;
        }
        point = threatPos;
        return hasThreat;
    }

    protected override void ConfigureTasks(NpcTaskArbiter a)
    {
        a.Add(new DelegateTask("Surrender", BandSurrender, BandSurrender,
            score: () => _surrendered ? 1f : 0f,
            tick: _ =>
            {
                if (!_surrendered) return TaskStatus.Succeeded;
                HoldSurrenderPose();
                return TaskStatus.Running;
            },
            enter: () => { if (State != NpcState.Idle) ChangeState(NpcState.Idle); }));

        // 撤离：自然结束（超时/不再该逃）后 3s 内不再撤离——被追上时先回身反击，避免逐帧"逃-打"翻转
        var flee = new DelegateTask("Flee", BandFlee, BandFlee,
            score: () => _engage != null && ShouldFlee() ? 1f : 0f,
            tick: _ =>
            {
                if (StateTimer > FleeMaxTime || !ShouldKeepFleeing()) return TaskStatus.Succeeded;
                SetMoveTarget(GetFleePosition(_engage?.Position ?? Senses.LastKnownPlayerPos));
                return TaskStatus.Running;
            },
            enter: () =>
            {
                MarkAggro();
                ChangeState(NpcState.Flee);
                StateTimer = 0f;
            });
        a.Add(flee);
        flee.UseCooldown(Cooldowns.Create("raider.flee"), onSuccess: 3f);

        a.Add(new DelegateTask("Engage", BandEngage, BandEngage,
            score: () => _engage != null ? 1f : 0f,
            tick: TickEngage,
            enter: MarkAggro));
        a.Add(CreateAnimalDefenseTask(BandAnimal, BandAnimal));
        a.Add(new DelegateTask("Investigate", BandInvestigate, BandInvestigate,
            score: () => _engage == null && InvestigateLastPos && IsAggro && !ShouldFlee() &&
                         TryGetInvestigatePoint(out _) ? 1f : 0f,
            tick: TickInvestigate,
            enter: () => ChangeState(NpcState.Investigate),
            exit: reason => { if (reason is TaskExitReason.Succeeded) ClearAggro(); }));
        a.Add(CreateSelfTreatTask(BandSelfTreat, BandInvestigate));
        a.Add(new DelegateTask("Wander", BandWander, BandWander,
            score: () => 1f,
            tick: dt =>
            {
                TickDefaultState(dt);
                return TaskStatus.Running;
            },
            enter: () => { if (State != NpcState.Wander) ChangeState(NpcState.Wander); }));
    }

    /// <summary>交战：持枪恒为 Chase（射程带管理），近战按攻击范围滞后在 Chase/Attack 间切换。</summary>
    private TaskStatus TickEngage(float dt)
    {
        var target = _engage;
        if (target == null) return TaskStatus.Succeeded;
        var body = target.Body;
        var dist = Vector2.Distance(NpcBody.transform.position, target.Position);

        if (Combat.HasUsableGun())
        {
            if (State != NpcState.Chase) ChangeState(NpcState.Chase);
        }
        else
        {
            TransitionToCombatState(dist);
        }

        if (State == NpcState.Attack)
        {
            StopMoving(); // 仲裁器模式不再按 Attack 状态门控移动
            TickAttackShared(dt);
        }
        else
        {
            TickChaseTarget(dt, body, target.Visible, target.Position);
        }
        return TaskStatus.Running;
    }

    /// <summary>调查：前往最后目击点；到达后搜索 InvestigateSearchTime 或超过 InvestigateMaxTime 结束（退出时解除激怒）。</summary>
    private TaskStatus TickInvestigate(float dt)
    {
        if (_engage != null || !TryGetInvestigatePoint(out var point)) return TaskStatus.Succeeded;
        var arrived = Vector2.Distance(NpcBody.transform.position, point) < 3f;
        if ((arrived && StateTimer > InvestigateSearchTime) || StateTimer > InvestigateMaxTime)
            return TaskStatus.Succeeded;
        SetMoveTarget(point);
        return TaskStatus.Running;
    }

    /// <summary>调试描述（npcai status）。</summary>
    internal string DescribeRaider() =>
        $"engage={(_engage == null ? "-" : $"{_engage.Kind}{(_engage.Visible ? "" : " lost")} d={_engage.DistToSelf:F0}")}" +
        $" aggro={IsAggro} surrendered={_surrendered} flee={(_fleeDecided ? (_fleeChosen ? "chosen" : "declined") : "-")}";

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.3f,
        NpcState.Flee => 1.6f,
        NpcState.Wander => 0.7f,
        _ => 1f,
    };
}
