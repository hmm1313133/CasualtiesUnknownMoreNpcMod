using System;
using System.Collections.Generic;
using CUMoreNpcMod.Patches;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

internal enum ExecStatus
{
    Running,
    /// <summary>计划完成并停在 GoalX。</summary>
    Arrived,
    /// <summary>需要从当前位置重新规划（落到别的段、空中恢复落地等），不算执行失败。</summary>
    Replan,
    /// <summary>执行失败（被挡、超时、原生拒绝起跳），上层计入失败次数。</summary>
    Failed,
}

/// <summary>
/// 计划执行层：逐帧回放机动边的输入脚本，只做小幅闭环纠偏，不做任何"该不该跳"的地形判断。
///
///   Approach : 在起点段内走到 [LaunchXMin, LaunchXMax]，按 RequiredVx 调速（不足时先后退拉开助跑）
///   Launch   : 窗口内、速度达标、jumpCooldown ≤ 0 时执行 Script[0]（含 Jump()），记录 t0
///   Replay   : 第 i 个 FixedUpdate 应用 Script[i]；蹬墙帧等待贴墙最多 5 帧；抓绳帧校验 currentClimbable
///   Correct  : CorrectFromFrame 之后比较 Trajectory[i]，|dx|>0.2 朝轨迹加力，超阈值中止
///   Land     : 着地落在 To 上 → 下一步；落到其他段 → Replan（记一次边失败）
///   Recover  : 中止后从当前速度/位置仿真若干空中策略，选落点最好的回放；落地后 Replan
/// </summary>
internal sealed class PlanExecutor
{
    private enum Phase { Idle, Approach, Replay, Recover }

    private const float AbortErrX = 1.6f;
    private const float AbortErrY = 3.0f;
    private const float CoarseAbortErr = 4.5f;
    private const float CorrectDeadband = 0.2f;
    private const int WallWaitFrames = 5;
    private const float StepTimeout = 10f;
    private const float BlockedTimeout = 1.5f;
    private const int ReplayTimeoutFrames = 90;
    private const float MaxCommittedTime = 7f;
    private const float NoLandingWait = 2.5f;

    private readonly Body _body;
    private SurfacePlan? _plan;
    private int _idx;
    private Phase _phase;
    private Maneuver? _active;
    private float _t0;
    private int _shift, _lastIdx = -1, _lastJumpFrame = -1;
    private int _waitStartRaw = -1, _holdI;
    private bool _backingUp, _runningUp, _crouchEdge;
    private float _stepTimer, _blockedTimer, _committedTime, _noLandingTimer;

    public string LastEvent { get; private set; } = "";
    public float RiskTolerance = 1f;
    private Vector2 _launchOffset; // 实际起跳点相对脚本轨迹起点的偏移（窗口内任意点起跳都合法）

    public PlanExecutor(Body body) { _body = body; }

    public bool HasPlan => _plan != null;
    /// <summary>正在回放脚本（空中/绳上）：上层不得在此期间替换计划或切换模式。</summary>
    public bool IsCommitted => _phase is Phase.Replay or Phase.Recover;
    public SurfacePlan? Plan => _plan;
    public Maneuver? CurrentStep => _plan != null && _idx < _plan.Steps.Count ? _plan.Steps[_idx] : null;

    public void SetPlan(SurfacePlan plan)
    {
        _plan = plan;
        _idx = 0;
        _phase = Phase.Approach;
        ResetStep();
        _committedTime = 0f;
    }

    /// <summary>
    /// 计划外起步（绳上 / 被击飞在空中）：直接回放一条 Recover 脚本，落地后返回 Replan 交给正常规划。
    /// </summary>
    public void StartFree(Maneuver m, int bucket)
    {
        _plan = new SurfacePlan(new List<Maneuver>(), m.To, m.To, m.LandX, false, bucket);
        _idx = 0;
        ResetStep();
        _committedTime = 0f;
        if (m.Script.Length > 0 && m.Script[0].Jump)
        {
            _body.moveDir = new Vector2(m.Script[0].X, m.Script[0].MoveY);
            _body.endedJump = false;
            try { _body.Jump(); } catch { }
            _lastJumpFrame = 0;
        }
        Log($"free start -> {m.To} ({m.Script.Length}f)");
        BeginReplay(m);
    }

    public void Clear()
    {
        _plan = null;
        _phase = Phase.Idle;
        ResetStep();
        try { NpcNativeSuppressor.SetCrouchRequested(_body, false); } catch { }
    }

    private void ResetStep()
    {
        _active = null;
        _stepTimer = _blockedTimer = 0f;
        _backingUp = _runningUp = false;
        _shift = 0;
        _lastIdx = _lastJumpFrame = -1;
        _waitStartRaw = -1;
        _noLandingTimer = 0f;
        // _committedTime 不在这里清零：中止→空中恢复→再中止 必须累计到同一个硬上限
    }

    private void Log(string msg)
    {
        LastEvent = msg;
        DebugTools.NpcDbg.Log($"[PlanExec] {_body.name} {msg}");
    }

    public ExecStatus Tick(float dt)
    {
        if (_plan == null || _phase == Phase.Idle) return ExecStatus.Failed;
        var rb = _body.rb;
        if (rb == null) return ExecStatus.Failed;
        _body.endedJump = false; // NPC 永不松跳：物理模型就是单一抛物线（gravityScale 恒 1）
        var pos = rb.position;
        var vel = rb.velocity;
        if (_phase is Phase.Replay or Phase.Recover)
        {
            // 冲刺倍率下 actualMaxSpeed 高于档位值：空中"低于上限才加力"会比仿真多推。回放期间压回档位
            // （行为层 Apply 每帧重设 maxSpeed，这里的缩放不会累积）。
            if (_plan != null && SurfaceGraph.TryGetBucketParams(_plan.Bucket, out var bp))
            {
                float actual = _body.actualMaxSpeed;
                if (actual > bp.MaxSpeed * 1.02f) _body.maxSpeed *= bp.MaxSpeed / actual;
            }
            // 硬上限：回放/恢复阶段会阻塞上层所有模式切换，任何意外（落在别的 NPC/建筑上 grounded 不置位、
            // 进水、被卡在缝里）都不能让它无限持续
            _committedTime += dt;
            // 液体已进入仿真模型（浮力/阻尼/水中可跳），入水不再强制退出回放
            if (_committedTime > MaxCommittedTime)
            {
                Log($"committed bailout t={_committedTime:F1}s water={_body.inWater} step={_active}");
                if (_active != null && _active.Kind != ManeuverKind.Recover) SurfaceGraph.RecordOutcome(_active, false);
                _phase = Phase.Approach;
                ResetStep();
                _body.moveDir = Vector2.zero;
                return ExecStatus.Failed;
            }
            return TickReplay(pos, vel);
        }
        return TickApproach(dt, pos, vel);
    }

    // ───────────────────────── Approach ─────────────────────────

    private ExecStatus TickApproach(float dt, Vector2 pos, Vector2 vel)
    {
        var plan = _plan!;
        SurfaceGraph.TryGetBucketParams(plan.Bucket, out var p);
        if (_body.currentClimbable != null) { Log("on rope outside plan"); return ExecStatus.Replan; }

        var cur = CurrentStep;
        _crouchEdge = cur != null && cur.CrouchLaunch; // 蹲姿起跳的边：助跑阶段就提前蹲下（蹲姿最高速只有一半）
        var under = SurfaceGraph.SpanUnderBody(pos);
        if (!_body.grounded)
        {
            if (cur != null && cur.Kind == ManeuverKind.WalkOff && WalkOffLifted(cur, pos))
            {
                SurfaceGraph.StatLaunches++;
                SurfaceGraph.NoteLaunch(cur);
                BeginReplay(cur);
                return ExecStatus.Running;
            }
            // ±1 台阶下落等短暂离地仍在段上；真正掉出段才进入空中恢复
            if (under == null && _body.timeSinceGrounded > 0.2f)
            {
                _committedTime = 0f; // 计划外离地：开始新的空中段
                return BeginRecover(pos, cur);
            }
            return ExecStatus.Running;
        }

        _stepTimer += dt;
        if (_stepTimer > StepTimeout) { Log($"step timeout {cur}"); return ExecStatus.Failed; }

        if (cur == null)
        {
            // 终段：在目标段内走到 GoalX
            if (under != null && !under.SameAs(plan.Goal)) { Log($"final off goal {under}"); return ExecStatus.Replan; }
            float dx = plan.GoalX - pos.x;
            if (Mathf.Abs(dx) < 0.6f) { Drive(0, pos); return ExecStatus.Arrived; }
            return Drive(dx > 0f ? (sbyte)1 : (sbyte)-1, pos, vel, dt);
        }

        if (under != null && !under.SameAs(cur.From))
        {
            // 原生 StepUp 提前完成 Walk 边、或被推到了后续步骤的起点：直接对齐
            for (int j = _idx; j < plan.Steps.Count; j++)
            {
                if (under.SameAs(plan.Steps[j].To)) { _idx = j + 1; ResetStep(); return ExecStatus.Running; }
                if (j > _idx && under.SameAs(plan.Steps[j].From)) { _idx = j; ResetStep(); return ExecStatus.Running; }
            }
            Log($"off plan: on {under}, expected {cur.From}");
            return ExecStatus.Replan;
        }

        switch (cur.Kind)
        {
            case ManeuverKind.Walk:
                return Drive(cur.Dir, pos, vel, dt);
            case ManeuverKind.WalkOff:
                return ApproachWalkOff(cur, pos, vel, in p, dt);
            default:
                return ApproachLaunch(cur, pos, vel, in p, dt);
        }
    }

    private static bool WalkOffLifted(Maneuver m, Vector2 pos)
    {
        float edgeX = m.Dir > 0 ? m.From.WorldXMax : m.From.WorldXMin;
        return (pos.x - edgeX) * m.Dir >= ManeuverGen.WalkOffLiftMargin - 0.15f;
    }

    private ExecStatus ApproachWalkOff(Maneuver m, Vector2 pos, Vector2 vel, in NpcTraversalSim.Params p, float dt)
    {
        sbyte d = m.Dir;
        if (m.VxTol < p.MaxSpeed * 0.5f)
        {
            // 该边要求接近满速离地：助跑距离不够先后退
            float edgeX = d > 0 ? m.From.WorldXMax : m.From.WorldXMin;
            float runway = SurfaceGraph.RunwayFor(_plan!.Bucket, m.RequiredVx);
            float need = runway + 0.5f;
            // 身体真正能退到的最远处（段端外紧邻实心格时比格中心少 0.4）
            float lim = ManeuverGen.ReachLimit(m.From, (sbyte)-d);
            float avail = Mathf.Max(0f, d > 0 ? edgeX - lim : lim - edgeX) + ManeuverGen.WalkOffLiftMargin;
            // 从最远处助跑到离地点也跑不出所需速度、现在速度又不够：这条边不可能完成，直接判失败重规划
            if (!_runningUp && runway > avail && vel.x * d < Mathf.Abs(m.RequiredVx) - m.VxTol)
                return FailRunup(m, pos, runway, avail);
            float haveV = vel.x * d > 0f ? SurfaceGraph.RunwayFor(_plan!.Bucket, vel.x) : 0f;
            if (vel.x * d < Mathf.Abs(m.RequiredVx) - m.VxTol
                && NeedsStandingSpeed(m.RequiredVx, m.VxTol, in p)
                && CrouchOnRunup(m.From, edgeX, d, Mathf.Max(0f, runway - haveV) + 0.5f))
                return FailRunup(m, pos, runway, avail, "run-up blocked by low ceiling");

            if (_backingUp)
            {
                float startX = m.From.ClampWorldX(edgeX - d * need);
                startX = d > 0 ? Mathf.Max(startX, lim) : Mathf.Min(startX, lim);
                if ((pos.x - startX) * d <= 0.05f || AtSpanEnd(m.From, pos.x, (sbyte)-d)) { _backingUp = false; _runningUp = true; }
                else return Drive((sbyte)-d, pos, vel, dt);
            }
            else if (!_runningUp)
            {
                float remain = (edgeX - pos.x) * d + 1.2f;
                if (vel.x * d < Mathf.Abs(m.RequiredVx) - m.VxTol && remain < need) { _backingUp = true; return Drive((sbyte)-d, pos, vel, dt); }
                _runningUp = true;
            }
        }
        return Drive(d, pos, vel, dt);
    }

    /// <summary>身体中心是否已退到段在 dir 方向上能到达的极限（考虑半宽，见 ManeuverGen.ReachLimit）。</summary>
    private static bool AtSpanEnd(Span s, float x, sbyte dir)
    {
        float lim = ManeuverGen.ReachLimit(s, dir);
        return dir > 0 ? x >= lim - 0.1f : x <= lim + 0.1f;
    }

    /// <summary>该边是否需要站立速度：蹲姿最高速只有一半（Body 589），蹲着永远达不到。</summary>
    private static bool NeedsStandingSpeed(float req, float tol, in NpcTraversalSim.Params p)
        => p.MaxSpeed > 0.1f && Mathf.Abs(req) - tol > p.MaxSpeed * 0.5f + 1e-3f;

    /// <summary>
    /// 最后 runway 长度的助跑路径上是否存在强制蹲姿位置（站姿上半身盒与地形重叠，Body 3670）。
    /// 身体进入这种位置就被钳到半速，从这里到窗口前沿跑不出所需速度。
    /// </summary>
    private static bool CrouchOnRunup(Span from, float front, sbyte d, float runway)
    {
        float back = front - d * Mathf.Max(runway, 0.5f);
        // 不越过身体能退到的极限：再往后是墙，不属于助跑路径
        float lim = ManeuverGen.ReachLimit(from, (sbyte)-d);
        back = d > 0 ? Mathf.Max(back, lim) : Mathf.Min(back, lim);
        float x0 = Mathf.Min(back, front), x1 = Mathf.Max(back, front);
        for (float x = x0; x <= x1 + 1e-3f; x += 0.5f)
            if (NpcTraversalSim.ForcedCrouch(from.BodyCenterAt(x))) return true;
        return false;
    }

    /// <summary>
    /// 窗口 [near, far] 内是否**没有任何**起跳点能凑出干净的助跑段。
    /// 窗口内任意点都可以起跳：近端被低顶压住时，身体仍可能越过它、在窗口后段重新加速。
    /// </summary>
    private static bool CrouchBlocksWindow(Span from, float near, float far, sbyte d, float need)
    {
        for (float xw = near; d > 0 ? xw <= far + 1e-3f : xw >= far - 1e-3f; xw += d * 0.25f)
            if (!CrouchOnRunup(from, xw, d, need)) return false;
        return true;
    }

    private ExecStatus ApproachLaunch(Maneuver m, Vector2 pos, Vector2 vel, in NpcTraversalSim.Params p, float dt)
    {
        float x = pos.x, vx = vel.x;
        float lo = m.LaunchXMin, hi = m.LaunchXMax, c = m.LaunchCenter;
        float req = m.RequiredVx, tol = m.VxTol;
        bool inWin = x >= lo - 0.05f && x <= hi + 0.05f;
        bool vOk = Mathf.Abs(vx - req) <= tol;
        if (inWin && vOk && _body.jumpCooldown <= 0f) return Launch(m);

        if (Mathf.Abs(req) < 0.1f * p.MaxSpeed)
        {
            // 静止起跳：走到窗口中心再刹停。地面阻尼每帧 1-slowdown*leg，停车距离约 v*dt/(slowdown*leg)，
            // 全速冲向窗口中心必然冲过窄窗口（实测 35% 的空中边窗口宽度 < 0.25），
            // 所以按"剩余距离还刹得住"限速：刹不住就松手靠阻尼减速，刹得住才继续推。
            if (!inWin)
            {
                float gap = c - x;
                sbyte dir = gap > 0f ? (sbyte)1 : (sbyte)-1;
                float vToward = vx * dir;
                float stopDist = Mathf.Max(0f, vToward) * NpcTraversalSim.Dt
                                 / Mathf.Max(0.05f, p.SlowdownAmount * p.LegSpeedMult);
                if (vToward > 0f && stopDist >= Mathf.Abs(gap) - 0.02f) { Drive(0, pos); return ExecStatus.Running; }
                return Drive(dir, pos, vel, dt);
            }
            Drive(0, pos);
            return ExecStatus.Running;
        }

        sbyte d = req > 0f ? (sbyte)1 : (sbyte)-1;
        float front = d > 0 ? hi : lo;
        int bucket = _plan!.Bucket;
        float runway = SurfaceGraph.RunwayFor(bucket, req);
        float lim = ManeuverGen.ReachLimit(m.From, (sbyte)-d);
        float avail = Mathf.Max(0f, d > 0 ? front - lim : lim - front);
        // 从最远处助跑到窗口前沿也跑不出所需速度、现在速度又不够：这条边不可能完成
        if (!_runningUp && runway > avail && vx * d < Mathf.Abs(req) - tol)
            return FailRunup(m, pos, runway, avail);
        // 蹲姿限速：需要站立速度的边，助跑被低顶压住就永远跑不出所需速度（静态不可能，直接快速失败）。
        // 窗口是"进入即起跳"，所以只需要跑到窗口近端：近端之前的助跑段有强制蹲姿格就已不可能。
        float near = d > 0 ? lo : hi;
        float haveV = vx * d > 0f ? SurfaceGraph.RunwayFor(bucket, vx) : 0f; // 当前速度已经跑出来的距离
        if (vx * d < Mathf.Abs(req) - tol
            && NeedsStandingSpeed(req, tol, in p)
            && CrouchBlocksWindow(m.From, near, front, d, Mathf.Max(0f, runway - haveV) + 0.3f))
            return FailRunup(m, pos, runway, avail, "run-up blocked by low ceiling");

        if (_backingUp)
        {
            float need = runway + 0.3f;
            float startX = m.From.ClampWorldX(c - d * need);
            startX = d > 0 ? Mathf.Max(startX, lim) : Mathf.Min(startX, lim);
            if ((x - startX) * d <= 0.05f || AtSpanEnd(m.From, x, (sbyte)-d)) { _backingUp = false; _runningUp = true; }
            else return Drive((sbyte)-d, pos, vel, dt);
        }
        if ((x - front) * d > 0.05f)
        {
            _backingUp = true; // 冲过窗口：退回去重新助跑
            _runningUp = false;
            return Drive((sbyte)-d, pos, vel, dt);
        }
        if (!_runningUp)
        {
            float remain = (front - x) * d;
            float have = vx * d > 0f ? SurfaceGraph.RunwayFor(bucket, vx) : 0f;
            if (SurfaceGraph.RunwayFor(bucket, req) - have > remain + 0.2f)
            {
                _backingUp = true;
                return Drive((sbyte)-d, pos, vel, dt);
            }
            _runningUp = true;
        }
        // 速度控制：低于目标就加力，高于目标松手靠阻尼减速
        bool push = vx * d < Mathf.Abs(req) - tol * 0.3f;
        return Drive(push ? d : (sbyte)0, pos, vel, dt);
    }

    private ExecStatus Launch(Maneuver m)
    {
        var f0 = m.Script.Length > 0 ? m.Script[0] : default;
        _body.moveDir = new Vector2(f0.X, f0.MoveY);
        // 蹲姿起跳的边在助跑阶段就已预蹲；空中预蹲的边从脚本第 0 帧开始请求蹲姿
        try { NpcNativeSuppressor.SetCrouchRequested(_body, m.CrouchLaunch || f0.Crouch); } catch { }
        if (f0.Jump)
        {
            _body.endedJump = false;
            try { _body.Jump(); } catch { }
            if (_body.jumpCooldown <= 0f)
            {
                // Body.Jump 提前 return（!standing / forceWalk / !movingAllowed 等）
                SurfaceGraph.StatRejected++;
                Log($"launch rejected {m}");
                return ExecStatus.Failed;
            }
            _lastJumpFrame = 0;
        }
        SurfaceGraph.StatLaunches++;
        SurfaceGraph.NoteLaunch(m);
        BeginReplay(m);
        return ExecStatus.Running;
    }

    private void BeginReplay(Maneuver m)
    {
        int lastJump = _lastJumpFrame;
        if (m.Kind != ManeuverKind.Recover) _committedTime = 0f; // 从地面新起跳/走出：新的空中段
        _active = m;
        _phase = m.Kind == ManeuverKind.Recover ? Phase.Recover : Phase.Replay;
        _t0 = Time.fixedTime;
        _shift = 0;
        _lastIdx = 0;
        _waitStartRaw = -1;
        _lastJumpFrame = lastJump;
        var rb = _body.rb;
        _launchOffset = m.Trajectory.Length > 0 && rb != null ? rb.position - m.Trajectory[0] : Vector2.zero;
        DebugTools.NpcDbg.Log($"[PlanExec] {_body.name} replay {m} offset={_launchOffset}");
    }

    // ───────────────────────── Replay / Correct / Land ─────────────────────────

    private ExecStatus TickReplay(Vector2 pos, Vector2 vel)
    {
        var m = _active;
        bool onRope = _body.currentClimbable != null;
        // 蹲姿起跳的边全程保持蹲姿（仿真按固定半高跑，站起会撞进低顶）；
        // 其余边按脚本逐帧请求蹲姿（空中预蹲），脚本耗尽后沿用最后一帧的请求
        if (m == null) { try { NpcNativeSuppressor.SetCrouchRequested(_body, false); } catch { } }
        if (m == null)
        {
            // 无可用恢复策略：松手等落地后重规划；速度近零却不 grounded（卡在 NPC/建筑上）也视为落地
            _body.moveDir = Vector2.zero;
            _noLandingTimer = Mathf.Abs(vel.y) < 0.3f ? _noLandingTimer + Time.deltaTime : 0f;
            if (_body.grounded || onRope || _noLandingTimer > 0.3f || _committedTime > NoLandingWait)
            {
                _phase = Phase.Approach;
                ResetStep();
                return ExecStatus.Replan;
            }
            return ExecStatus.Running;
        }

        int raw = Mathf.RoundToInt((Time.fixedTime - _t0) / NpcTraversalSim.Dt);
        int i = _waitStartRaw >= 0 ? _holdI : Mathf.Max(0, raw - _shift);
        if (m.Script.Length > 0)
        {
            bool wantCrouch = m.CrouchLaunch || m.Script[Mathf.Min(i, m.Script.Length - 1)].Crouch;
            try { NpcNativeSuppressor.SetCrouchRequested(_body, wantCrouch); } catch { }
        }

        if (i < m.Script.Length)
        {
            var inp = m.Script[i];

            // 跳帧补偿：渲染帧率低于物理帧率时可能跨过脚本里的 Jump 帧
            int jumpFrame = -1;
            for (int k = Mathf.Max(1, _lastIdx + 1); k <= i; k++)
                if (m.Script[k].Jump && k != _lastJumpFrame) { jumpFrame = k; break; }
            if (inp.Jump && i > 0 && i != _lastJumpFrame) jumpFrame = i;

            if (jumpFrame > 0)
            {
                bool isWall = Array.IndexOf(m.WallJumpFrames, jumpFrame) >= 0;
                if (isWall)
                {
                    bool ready = (_body.slidingLeft || _body.slidingRight
                                  || _body.timeSinceSlidLeft < 0.21f || _body.timeSinceSlidRight < 0.21f)
                                 && _body.jumpCooldown <= 0f;
                    if (!ready)
                    {
                        if (_waitStartRaw < 0) { _waitStartRaw = raw; _holdI = jumpFrame; }
                        if (raw - _waitStartRaw <= WallWaitFrames)
                        {
                            sbyte press = m.Script[Mathf.Max(0, jumpFrame - 1)].X;
                            _body.moveDir = new Vector2(press, 0f);
                            return ExecStatus.Running;
                        }
                        return Abort(pos, "wall contact missing");
                    }
                    if (_waitStartRaw >= 0) { _shift = raw - _holdI; _waitStartRaw = -1; }
                }
                else if (!onRope && m.Kind != ManeuverKind.Recover)
                {
                    // 非蹬墙的段内起跳只有两种：离绳跳、水中跳（游泳）
                    bool wet = _body.bodyAffect != null && _body.bodyAffect.wasWater;
                    if (!wet) return Abort(pos, "mid-air jump needs rope or water");
                }

                _body.moveDir = new Vector2(m.Script[jumpFrame].X, m.Script[jumpFrame].MoveY);
                _body.endedJump = false;
                try { _body.Jump(); } catch { }
                _lastJumpFrame = jumpFrame;
                if (_body.jumpCooldown <= 0f) return Abort(pos, $"jump rejected at f{jumpFrame}");
                i = jumpFrame;
                onRope = _body.currentClimbable != null;
            }
            _lastIdx = Mathf.Max(_lastIdx, i);

            // 抓绳校验
            if (m.GrabFrame >= 0 && i > m.GrabFrame + 8 && (m.ReleaseFrame < 0 || i < m.ReleaseFrame) && !onRope)
                return Abort(pos, "rope grab missed");

            float x = inp.X;
            if (!onRope && m.Trajectory.Length > 0)
            {
                // 窗口内偏离采样点起跳时，开环回放的轨迹整体平移（ComputeWindow 已验证平移后仍落在 To 上）
                var exp = m.Trajectory[Mathf.Min(i, m.Trajectory.Length - 1)] + _launchOffset;
                var err = exp - pos;
                if (i >= m.CorrectFromFrame)
                {
                    if (Mathf.Abs(err.x) > AbortErrX || Mathf.Abs(err.y) > AbortErrY)
                        return Abort(pos, $"drift f{i} err={err}");
                    if (Mathf.Abs(err.x) > CorrectDeadband) x = Mathf.Sign(err.x);
                }
                else if (err.magnitude > CoarseAbortErr)
                {
                    return Abort(pos, $"coarse drift f{i} err={err}");
                }
            }
            _body.moveDir = new Vector2(x, inp.MoveY);
            _body.targetLookPos = new Vector3(pos.x + (x != 0f ? x : m.Dir) * 5f, pos.y, 0f);
        }
        else
        {
            sbyte tail = m.Script.Length > 0 ? m.Script[m.Script.Length - 1].X : (sbyte)0;
            _body.moveDir = new Vector2(tail, 0f);
            if (i > m.Script.Length + ReplayTimeoutFrames) return Abort(pos, "replay timeout");
        }

        if (_body.grounded && !onRope && i > 2 && vel.y <= 0.5f) return Land(m, pos);
        return ExecStatus.Running;
    }

    private ExecStatus Land(Maneuver m, Vector2 pos)
    {
        var under = SurfaceGraph.SpanUnderBody(pos);
        _phase = Phase.Approach;
        if (m.Kind == ManeuverKind.Recover)
        {
            SurfaceGraph.StatRecovered++;
            ResetStep();
            Log($"recovered on {under}");
            return ExecStatus.Replan;
        }
        if (under != null && under.SameAs(m.To))
        {
            SurfaceGraph.RecordOutcome(m, true);
            SurfaceGraph.StatSuccess++;
            SurfaceGraph.NoteSuccess(m);
            _idx++;
            ResetStep();
            return ExecStatus.Running;
        }
        SurfaceGraph.RecordOutcome(m, false);
        SurfaceGraph.StatWrongSpan++;
        SurfaceGraph.NoteWrongSpan(m);
        Log($"landed on {under?.ToString() ?? "?"} instead of {m.To} via {m}");
        ResetStep();
        return ExecStatus.Replan;
    }

    /// <summary>
    /// 助跑距离不够且当前速度也不够：这条边从现在起不可能完成。
    /// 记一次失败；同一条边连续 <see cref="SurfaceGraph.RunupBanThreshold"/> 次才封禁若干秒（单次失败多半只是当时速度不够），
    /// 该边一旦成功立即解封。返回 Failed——不去顶墙等 BlockedTimeout。
    /// 返回 Failed 而不是 Replan：Replan 在上层不计数，缺替代边时会每帧重规划空转；
    /// Failed 会计入 ExecFailLimit，连续多次后上层转不可达协议。
    /// </summary>
    private ExecStatus FailRunup(Maneuver m, Vector2 pos, float need, float avail, string reason = "run-up impossible")
    {
        SurfaceGraph.RecordOutcome(m, false);
        SurfaceGraph.StatAborted++;
        SurfaceGraph.NoteAborted(m);
        bool banned = SurfaceGraph.NoteRunupFail(m);
        Log($"{reason} (need {need:F1} > avail {avail:F1}) at {pos} step={m}{(banned ? " [banned]" : "")}");
        _phase = Phase.Approach;
        ResetStep();
        return ExecStatus.Failed;
    }

    private ExecStatus Abort(Vector2 pos, string reason)
    {
        var m = _active;
        if (m != null && m.Kind != ManeuverKind.Recover)
        {
            SurfaceGraph.RecordOutcome(m, false);
            SurfaceGraph.StatAborted++;
            SurfaceGraph.NoteAborted(m);
        }
        Log($"abort ({reason}) {m}");
        if (_body.grounded || _body.currentClimbable != null)
        {
            _phase = Phase.Approach;
            ResetStep();
            return ExecStatus.Replan;
        }
        return BeginRecover(pos, m);
    }

    /// <summary>空中重规划：从当前位置/速度仿真若干空中策略，选最接近原目标（或后续步骤）的落点。</summary>
    private ExecStatus BeginRecover(Vector2 pos, Maneuver? failed)
    {
        var plan = _plan!;
        ResetStep();
        _phase = Phase.Recover;
        if (_body.currentClimbable != null || !SurfaceGraph.TryGetBucketParams(plan.Bucket, out var p))
        {
            _phase = Phase.Approach;
            return ExecStatus.Replan;
        }
        var st = NpcTraversalSim.State.FromBody(_body);
        var want = failed?.To ?? CurrentStep?.To ?? plan.Goal;
        var wantPos = want.BodyCenterAt(failed != null && failed.Kind != ManeuverKind.Recover ? failed.LandX : want.ClampWorldX(pos.x));
        bool canWall = (st.SinceSlidLeft < 0.21f || st.SinceSlidRight < 0.21f) && st.JumpCooldown <= 0f;

        Maneuver? best = null;
        float bestScore = float.MaxValue;
        var risk = NpcTraversalSim.FallRisk.FromBody(_body, RiskTolerance);
        void Consider(Maneuver? c)
        {
            if (c == null) return;
            float score = c.To.SameAs(want) ? 0f : 5f + Vector2.Distance(c.To.BodyCenterAt(c.LandX), wantPos) * 0.5f;
            for (int j = _idx; j < plan.Steps.Count; j++)
            {
                if (c.To.SameAs(plan.Steps[j].To)) score = Mathf.Min(score, 0.5f);
                else if (c.To.SameAs(plan.Steps[j].From)) score = Mathf.Min(score, j > _idx ? 1f : 2f);
            }
            if (c.To.SameAs(plan.Goal)) score = Mathf.Min(score, 0.5f);
            // 已经在空中：超限落差也只能接受，但强烈偏好更轻的落点
            score += risk.Cost(c.Impact) + (risk.Allowed(c.Impact) ? 0f : 60f) + c.Duration * 0.2f;
            if (score < bestScore) { bestScore = score; best = c; }
        }

        // 定向转向：瞄准原落点 / 后续步骤的落点（与边生成同一控制律）
        Consider(ManeuverGen.RecoverSteer(st, wantPos.x, wantPos.y, in p, plan.Bucket));
        for (int j = _idx + 1; j < Mathf.Min(plan.Steps.Count, _idx + 3); j++)
        {
            var sj = plan.Steps[j];
            var tp = sj.From.BodyCenterAt(sj.From.ClampWorldX(sj.LaunchCenter));
            Consider(ManeuverGen.RecoverSteer(st, tp.x, tp.y, in p, plan.Bucket));
        }
        // 固定方向（兜底；含首帧蹬墙）
        for (sbyte hx = -1; hx <= 1; hx++)
        for (int wj = 0; wj < (canWall ? 2 : 1); wj++)
            Consider(ManeuverGen.RecoverCandidate(st, hx, wj == 1, in p, plan.Bucket));

        if (best == null)
        {
            Log("recover: no landing found, releasing input");
            _active = null;
            return ExecStatus.Running;
        }
        if (best.Script.Length > 0 && best.Script[0].Jump)
        {
            _body.moveDir = new Vector2(best.Script[0].X, 0f);
            _body.endedJump = false;
            try { _body.Jump(); } catch { }
            _lastJumpFrame = 0;
        }
        Log($"recover -> {best.To} score={bestScore:F1}");
        BeginReplay(best);
        return ExecStatus.Running;
    }

    // ───────────────────────── 地面驱动 ─────────────────────────

    private void Drive(sbyte x, Vector2 pos)
    {
        _body.moveDir = new Vector2(x, 0f);
        if (x != 0) _body.targetLookPos = new Vector3(pos.x + x * 5f, pos.y, 0f);
        // 预蹲：脚下或前方 1~2 格是蹲姿格时提前蹲下（站姿碰撞盒会被低顶边缘挡住进不去）
        var cell = WorldGrid.BodyCenterToStandCell(pos);
        bool crouch = WorldGrid.IsCrouchOnly(cell.x, cell.y);
        if (!crouch && x != 0)
            for (int k = 1; k <= 2 && !crouch; k++)
                for (int dy = -1; dy <= 1 && !crouch; dy++)
                    crouch = WorldGrid.IsCrouchOnly(cell.x + x * k, cell.y + dy);
        if (_crouchEdge) crouch = true;
        try { NpcNativeSuppressor.SetCrouchRequested(_body, crouch); } catch { }
    }

    private ExecStatus Drive(sbyte x, Vector2 pos, Vector2 vel, float dt)
    {
        Drive(x, pos);
        // 有输入但长期不动：被动态障碍（建筑/其他 NPC）挡住，交给上层重规划/让行
        if (x != 0 && Mathf.Abs(vel.x) < 0.3f) _blockedTimer += dt;
        else _blockedTimer = 0f;
        if (_blockedTimer > BlockedTimeout)
        {
            Log($"blocked at {pos} step={CurrentStep}");
            _blockedTimer = 0f;
            return ExecStatus.Failed;
        }
        return ExecStatus.Running;
    }
}
