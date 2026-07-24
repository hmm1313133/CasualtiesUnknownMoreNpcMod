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

    // ─── 战场急救状态（按原生绷带机制） ───
    private const float FirstAidTriggerRange = 15f;
    private const float FirstAidApplyRange = 2.5f;
    private const float FirstAidChannelTime = 2.5f;
    private const float FirstAidRetryCooldown = 4f;
    private const float FirstAidInterruptedCooldown = 8f;
    private const float FirstAidMinBleed = 1f;
    private const float FirstAidMinSkinDamage = 2f;
    private const float BandageDosePerWrap = 1f / 12f;
    private float _firstAidChannel = -1f;   // <0 = 未在施放
    private float _firstAidAppliedDose;
    private float _firstAidCooldown;
    private float _noBandageCooldown;
    private Body? _firstAidTarget;
    private Limb? _firstAidLimb;
    private Item? _firstAidBandage;

    private const float RescueBloodVolumeThreshold = 35f;
    private const float RescueInfusionMl = 80f;
    private const float RescueChannelTime = 3f;
    private const float RescueRetryCooldown = 6f;
    private float _rescueChannel = -1f;
    private float _rescueCooldown;
    private WaterContainerItem? _rescueFluid;
    private Limb? _rescueLimb;


    public CompanionBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = false;
        InvestigateLastPos = true;
        _catchUp = new NpcCatchUp(npcBody, this, Dialogue);
        ChangeState(NpcState.Follow);
    }

    // ─── 命令系统（§5.1） ───

    /// <summary>命令：跟随玩家。</summary>
    public void CommandFollow()
    {
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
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

    /// <summary>好感度（P3：喂食/被急救积累；门槛解锁命令为后续扩展，本期仅累积记录）</summary>
    public int Affection { get; private set; }

    internal void RestoreStableState(bool isHolding, int affection)
    {
        Affection = Mathf.Max(0, affection);
        if (isHolding) CommandHold();
        else CommandFollow();
        FirstAidRequested = false;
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
        var player = GetOwnerBody();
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

    protected override bool KeepCrouchWhenStationary => _firstAidChannel >= 0f || _rescueChannel >= 0f;

    private void CancelFirstAid(float cooldown, bool consumeProgress = false)
    {
        if (consumeProgress && _firstAidBandage != null)
            ApplyFirstAidProgress(_firstAidLimb, _firstAidBandage, _firstAidAppliedDose);
        _firstAidChannel = -1f;
        _firstAidAppliedDose = 0f;
        _firstAidTarget = null;
        _firstAidLimb = null;
        _firstAidBandage = null;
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
        if (_firstAidChannel >= 0f)
            CancelFirstAid(FirstAidInterruptedCooldown, consumeProgress: true);
        if (_rescueChannel >= 0f)
            CancelRescue(FirstAidInterruptedCooldown);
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
            var dose = Mathf.Min(BandageDosePerWrap,
                BandageDosePerWrap * Mathf.Clamp01(_firstAidChannel / FirstAidChannelTime));
            ApplyFirstAidProgress(_firstAidLimb, _firstAidBandage, dose - _firstAidAppliedDose);
            _firstAidAppliedDose = dose;
            if (_firstAidChannel >= FirstAidChannelTime)
            {
                var treatedLimb = _firstAidLimb;
                CancelFirstAid(FirstAidRetryCooldown);
                if (treatedLimb != null) Affection++;
            }
            return true;
        }

        if (State is not (NpcState.Follow or NpcState.Idle) || _firstAidCooldown > 0f || !player.alive)
            return false;

        var limbToTreat = FindInjuredLimb(player);
        if (limbToTreat == null)
        {
            ClearFirstAidRequest();
            return false;
        }
        var dist = Vector2.Distance(NpcBody.transform.position, player.transform.position);
        if (dist > FirstAidTriggerRange) return false;
        if (!FirstAidRequested && limbToTreat.bleedAmount < FirstAidMinBleed &&
            limbToTreat.skinHealth >= 100f - FirstAidMinSkinDamage)
            return false;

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

        if (dist > FirstAidApplyRange)
        {
            if (IsHolding) return false;
            SetMoveTarget(player.transform.position);
            return true;
        }

        _firstAidTarget = player;
        _firstAidLimb = limbToTreat;
        _firstAidBandage = bandage;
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
                    Affection++;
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

    protected override void TickDefaultState(float dt)
    {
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

        // 活跃威胁优先于启动普通医疗任务。
        if (TickSelfDefense()) return;

        if (TickFirstAid(dt, player)) return;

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
