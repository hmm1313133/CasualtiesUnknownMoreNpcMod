using CUMoreNpcMod.Behavior.Arbiter;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>
/// "走到主人身边 → 引导 → 结算"类社交任务的公共骨架（安慰、递药）：
/// 接近 15s 超时或主人走出触发距离 ×1.5 即放弃（进入重试冷却）；引导期间面向主人。
/// </summary>
internal abstract class ApproachChannelTask : CompanionTask
{
    private const float ApproachTimeout = 15f;

    private float _approachTimer;
    private float _channel;

    protected ApproachChannelTask(CompanionBehavior companion, string name, float retryDelay)
        : base(companion, name, CompanionBands.Social, CompanionBands.Care, timeout: 25f, retryDelay: retryDelay)
    {
    }

    protected abstract float TriggerRange { get; }
    protected abstract float ChannelTime { get; }

    /// <summary>沿用重构前语义：任务运行期间（含接近）都算引导中（蹲姿、社交任务判定）。</summary>
    public override bool IsChanneling => IsActive;

    public override void Enter()
    {
        C.SuspendHoldForTask();
        _approachTimer = ApproachTimeout;
        _channel = 0f;
    }

    /// <summary>引导期间每帧额外校验（物资失效等）；返回 false 即放弃（无冷却）。</summary>
    protected virtual bool StillValid() => true;

    /// <summary>引导完成结算。</summary>
    protected abstract void Complete(Body player);

    public sealed override TaskStatus Tick(float dt)
    {
        if (!TryGetLiveOwner(out var player) || !StillValid()) return TaskStatus.Failed;
        var playerPos = (Vector2)player.transform.position;
        var dist = Owner.Distance;
        if (dist > InteractRange)
        {
            _approachTimer -= dt;
            if (_approachTimer <= 0f || dist > TriggerRange * 1.5f)
            {
                Plugin.Log.LogInfo($"[Companion{Name}] Abandoned approach. dist={dist:F2}, timedOut={_approachTimer <= 0f}");
                AbandonedApproach = true;
                return TaskStatus.Failed;
            }
            C.SetMoveTarget(playerPos);
            return TaskStatus.Running;
        }

        C.StopMoving();
        C.FaceTarget(playerPos);
        _channel += dt;
        if (_channel < ChannelTime) return TaskStatus.Running;
        Complete(player);
        return TaskStatus.Succeeded;
    }

    /// <summary>本次失败是否为接近失败（仅此情况写入重试冷却）。</summary>
    protected bool AbandonedApproach { get; private set; }

    protected abstract float SuccessCooldown { get; }
    protected abstract float RetryCooldown { get; }

    protected override float CooldownFor(TaskExitReason reason) => reason switch
    {
        TaskExitReason.Succeeded => SuccessCooldown,
        TaskExitReason.Failed when AbandonedApproach => RetryCooldown,
        _ => 0f,
    };

    public override void Exit(TaskExitReason reason)
    {
        AbandonedApproach = false;
        _channel = 0f;
        C.StopMoving();
    }
}

/// <summary>
/// 主动安慰（§3.1，40 档）：主人 totalHappiness ≤ -30、8 格内、好感 ≥ 10、无威胁 → 走近 2s 安慰：
/// happiness +6、打断自残倒计时。成功冷却 90s，接近失败冷却 30s。
/// </summary>
internal sealed class ComfortTask : ApproachChannelTask
{
    private const float TriggerMood = -30f;
    private const float AffectionGate = 10f;
    private const float Happiness = 6f;

    private bool _forced;

    public ComfortTask(CompanionBehavior companion) : base(companion, "Comfort", retryDelay: 30f)
    {
        Cooldown = companion.Cooldowns.Create("comfort");
    }

    protected override float TriggerRange => 8f;
    protected override float ChannelTime => 2f;
    protected override float SuccessCooldown => 90f;
    protected override float RetryCooldown => 30f;

    public override float Score()
    {
        if (_forced) return Owner.IsAlive ? 1f : 0f;
        if (C.Emotion.IsMindwiped || C.Affection < AffectionGate) return 0f;
        if (!Owner.IsAlive || Owner.Mood > TriggerMood) return 0f;
        if (C.Threats.Current != null) return 0f; // 有活跃威胁不安慰
        if (Owner.Distance > TriggerRange) return 0f;
        return C.CanLeaveAnchorFor(Owner.Position!.Value, Band) ? 1f : 0f;
    }

    public override void Enter()
    {
        _forced = false;
        base.Enter();
    }

    /// <summary>调试命令强制触发（跳过触发条件，保留结算路径）。</summary>
    public void DebugForce()
    {
        C.AbortTask(this);
        Cooldown!.Clear();
        _forced = true;
    }

    public override void Cancel() => _forced = false;

    protected override void Complete(Body player)
    {
        CompanionMedical.ApplyPlayerHappiness(player, Happiness);
        CompanionMedical.ClearSelfHarmBuildup(player); // §3.1：安慰清零 timeWasStill，打断自残倒计时
        C.Dialogue.OnEvent("comfort");
    }
}

/// <summary>
/// 抗抑郁药分享（§6.2 / P4-6，40 档）：主人 totalHappiness ≤ -40、12 格内、伙伴携带 ≥20ml 抗抑郁药 →
/// 走近 2s 递药。原生一剂语义：WaterContainerItem.Drink(player, 20, "pills") → TakeDose(100) + happiness+1。
/// 成功冷却 600s（防过量，原生过量阈值 currentAmount≥250≈2.5 剂），接近失败冷却 60s。
/// </summary>
internal sealed class MedShareTask : ApproachChannelTask
{
    private const float TriggerMood = -40f;
    private const float AffectionGate = 10f;

    private WaterContainerItem? _fluid;

    public MedShareTask(CompanionBehavior companion) : base(companion, "MedShare", retryDelay: 60f)
    {
        Cooldown = companion.Cooldowns.Create("medShare");
    }

    protected override float TriggerRange => 12f;
    protected override float ChannelTime => 2f;
    protected override float SuccessCooldown => 600f;
    protected override float RetryCooldown => 60f;

    public override float Score()
    {
        if (C.Emotion.IsMindwiped || C.Affection < AffectionGate) return 0f;
        if (!Owner.IsAlive || Owner.Mood > TriggerMood) return 0f;
        if (C.Threats.Current != null || Owner.Distance > TriggerRange) return 0f;
        if (!C.CanLeaveAnchorFor(Owner.Position!.Value, Band)) return 0f;
        return C.Inventory.Antidepressants != null ? 1f : 0f;
    }

    public override void Enter()
    {
        _fluid = C.Inventory.Antidepressants;
        base.Enter();
    }

    protected override bool StillValid() =>
        _fluid != null && _fluid.AmountOf("antidepressants") >= NpcInventoryCache.AntidepressantDoseMl;

    protected override void Complete(Body player)
    {
        if (NpcKrokMpCompat.IsSpawnAuthority() && _fluid != null)
        {
            try
            {
                _fluid.Drink(player, NpcInventoryCache.AntidepressantDoseMl, "pills");
                NpcKrokMpCompat.QueueBodyHealthSync(player);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning($"[Companion] MedShare failed: {ex.Message}");
            }
            C.Inventory.MarkDirty();
        }
        C.Dialogue.OnEvent("comfort_request");
    }

    public override void Exit(TaskExitReason reason)
    {
        _fluid = null;
        base.Exit(reason);
    }
}
