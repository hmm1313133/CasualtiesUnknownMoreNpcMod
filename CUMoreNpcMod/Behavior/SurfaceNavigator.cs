using UnityEngine;

namespace CUMoreNpcMod.Behavior;

internal enum NavStatus
{
    /// <summary>正在执行计划（或搜索中），本帧 moveDir 已由导航器写入。</summary>
    Driving,
    /// <summary>完整计划执行到底。</summary>
    Arrived,
    /// <summary>新规划器本帧无法处理（不在地面段上/绳上/目标附近无段/无路冷却），调用方走旧管线。</summary>
    Unavailable,
    /// <summary>连续多次无路径或执行失败，调用方进入不可达协议。</summary>
    Unreachable,
}

/// <summary>
/// 行为层入口：输入序列规划（SurfacePlanner）+ 脚本回放执行（PlanExecutor）。
/// 跟随路径时不经过 NpcMotor 的反应式分支；反应式只留给直扑模式和本类返回 Unavailable 的场合。
///
/// 防卡死约定：
/// - 搜索跨帧增量推进；搜索期间若已有旧计划继续执行，否则朝目标水平方向走（不原地站着等）。
/// - NoPath / 执行失败只做有限次计数，之后交给上层不可达协议；上层复查时调 <see cref="ResetCounters"/> 重新给机会。
/// - 计划完成（Arrived）后立即标记重规划，目标移动后不会停在旧终点不动。
/// </summary>
internal sealed class SurfaceNavigator
{
    /// <summary>总开关（配置 Pathfinding.InputSequencePlanner）。</summary>
    public static bool Enabled = true;

    private const int NoPathLimit = 3;
    private const int ExecFailLimit = 4;
    private const int PartialRepeatLimit = 3;
    private const float NoPathRetry = 0.75f;
    private const float StaleTickGap = 0.25f;
    private const float SearchWalkAfter = 0.15f;

    private readonly Body _body;
    private readonly PlanExecutor _exec;
    private readonly SurfacePlanner _planner = new();
    private Vector2 _planTarget;
    private float _repathTimer;
    private bool _needReplan = true;
    private int _noPath, _execFails, _partialRepeats;
    private long _lastPartialGoal;
    private float _retryAt, _lastTick = -1f, _searchSince = -1f;

    public SurfaceNavigator(Body body)
    {
        _body = body;
        _exec = new PlanExecutor(body);
    }

    public bool IsCommitted => _exec.IsCommitted;
    public bool HasPlan => _exec.HasPlan;
    public PlanExecutor Executor => _exec;

    /// <summary>落地受伤容忍度（行为层每帧设置；1=默认）。</summary>
    public float RiskTolerance
    {
        get => _exec.RiskTolerance;
        set => _exec.RiskTolerance = value;
    }

    public void Clear()
    {
        _exec.Clear();
        _planner.Cancel();
        _needReplan = true;
        _searchSince = -1f;
    }

    /// <summary>调用方进入/退出不可达协议、切换状态时复位计数，重新给新规划器机会。</summary>
    public void ResetCounters()
    {
        _noPath = _execFails = _partialRepeats = 0;
        _retryAt = 0f;
    }

    public NavStatus Tick(Vector2 target, float dt, float driftThreshold, float repathInterval)
    {
        if (!Enabled || _body.rb == null) return NavStatus.Unavailable;

        // 中断过（Attack/Idle 期间未调用）：旧回放的帧号已失效
        if (_lastTick >= 0f && Time.time - _lastTick > StaleTickGap && !_exec.IsCommitted) Clear();
        _lastTick = Time.time;

        var pos = _body.rb.position;
        _repathTimer += dt;
        bool drift = _exec.HasPlan && _repathTimer >= repathInterval && Vector2.Distance(target, _planTarget) > driftThreshold;
        bool wantPlan = _needReplan || !_exec.HasPlan || drift || _planner.Active;

        if (wantPlan && !_exec.IsCommitted)
        {
            if (_body.currentClimbable != null || _body.inWater)
            {
                // 绳上起步/水中不在仿真模型内：交给旧管线（离绳落地后自然回到这里）
                Clear();
                return NavStatus.Unavailable;
            }
            if (!_body.grounded && _body.timeSinceGrounded > 0.2f && !_exec.HasPlan)
                return NavStatus.Unavailable; // 计划外的空中（被击飞等）

            if (Time.time < _retryAt && !_exec.HasPlan) return NavStatus.Unavailable;

            if (_body.grounded || _body.timeSinceGrounded <= 0.2f)
            {
                var r = _planner.Plan(_body, pos, target, out var plan, RiskTolerance);
                switch (r)
                {
                    case PlanResult.Budget:
                        if (_searchSince < 0f) _searchSince = Time.time;
                        if (!_exec.HasPlan)
                        {
                            // 搜索跨帧进行：先朝目标水平方向走（同段内一定安全：执行层不会自己走出段边缘外的空气）
                            SearchWalk(pos, target);
                            return NavStatus.Driving;
                        }
                        break; // 有旧计划：继续执行，下帧接着搜
                    case PlanResult.Found:
                    case PlanResult.Partial:
                        _searchSince = -1f;
                        if (r == PlanResult.Partial)
                        {
                            long gk = plan!.Goal.GeoKey;
                            _partialRepeats = gk == _lastPartialGoal ? _partialRepeats + 1 : 0;
                            _lastPartialGoal = gk;
                            if (_partialRepeats >= PartialRepeatLimit && plan.Steps.Count == 0)
                            {
                                // 已站在离目标最近的可达段上：交给上层不可达协议（2s 复查会重新给机会）
                                _partialRepeats = 0;
                                Clear();
                                return NavStatus.Unreachable;
                            }
                        }
                        else _partialRepeats = 0;
                        _exec.SetPlan(plan!);
                        _planTarget = target;
                        _repathTimer = 0f;
                        _needReplan = false;
                        _noPath = 0;
                        DebugTools.NpcDbg.Log($"[SurfaceNav] {_body.name} {plan}");
                        break;
                    case PlanResult.NoPath:
                        _searchSince = -1f;
                        Clear();
                        _retryAt = Time.time + NoPathRetry;
                        DebugTools.NpcDbg.Log($"[SurfaceNav] {_body.name} no path #{_noPath + 1} pos={pos} target={target}");
                        if (++_noPath >= NoPathLimit) { _noPath = 0; return NavStatus.Unreachable; }
                        return NavStatus.Unavailable;
                    default:
                        _searchSince = -1f;
                        Clear();
                        _retryAt = Time.time + NoPathRetry;
                        return NavStatus.Unavailable;
                }
            }
        }

        if (!_exec.HasPlan) return NavStatus.Unavailable;
        var st = _exec.Tick(dt);
        switch (st)
        {
            case ExecStatus.Arrived:
                _execFails = 0;
                _needReplan = true; // 目标会继续移动：下帧从当前位置重规划（同段时即时返回）
                return _exec.Plan!.Complete ? NavStatus.Arrived : NavStatus.Driving;
            case ExecStatus.Replan:
                _needReplan = true;
                return NavStatus.Driving;
            case ExecStatus.Failed:
                _needReplan = true;
                if (++_execFails >= ExecFailLimit)
                {
                    _execFails = 0;
                    Clear();
                    return NavStatus.Unreachable;
                }
                return NavStatus.Driving;
            default:
                if (_exec.Plan != null && _exec.CurrentStep == null && !_exec.IsCommitted) _execFails = 0;
                return NavStatus.Driving;
        }
    }

    private void SearchWalk(Vector2 pos, Vector2 target)
    {
        if (_searchSince >= 0f && Time.time - _searchSince < SearchWalkAfter)
        {
            _body.moveDir = Vector2.zero;
            return;
        }
        var span = SurfaceGraph.SpanUnderBody(pos);
        float dx = target.x - pos.x;
        sbyte dir = Mathf.Abs(dx) < 0.6f ? (sbyte)0 : dx > 0f ? (sbyte)1 : (sbyte)-1;
        // 只在当前段内移动，到段端就停：不在规划结果出来前自己走下悬崖
        if (span != null && dir != 0)
        {
            float edge = dir > 0 ? span.WorldXMax : span.WorldXMin;
            if ((edge - pos.x) * dir < 0.3f) dir = 0;
        }
        _body.moveDir = new Vector2(dir, 0f);
    }
}
