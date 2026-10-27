using CUMoreNpcMod.Behavior.Arbiter;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>
/// 崩溃进程接管（§5.1，60 档）：Crisis/Despair 时原地蜷缩，只响应拥抱（玩家发起的拥抱由本任务继续驱动）。
/// 崩溃刚开始（TickExtra 记录的边沿，被更高档任务推迟时顺延）取消一切医疗/社交任务并自语，此后每 20-40s 自语一次。
/// </summary>
internal sealed class BreakdownTask : CompanionTask
{
    private float _barkTimer;

    public BreakdownTask(CompanionBehavior companion)
        : base(companion, "Breakdown", CompanionBands.Breakdown, CompanionBands.Breakdown)
    {
    }

    private CompanionCrisisStage Crisis =>
        C.Emotion.IsMindwiped ? CompanionCrisisStage.None : C.Emotion.Crisis; // 麻木躯壳不再崩溃（§5.2）

    public override float Score() => Crisis != CompanionCrisisStage.None ? 1f : 0f;

    public override TaskStatus Tick(float dt)
    {
        if (Crisis == CompanionCrisisStage.None) return TaskStatus.Succeeded;

        // §5.1 例外：崩溃期间只响应安慰/拥抱——玩家发起的拥抱照常进行
        if (C.Hug.IsRequested)
        {
            C.Hug.TickEmbedded(dt);
            return TaskStatus.Running;
        }

        if (C.ConsumeCrisisOnset())
        {
            // 刚进入崩溃：中断一切主动行为（不急救、不跟随，§5.1）
            C.CancelAllTasks(includeIntervention: false);
            C.Dialogue.OnEvent("breakdown");
            _barkTimer = Random.Range(20f, 40f);
            Plugin.Log.LogInfo($"[Companion] #{Npc.GetInstanceID()} breakdown started ({Crisis}).");
        }

        // 原地蜷缩（KeepCrouchWhenStationary 复用蹲姿演出），每 20-40s 崩溃自语
        C.StopMoving();
        _barkTimer -= dt;
        if (_barkTimer <= 0f)
        {
            _barkTimer = Random.Range(20f, 40f);
            C.Dialogue.OnEvent("breakdown");
        }
        return TaskStatus.Running;
    }
}

/// <summary>
/// 守夜（§6.1，30 档，好感 ≥ 25）：主人睡眠时锚定其 3 格内、面向外侧警戒，感知范围 ×1.5；
/// 0.5s 检查一次感知扫描结果，发现任何可见动物或敌对 NPC 即唤醒主人。
/// 主人在被守护的睡眠中自然醒来 → 主人 happiness+5、伙伴 Mood+3。待命时不离开锚点。
/// </summary>
internal sealed class NightWatchTask : CompanionTask
{
    private const float AffectionGate = 25f;
    private const float AnchorDist = 3f;
    private const float ScanInterval = 0.5f;
    private const float SenseMultiplier = 1.5f;
    private const float WakeHappiness = 5f;

    private bool _threatWake;
    private float _scanTimer;

    public NightWatchTask(CompanionBehavior companion)
        : base(companion, "NightWatch", CompanionBands.NightWatch, CompanionBands.Social)
    {
    }

    private bool CanWatch =>
        !C.Emotion.IsMindwiped && C.Affection >= AffectionGate &&
        C.Emotion.Crisis == CompanionCrisisStage.None && !C.InSocialTask &&
        Owner.IsAlive && Owner.IsSleeping;

    public override float Score() => CanWatch ? 1f : 0f;

    public override void Enter()
    {
        _threatWake = false;
        _scanTimer = ScanInterval;
        C.Senses.RangeMultiplier = SenseMultiplier;
        Plugin.Log.LogInfo($"[Companion] #{Npc.GetInstanceID()} night watch started.");
    }

    public override TaskStatus Tick(float dt)
    {
        if (!CanWatch) return TaskStatus.Succeeded;
        var player = Owner.Body!;

        _scanTimer -= dt;
        if (_scanTimer <= 0f)
        {
            _scanTimer = ScanInterval;
            if (TryFindWatchThreat(out var threatPos))
            {
                _threatWake = true;
                try { player.WakeUp(); } // 原生惊醒方法（噩梦惊醒同款，Body.WakeUp）
                catch (System.Exception ex) { Plugin.Log.LogWarning($"[Companion] Watch wake failed: {ex.Message}"); }
                C.Dialogue.OnEvent("danger");
                Plugin.Log.LogInfo($"[Companion] #{Npc.GetInstanceID()} night watch woke owner (threat at {threatPos}).");
                return TaskStatus.Succeeded;
            }
        }

        // 锚定主人 3 格内，面向外围警戒；待命时（CanLeaveAnchorFor 对守夜档恒 false）原地朝外警戒
        var npcPos = NpcPos;
        var playerPos = (Vector2)player.transform.position;
        if (Owner.Distance > AnchorDist && C.CanLeaveAnchorFor(playerPos, Band))
        {
            C.SetMoveTarget(playerPos);
        }
        else
        {
            C.StopMoving();
            var outward = npcPos.x - playerPos.x;
            C.SetLookDirection(Mathf.Abs(outward) > 0.5f ? Mathf.Sign(outward) : (Npc.isRight ? 1f : -1f));
        }
        return TaskStatus.Running;
    }

    /// <summary>
    /// 守夜威胁：直接读感知扫描（守夜期间范围 ×1.5，动物 health≥0.5 + LOS，敌对 NPC + LOS），
    /// 不经威胁表的"8 格内/主动敌对"过滤——守夜要对任何靠近的活物警觉，但不应让自卫任务去追打被动动物。
    /// </summary>
    private bool TryFindWatchThreat(out Vector2 position)
    {
        var animals = C.Senses.VisibleAnimals;
        for (var i = 0; i < animals.Count; i++)
        {
            if (animals[i] == null || !NpcTargeting.IsAnimalAlive(animals[i])) continue;
            position = animals[i].transform.position;
            return true;
        }
        var npcs = C.Senses.VisibleNpcs;
        for (var i = 0; i < npcs.Count; i++)
        {
            if (npcs[i] == null || !npcs[i].IsAlive) continue;
            position = npcs[i].Body.transform.position;
            return true;
        }
        position = default;
        return false;
    }

    /// <summary>守夜结束结算：在被守护的睡眠中自然醒来 → 玩家 happiness+5、伙伴 Mood+3（§6.1）。</summary>
    public override void Exit(TaskExitReason reason)
    {
        C.Senses.RangeMultiplier = 1f;
        var player = Owner.Body;
        if (!_threatWake && player != null && player.alive && !player.sleeping)
        {
            CompanionMedical.ApplyPlayerHappiness(player, WakeHappiness); // "睡了个安稳觉"
            C.Emotion.ComfortedByOwner(3f);
            C.Dialogue.OnEvent("morning");
        }
        _threatWake = false;
    }
}

/// <summary>
/// 命令层执行（§3.4，10 档兜底，永远适用）：
/// Hold = 被任务挂起时走回锚点后恢复驻守，否则原地看向主人（不追赶不传送）；
/// Follow = 分级追赶/离屏传送 + 跟随滞后带（守护状态 3 格、焦虑时缩短 30%）；Rally = 限时贴身，到达即降级为 Follow。
/// </summary>
internal sealed class OrderTask : CompanionTask
{
    private const float FollowDist = 15f;
    private const float StopDist = 7f;
    private const float HoldReturnArriveDist = 2f;
    private const float RallyStopDist = 2.5f;
    private const float GuardFollowDist = 3f;

    public OrderTask(CompanionBehavior companion)
        : base(companion, "Order", CompanionBands.Order, CompanionBands.Order)
    {
    }

    public override float Score() => 1f;

    public override TaskStatus Tick(float dt)
    {
        var player = Owner.Body;
        if (player == null)
        {
            C.StopMoving();
            return TaskStatus.Running;
        }

        if (C.IsHolding)
        {
            if (C.HoldSuspended)
            {
                // 自动任务结束：走回锚点后恢复驻守
                if (Vector2.Distance(NpcPos, C.AnchorPoint) > HoldReturnArriveDist)
                {
                    C.EnterState(NpcState.Follow);
                    C.SetMoveTarget(C.AnchorPoint);
                    return TaskStatus.Running;
                }
                C.ResumeHold();
            }
            if (C.State != NpcState.Idle) C.EnterState(NpcState.Idle);
            C.StopMoving();
            C.SetLookAt(player.transform.position);
            return TaskStatus.Running;
        }

        if (C.State != NpcState.Follow) C.EnterState(NpcState.Follow);

        // 分级追赶/离屏传送（§5.6）
        C.CatchUp.Tick(dt, player);

        var dist = Owner.Distance;
        float followDist, stopDist;
        if (C.Order == CompanionOrderKind.Rally)
        {
            // 集合命令：限时贴到玩家身边，到达即结束
            followDist = RallyStopDist;
            stopDist = RallyStopDist;
            if (dist <= RallyStopDist) C.EndRally("arrived");
        }
        else if (C.GuardActive)
        {
            // §4 守护状态（自杀档干预后 300s）：跟随距离缩至 3 格，视线不离开玩家
            followDist = GuardFollowDist;
            stopDist = GuardFollowDist * 0.6f;
        }
        else if (C.Emotion.Tier == CompanionMoodTier.Anxious)
        {
            // §2.2：Anxious（焦虑）时跟随距离缩短 30%（贴得更紧）
            followDist = FollowDist * 0.7f;
            stopDist = StopDist * 0.7f;
        }
        else
        {
            followDist = FollowDist;
            stopDist = StopDist;
        }

        // 跟随滞后带：>followDist 追赶；≤stopDist 停下；中间带保持现状（防跟随抖动）
        if (dist > followDist)
        {
            C.SetMoveTarget(player.transform.position);
        }
        else if (dist <= stopDist)
        {
            C.StopMoving();
            C.SetLookAt(player.transform.position);
        }
        return TaskStatus.Running;
    }
}
