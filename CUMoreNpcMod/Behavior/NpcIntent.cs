using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 朝向意图优先级。同帧内高优先级覆盖低优先级，同级后写覆盖先写。
/// </summary>
public enum LookPriority : byte
{
    /// <summary>本帧无人指定朝向（保留执行层按移动方向写入的朝向）。</summary>
    None = 0,
    /// <summary>环境默认朝向：可见玩家时看向玩家（基类在无更高意图时填充）。</summary>
    Ambient = 10,
    /// <summary>行为/任务朝向：跟随看主人、急救面向伤员、守夜朝外、不可达协议面向目标。</summary>
    Task = 20,
    /// <summary>战斗朝向：瞄准/近战目标。</summary>
    Combat = 30,
}

/// <summary>
/// 行为层输出（行为层重构方案 §2）。行为代码只向这里提交意图，由 NpcBehaviorBase.Apply
/// 在 Tick 末尾一次性写入 Body，消除同帧多处直写 targetLookPos/moveDir 的互相覆盖。
///
/// - Move：跨帧持久（"走到某处直到到达或被取消"），由 SetMove/ClearMove 显式改写；
/// - Look/Crouch：逐帧重置，每帧由行为层重新提交。
/// </summary>
public sealed class NpcIntent
{
    /// <summary>默认到达判定半径（FollowPath 以此清除移动意图）。</summary>
    public const float DefaultArriveRadius = 2f;

    // ─── Move（持久） ───
    public bool HasMove { get; private set; }
    public Vector2 MoveTarget { get; private set; }
    public float ArriveRadius { get; private set; } = DefaultArriveRadius;

    // ─── Look（逐帧） ───
    public LookPriority LookPriority { get; private set; }
    public Vector2 LookPoint { get; private set; }
    /// <summary>是否要求按水平方向翻转身体朝向（FaceTarget 语义，带 ±1 格死区）。</summary>
    public bool LookFlip { get; private set; }

    // ─── Crouch（逐帧，null = 使用行为默认） ───
    public bool? Crouch { get; set; }

    public NpcIntent(Vector2 initialMoveTarget)
    {
        MoveTarget = initialMoveTarget;
    }

    /// <summary>输出快照（仲裁器抢占时保护获胜任务的本帧输出不被旧任务的 Cancel 清除）。</summary>
    internal readonly struct Snapshot
    {
        internal Snapshot(NpcIntent i)
        {
            HasMove = i.HasMove; MoveTarget = i.MoveTarget; ArriveRadius = i.ArriveRadius;
            LookPriority = i.LookPriority; LookPoint = i.LookPoint; LookFlip = i.LookFlip; Crouch = i.Crouch;
        }
        internal readonly bool HasMove;
        internal readonly Vector2 MoveTarget;
        internal readonly float ArriveRadius;
        internal readonly LookPriority LookPriority;
        internal readonly Vector2 LookPoint;
        internal readonly bool LookFlip;
        internal readonly bool? Crouch;
    }

    internal Snapshot Capture() => new(this);

    internal void Restore(in Snapshot s)
    {
        HasMove = s.HasMove; MoveTarget = s.MoveTarget; ArriveRadius = s.ArriveRadius;
        LookPriority = s.LookPriority; LookPoint = s.LookPoint; LookFlip = s.LookFlip; Crouch = s.Crouch;
    }

    /// <summary>每帧决策前调用：清空逐帧通道，Move 保持。</summary>
    public void BeginTick()
    {
        LookPriority = LookPriority.None;
        LookFlip = false;
        Crouch = null;
    }

    public void SetMove(Vector2 target, float arriveRadius = DefaultArriveRadius)
    {
        MoveTarget = target;
        ArriveRadius = arriveRadius;
        HasMove = true;
    }

    public void ClearMove()
    {
        HasMove = false;
        ArriveRadius = DefaultArriveRadius;
    }

    /// <summary>提交朝向意图；低于当前已提交优先级的请求被忽略。</summary>
    public void Look(Vector2 point, LookPriority priority, bool flip)
    {
        if (priority < LookPriority) return;
        LookPriority = priority;
        LookPoint = point;
        LookFlip = flip;
    }
}
