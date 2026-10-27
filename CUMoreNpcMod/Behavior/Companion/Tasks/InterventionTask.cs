using CUMoreNpcMod.Behavior.Arbiter;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>
/// 自残干预（§4，85 档，护盾 90）：由 SelfHarmerIntervenePatch 请求——紧急奔赴（×1.6 冲刺）→ 3s 抱住 → 结算。
/// 被救援/出血包扎抢占时保留目标，结束后继续奔赴；奔赴累计 30s 未完成即放弃。受击不放弃。
/// </summary>
internal sealed class InterventionTask : CompanionTask
{
    private const float HugTime = 3f;
    private const float Happiness = 15f;
    private const float GiveUpTime = 30f;
    private const float GuardDuration = 300f;

    private Body? _target;
    private float _channel = -1f;
    private float _timer;
    private bool _barked;
    private bool _suicideGrade;
    private bool _censored;

    public InterventionTask(CompanionBehavior companion)
        : base(companion, "Intervention", CompanionBands.Intervention, CompanionBands.UrgentCare)
    {
    }

    /// <summary>有待执行的干预（目标存活）。被抢占期间仍为 true（奔赴冲刺倍率、社交任务判定）。</summary>
    public bool Pending => _target != null && _target.alive;

    public override bool IsChanneling => _channel >= 0f;

    /// <summary>请求干预。返回 false = 已在奔赴或不可用。</summary>
    public bool Request(Body player, bool censored)
    {
        if (player == null || !player.alive || Pending) return false;
        _target = player;
        _censored = censored;
        _suicideGrade = player.totalHappiness <= -90f;
        _timer = 0f;
        _channel = -1f;
        _barked = false;
        Plugin.Log.LogInfo($"[Companion] #{Npc.GetInstanceID()} intervention requested (suicideGrade={_suicideGrade}).");
        return true;
    }

    public override float Score() => Pending ? 1f : 0f;

    public override TaskStatus Tick(float dt)
    {
        var player = _target;
        if (player == null) return TaskStatus.Failed;
        _timer += dt;
        if (!player.alive || _timer > GiveUpTime)
        {
            Plugin.Log.LogInfo($"[Companion] #{Npc.GetInstanceID()} intervention abandoned (alive={player.alive}, t={_timer:F0}s).");
            return TaskStatus.Failed;
        }

        var playerPos = (Vector2)player.transform.position;
        if (Vector2.Distance(NpcPos, playerPos) > InteractRange)
        {
            // 玩家移动/尚未到达：继续奔赴（引导进度作废重贴）
            _channel = -1f;
            _barked = false;
            C.SetMoveTarget(playerPos);
            return TaskStatus.Running;
        }

        C.StopMoving();
        C.FaceTarget(playerPos);
        if (!_barked)
        {
            _barked = true;
            // censorMood 开启时干预退化为普通安慰台词（§4 尊重审查设置）
            C.Dialogue.OnEvent(_censored ? "comfort" : (_suicideGrade ? "dontdie2" : "dontdie"));
            _channel = 0f;
        }
        _channel += dt;
        if (_channel < HugTime) return TaskStatus.Running;

        CompanionMedical.ApplyPlayerHappiness(player, Happiness);
        CompanionMedical.ClearSelfHarmBuildup(player);
        C.Emotion.Notify(EmotionEventKind.OwnerSelfHarm); // 伙伴最恐惧的事：Mood-25/Trauma+30
        if (_suicideGrade)
            C.StartGuard(GuardDuration); // 自杀档：事后 300s 守护（§4）
        return TaskStatus.Succeeded;
    }

    public override void Exit(TaskExitReason reason)
    {
        C.StopMoving();
        if (reason == TaskExitReason.Preempted)
        {
            // 让位于救援/包扎：保留目标，回来后重新抱住
            _channel = -1f;
            _barked = false;
            return;
        }
        Clear();
    }

    public override void Cancel() => Clear();

    private void Clear()
    {
        _target = null;
        _channel = -1f;
        _barked = false;
    }
}
