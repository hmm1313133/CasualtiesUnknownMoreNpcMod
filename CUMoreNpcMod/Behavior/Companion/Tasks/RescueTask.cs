using CUMoreNpcMod.Behavior.Arbiter;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>
/// 濒死救援（90 档）：主人濒死且伙伴带着能处理当前危险的物资时启动——必要时紧急传送到附近、走到身边；
/// 出血由 BleedFirstAid 接手（到达后本任务让出），失血 &lt;35 则 3s 输液 80ml（生理盐水/林格液/血液）。
/// 覆盖待命命令。引导中遇到可交战威胁即中断（8s 冷却）。
/// </summary>
internal sealed class RescueTask : CompanionTask
{
    private const float BloodVolumeThreshold = 35f;
    private const float ApplyRange = 2.5f;
    private const float ChannelTime = 3f;
    private const float RetryCooldown = 6f;
    private const float InterruptedCooldown = 8f;

    private float _channel = -1f;
    private WaterContainerItem? _fluid;
    private Limb? _limb;
    private float _failCooldown;

    public RescueTask(CompanionBehavior companion)
        : base(companion, "EmergencyRescue", CompanionBands.UrgentCare, CompanionBands.UrgentCare,
            timeout: 20f, retryDelay: 20f)
    {
        Cooldown = companion.Cooldowns.Create("rescue");
    }

    public override bool IsChanneling => _channel >= 0f;

    private bool NeedsBleedCare(Body owner) =>
        owner.totalBleedSpeed > CompanionMedical.MinBleed &&
        CompanionMedical.FindEmergencyBleedingLimb(owner) != null && C.Inventory.Bandage != null;

    private bool NeedsInfusion(Body owner) =>
        owner.bloodVolume < BloodVolumeThreshold && C.Inventory.Infusion != null;

    /// <summary>伙伴是否带着能处理主人当前危险的物资（自疗让位判定共用）。</summary>
    public bool HasSuppliesFor(Body owner) => NeedsBleedCare(owner) || NeedsInfusion(owner);

    public override float Score()
    {
        if (!Owner.IsCriticallyDying) return 0f;
        var owner = Owner.Body!;
        var bleed = NeedsBleedCare(owner);
        if (!bleed && !NeedsInfusion(owner)) return 0f;
        // 已在身边且主人在出血：交给 BleedFirstAid（同档，避免两者来回抢占）
        if (bleed && Owner.Distance <= ApplyRange) return 0f;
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
            if (_fluid == null || _limb == null || Owner.Distance > ApplyRange + 0.5f || C.Defend.HasEngageableThreat)
            {
                _failCooldown = InterruptedCooldown;
                return TaskStatus.Failed;
            }
            C.StopMoving();
            C.FaceTarget(playerPos);
            _channel += dt;
            if (_channel < ChannelTime) return TaskStatus.Running;

            if (!NpcKrokMpCompat.IsSpawnAuthority())
            {
                _failCooldown = RetryCooldown;
                return TaskStatus.Failed;
            }
            try
            {
                _fluid.Inject(_limb, NpcInventoryCache.InfusionDoseMl);
                NpcKrokMpCompat.QueueBodyHealthSync(_limb.body);
                Sound.Play("syringe", playerPos);
                C.GainAffection();
                C.Emotion.Notify(EmotionEventKind.FirstAidDone);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning($"[Companion] Emergency infusion failed: {ex.Message}");
            }
            C.Inventory.MarkDirty();
            return TaskStatus.Succeeded;
        }

        if (!player.isCriticallyDying || !HasSuppliesFor(player)) return TaskStatus.Failed;

        C.SuspendHoldForTask();
        C.CatchUp.TryEmergencyRescueTeleport(player);
        if (Vector2.Distance(NpcPos, playerPos) > ApplyRange)
        {
            C.SetMoveTarget(playerPos);
            return TaskStatus.Running;
        }

        // 到达：出血先包扎（BleedFirstAid 同帧接手），失血才输液
        if (NeedsBleedCare(player)) return TaskStatus.Failed;
        var fluid = C.Inventory.Infusion;
        if (player.bloodVolume >= BloodVolumeThreshold || fluid == null) return TaskStatus.Failed;
        var limb = player.limbs.Length > 1 ? player.limbs[1] : null;
        if (limb == null || limb.dismembered) return TaskStatus.Failed;

        _fluid = fluid;
        _limb = limb;
        _channel = 0f;
        C.Dialogue.OnEvent("firstaid");
        Plugin.Log.LogInfo($"[Companion] #{Npc.GetInstanceID()} emergency infusion started (blood={player.bloodVolume:F0}).");
        return TaskStatus.Running;
    }

    protected override float CooldownFor(TaskExitReason reason) => reason switch
    {
        TaskExitReason.Succeeded => RetryCooldown,
        TaskExitReason.Failed => _failCooldown,
        TaskExitReason.Timeout => 0f,
        _ => _channel >= 0f ? InterruptedCooldown : 0f,
    };

    public override void Exit(TaskExitReason reason)
    {
        _channel = -1f;
        _fluid = null;
        _limb = null;
        C.StopMoving();
        C.ReturnToDefaultState();
    }
}
