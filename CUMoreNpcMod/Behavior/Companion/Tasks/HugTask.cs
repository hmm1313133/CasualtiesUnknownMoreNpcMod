using CUMoreNpcMod.Behavior.Arbiter;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>
/// 拥抱（§3.2A 玩家主动 / §3.2B 伙伴邀请后玩家接受，40 档）：由请求驱动（TryByPlayer / RespondToInvite）。
/// 接近 15s 超时 → 双方定格抬臂 1.5s → 结算（120s 冷却）。
/// 崩溃（Crisis/Despair）期间拥抱是伙伴唯一响应的互动：被崩溃任务抢占时保留请求，由 BreakdownTask 继续驱动。
/// 拥抱姿态对玩家 Body 的直接写入（翻转/速度/位置校正）属已知联机限制（方案 §4.4）。
/// </summary>
internal sealed class HugTask : CompanionTask
{
    private const float AffectionGate = 10f;
    private const float ChannelTime = 1.5f;
    private const float HugCooldown = 120f;
    private const float Happiness = 8f;              // 对标原生商人拥抱(+2.5)，伙伴更亲密
    private const float OfferHappiness = 12f;        // §3.2B 伙伴主动（更强的干预）
    private const float DirtyRejectChance = 0.3f;    // 玩家 dirtyness>50 时被嫌弃概率
    private const float InviteTimeout = 12f;
    private const float InviteRetry = 30f;
    private const float ApproachTimeout = 15f;
    private const float PullStrength = 4f;

    private bool _requested;
    private bool _byCompanion;
    private bool _poseActive;
    private float _approachTimer;
    private float _channel;
    private bool _invitePending;
    private float _inviteTimer;

    public HugTask(CompanionBehavior companion)
        : base(companion, "Hug", CompanionBands.Social, CompanionBands.Care, timeout: 25f, retryDelay: 30f)
    {
        Cooldown = companion.Cooldowns.Create("hug");
        InviteRetryCooldown = companion.Cooldowns.Create("hug.inviteRetry");
    }

    public Cooldown InviteRetryCooldown { get; }

    /// <summary>拥抱已请求（接近或姿态中）。</summary>
    public bool IsRequested => _requested;

    public bool InvitePending => _invitePending;

    /// <summary>蹲姿/让位语义沿用重构前：请求存在期间即视为引导中。</summary>
    public override bool IsChanneling => _requested;

    public float CooldownRemaining => Cooldown!.Remaining;

    /// <summary>玩家主动拥抱（命令菜单调用）。返回 false = 被拒/不可用。</summary>
    public bool TryByPlayer()
    {
        if (C.Emotion.IsMindwiped || C.MindwipeInProgress) return false;
        if (C.Affection < AffectionGate || !Cooldown!.Ready || _requested || _invitePending) return false;
        if (!TryGetLiveOwner(out var player)) return false;

        // 致敬原生商人 dirtyness 判定：太脏小概率被嫌弃（无惩罚无 buff，不进冷却）
        if (player.dirtyness > 50f && Random.value < DirtyRejectChance)
        {
            C.Dialogue.OnEvent("hugdirty");
            return false;
        }
        _byCompanion = false;
        return Begin();
    }

    /// <summary>伙伴发出邀请（HugOfferTask）。</summary>
    public void OpenInvite()
    {
        _invitePending = true;
        _inviteTimer = InviteTimeout;
        Controller.NpcCommandMenu.OpenHugInvite(C);
        Plugin.Log.LogInfo($"[CompanionHug] #{Npc.GetInstanceID()} invite opened.");
    }

    /// <summary>邀请计时（伙伴 TickExtra 每帧调用）：超时关闭菜单并进入 30s 重试冷却。</summary>
    public void TickInvite(float dt)
    {
        if (!_invitePending || (_inviteTimer -= dt) > 0f) return;
        _invitePending = false;
        InviteRetryCooldown.Set(InviteRetry);
        Controller.NpcCommandMenu.CloseHugInvite(C);
    }

    /// <summary>清除邀请状态（跨层恢复，不操作菜单）。</summary>
    public void ResetInvite()
    {
        _invitePending = false;
        _inviteTimer = 0f;
    }

    /// <summary>玩家回应伙伴的主动拥抱邀请。</summary>
    public bool RespondToInvite(bool accept)
    {
        if (!_invitePending) return false;
        _invitePending = false;
        _inviteTimer = 0f;
        if (!accept)
        {
            InviteRetryCooldown.Set(InviteRetry);
            return true;
        }

        if (!TryGetLiveOwner(out var player) || C.Threats.Current != null)
        {
            Plugin.Log.LogWarning("[CompanionHug] Invite accepted but hug could not start: player unavailable or threat active.");
            return false;
        }
        _byCompanion = true;
        Plugin.Log.LogInfo($"[CompanionHug] Invite accepted; starting approach. dist={Vector2.Distance(NpcPos, player.transform.position):F2}");
        return Begin();
    }

    /// <summary>调试命令强制触发（跳过好感/冷却门槛）。</summary>
    public void DebugForce()
    {
        C.AbortTask(this);
        Cooldown!.Clear();
        _byCompanion = false;
        Begin();
    }

    private bool Begin()
    {
        C.SuspendHoldForTask();
        _approachTimer = ApproachTimeout;
        _channel = 0f;
        _poseActive = false;
        _requested = true;
        return true;
    }

    public override float Score() => _requested ? 1f : 0f;

    public override TaskStatus Tick(float dt) => TickCore(dt);

    /// <summary>由崩溃任务代为驱动（崩溃期间本任务无法赢得仲裁）。结束时自行清理。</summary>
    public TaskStatus TickEmbedded(float dt)
    {
        var status = TickCore(dt);
        if (status != TaskStatus.Running) Cleanup();
        return status;
    }

    private TaskStatus TickCore(float dt)
    {
        if (!_requested) return TaskStatus.Failed;
        if (!TryGetLiveOwner(out var player) || !Npc.alive || C.Threats.Current != null)
            return TaskStatus.Failed;

        var playerPos = (Vector2)player.transform.position;
        var dist = Vector2.Distance(NpcPos, playerPos);
        if (!_poseActive && dist > InteractRange)
        {
            _approachTimer -= dt;
            if (_approachTimer <= 0f)
            {
                Plugin.Log.LogWarning($"[CompanionHug] Approach timed out. dist={dist:F2}, npc={NpcPos}, player={playerPos}");
                return TaskStatus.Failed;
            }
            C.SetMoveTarget(playerPos);
            C.FaceTarget(playerPos);
            return TaskStatus.Running;
        }

        if (!_poseActive)
        {
            if (Mathf.Abs(playerPos.y - NpcPos.y) > 1.25f) return TaskStatus.Failed;
            _poseActive = true;
            Plugin.Log.LogInfo($"[CompanionHug] Pose started. dist={dist:F2}");
            FaceBodiesTowardsEachOther(player);
            PlayHugArms(Npc);
            PlayHugArms(player);
        }

        C.StopMoving();
        player.moveDir = Vector2.zero;
        if (Npc.rb != null) Npc.rb.velocity = Vector2.zero;
        if (player.rb != null) player.rb.velocity = Vector2.zero;
        // 避免 ArmsSwing 状态或角色重叠触发原生下蹲视觉。
        Npc.Stand(true);
        player.Stand(true);
        Npc.crouching = false;
        player.crouching = false;
        Npc.crouchAmount = 0f;
        player.crouchAmount = 0f;
        FaceBodiesTowardsEachOther(player);

        var dx = player.transform.position.x - Npc.transform.position.x;
        var side = Mathf.Sign(Mathf.Abs(dx) > 0.01f ? dx : (Npc.isRight ? 1f : -1f));
        // 保留约一个碰撞体宽度，不能拉到 0.7 格造成胶囊体重叠和挤压蹲姿。
        var correction = (dx - 1.6f * side) * Mathf.Clamp01(dt * PullStrength) * 0.5f;
        Npc.transform.position += new Vector3(correction, 0f, 0f);
        player.transform.position -= new Vector3(correction, 0f, 0f);

        _channel += dt;
        if (_channel < ChannelTime) return TaskStatus.Running;

        var byCompanion = _byCompanion;
        Cooldown!.Extend(HugCooldown); // 手动写入：崩溃任务代驱动时不经仲裁器退出
        CompanionMedical.ApplyPlayerHappiness(player, byCompanion ? OfferHappiness : Happiness);
        CompanionMedical.ClearSelfHarmBuildup(player);
        C.Emotion.Notify(EmotionEventKind.Hugged);
        C.GainAffection();
        C.Dialogue.OnEvent(byCompanion ? "hugcomfort" : "hug");
        Sound.Play("combine", player.transform.position);
        Plugin.Log.LogInfo($"[CompanionHug] Completed. initiator={(byCompanion ? "companion" : "player")}, happiness+={(byCompanion ? OfferHappiness : Happiness):F0}");
        return TaskStatus.Succeeded;
    }

    public override void Exit(TaskExitReason reason)
    {
        // 被崩溃任务抢占：拥抱是崩溃期间唯一的响应，保留请求由 BreakdownTask 继续驱动
        if (reason == TaskExitReason.Preempted && C.Emotion.Crisis != CompanionCrisisStage.None && !C.Emotion.IsMindwiped)
            return;
        Cleanup();
    }

    public override void Cancel() => Cleanup();

    private void Cleanup()
    {
        if (!_requested && !_poseActive) return;
        EndHugPose();
        _requested = false;
        _byCompanion = false;
        _channel = 0f;
        C.StopMoving();
    }

    private void EndHugPose()
    {
        if (!_poseActive) return;
        _poseActive = false;
        if (Npc.armsAnimator != null) Npc.armsAnimator.speed = 1f;
        var player = Owner.Body;
        if (player != null && player.armsAnimator != null) player.armsAnimator.speed = 1f;
    }

    private void FaceBodiesTowardsEachOther(Body player)
    {
        var dx = player.transform.position.x - Npc.transform.position.x;
        if (Mathf.Abs(dx) < 0.01f) dx = Npc.isRight ? 1f : -1f;

        // 不使用 FaceTarget：它带 ±1 格死区；拥抱时必须每帧精确锁定相反朝向。
        var npcShouldFaceRight = dx > 0f;
        if (Npc.isRight != npcShouldFaceRight) Npc.SwitchDir();
        var playerShouldFaceRight = !npcShouldFaceRight;
        if (player.isRight != playerShouldFaceRight) player.SwitchDir();
        // NPC 视线走 Intent（Apply 统一写入）；翻转与玩家侧写入属拥抱姿态的直接控制（Intent 只管本 NPC）
        C.LookAt(player.transform.position, LookPriority.Combat);
        player.targetLookPos = Npc.transform.position;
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
}

/// <summary>
/// 伙伴邀请拥抱（§3.2B，40 档）：主人明显低落（totalHappiness ≤ -50）、无威胁、12 格内且存在完整路径时，
/// 打开命令菜单的邀请项。本任务只负责发出邀请（一帧完成），拥抱本身由玩家接受后的 HugTask 执行。
/// 路径检查较贵，放在 Tick 中；不可达时 5s 内不再尝试。
/// </summary>
internal sealed class HugOfferTask : CompanionTask
{
    private const float TriggerMood = -50f;
    private const float InviteRange = 12f;
    private const float UnreachableRetry = 5f;

    private readonly HugTask _hug;

    public HugOfferTask(CompanionBehavior companion, HugTask hug)
        : base(companion, "HugOffer", CompanionBands.Social, CompanionBands.Care)
    {
        _hug = hug;
        Cooldown = companion.Cooldowns.Create("hugOffer.path");
        CooldownOnFail = UnreachableRetry;
    }

    public override float Score()
    {
        if (_hug.IsRequested || _hug.InvitePending || !_hug.InviteRetryCooldown.Ready || !_hug.Cooldown!.Ready) return 0f;
        if (Controller.NpcCommandMenu.IsOpen) return 0f;
        if (C.Emotion.IsMindwiped || C.MindwipeInProgress) return 0f;
        if (!Owner.IsAlive || Owner.Mood > TriggerMood || C.Threats.Current != null) return 0f;
        return Owner.Distance <= InviteRange ? 1f : 0f;
    }

    public override TaskStatus Tick(float dt)
    {
        if (!TryGetLiveOwner(out var player)) return TaskStatus.Failed;
        var npcPos = NpcPos;
        var playerPos = (Vector2)player.transform.position;
        // P3：与路径跟随同一规划器判定能否走到玩家身边；预算不够时下一帧再问（任务保持运行）
        switch (NavQuery.CanReach(Npc, npcPos, playerPos, 3f))
        {
            case NavQuery.Reach.Pending: return TaskStatus.Running;
            case NavQuery.Reach.No: return TaskStatus.Failed;
        }
        _hug.OpenInvite();
        return TaskStatus.Succeeded;
    }
}
