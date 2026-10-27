using System;

namespace CUMoreNpcMod.Behavior.Arbiter;

/// <summary>任务单帧执行结果。</summary>
public enum TaskStatus
{
    Running,
    Succeeded,
    Failed,
}

/// <summary>任务退出原因。</summary>
public enum TaskExitReason
{
    /// <summary>任务自行完成（Tick 返回 Succeeded）。</summary>
    Succeeded,
    /// <summary>任务自行放弃（Tick 返回 Failed：目标失效、接近失败、引导被打断等）。</summary>
    Failed,
    /// <summary>被更高档（或同档高分）任务抢占。</summary>
    Preempted,
    /// <summary>连续运行超过任务超时。</summary>
    Timeout,
    /// <summary>外部取消（命令、受击、崩溃开始、干预请求等，见 NpcTaskArbiter.Abort）。</summary>
    Aborted,
    /// <summary>仲裁器被整体重置（mindwipe、无主人、切换新旧链路等）。</summary>
    Reset,
}

/// <summary>
/// 行为任务（行为层重构方案 §3.1）：Score 判定是否适用 → Enter → 逐帧 Tick → Exit。
/// - <see cref="Score"/> 只在任务未运行时由仲裁器调用：≤0 = 不适用；>0 = 适用，同档内比较得分。
///   必须廉价（读 Blackboard/缓存）且不得产生行为副作用（台词、移动、改写状态）。
/// - <see cref="Enter"/> 在赢得仲裁后调用一次；<see cref="Tick"/> 每帧执行并返回状态；
///   非 Running 即退出。<see cref="Exit"/> 收到退出原因，负责清理本任务的全部运行态。
/// - 冷却：任务声明 <see cref="Cooldown"/> 与三类冷却时长，仲裁器在退出时统一写入、在评估前统一检查
///   （冷却表每帧无条件递减，见 <see cref="CooldownTable"/>）。
/// </summary>
public abstract class NpcTask
{
    protected NpcTask(string name, int band, int shieldBand, float timeout = 0f, float retryDelay = 0f)
    {
        Name = name;
        Band = band;
        ShieldBand = Math.Max(band, shieldBand);
        Timeout = timeout;
        RetryDelay = retryDelay;
    }

    public string Name { get; }

    /// <summary>优先级档：高档无条件抢占低档（受护盾约束）。</summary>
    public int Band { get; }

    /// <summary>运行中只允许档位 ≥ ShieldBand 的任务抢占（引导期护盾）。恒 ≥ Band。</summary>
    public int ShieldBand { get; }

    /// <summary>连续运行超过该秒数即强制退出（0 = 不限）。所有"接近"类任务的兜底。</summary>
    public float Timeout { get; }

    /// <summary>超时退出后的重试屏蔽时长。</summary>
    public float RetryDelay { get; }

    /// <summary>任务冷却（null = 无冷却）。冷却未就绪时仲裁器不评估本任务。</summary>
    public Cooldown? Cooldown { get; protected set; }

    /// <summary>自行完成后写入的冷却。</summary>
    public float CooldownOnSuccess { get; protected set; }

    /// <summary>自行放弃/超时后写入的冷却。</summary>
    public float CooldownOnFail { get; protected set; }

    /// <summary>被抢占/外部取消/重置后写入的冷却。</summary>
    public float CooldownOnInterrupt { get; protected set; }

    /// <summary>声明冷却（供委托式任务在构造后配置；子类可直接设置受保护属性）。</summary>
    public NpcTask UseCooldown(Cooldown cooldown, float onSuccess = 0f, float onFail = 0f, float onInterrupt = 0f)
    {
        Cooldown = cooldown;
        CooldownOnSuccess = onSuccess;
        CooldownOnFail = onFail;
        CooldownOnInterrupt = onInterrupt;
        return this;
    }

    /// <summary>任务是否处于运行态（Enter 之后、Exit 之前）。</summary>
    public bool IsActive { get; internal set; }

    /// <summary>赢得仲裁时的得分。</summary>
    public float EnterScore { get; internal set; }

    /// <summary>最近一次评估得分（调试）。</summary>
    public float LastScore { get; internal set; }

    internal float LastEvaluated = -1f;
    internal float BlockedUntil;
    internal int Order;

    /// <summary>启动评估（未运行时调用）：≤0 不适用；>0 适用。</summary>
    public abstract float Score();

    /// <summary>运行中的得分，供同档挑战者比较（默认 = 进入时得分）。</summary>
    public virtual float RunningScore => EnterScore;

    public virtual void Enter() { }

    public abstract TaskStatus Tick(float dt);

    public virtual void Exit(TaskExitReason reason) { }

    /// <summary>外部取消时清除尚未开始的挂起请求（例如已请求但尚未被选中的拥抱）。</summary>
    public virtual void Cancel() { }

    /// <summary>按退出原因给出冷却时长；在 Exit 之前调用，子类可据运行态细分（例如仅引导中被打断才进冷却）。</summary>
    protected virtual float CooldownFor(TaskExitReason reason) => reason switch
    {
        TaskExitReason.Succeeded => CooldownOnSuccess,
        TaskExitReason.Failed or TaskExitReason.Timeout => CooldownOnFail,
        _ => CooldownOnInterrupt,
    };

    internal float GetCooldownFor(TaskExitReason reason) => CooldownFor(reason);
}

/// <summary>委托式任务：用于逻辑简短、直接复用行为类方法的任务（Raider、基类通用任务）。</summary>
public sealed class DelegateTask : NpcTask
{
    private readonly Func<float> _score;
    private readonly Func<float, TaskStatus> _tick;
    private readonly Action? _enter;
    private readonly Action<TaskExitReason>? _exit;

    public DelegateTask(string name, int band, int shieldBand, Func<float> score, Func<float, TaskStatus> tick,
        Action? enter = null, Action<TaskExitReason>? exit = null, float timeout = 0f, float retryDelay = 0f)
        : base(name, band, shieldBand, timeout, retryDelay)
    {
        _score = score;
        _tick = tick;
        _enter = enter;
        _exit = exit;
    }

    public override float Score() => _score();
    public override void Enter() => _enter?.Invoke();
    public override TaskStatus Tick(float dt) => _tick(dt);
    public override void Exit(TaskExitReason reason) => _exit?.Invoke(reason);
}
