using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 伙伴行为（Companion，由 FollowerBehavior 更名改造，NPC_REDESIGN §5）。
/// 生存辅助优先：跟随玩家、命令系统（跟随/待命/集合/急救/给予物品）、
/// 战场急救、自卫近战（弱化）、分级追赶/离屏传送（NpcCatchUp）。
/// </summary>
public sealed class CompanionBehavior : NpcBehaviorBase
{
    private const float FollowDist = 5f;
    private const float StopDist = 2.5f;
    private const float ChaseGiveUpDist = 15f;

    /// <summary>分级追赶/离屏传送模块（§5.6）</summary>
    private readonly NpcCatchUp _catchUp;

    /// <summary>待命模式：锚定当前位置不跟随（§5.1 待命命令）</summary>
    public bool IsHolding { get; private set; }

    /// <summary>急救请求标记（命令菜单/bark 设置，由急救逻辑消费）</summary>
    public bool FirstAidRequested { get; private set; }

    // ─── 战场急救状态（§5.2） ───
    private const float FirstAidTriggerRange = 15f;
    private const float FirstAidApplyRange = 2.5f;
    private const float FirstAidChannelTime = 2.5f;
    private float _firstAidChannel = -1f;   // <0 = 未在施放
    private float _noBandageCooldown;

    public CompanionBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        InvestigateLastPos = true;
        _catchUp = new NpcCatchUp(npcBody, this, Dialogue);
    }

    // ─── 命令系统（§5.1） ───

    /// <summary>命令：跟随玩家。</summary>
    public void CommandFollow()
    {
        IsHolding = false;
        ChangeState(NpcState.Follow);
    }

    /// <summary>命令：待命——锚定当前位置（复用 Guard 锚点机制）。</summary>
    public void CommandHold()
    {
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
        IsHolding = false;
        var player = PlayerCamera.main?.body;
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

    /// <summary>好感度（P3：喂食/被急救积累；门槛解锁命令为后续扩展，本期仅累积记录）</summary>
    public int Affection { get; private set; }

    /// <summary>
    /// 玩家喂食手中食物（P3 §5.1）：食物/药品类可用，伙伴吃掉恢复肢体健康并积累好感。
    /// </summary>
    public bool FeedWithHeldItem()
    {
        var player = PlayerCamera.main?.body;
        if (player == null || !player.alive) return false;
        if (!player.HoldingItem(player.handSlot)) return false;

        var item = player.GetItem(player.handSlot);
        var category = item != null && item.Stats != null ? item.Stats.category : null;
        if (category != "food" && category != "drug") return false;

        Affection++;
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
        var player = PlayerCamera.main?.body;
        if (player == null || !player.alive) return false;
        if (!player.HoldingItem(player.handSlot)) return false;

        var slot = !NpcBody.HoldingItem(1) ? 1 : (!NpcBody.HoldingItem(2) ? 2 : -1);
        if (slot < 0) return false;

        var item = player.GetItem(player.handSlot);
        if (item == null) return false;

        NpcBody.PickUpItem(item, slot, force: true);
        Dialogue.OnEvent("thanks");
        return true;
    }

    // ─── 行为状态 ───

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(IsHolding ? NpcState.Idle : NpcState.Follow);
    }

    /// <summary>
    /// 受击打断急救施放（§5.2：绷带已消耗不返还）。
    /// </summary>
    public override void OnHit()
    {
        base.OnHit();
        _firstAidChannel = -1f;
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

        // 低血逃向玩家身后（§5.4）
        if (NpcBody.brainHealth < FleeToPlayerHp)
        {
            var player = PlayerCamera.main?.body;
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
        if (dist > Definition.AttackRange)
        {
            SetMoveTarget(target.Position);
        }
        else
        {
            HasMoveTarget = false;
            // AttackDamage 12（目录值）近战迎击；动物/敌对NPC 分流
            if (target.Animal != null)
                Combat.TryAttackAnimal(target.Animal);
            else if (target.TargetBody != null)
                Combat.TryAttack(target.TargetBody);
        }
        return true;
    }

    // ─── 战场急救（§5.2，核心特色） ───

    /// <summary>玩家是否需要急救：失血/高疼痛/昏迷/大出血（§5.2 触发条件）。</summary>
    private static bool PlayerNeedsFirstAid(Body player)
    {
        if (player.bloodVolume < 60f) return true;
        if (player.averagePain > 40f) return true;
        if (player.consciousness < 50f) return true;
        foreach (var limb in player.limbs)
            if (limb != null && limb.bleedAmount > 2f) return true;
        return false;
    }

    private Item? FindBandage()
    {
        for (var i = 0; i < NpcBody.slots.Length; i++)
        {
            if (!NpcBody.HoldingItem(i)) continue;
            var item = NpcBody.GetItem(i);
            if (item != null && item.id == "bandage") return item;
        }
        return null;
    }

    /// <summary>
    /// 急救 Tick（仅非战斗状态 Follow/Idle 调用）。返回 true=本帧被急救逻辑接管。
    /// 流程：判定需求 → 检查绷带 → 寻路接近 → 蹲下施放 2.5s → 结算（§5.2）。
    /// </summary>
    private bool TickFirstAid(float dt, Body player)
    {
        if (_noBandageCooldown > 0f) _noBandageCooldown -= dt;

        // ── 施放中 ──
        if (_firstAidChannel >= 0f)
        {
            var distC = Vector2.Distance(NpcBody.transform.position, player.transform.position);
            if (distC > FirstAidApplyRange + 1.5f)
            {
                _firstAidChannel = -1f; // 玩家走开：中止（绷带已消耗不返还）
                return false;
            }
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            FaceTarget(player.transform.position);
            _firstAidChannel += dt;
            if (_firstAidChannel >= FirstAidChannelTime)
            {
                _firstAidChannel = -1f;
                ApplyFirstAid(player);
            }
            return true;
        }

        // ── 触发判定：命令请求 或 自动（非战斗 + <15格 + 玩家重伤） ──
        if (State is not (NpcState.Follow or NpcState.Idle)) return false;
        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
        if (dist > FirstAidTriggerRange) return false;
        if (!FirstAidRequested && !PlayerNeedsFirstAid(player)) return false;

        // ── 绷带检查：无绷带提示（驱动玩家"给予绷带"互动） ──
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

        // ── 接近玩家 ──
        if (dist > FirstAidApplyRange)
        {
            SetMoveTarget(player.transform.position);
            return true;
        }

        // ── 开始施放：消耗绷带（condition 归零 → destroyAtZeroCondition 由
        // Item.Update:136 自动销毁，与原生绷带消耗同机制） ──
        bandage.condition = 0f;
        _firstAidChannel = 0f;
        Dialogue.OnEvent("firstaid");
        ClearFirstAidRequest();
        return true;
    }

    /// <summary>
    /// 急救结算：止血 + 疼痛缓解 + 阿片（§5.2）。
    /// 字段与原生绷带 useLimbAction（Item.cs:246-255：skinHealAmount+30/bandageSlowAmount+45）
    /// 及医疗站（MedStationScript.cs:47：opiateAmount+=30，急救取半量 15）对齐。
    /// </summary>
    private void ApplyFirstAid(Body player)
    {
        try
        {
            foreach (var limb in player.limbs)
            {
                if (limb == null) continue;
                limb.bleedAmount = 0f;
                limb.pain *= 0.4f;
                limb.skinHealAmount += 30f;
                limb.bandageSlowAmount += 45f;
            }
            // GetOrAddComponent 是游戏内部扩展（不在公开程序集），手写等价逻辑
            var pk = player.GetComponent<Painkillers>();
            if (pk == null) pk = player.gameObject.AddComponent<Painkillers>();
            if (pk != null) pk.opiateAmount += 15f;
            Sound.Play("bandage", player.transform.position);
            Affection++; // 成功急救积累好感（P3）
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplyFirstAid failed: {ex.Message}");
        }
    }

    protected override void TickDefaultState(float dt)
    {
        // Follow/Idle：跟随玩家（待命时原地驻守）
        var player = PlayerCamera.main?.body;
        if (player == null)
        {
            NpcBody.moveDir = Vector2.zero;
            return;
        }

        // 战场急救优先于跟随/待命
        if (TickFirstAid(dt, player)) return;

        // 自卫迎击（§5.4：威胁玩家/自身的动物与敌对 NPC）
        if (TickSelfDefense()) return;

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

        // B1修复: FollowDist/StopDist滞后带（原两分支相同导致永远贴脸）。
        // >FollowDist 追赶；≤StopDist 停下并清除移动目标；中间带保持现状（防跟随抖动）
        if (dist > FollowDist)
        {
            SetMoveTarget(player.transform.position);
        }
        else if (dist <= StopDist)
        {
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            SetLookAt(player.transform.position);
        }
    }

    /// <summary>追击太远放弃，回到跟随。</summary>
    protected override void TickChaseShared(float dt)
    {
        var player = PlayerCamera.main?.body;
        if (player != null && Vector2.Distance(NpcBody.transform.position, player.transform.position) > ChaseGiveUpDist)
        {
            ChangeState(NpcState.Follow);
            return;
        }
        base.TickChaseShared(dt);
    }

    protected override void UpdateStateTransitions(float dt)
    {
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
        // §5.6 第一级冲刺：跟随状态 20-45 格 ×1.6（玩家看得见时的主要追赶手段）
        if (State == NpcState.Follow && !IsHolding)
            return _catchUp.GetSpeedMultiplier(Senses.DistanceToPlayer);
        return State == NpcState.Chase ? 1.3f : 1f;
    }
}
