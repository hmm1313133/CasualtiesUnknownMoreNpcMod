using CUMoreNpcMod.Behavior.Arbiter;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>医疗任务类型（P4-7 §6.2：绷带之外扩展夹板/消毒）。</summary>
internal enum MedTask { Bandage, Splint, Disinfect }

/// <summary>本帧急救计划：要处理的肢体、方式与物资。Limb 为 null 表示无可执行的急救。</summary>
internal readonly struct FirstAidPlan
{
    public FirstAidPlan(Limb limb, MedTask task, Item? supply, WaterContainerItem? fluid, bool urgent)
    {
        Limb = limb;
        Task = task;
        Supply = supply;
        Fluid = fluid;
        Urgent = urgent;
    }

    public Limb? Limb { get; }
    public MedTask Task { get; }
    public Item? Supply { get; }
    public WaterContainerItem? Fluid { get; }
    /// <summary>出血包扎（生存优先，BleedFirstAid 档）；否则为夹板/消毒/擦伤（CareFirstAid 档）。</summary>
    public bool Urgent { get; }
    public bool IsValid => Limb != null;
}

/// <summary>
/// 急救计划器：每帧决策前（BeforeArbiter / 旧链路入口）按 §6.2 选择一次任务，两个急救任务的 Score 只读结果。
/// 选择顺序：出血绷带（生存优先）→ 骨折夹板 → 感染消毒 → 小擦伤绷带。距离判定先于物资查询，
/// 物资走背包缓存（1s 节流）。缺绷带的提示台词（10s 节流）与菜单急救请求的消费也在这里完成，
/// 使任务的 Score 不产生副作用。
/// </summary>
internal sealed class FirstAidPlanner
{
    public const float TriggerRange = 15f;
    private const float NoBandageBarkInterval = 10f;

    private readonly CompanionBehavior _c;
    private readonly Cooldown _noBandageBark;

    public FirstAidPlanner(CompanionBehavior companion)
    {
        _c = companion;
        Cooldown = companion.Cooldowns.Create("firstaid");
        _noBandageBark = companion.Cooldowns.Create("firstaid.noBandageBark");
    }

    /// <summary>急救冷却（出血包扎与普通护理共用，与重构前单一 _firstAidCooldown 一致）。</summary>
    public Cooldown Cooldown { get; }

    public FirstAidPlan Plan { get; private set; }

    /// <summary>重新评估本帧计划。<paramref name="advise"/> = 允许播缺物资台词/消费菜单请求（无急救任务运行时）。</summary>
    public void Refresh(bool advise)
    {
        Plan = default;
        if (!Cooldown.Ready) return;
        var view = _c.OwnerView;
        if (!view.IsAlive || view.Distance > FirstAidPlanner.TriggerRange) return;
        var player = view.Body!;

        var bandageLimb = CompanionMedical.FindInjuredLimb(player);
        var urgentBleed = bandageLimb != null && bandageLimb.bleedAmount >= CompanionMedical.MinBleed;
        var inventory = _c.Inventory;

        if (urgentBleed)
        {
            var bandage = inventory.Bandage;
            if (bandage == null)
            {
                NoSupplies(advise);
                return;
            }
            Plan = new FirstAidPlan(bandageLimb!, MedTask.Bandage, bandage, null, urgent: true);
            return;
        }

        var splintLimb = CompanionMedical.FindBrokenUnsplintedLimb(player);
        var splint = splintLimb != null ? inventory.Splint : null;
        if (splintLimb != null && splint != null)
        {
            Plan = new FirstAidPlan(splintLimb, MedTask.Splint, splint, null, urgent: false);
            return;
        }

        var infectedLimb = CompanionMedical.FindInfectedLimb(player);
        var disinfectant = infectedLimb != null ? inventory.Disinfectant : null;
        if (infectedLimb != null && disinfectant != null)
        {
            Plan = new FirstAidPlan(infectedLimb, MedTask.Disinfect, disinfectant.GetComponent<Item>(), disinfectant, urgent: false);
            return;
        }

        if (bandageLimb == null)
        {
            if (advise) _c.ClearFirstAidRequest(); // 菜单请求但无伤可治
            return;
        }

        var scrapeBandage = inventory.Bandage;
        if (scrapeBandage == null)
        {
            NoSupplies(advise);
            return;
        }

        // 自动触发门槛（原逻辑）：无菜单请求时小擦伤绷带不自动施放。
        // 注意：FindInjuredLimb 已过滤掉"无出血且 skin ≥ 98"的肢体，此门槛与其互斥、实际不会生效
        // （任何 skin &lt; 98 的擦伤都会自动包扎），设计意图待确认，见方案阶段 0"另发现"。
        if (!_c.FirstAidRequested && bandageLimb.bleedAmount < CompanionMedical.MinBleed &&
            bandageLimb.skinHealth >= 100f - CompanionMedical.MinSkinDamage)
            return;

        Plan = new FirstAidPlan(bandageLimb, MedTask.Bandage, scrapeBandage, null, urgent: false);
    }

    private void NoSupplies(bool advise)
    {
        if (!advise) return;
        if (_noBandageBark.Ready)
        {
            _noBandageBark.Set(NoBandageBarkInterval);
            _c.Dialogue.OnEvent("needbandage");
        }
        _c.ClearFirstAidRequest();
    }
}

/// <summary>
/// 战场急救（§5.2）：走到主人 2.5 格内 → 2.5s 引导（绷带按进度增量施加，夹板/消毒完成时结算）→ 好感 + 情绪。
/// 两个实例：BleedFirstAid（出血包扎，90 档）与 CareFirstAid（夹板/消毒/擦伤，50 档），共用计划器与冷却。
/// 引导中遇到可交战威胁即中断（8s 冷却），由自卫接管；被打断时已缠上的绷带即为已消耗。
/// </summary>
internal sealed class FirstAidTask : CompanionTask
{
    private const float ApplyRange = 2.5f;
    private const float ChannelTime = 2.5f;
    private const float RetryCooldown = 4f;
    private const float InterruptedCooldown = 8f;

    private readonly bool _urgent;
    private readonly FirstAidPlanner _planner;

    private float _channel = -1f;
    private float _appliedDose;
    private Body? _target;
    private Limb? _limb;
    private Item? _supply;
    private WaterContainerItem? _fluid;
    private MedTask _task;
    private float _failCooldown;

    public FirstAidTask(CompanionBehavior companion, FirstAidPlanner planner, bool urgent)
        : base(companion, urgent ? "BleedFirstAid" : "CareFirstAid",
            urgent ? CompanionBands.UrgentCare : CompanionBands.Care,
            urgent ? CompanionBands.UrgentCare : CompanionBands.Defend,
            timeout: 20f, retryDelay: urgent ? 10f : 15f)
    {
        _urgent = urgent;
        _planner = planner;
        Cooldown = planner.Cooldown;
    }

    public override bool IsChanneling => _channel >= 0f;

    public override float Score()
    {
        var plan = _planner.Plan;
        if (!plan.IsValid || plan.Urgent != _urgent || !Owner.IsAlive) return 0f;
        // 待命时：出血包扎（生存）可离开锚点；其余护理仅当主人在锚点附近
        if (Owner.Distance > ApplyRange && !C.CanLeaveAnchorFor(Owner.Position!.Value, Band)) return 0f;
        return 1f;
    }

    public override TaskStatus Tick(float dt)
    {
        _failCooldown = _channel >= 0f ? InterruptedCooldown : 0f;
        if (!TryGetLiveOwner(out var player)) return TaskStatus.Failed;
        _failCooldown = 0f;
        var playerPos = (Vector2)player.transform.position;

        if (_channel >= 0f)
        {
            if (_target != player || _limb == null || _limb.dismembered ||
                Owner.Distance > ApplyRange + 0.5f || C.Defend.HasEngageableThreat)
            {
                _failCooldown = InterruptedCooldown;
                return TaskStatus.Failed;
            }

            C.StopMoving();
            C.FaceTarget(playerPos);
            _channel += dt;
            if (_task == MedTask.Bandage)
            {
                // 绷带任务：效果随引导进度按比例施加（夹板/消毒为完成时一次性结算）
                var dose = CompanionMedical.BandageDosePerWrap * Mathf.Clamp01(_channel / ChannelTime);
                CompanionMedical.ApplyBandageProgress(_limb, _supply, dose - _appliedDose);
                _appliedDose = dose;
            }
            if (_channel < ChannelTime) return TaskStatus.Running;

            var completed = _task switch
            {
                MedTask.Splint => CompanionMedical.ApplySplint(_limb, _supply),
                MedTask.Disinfect => CompanionMedical.ApplyDisinfect(_limb, _fluid),
                _ => true, // Bandage 效果已在引导中按剂量施加
            };
            C.Inventory.MarkDirty();
            if (completed)
            {
                C.GainAffection();
                C.Emotion.Notify(EmotionEventKind.FirstAidDone);
            }
            return TaskStatus.Succeeded;
        }

        // ── 接近阶段：计划每帧重算（伤情/物资变化即放弃，不进冷却） ──
        var plan = _planner.Plan;
        if (!plan.IsValid || plan.Urgent != _urgent) return TaskStatus.Failed;

        if (Owner.Distance > ApplyRange)
        {
            if (!C.CanLeaveAnchorFor(playerPos, Band)) return TaskStatus.Failed;
            C.SuspendHoldForTask();
            C.SetMoveTarget(playerPos);
            return TaskStatus.Running;
        }

        _target = player;
        _limb = plan.Limb;
        _supply = plan.Supply;
        _fluid = plan.Fluid;
        _task = plan.Task;
        _appliedDose = 0f;
        _channel = 0f;
        C.Dialogue.OnEvent("firstaid");
        C.ClearFirstAidRequest();
        DebugTools.NpcDbg.Log($"[Companion] #{Npc.GetInstanceID()} {Name} start {_task} on {_limb!.name}");
        return TaskStatus.Running;
    }

    protected override float CooldownFor(TaskExitReason reason) => reason switch
    {
        TaskExitReason.Succeeded => RetryCooldown,
        TaskExitReason.Failed => _failCooldown,
        TaskExitReason.Timeout => 0f, // 由仲裁器 RetryDelay 屏蔽
        _ => _channel >= 0f ? InterruptedCooldown : 0f,
    };

    /// <summary>
    /// 结束急救。绷带效果在引导中已按进度增量施加（"已缠上的部分即已消耗"），
    /// 这里不得再次结算剂量，否则被打断的包扎会生效两次（B3）。
    /// </summary>
    public override void Exit(TaskExitReason reason)
    {
        _channel = -1f;
        _appliedDose = 0f;
        _target = null;
        _limb = null;
        _supply = null;
        _fluid = null;
        _task = MedTask.Bandage;
        C.StopMoving();
    }
}
