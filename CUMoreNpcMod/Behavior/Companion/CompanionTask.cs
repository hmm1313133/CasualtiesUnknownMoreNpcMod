using CUMoreNpcMod.Behavior.Arbiter;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>伙伴任务档位（行为层重构方案 §3.3）。高档无条件抢占低档（受护盾约束）。</summary>
internal static class CompanionBands
{
    public const int Evade = 100;       // 低血撤向主人/无枪躲长老刺背（仍在 Defend 内实现，按此档放行离开锚点）
    public const int UrgentCare = 90;   // 濒死输液、出血包扎
    public const int Intervention = 85;
    public const int Defend = 70;
    public const int SelfTreat = 65;    // 方案为 50；自身出血属生存需求，放在崩溃蜷缩之上
    public const int Breakdown = 60;
    public const int Care = 50;         // 夹板/消毒/擦伤
    public const int Social = 40;
    public const int NightWatch = 30;
    public const int Order = 10;
}

/// <summary>
/// 伙伴任务基类：持有伙伴行为引用，经其 protected internal 成员提交意图、读取黑板。
/// 运行态只存在于任务对象内部（取代 CompanionBehavior 中的 float=-1 哨兵与 CancelX 方法）。
/// </summary>
internal abstract class CompanionTask : NpcTask
{
    /// <summary>
    /// 近身交互距离：Body.col 为 BoxCollider2D，origColSize=(1.6,5.0)、edgeRadius=0.1，实际宽 1.8；
    /// NPC 与玩家默认保持碰撞（NpcPlayerCollision=true），两体中心距不可能小于 1.8。
    /// 任何"走到身边再引导"的任务都必须用 ≥1.8 的距离，否则永远无法开始。
    /// </summary>
    public const float InteractRange = 1.85f;

    protected readonly CompanionBehavior C;

    protected CompanionTask(CompanionBehavior companion, string name, int band, int shieldBand,
        float timeout = 0f, float retryDelay = 0f)
        : base(name, band, shieldBand, timeout, retryDelay)
    {
        C = companion;
    }

    protected CompanionOwnerView Owner => C.OwnerView;
    protected Body Npc => C.NpcBody;
    protected Vector2 NpcPos => C.NpcBody.transform.position;

    /// <summary>引导中（蹲姿演出、自疗让位判定用）。</summary>
    public virtual bool IsChanneling => false;

    /// <summary>主人当前存活时返回其 Body。</summary>
    protected bool TryGetLiveOwner(out Body owner)
    {
        owner = Owner.Body!;
        return Owner.IsAlive;
    }
}
