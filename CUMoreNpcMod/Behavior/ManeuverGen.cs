using System.Collections.Generic;
using UnityEngine;
using static CUMoreNpcMod.Behavior.NpcTraversalSim;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 机动边生成器：从地面段的采样起跳点枚举离散输入原语，用 <see cref="NpcTraversalSim"/> 前向仿真，
/// 落到别的段上就生成一条带逐帧脚本的边。规划层不再有任何几何"能不能跳过去"的判定。
///
/// 原语：
///   Jump(dir, runup∈{0,0.5,1}×max, air∈{保持,顶点后松手,顶点后反向})
///   WalkOff(dir, air∈{保持,松手,反向})
///   WallChain(side, n≤4, 贴墙后第 k 帧蹬, 模式∈{烟囱交替, 同墙(需爪子)}, 末段方向)
///   Rope(跳抓/直接抓, 出口高度, 出口方向)
/// 每条入选边再在采样点附近扩展出起跳窗口与速度容差，窗口内每个点都经回放验证。
/// </summary>
internal static class ManeuverGen
{
    private delegate InputFrame Policy(int frame, in State s);

    private const int MaxFrames = 300;
    private const float AbsFallGuard = 200f;    // 兜底；正常由冲击比截断
    private const float MaxLiquidSeconds = 5f;  // 一条边在液体里的最长时间
    private const float WindowStep = 0.25f;
    /// <summary>
    /// 窗口粗探（步长 <see cref="WindowStep"/>）失败后的补探偏移。粗探会把真实带宽 0.1~0.25 的边误判成单点窗口
    /// （实测层 0 有 35% 的空中边窗口宽度为 0），执行器只能按单点瞄准、几乎打不中。
    /// 只在窗口仍然窄于一个粗步长时才补探，代价只落在本来会退化成单点的边上。
    /// </summary>
    private static readonly float[] FineProbe = { 0.05f, 0.1f, 0.2f };
    private const int WindowSteps = 10;
    private const float EdgeOvershoot = 0.45f;   // 起跳窗口可越过段端格中心（含土狼余量）
    private const int MaxSamples = 9;
    private const int ReplayTail = 40;

    private static readonly List<InputFrame> _script = new();
    private static readonly List<Vector2> _traj = new();
    private static readonly List<int> _wall = new();

    private struct Outcome
    {
        public bool Ok;
        public Vector2 End;
        public float LandVy;
        public int Frames, Grab, Release, Jumps, LiquidFrames, SwimJumps;
        public bool Harmful;
        /// <summary>站姿身体撞到过头顶（低顶挡住去路）：值得用"空中预蹲"重跑一次。</summary>
        public bool HitCeiling;
        public State EndState;
    }

    /// <summary>
    /// 游泳：在液体里 Body.Jump 不要求着地（2672 wasWater），冷却 0.25s。目标高于身体或身体正在下沉时就跳，
    /// 这是原生游泳的唯一手段。所有空中策略都叠加这条规则，入水/出水由同一套仿真自然覆盖。
    /// </summary>
    private static bool SwimJump(in State st, float targetY)
        => st.Liquid != 0 && st.JumpCooldown <= 0f && (targetY > st.Center.y - 0.5f || st.Vel.y < -4f);

    private static byte F(bool jump, byte extra = 0) => (byte)((jump ? InputFrame.FlagJump : 0) | extra);

    // ───────────────────────── 分阶段计时（npcnav bench 用） ─────────────────────────

    public const int PhWalkOff = 0, PhJump = 1, PhWall = 2, PhRope = 3, PhWindow = 4, PhaseCount = 5;
    public static readonly string[] PhaseNames = { "walkoff", "jump", "wallchain", "rope", "window" };
    public static readonly double[] PhaseMs = new double[PhaseCount];
    public static readonly long[] PhaseSims = new long[PhaseCount];
    /// <summary>各阶段单步（一次 yield）内的最大仿真次数：衡量分步粒度，与运行时速度无关。</summary>
    public static readonly int[] PhaseMaxStepSims = new int[PhaseCount];
    private static int _curPhase = PhWalkOff;
    public static long StatCandidates, StatSamples, StatSkippedFanOuts;
    /// <summary>
    /// 空中预蹲原语开关。默认关：11 层真实地图沙盒对照里，打开它到达 71→69、中止 344→389，
    /// 还要多跑约 25.8 万次仿真（约 2.6 万次/层）。新边本身能执行（落点成功率不变），
    /// 但它们通向"以前到不了"的低顶目标，规划器改走这些路线后执行器在低顶隧道里更容易跑偏。
    /// 瓶颈从"规划不出来"变成了"低顶路线执行不可靠"，先修执行再开这个开关。
    /// </summary>
    public static bool AirCrouchEnabled = false;
    /// <summary>空中预蹲原语：尝试次数 / 生成的候选边 / 入选（过窗口校验）的边。</summary>
    public static long StatAirCrouchTries, StatAirCrouchCands, StatAirCrouchKept;
    public static double StatMaxStepMs;
    private static readonly System.Diagnostics.Stopwatch _phaseSw = System.Diagnostics.Stopwatch.StartNew();
    private static double _mark;
    private static int _markSims;

    public static void ResetPhaseStats()
    {
        System.Array.Clear(PhaseMs, 0, PhaseCount);
        System.Array.Clear(PhaseSims, 0, PhaseCount);
        System.Array.Clear(PhaseMaxStepSims, 0, PhaseCount);
        _curPhase = PhWalkOff;
        StatCandidates = StatSamples = StatSkippedFanOuts = 0;
        StatAirCrouchTries = StatAirCrouchCands = StatAirCrouchKept = 0;
    }

    private static void Mark()
    {
        _mark = _phaseSw.Elapsed.TotalMilliseconds;
        _markSims = SurfaceGraph.StatSims;
    }

    private static void Lap(int phase)
    {
        _curPhase = phase;
        double now = _phaseSw.Elapsed.TotalMilliseconds;
        PhaseMs[phase] += now - _mark;
        PhaseSims[phase] += SurfaceGraph.StatSims - _markSims;
        _mark = now;
        _markSims = SurfaceGraph.StatSims;
    }

    // ───────────────────────── 仿真 ─────────────────────────

    private static Outcome Simulate(State start, Policy policy, in Params p, int maxFrames, bool stopOnGrab = false, float halfH = -1f)
    {
        _script.Clear(); _traj.Clear(); _wall.Clear();
        _traj.Add(start.Center);
        SurfaceGraph.StatSims++;
        var s = start;
        var o = new Outcome { Grab = -1, Release = -1 };
        bool left = !s.Grounded;
        for (int i = 0; i < maxFrames; i++)
        {
            var inp = policy(i, in s);
            float vy = s.Vel.y;
            bool wetBefore = s.Liquid != 0 && !s.Grounded;
            var ev = Step(ref s, inp, in p, halfH);
            if (wetBefore && (ev & StepEvent.Jumped) != 0) o.SwimJumps++;
            _script.Add(inp);
            _traj.Add(s.Center);
            if ((ev & StepEvent.JumpRejected) != 0) return o; // 脚本要求的跳原生不会执行：整条作废
            if ((ev & StepEvent.InLiquid) != 0)
            {
                o.LiquidFrames++;
                if (LiquidHarmful(s.Liquid)) { o.Harmful = true; return o; } // 烫伤液体：整条作废
            }
            if ((ev & StepEvent.HitCeiling) != 0) o.HitCeiling = true;
            if ((ev & StepEvent.Jumped) != 0) o.Jumps++;
            if ((ev & StepEvent.WallJumped) != 0) { o.Jumps++; _wall.Add(i); }
            if ((ev & StepEvent.RopeRelease) != 0) o.Release = i;
            if ((ev & StepEvent.RopeGrab) != 0)
            {
                o.Grab = i;
                if (stopOnGrab) { o.Ok = true; o.End = s.Center; o.Frames = i + 1; o.EndState = s; return o; }
            }
            if (!s.Grounded) left = true;
            if (left && s.Rope < 0 && (ev & StepEvent.Landed) != 0)
            {
                o.Ok = true; o.End = s.Center; o.LandVy = vy; o.Frames = i + 1; o.EndState = s;
                return o;
            }
            // 下落速度已超过可生成的冲击上限：之后落地只会更重，提前截断（不按固定高度截断）
            if (s.Rope < 0 && FallImpactRatio(s.Vel.y, p.BaseJumpSpeed) > GenMaxImpact + 0.15f) return o;
            if (s.Center.y < start.Center.y - AbsFallGuard) return o;
        }
        return o;
    }

    /// <summary>从 start 原样回放脚本（耗尽后以末帧方向续推），判断是否落在 to 上。</summary>
    internal static bool ReplayLands(State s, InputFrame[] script, in Params p, Span to, float halfH = -1f)
    {
        SurfaceGraph.StatSims++;
        bool left = !s.Grounded;
        sbyte tailX = script.Length > 0 ? script[script.Length - 1].X : (sbyte)0;
        // 脚本耗尽后的续推帧要保留蹲姿请求：空中预蹲的边一旦松开就会在低顶前站起撞头
        byte tailFlags = script.Length > 0 ? (byte)(script[script.Length - 1].Flags & InputFrame.FlagCrouch) : (byte)0;
        int total = script.Length + ReplayTail;
        for (int i = 0; i < total; i++)
        {
            var inp = i < script.Length ? script[i] : new InputFrame(tailX, tailFlags);
            var ev = Step(ref s, inp, in p, halfH);
            if ((ev & StepEvent.JumpRejected) != 0) return false;
            if ((ev & StepEvent.InLiquid) != 0 && LiquidHarmful(s.Liquid)) return false;
            if (!s.Grounded) left = true;
            if (left && s.Rope < 0 && (ev & StepEvent.Landed) != 0)
                return to.SameAs(SurfaceGraph.SpanUnderBody(s.Center));
        }
        return false;
    }

    // ───────────────────────── 入口 ─────────────────────────

    /// <summary>
    /// 可分步执行的建边任务（P1 第二版）。单段建边 10–48ms 不可再作为一个整体在主线程执行：
    /// 每次 <see cref="Step"/> 只做一个原语展开或一条边的窗口求解（约 0.5–2.5ms），调用方按时间片推进。
    /// 每个任务有自己的目标覆盖表；共享的仿真暂存区只在单步内部使用，任务之间可交替推进。
    /// </summary>
    internal sealed class BuildJob
    {
        public readonly Span Span;
        public readonly int Bucket;
        public readonly List<Maneuver> Edges = new();
        internal readonly Dictionary<Span, int> Cover = new();
        private readonly IEnumerator<int> _it;
        public bool Done { get; private set; }

        public BuildJob(Span s, int bucket)
        {
            Span = s;
            Bucket = bucket;
            _it = BuildSteps(this).GetEnumerator();
        }

        /// <summary>推进一步；返回是否已完成。</summary>
        public bool Step()
        {
            if (Done) return true;
            if (Span.Stale) { Done = true; Edges.Clear(); return true; }
            _cover = Cover;
            Mark();
            var t0 = _phaseSw.Elapsed.TotalMilliseconds;
            int simsAtStart = SurfaceGraph.StatSims;
            if (!_it.MoveNext()) Done = true;
            int stepSims = SurfaceGraph.StatSims - simsAtStart;
            if (stepSims > PhaseMaxStepSims[_curPhase]) PhaseMaxStepSims[_curPhase] = stepSims;
            double ms = _phaseSw.Elapsed.TotalMilliseconds - t0;
            SurfaceGraph.StatEdgeBuildMs += ms;
            if (ms > StatMaxStepMs) StatMaxStepMs = ms;
            return Done;
        }
    }

    /// <summary>同步建边（一次跑完）。</summary>
    public static List<Maneuver> Build(Span s, int bucket)
    {
        var job = new BuildJob(s, bucket);
        while (!job.Step()) { }
        return job.Edges;
    }

    private static IEnumerable<int> BuildSteps(BuildJob job)
    {
        var s = job.Span;
        int bucket = job.Bucket;
        var edges = job.Edges;
        if (!WorldGrid.Ready || !SurfaceGraph.TryGetBucketParams(bucket, out var p)) yield break;

        AddWalkLinks(s, edges, in p, bucket);

        var cands = new List<Maneuver>();
        var samples = Samples(s);
        float rise = p.JumpSpeed * p.JumpMult * p.JumpSpeed * p.JumpMult / (2f * Mathf.Abs(p.GravityY * p.GravityScale));
        // 走出边缘先做：它不耗体力，同一目标段优先由它占位
        for (sbyte dir = -1; dir <= 1; dir += 2)
        {
            TryWalkOff(s, dir, rise, in p, bucket, cands);
            Lap(PhWalkOff);
            yield return 0;
        }
        foreach (var x in samples)
        {
            // 档位顺序：静止 → 满速 ±1 → 半速 ±0.5（半速只补未覆盖目标）。r 值保持旧编码（统计键稳定）
            foreach (int r in SpeedOrder)
            {
                float vx = r == 0 ? 0f : (r <= 2 ? 0.5f : 1f) * p.MaxSpeed * ((r & 1) == 1 ? 1f : -1f);
                sbyte dir = vx > 0f ? (sbyte)1 : vx < 0f ? (sbyte)-1 : (sbyte)0;
                if (dir != 0 && !HasRunway(s, x, dir, vx, bucket)) continue;
                FanOut(s, ManeuverKind.Jump, dir, (byte)r, x, vx, State.Standing(s.BodyCenterAt(x), vx), true, rise, in p, bucket, cands,
                    optional: r == 1 || r == 2);
                Lap(PhJump);
                yield return 0;
            }
            // 蹬墙链按"一次仿真一步"推进（原来一次调用最多 模式×kk×fi×n = 16 次仿真）
            for (sbyte dir = -1; dir <= 1; dir += 2)
                foreach (var _ in TryWallChainsSteps(s, x, dir, rise, p, bucket, cands))
                {
                    Lap(PhWall);
                    yield return 0;
                }
        }
        // 每根绳按"一次仿真一步"推进（原来一根绳一步：进入 × 出口高度 × 方向，实测单步可达 15ms）
        int ropeCount = Ropes.Length;
        for (int ri = 0; ri < ropeCount && ri < Ropes.Length; ri++)
            foreach (var _ in TryRopesSteps(s, samples, rise, p, bucket, cands, ri))
            {
                Lap(PhRope);
                yield return 0;
            }

        StatCandidates += cands.Count;
        StatSamples += samples.Count;
        // 窗口按"一次回放一步"推进（原来一条边最多 2×10 次窗口回放 + 4 次容差回放 = 24 次仿真）
        foreach (var m in SelectKept(cands))
        {
            foreach (var _ in ComputeWindowSteps(m, p, bucket))
            {
                Lap(PhWindow);
                yield return 0;
            }
            if (m.AirCrouch) StatAirCrouchKept++;
            edges.Add(m);
        }
    }

    private static List<float> Samples(Span s)
    {
        var list = new List<float>();
        int w = s.Width;
        int n = Mathf.Clamp(1 + (w + 2) / 4, 1, MaxSamples);
        if (n == 1)
        {
            float x1 = FreeX(s, WorldGrid.CellToWorld(s.XMin + w / 2, 0).x);
            if (!float.IsNaN(x1)) list.Add(x1);
            return list;
        }
        for (int i = 0; i < n; i++)
        {
            int cx = s.XMin + Mathf.RoundToInt(i * (w - 1) / (float)(n - 1));
            float x = FreeX(s, WorldGrid.CellToWorld(cx, 0).x);
            if (float.IsNaN(x)) continue;
            if (list.Count == 0 || Mathf.Abs(list[list.Count - 1] - x) > 0.1f) list.Add(x);
        }
        // 常规采样点全部放不下身体：逐格再找一遍（3~5 格宽的段只采两端，中间的可站立位置会被漏掉）
        if (list.Count == 0)
            for (int cx = s.XMin; cx <= s.XMax; cx++)
            {
                float x = FreeX(s, WorldGrid.CellToWorld(cx, 0).x);
                if (float.IsNaN(x)) continue;
                if (list.Count == 0 || Mathf.Abs(list[list.Count - 1] - x) > 0.1f) list.Add(x);
            }
        return list;
    }

    private static readonly float[] FreeOffsets = { 0f, 0.25f, -0.25f, 0.5f, -0.5f, 0.75f, -0.75f, 0.95f, -0.95f };

    /// <summary>
    /// 离 x 最近、身体不与墙重叠的站立 x（NaN = 附近都站不下）。
    /// 身体宽 1.8 而格宽 1：窄段/贴墙段的格中心往往嵌在墙里，真实身体会被挤到偏离格中心的位置
    /// （实测 NPC 站在 x=461.92 而格中心是 461.5）。只检查下半身（蹲姿高度），头顶低由仿真自动蹲处理。
    /// </summary>
    internal static float FreeX(Span s, float x)
    {
        float e = EdgeRadius;
        var half = new Vector2(BodyHalfWidth + e, StandHalfHeight * 0.5f);
        foreach (var o in FreeOffsets)
        {
            float xx = x + o;
            int cell = WorldGrid.WorldToCell(new Vector2(xx, 0f)).x;
            if (cell < s.XMin - 1 || cell > s.XMax + 1) continue;
            var c = s.BodyCenterAt(Mathf.Clamp(xx, s.WorldXMin - 0.5f, s.WorldXMax + 0.5f));
            var foot = c.y - StandHalfHeight - e;           // 接触盒底 = 地面
            var box = new Vector2(xx, foot + half.y + 0.02f);
            if (!WorldGrid.BoxOverlapsSolid(box, half)) return xx;
        }
        return float.NaN;
    }

    /// <summary>段 s 上 x 处能否放下半高 halfH 的身体（接触盒 = 核心盒 + edgeRadius）。</summary>
    private static bool BodyFitsAt(Span s, float x, float halfH)
    {
        float e = EdgeRadius;
        var half = new Vector2(BodyHalfWidth + e, halfH + e);
        var c = s.BodyCenterAt(x);
        float foot = c.y - StandHalfHeight - e;
        return !WorldGrid.BoxOverlapsSolid(new Vector2(x, foot + half.y + 0.02f), half);
    }

    /// <summary>这条边的固定半高：蹲姿起跳的边全程保持蹲姿（-1 = 按地形自动蹲站）。</summary>
    private static float HalfHFor(Maneuver m) => m.CrouchLaunch ? HalfHeightForCrouch(1f) : -1f;

    /// <summary>落在段 t 的 x 处是否必须蹲着（站姿放不下、蹲姿放得下）。</summary>
    private static bool NeedsCrouchAt(Span t, float x)
        => !BodyFitsAt(t, x, StandHalfHeight) && BodyFitsAt(t, x, HalfHeightForCrouch(1f));

    /// <summary>
    /// 把瞄准点挪到目标段上身体真放得下的位置。格中心常常嵌在墙里（身体宽 1.8 而格宽 1），
    /// 瞄准格中心会让身体蹭到邻格更高的台阶或直接撞墙；找不到可行点就退回原值。
    /// </summary>
    private static float AimX(Span t, float want, float lo, float hi)
    {
        float crouch = HalfHeightForCrouch(1f);
        if (BodyFitsAt(t, want, crouch)) return want;
        for (float d = 0.25f; d <= 3f; d += 0.25f)
            for (int s = 0; s < 2; s++)
            {
                float x = want + (s == 0 ? d : -d);
                if (x < lo - 1e-3f || x > hi + 1e-3f) continue;
                if (BodyFitsAt(t, x, crouch)) return x;
            }
        return want;
    }

    /// <summary>
    /// 身体中心朝 dir 方向在段 s 上能到达的极限位置（世界 x）。
    /// 段的端点是格中心；端点外紧邻实心格时，身体半宽 0.9 只能退到"格中心 − 0.4"（半格 0.5 放不下身体）。
    /// 建边与执行器都必须用它判断助跑距离：用几何端点会生成/要求一条永远达不到的助跑，
    /// 执行器会顶着墙死循环（实测整层 7008 条边会这样卡死）。
    /// </summary>
    internal static float ReachLimit(Span s, sbyte dir)
    {
        int cell = dir > 0 ? s.XMax : s.XMin;
        int y = s.HeightAt(cell);
        float c = dir > 0 ? s.WorldXMax : s.WorldXMin;
        for (int k = 0; k <= 4; k++)                      // 站立身体占 y..y+4；任一行被挡即视为贴墙
            if (WorldGrid.IsSolid(cell + dir, y + k)) return c - dir * 0.4f;
        return c;
    }

    private static bool HasRunway(Span s, float x, sbyte dir, float vx, int bucket)
    {
        float back = ReachLimit(s, (sbyte)-dir);
        float dist = dir > 0 ? x - back : back - x;
        return SurfaceGraph.RunwayFor(bucket, vx) <= dist;
    }

    // ───────────────────────── 原语 ─────────────────────────

    private static void AddWalkLinks(Span s, List<Maneuver> edges, in Params p, int bucket)
    {
        for (sbyte dir = -1; dir <= 1; dir += 2)
        {
            int ex = dir > 0 ? s.XMax : s.XMin;
            int y = s.HeightAt(ex);
            int nx = ex + dir;
            for (int k = 0; k < 3; k++)
            {
                int y2 = y + (k == 0 ? 0 : k == 1 ? 1 : -1);
                var t = SurfaceGraph.SpanAt(nx, y2);
                if (t == null || ReferenceEquals(t, s)) continue;
                bool ok = dir > 0 ? SurfaceGraph.StepPassable(ex, y, y2) : SurfaceGraph.StepPassable(nx, y2, y);
                if (!ok) continue;
                float lx = WorldGrid.CellToWorld(ex, 0).x;
                edges.Add(new Maneuver
                {
                    From = s, To = t, Kind = ManeuverKind.Walk, Dir = dir,
                    LaunchXMin = lx, LaunchXMax = lx, LandX = WorldGrid.CellToWorld(nx, 0).x,
                    Duration = 1f / p.MaxSpeed, Cost = 1f / p.MaxSpeed + (t.Toxic ? 4f : 0f), Bucket = bucket,
                });
                break;
            }
        }
    }

    // ───────────────────────── 空中机动：包络 + 定向转向 ─────────────────────────
    //
    // 空中横向控制很强（|vx|<max 时满推力 moveForce；无输入时每帧阻尼 1-slowdown*0.5*leg），同一次起跳/走出
    // 可以落到一整片区域里的任何平台上。做法：
    //   1. 包络：全程按左、全程按右各仿真一次（本身也是两条候选），得到可达的水平范围；
    //   2. 在"起跳点 ± 最大水平速度×下落时间"、向下到最大可规划冲击比对应深度的矩形里收集地面段；
    //   3. 对每个候选段算一个瞄准点，用闭环转向策略（按剩余下落时间求所需 vx，bang-bang 输入）仿真；
    //      落到哪个段就生成哪条边（中途先落到别的平台也照样成边）。
    // 每个目标段最多 MaxPerTarget 条候选，后续采样点不再重复瞄准已覆盖的段，控制仿真次数。

    private static readonly int[] SpeedOrder = { 0, 3, 4, 1, 2 };
    private const int MaxSteerPerLaunch = 8;
    /// <summary>
    /// AimX 允许把瞄准点挪出目标段端点格中心的最大距离（格）。身体接触盒半宽 0.9：只踩住段端半格也能站住，
    /// <see cref="SurfaceGraph.SpanUnderBody"/> 也允许身体中心偏到相邻一列。
    /// 段的 WorldXMin/WorldXMax 是端点格中心，1 格宽的段两端重合 —— 只按它瞄准会把瞄准点钉死在格中心，
    /// AimX 的搜索范围退化成一个点。实测层0 (25,2)→(26,4)、层4 (40,61)→(39,63) 瞄准格中心必然失败，
    /// 挪到格中心外侧 0.25~0.5 才落得上去。
    /// 只放宽"瞄准哪里"，不放宽可达性判定与排序（见 FanOut 里的说明）：实测两者一起放宽会让规划器
    /// 改走一条早已存在、但执行器跑不出来的蹬墙链边，11 层统一仿真净丢 3 个到达。
    /// </summary>
    private const float AimOverhang = 1.25f;
    private const int MaxPerTarget = 2;
    private const int MaxReachCells = 24;
    private const int MaxDropCells = 64;

    /// <summary>当前推进中的任务的目标覆盖表（BuildJob.Step 每步开头切换）。</summary>
    private static Dictionary<Span, int> _cover = new();
    private static readonly List<Span> _spanScratch = new();
    private static readonly List<(float pri, Span s, float tx)> _targets = new();

    /// <summary>
    /// 空中转向：按到达目标高度所需时间求期望 vx，偏差超出一帧加速量就推/反推，否则松手。
    /// 目标高于可达顶点时按顶点时间瞄准（结果交给仿真判定）。
    /// </summary>
    private static sbyte SteerX(Vector2 c, Vector2 v, float tx, float ty, in Params p)
    {
        float g = Mathf.Max(0.1f, -p.GravityY * p.GravityScale);
        float disc = v.y * v.y + 2f * g * (c.y - ty);
        float t = disc >= 0f ? (v.y + Mathf.Sqrt(disc)) / g : Mathf.Max(v.y / g, Dt);
        float lead = Mathf.Max(t * 0.8f - 0.05f, Dt * 2f); // 提前到位，避免侧面撞上平台边缘
        float want = (tx - c.x) / lead;
        float band = p.MoveForce / p.Mass * Dt * 1.5f;
        float gap = want - v.x;
        if (gap > band) return 1;
        if (gap < -band) return -1;
        return 0;
    }

    /// <summary>从 launch 状态展开一组空中机动。jump=true 时首帧调用 Jump()（地面起跳）。</summary>
    private static void FanOut(Span s, ManeuverKind kind, sbyte dir, byte variant, float x, float vx, State launch,
        bool jump, float rise, in Params p, int bucket, List<Maneuver> cands, bool optional = false)
    {
        // P1 剪枝：候选段先用解析包络收集（不再先跑两次包络仿真）。optional=true（半速档）时，
        // 若前面的速度档已经覆盖了所有可达目标段，就整组跳过——P0 bench 中跳跃展开占建边耗时 56–71%。
        float g = Mathf.Max(0.1f, -p.GravityY * p.GravityScale);
        float vy0 = jump ? p.JumpSpeed * p.JumpMult : launch.Vel.y;
        float vMax = GenMaxImpact * p.BaseJumpSpeed;
        float drop = Mathf.Min(MaxDropCells, vMax * vMax / (2f * g) - Mathf.Max(0f, vy0 * vy0 / (2f * g)));
        var lc = WorldGrid.BodyCenterToStandCell(launch.Center);
        float tAll = (Mathf.Max(0f, vy0) + Mathf.Sqrt(vy0 * vy0 + 2f * g * Mathf.Max(1f, drop))) / g;
        int reach = Mathf.Min(MaxReachCells, Mathf.CeilToInt((p.MaxSpeed + Mathf.Abs(vx) * 0.25f) * tAll) + 2);
        int up = jump ? Mathf.CeilToInt(rise) + 1 : 0;
        SurfaceGraph.CollectSpans(lc.x - reach, lc.x + reach, lc.y - Mathf.CeilToInt(drop), lc.y + up, _spanScratch);

        _targets.Clear();
        foreach (var t in _spanScratch)
        {
            if (t.SameAs(s) || t.Stale) continue;
            _cover.TryGetValue(t, out int covered);
            if (covered >= MaxPerTarget) continue;
            // 粗可达性：到达该段高度时，水平方向最多移动 max*t（再加初速贡献）
            float ty = WorldGrid.StandCellToBodyCenter(0, t.YMax).y;
            float disc = vy0 * vy0 + 2f * g * (launch.Center.y - ty);
            if (disc < 0f) continue; // 高于顶点
            float tt = (vy0 + Mathf.Sqrt(disc)) / g;
            float natural = launch.Center.x + vx * Mathf.Min(tt, 0.5f);
            float r = p.MaxSpeed * tt + 0.8f;
            float lo = Mathf.Max(t.WorldXMin, natural - r), hi = Mathf.Min(t.WorldXMax, natural + r);
            if (lo > hi) continue;
            // 瞄准点：离"不转向"的自然落点最近的点，且距段端至少 0.6（宽度允许时）
            float innerLo = t.WorldXMin + 0.6f, innerHi = t.WorldXMax - 0.6f;
            float tx = Mathf.Clamp(natural, lo, hi);
            if (innerLo <= innerHi) tx = Mathf.Clamp(tx, Mathf.Max(lo, innerLo), Mathf.Max(Mathf.Min(hi, innerHi), Mathf.Max(lo, innerLo)));
            // 排序用挪动前的 tx：可达性判定与前 MaxSteerPerLaunch 个目标的选择保持与原来完全一致，
            // 悬挑只影响"瞄准哪里"，不改变"瞄准哪些段"（实测改排序会让规划器改走一条早已存在的坏蹬墙链边）
            float pri = covered * 1000f + Mathf.Abs(tx - natural) + Mathf.Abs(ty - launch.Center.y) * 0.25f;
            float aimLo = Mathf.Max(t.WorldXMin - AimOverhang, natural - r), aimHi = Mathf.Min(t.WorldXMax + AimOverhang, natural + r);
            tx = AimX(t, tx, aimLo, aimHi);
            _targets.Add((pri, t, tx));
        }
        _targets.Sort((a, b) => a.pri.CompareTo(b.pri));
        bool anyUncovered = false;
        foreach (var tg in _targets) { _cover.TryGetValue(tg.s, out int cv); if (cv == 0) { anyUncovered = true; break; } }
        if (optional && !anyUncovered) { StatSkippedFanOuts++; return; }

        // 包络：全程按左 / 全程按右（本身也是两条候选；可能顺带覆盖若干目标段）
        for (int e = 0; e < 2; e++)
        {
            sbyte h = e == 0 ? (sbyte)-1 : (sbyte)1;
            float surfaceY = launch.Center.y;
            Policy hold = (int f, in State st) => new InputFrame(h, F((f == 0 && jump) || (f > 0 && SwimJump(in st, surfaceY))));
            var o = Simulate(launch, hold, in p, MaxFrames);
            if (o.Ok) AddAir(s, kind, dir, (byte)(variant * 16 + e), x, vx, jump, in o, in p, bucket, cands);
        }

        // 定向转向（跳过包络已覆盖满的目标）
        int n = Mathf.Min(MaxSteerPerLaunch, _targets.Count);
        for (int k = 0; k < n; k++)
        {
            var (_, t, tx) = _targets[k];
            _cover.TryGetValue(t, out int covered);
            if (covered >= MaxPerTarget) continue;
            float ty = t.BodyCenterAt(tx).y;
            float jv = p.JumpSpeed * p.JumpMult;
            var pp = p;
            Policy steer = (int f, in State st) =>
            {
                var v = st.Vel;
                bool j = (f == 0 && jump) || (f > 0 && SwimJump(in st, ty));
                if (j) v.y = jv;
                return new InputFrame(SteerX(st.Center, v, tx, ty, in pp), F(j));
            };
            var o = Simulate(launch, steer, in p, MaxFrames);
            if (o.Ok) AddAir(s, kind, dir, (byte)(variant * 16 + 2 + Mathf.Min(k, 13)), x, vx, jump, in o, in p, bucket, cands);

            bool standingHit = false;
            if (o.Ok)
            {
                var landed = SurfaceGraph.SpanUnderBody(o.End);
                standingHit = landed != null && landed.SameAs(t);
            }
            if (standingHit) continue;

            // 落点必须蹲着才进得去（目标格净空 3~5）：再用蹲姿重跑一次。蹲姿最高速只有一半，所以只对静止/半速档有意义
            if (Mathf.Abs(vx) <= p.MaxSpeed * 0.5f + 1e-3f && NeedsCrouchAt(t, tx))
            {
                var o2 = Simulate(launch, steer, in p, MaxFrames, halfH: HalfHeightForCrouch(1f));
                if (o2.Ok) AddAir(s, kind, dir, (byte)(variant * 16 + 2 + Mathf.Min(k, 13)), x, vx, jump, in o2, in p, bucket, cands, crouchLaunch: true);
            }

            // 空中预蹲（第二轮）：站姿起跳/走出后立刻请求蹲姿，身体在空中缩到蹲姿再钻进低顶。
            // 空中水平速度不受蹲姿影响（只有地面钳速），所以能保留满速助跑，比"起跳前就蹲"落得更远。
            // 门控只认"落点必须蹲着才进得去"：实测放宽到"站姿撞过天花板"会让每层多出 3000+ 条边、
            // 多跑 3~5 万次仿真，11 层到达反而少 2 个（规划器改走这些新边后执行器跑不出来）。
            // 再加 covered == 0：前面的采样点已经用别的原语到达过这个目标段就不试了。
            // 实测这条几乎不减少仿真次数（层 0：3.49 万 → 3.47 万，蹲姿专属目标本来就没被普通原语覆盖）；
            // 真正把图规模压下来的是 SelectKept 里的"只补空缺"筛选（层 0 入选边 2325 → 406）。
            // 起跳点本身强制蹲姿时它与 CrouchLaunch 等价，跳过以免重复建边。
            if (AirCrouchEnabled && covered == 0 && launch.Crouch < 0.5f && NeedsCrouchAt(t, tx))
            {
                Policy steerCrouch = (int f2, in State st) =>
                {
                    var v = st.Vel;
                    bool j = (f2 == 0 && jump) || (f2 > 0 && SwimJump(in st, ty));
                    if (j) v.y = jv;
                    return new InputFrame(SteerX(st.Center, v, tx, ty, in pp), (byte)(F(j) | InputFrame.FlagCrouch));
                };
                StatAirCrouchTries++;
                var o3 = Simulate(launch, steerCrouch, in p, MaxFrames);
                if (o3.Ok) AddAir(s, kind, dir, (byte)((variant * 16 + 2 + Mathf.Min(k, 13)) | 0x80), x, vx, jump, in o3, in p, bucket, cands);
            }
        }
    }

    private static void AddAir(Span s, ManeuverKind kind, sbyte dir, byte variant, float x, float vx, bool jump,
        in Outcome o, in Params p, int bucket, List<Maneuver> cands, bool crouchLaunch = false)
    {
        var to = SurfaceGraph.SpanUnderBody(o.End);
        if (to == null || to.SameAs(s)) return;
        if (kind == ManeuverKind.Jump && dir == 0) dir = (sbyte)(o.End.x >= x ? 1 : -1);
        var m = Make(s, to, kind, dir, variant, x, vx, in o, in p, bucket,
            _script.ToArray(), _traj.ToArray(), System.Array.Empty<int>(), crouchLaunch);
        if (m == null) return;
        m.CorrectFromFrame = jump ? 1 : 0;
        m.AirCrouch = (variant & 0x80) != 0;
        if (m.AirCrouch) StatAirCrouchCands++;
        cands.Add(m);
        _cover.TryGetValue(to, out int c);
        _cover[to] = c + 1;
    }

    /// <summary>离地判定点：身体中心越过段端格中心 0.5 以上且已离地（执行层用同一判据定 t0）。</summary>
    internal const float WalkOffLiftMargin = 0.5f;

    private static bool PreWalkToLiftoff(ref State st, Span s, sbyte dir, in Params p, float halfH = -1f)
    {
        float edgeX = dir > 0 ? s.WorldXMax : s.WorldXMin;
        for (int guard = 0; guard < 90; guard++)
        {
            if (!st.Grounded && (st.Center.x - edgeX) * dir >= WalkOffLiftMargin) return true;
            Step(ref st, new InputFrame(dir), in p, halfH);
            if (st.Center.y < s.BodyCenterAt(edgeX).y - 3f && (st.Center.x - edgeX) * dir < 0f) return false;
        }
        return false;
    }

    /// <summary>
    /// 走出边缘：满速走到离地点，之后与跳跃共用包络 + 转向展开（空中可减速贴回崖壁下方，也可横飘到远处平台）。
    /// 段长不够助跑时这条边跑不出来，但**不能在建边时砍掉**：实测砍掉后整层边数 72410→52560，连通性受损，
    /// 真实地图重规划从 3.7 飙到 15.9。正确做法是留着边，由执行器判"助跑不可能"快速失败并计入该边失败率。
    /// </summary>
    private static void TryWalkOff(Span s, sbyte dir, float rise, in Params p, int bucket, List<Maneuver> cands)
    {
        float edgeX = dir > 0 ? s.WorldXMax : s.WorldXMin;
        float sx = FreeX(s, s.ClampWorldX(edgeX - dir * 1.5f));
        if (float.IsNaN(sx)) return;
        var st = State.Standing(s.BodyCenterAt(sx), dir * p.MaxSpeed);
        if (!PreWalkToLiftoff(ref st, s, dir, in p)) return;
        FanOut(s, ManeuverKind.WalkOff, dir, 0, st.Center.x, st.Vel.x, st, false, rise, in p, bucket, cands);
    }

    /// <summary>蹬墙链的分步版：每次仿真后让出一步。</summary>
    /// <remarks>共享暂存区 _script/_traj/_wall 在让出前必须拷贝成本地数组（只有确定要建边时才拷贝）。</remarks>
    private static IEnumerable<int> TryWallChainsSteps(Span s, float x, sbyte side, float rise, Params p, int bucket, List<Maneuver> cands)
    {
        var pp = p; // 迭代器方法不能带 in 参数
        // 墙面锚点：side 方向 1~4 格内首个挡住胸口高度的实心列，且向上延伸超过普通跳 70% 的高度
        int cell = WorldGrid.WorldToCell(new Vector2(x, 0f)).x;
        int y = s.HeightAt(cell);
        int wallCol = int.MinValue;
        for (int d = 1; d <= 4; d++)
            if (WorldGrid.IsSolid(cell + side * d, y + 2)) { wallCol = cell + side * d; break; }
        if (wallCol == int.MinValue || !WorldGrid.IsSolid(wallCol, y + Mathf.CeilToInt(rise * 0.7f))) yield break;

        int modes = pp.HasClimbingClaws ? 2 : 1;
        var start = State.Standing(s.BodyCenterAt(x), 0f);
        for (int mode = 0; mode < modes; mode++)
        for (int kk = 0; kk < 2; kk++)
        for (int fi = 0; fi < 2; fi++)
        {
            int k = kk == 0 ? 1 : 4;
            sbyte final = fi == 0 ? side : (sbyte)-side;
            for (int n = 1; n <= 4; n++)
            {
                int jumps = 0, touch = 0;
                sbyte press = side;
                int nn = n, mm = mode;
                Policy pol = (int f, in State st) =>
                {
                    if (f == 0) return new InputFrame(side, InputFrame.FlagJump);
                    if (jumps >= nn) return new InputFrame(final);
                    bool touching = press < 0 ? st.SlidingLeft : st.SlidingRight;
                    touch = touching ? touch + 1 : 0;
                    if (touching && touch >= k && st.JumpCooldown <= 0f)
                    {
                        jumps++;
                        touch = 0;
                        if (mm == 0) press = (sbyte)-press; // 烟囱：蹬出后立刻压向对面墙
                        return new InputFrame(jumps >= nn ? final : press, InputFrame.FlagJump);
                    }
                    return new InputFrame(press);
                };
                var o = Simulate(start, pol, in pp, MaxFrames);
                // 让出前把要用的东西定下来：落点段在仿真结束的那一刻取（与原实现同一时刻），
                // 共享暂存区只在确定要建边时拷贝
                bool shortJumps = jumps < n;
                Span? to = null;
                InputFrame[]? script = null;
                Vector2[]? traj = null;
                int[]? wall = null;
                if (!shortJumps && o.Ok)
                {
                    to = SurfaceGraph.SpanUnderBody(o.End);
                    if (to != null && !to.SameAs(s))
                    {
                        script = _script.ToArray();
                        traj = _traj.ToArray();
                        wall = _wall.ToArray();
                    }
                }
                yield return 0;
                if (shortJumps) break; // 没用满 n 次就落地：更大的 n 只会重复
                if (script == null) continue;
                var m = Make(s, to!, ManeuverKind.WallChain, side,
                    (byte)((mode << 7) | (kk << 6) | (fi << 5) | n), x, 0f, in o, in pp, bucket,
                    script, traj, wall!);
                if (m == null) continue;
                m.CorrectFromFrame = wall!.Length > 0 ? wall[wall.Length - 1] + 1 : 1;
                cands.Add(m);
            }
        }
    }

    /// <summary>只处理第 only 根绳；按"一次仿真一步"让出（远处的绳直接跳过，不占一步）。</summary>
    /// <remarks>共享暂存区 _script/_traj 在每次 yield 前必须拷贝成本地数组，否则交错的建边任务会互相覆盖。</remarks>
    private static IEnumerable<int> TryRopesSteps(Span s, List<float> samples, float rise, Params p, int bucket, List<Maneuver> cands, int only)
    {
        var pp = p; // 迭代器方法不能带 in 参数
        var ropes = Ropes;
        if (only < 0 || only >= ropes.Length) yield break;
        var near = new List<float>(3);
        for (int ri = only; ri == only; ri++)
        {
            var r = ropes[ri];
            near.Clear();
            foreach (var x in samples)
                if (Mathf.Abs(r.X - x) <= 10f) near.Add(x);
            if (near.Count == 0) continue;
            near.Sort((a, b) => Mathf.Abs(a - r.X).CompareTo(Mathf.Abs(b - r.X)));
            if (near.Count > 3) near.RemoveRange(3, near.Count - 3);

            foreach (var x in near)
            {
                var c = s.BodyCenterAt(x);
                if (r.YBottom > c.y + rise + 1f || r.YTop < c.y - 1f) continue;
                sbyte dir = (sbyte)(r.X > x ? 1 : -1);
                for (int mode = 0; mode < 2; mode++)
                {
                    float gdx = r.X - x;
                    float gdy = c.y < r.YBottom ? r.YBottom - c.y : c.y > r.YTop ? c.y - r.YTop : 0f;
                    bool inReach = gdx * gdx + gdy * gdy < (RopeGrabDist + 0.3f) * (RopeGrabDist + 0.3f);
                    if (mode == 1 && !inReach) continue;
                    // 已在抓取距离内时跳抓不可复现：运行时 Jump() 先执行，jumpCooldown 会挡住同帧 StartClimbing
                    if (mode == 0 && inReach) continue;
                    float rx = r.X;
                    int md = mode;
                    Policy entry = (int f, in State st) =>
                    {
                        if (f == 0 && md == 0) return new InputFrame(dir, (byte)(InputFrame.FlagJump | InputFrame.FlagUp));
                        float dx = rx - st.Center.x;
                        return new InputFrame(Mathf.Abs(dx) > 0.3f ? (sbyte)(dx > 0f ? 1 : -1) : (sbyte)0, InputFrame.FlagUp);
                    };
                    var oe = Simulate(State.Standing(c, 0f), entry, in pp, 120, stopOnGrab: true);
                    var entryScript = _script.ToArray(); // yield 前拷贝共享暂存区
                    var entryTraj = _traj.ToArray();
                    yield return 0;
                    if (!oe.Ok || oe.EndState.Rope != ri) continue;
                    int grab = oe.Grab;
                    int entryJumps = oe.Jumps;

                    float len = r.YTop - r.YBottom;
                    int exits = Mathf.Clamp(Mathf.CeilToInt(len / 3f), 1, 6);
                    for (int ei = 0; ei < exits; ei++)
                    {
                        float target = exits == 1 ? len : Mathf.Lerp(1f, len, ei / (float)(exits - 1));
                        for (int xd = 0; xd < 2; xd++)
                        {
                            sbyte exitDir = xd == 0 ? (sbyte)-1 : (sbyte)1;
                            Policy climb = (int f, in State st) =>
                            {
                                if (st.Rope < 0) return new InputFrame(exitDir);
                                float d = target - st.RopeProgress;
                                if (Mathf.Abs(d) <= 0.35f)
                                    return st.JumpCooldown <= 0f ? new InputFrame(exitDir, InputFrame.FlagJump) : new InputFrame(0);
                                return new InputFrame(0, d > 0f ? InputFrame.FlagUp : InputFrame.FlagDown);
                            };
                            var o = Simulate(oe.EndState, climb, in pp, MaxFrames);
                            var exitScript = _script.ToArray(); // yield 前拷贝共享暂存区
                            var exitTraj = _traj.ToArray();
                            yield return 0;
                            if (!o.Ok) continue;
                            var to = SurfaceGraph.SpanUnderBody(o.End);
                            if (to == null || to.SameAs(s)) continue;

                            var script = new InputFrame[entryScript.Length + exitScript.Length];
                            entryScript.CopyTo(script, 0);
                            exitScript.CopyTo(script, entryScript.Length);
                            var traj = new Vector2[entryTraj.Length + exitTraj.Length - 1];
                            entryTraj.CopyTo(traj, 0);
                            for (int i = 1; i < exitTraj.Length; i++) traj[entryTraj.Length + i - 1] = exitTraj[i];
                            o.Frames += oe.Frames;
                            o.Jumps += entryJumps;
                            int release = o.Release >= 0 ? o.Release + entryScript.Length : -1;

                            var m = Make(s, to, ManeuverKind.Rope, dir, (byte)((ei << 2) | (xd << 1) | mode), x, 0f, in o, in pp, bucket,
                                script, traj, System.Array.Empty<int>());
                            if (m == null) continue;
                            m.GrabFrame = grab;
                            m.ReleaseFrame = release;
                            m.RopeId = r.Id;
                            m.CorrectFromFrame = release >= 0 ? release + 1 : script.Length;
                            m.Cost += 0.6f;
                            cands.Add(m);
                        }
                    }
                }
            }
        }
    }

    // ───────────────────────── 空中重规划 ─────────────────────────

    /// <summary>
    /// 从任意空中状态（State.FromBody）仿真一个简单空中策略，返回落点段与可回放脚本（Kind=Recover）。
    /// holdX：全程方向；wallJumpFirst：首帧蹬墙（仅在贴墙窗口内有效）。
    /// </summary>
    internal static Maneuver? RecoverCandidate(State start, sbyte holdX, bool wallJumpFirst, in Params p, int bucket)
    {
        float keepY = start.Center.y;
        Policy pol = (int f, in State st) => new InputFrame(holdX, F((f == 0 && wallJumpFirst) || (f > 0 && SwimJump(in st, keepY))));
        var o = Simulate(start, pol, in p, MaxFrames);
        if (!o.Ok) return null;
        var to = SurfaceGraph.SpanUnderBody(o.End);
        if (to == null) return null;
        return new Maneuver
        {
            From = to, To = to, Kind = ManeuverKind.Recover, Dir = holdX, Variant = (byte)(wallJumpFirst ? 1 : 0),
            Script = _script.ToArray(), Trajectory = _traj.ToArray(),
            WallJumpFrames = _wall.ToArray(), CorrectFromFrame = wallJumpFirst ? 1 : 0,
            LandX = o.End.x, Duration = o.Frames * Dt, Impact = FallImpactRatio(o.LandVy, p.BaseJumpSpeed), Bucket = bucket,
            Cost = o.Frames * Dt,
        };
    }

    /// <summary>
    /// 从绳上起步：沿绳爬/滑到若干出口高度，朝左/右跳离，落到哪个段就是一个候选（Kind=Recover，落地后正常规划）。
    /// 与 TryRopes 用同一爬绳策略；起始状态取 State.FromBody（含 climbableProgress/climbVelocity）。
    /// </summary>
    internal static List<Maneuver> RopeExits(State st, in Params p, int bucket)
    {
        var list = new List<Maneuver>();
        if (st.Rope < 0 || st.Rope >= Ropes.Length) return list;
        var r = Ropes[st.Rope];
        float len = r.YTop - r.YBottom;
        int exits = Mathf.Clamp(Mathf.CeilToInt(len / 3f), 1, 8);
        for (int ei = 0; ei < exits; ei++)
        {
            float target = exits == 1 ? len : Mathf.Lerp(0.5f, len, ei / (float)(exits - 1));
            for (int xd = 0; xd < 2; xd++)
            {
                sbyte exitDir = xd == 0 ? (sbyte)-1 : (sbyte)1;
                Policy climb = (int f, in State s) =>
                {
                    if (s.Rope < 0) return new InputFrame(exitDir);
                    float d = target - s.RopeProgress;
                    if (Mathf.Abs(d) <= 0.35f)
                        return s.JumpCooldown <= 0f ? new InputFrame(exitDir, InputFrame.FlagJump) : new InputFrame(0);
                    return new InputFrame(0, d > 0f ? InputFrame.FlagUp : InputFrame.FlagDown);
                };
                var o = Simulate(st, climb, in p, MaxFrames);
                if (!o.Ok) continue;
                var to = SurfaceGraph.SpanUnderBody(o.End);
                if (to == null) continue;
                list.Add(new Maneuver
                {
                    From = to, To = to, Kind = ManeuverKind.Recover, Dir = exitDir, Variant = (byte)(16 + ei),
                    Script = _script.ToArray(), Trajectory = _traj.ToArray(),
                    ReleaseFrame = o.Release, CorrectFromFrame = o.Release >= 0 ? o.Release + 1 : int.MaxValue,
                    RopeId = r.Id, LandX = o.End.x, Duration = o.Frames * Dt,
                    Impact = FallImpactRatio(o.LandVy, p.BaseJumpSpeed), Bucket = bucket, Cost = o.Frames * Dt,
                });
            }
        }
        return list;
    }

    /// <summary>空中恢复：朝指定落点 x 转向（与边生成同一控制律）。</summary>
    internal static Maneuver? RecoverSteer(State start, float tx, float ty, in Params p, int bucket)
    {
        var pp = p;
        Policy pol = (int f, in State st) => new InputFrame(SteerX(st.Center, st.Vel, tx, ty, in pp), F(SwimJump(in st, ty)));
        var o = Simulate(start, pol, in p, MaxFrames);
        if (!o.Ok) return null;
        var to = SurfaceGraph.SpanUnderBody(o.End);
        if (to == null) return null;
        return new Maneuver
        {
            From = to, To = to, Kind = ManeuverKind.Recover, Dir = (sbyte)(tx >= start.Center.x ? 1 : -1), Variant = 2,
            Script = _script.ToArray(), Trajectory = _traj.ToArray(), CorrectFromFrame = 0,
            LandX = o.End.x, Duration = o.Frames * Dt, Impact = FallImpactRatio(o.LandVy, p.BaseJumpSpeed), Bucket = bucket,
            Cost = o.Frames * Dt,
        };
    }

    // ───────────────────────── 组装/筛选 ─────────────────────────

    private static Maneuver? Make(Span from, Span to, ManeuverKind kind, sbyte dir, byte variant, float x, float vx,
        in Outcome o, in Params p, int bucket, InputFrame[] script, Vector2[] traj, int[] wall, bool crouchLaunch = false)
    {
        float impact = FallImpactRatio(o.LandVy, p.BaseJumpSpeed);
        if (impact > GenMaxImpact) return null; // 超过健康腿部的脱臼起点：任何伤情下都不可走
        float wet = o.LiquidFrames * Dt;
        if (wet > MaxLiquidSeconds) return null; // 长时间泡在液体里（呼吸/体温）：不作为可规划边
        // 体力：地面跳 1、蹬墙 0.7、水中跳 0.35（Body 2687）
        float stamina = (o.Jumps - wall.Length - o.SwimJumps) * 1f + wall.Length * 0.7f + o.SwimJumps * 0.35f;
        float dur = o.Frames * Dt + wet * 0.5f; // 泡水（湿身、降温）按时间额外计价
        return new Maneuver
        {
            From = from, To = to, Kind = kind, Dir = dir, Variant = variant,
            LaunchXMin = x, LaunchXMax = x, RequiredVx = vx, VxTol = 0.05f * p.MaxSpeed,
            Script = script, Trajectory = traj, WallJumpFrames = wall,
            LandX = o.End.x, Duration = dur, Impact = impact, Stamina = stamina, Bucket = bucket, CrouchLaunch = crouchLaunch,
            // 体力系数 0.3：跳一次≈0.3s 步行。落地伤害不在这里：由搜索按 NPC 当前伤情（FallRisk）另算
            Cost = dur + 0.3f * stamina + (to.Toxic ? 4f : 0f) + (Mathf.Abs(vx) > 0.1f ? 0.1f : 0f),
        };
    }

    /// <summary>
    /// 每个目标段保留：按健康状态综合代价最低的一条；冲击明显更小的一条（伤情加重时搜索会改选它）；
    /// 起跳位置明显不同的一条。再为入选边求窗口与容差。
    /// </summary>
    private static List<Maneuver> SelectKept(List<Maneuver> cands)
    {
        var result = new List<Maneuver>();
        var healthy = FallRisk.Healthy;
        cands.Sort((a, b) => (a.Cost + healthy.Cost(a.Impact)).CompareTo(b.Cost + healthy.Cost(b.Impact)));
        // 空中预蹲边只补空缺：同一目标段已经有其它原语（站姿/蹲姿起跳/走出）能到达时不让它进图。
        // 实测不加这条限制会让每层多出 2000~3500 条边，11 层到达 71→66（规划预算被吃掉、路线被带偏）。
        var reachable = new HashSet<long>();
        foreach (var m in cands)
            if (!m.AirCrouch) reachable.Add(m.To.GeoKey);
        var kept = new Dictionary<long, List<Maneuver>>();
        foreach (var m in cands)
        {
            var key = m.To.GeoKey;
            if (m.AirCrouch && reachable.Contains(key)) continue;
            if (!kept.TryGetValue(key, out var list)) kept[key] = list = new List<Maneuver>(3);
            if (list.Count >= 3) continue;
            if (list.Count > 0)
            {
                bool softer = true, distinct = true;
                foreach (var k in list)
                {
                    if (m.Impact > k.Impact - 0.25f || m.Impact <= 1f && k.Impact <= 1f) softer = false;
                    if (k.Kind == m.Kind && Mathf.Abs(k.LaunchXMin - m.LaunchXMin) < 2f) distinct = false;
                }
                if (!softer && !distinct) continue;
            }
            list.Add(m);
        }
        foreach (var list in kept.Values) result.AddRange(list);
        return result;
    }

    private static State LaunchState(Maneuver m, float x, float vx, in Params p, out bool ok)
    {
        ok = true;
        if (m.Kind != ManeuverKind.WalkOff) return State.Standing(m.From.BodyCenterAt(x), vx);
        float edgeX = m.Dir > 0 ? m.From.WorldXMax : m.From.WorldXMin;
        float sx = FreeX(m.From, m.From.ClampWorldX(edgeX - m.Dir * x));
        if (float.IsNaN(sx)) sx = m.From.ClampWorldX(edgeX - m.Dir * x);
        var st = State.Standing(m.From.BodyCenterAt(sx), vx);
        ok = PreWalkToLiftoff(ref st, m.From, m.Dir, in p, HalfHFor(m));
        return st;
    }

    /// <summary>ComputeWindow 的分步版：每次回放（一次仿真）让出一步。</summary>
    /// <remarks>ReplayLands / LaunchState 都不碰共享暂存区 _script/_traj/_wall，让出前后无需拷贝。</remarks>
    private static IEnumerable<int> ComputeWindowSteps(Maneuver m, Params p, int bucket)
    {
        var pp = p; // 迭代器方法不能带 in 参数
        if (m.Kind == ManeuverKind.WalkOff)
        {
            // 走出边：窗口=离地点；容差=能否从边缘内侧 0.6 格静止起步走出后仍落到同一段
            var st = LaunchState(m, 0.6f, 0f, in pp, out bool ok);
            bool lands = ok && ReplayLands(st, m.Script, in pp, m.To, HalfHFor(m)); // 保持原实现的短路：走不到离地点就不回放
            yield return 0;
            m.VxTol = lands ? pp.MaxSpeed : 0.15f * pp.MaxSpeed;
            yield break;
        }

        float x0 = m.LaunchXMin;
        float min = m.From.WorldXMin - EdgeOvershoot, max = m.From.WorldXMax + EdgeOvershoot;
        float lo = x0, hi = x0;
        if (BinaryWindow)
        {
            // 步数上限按段端 + EdgeOvershoot 夹紧（等价于线性版 xx < min / xx > max 的提前 break）
            int left = Mathf.Clamp(Mathf.FloorToInt((x0 - min) / WindowStep + 1e-3f), 0, WindowSteps);
            int right = Mathf.Clamp(Mathf.FloorToInt((max - x0) / WindowStep + 1e-3f), 0, WindowSteps);
            if (left > 0)
            {
                int ext = 0;
                foreach (var v in WindowExtentSteps(m, x0, -1, left, pp)) { ext = v; yield return 0; }
                lo = x0 - WindowStep * ext;
            }
            if (right > 0)
            {
                int ext = 0;
                foreach (var v in WindowExtentSteps(m, x0, 1, right, pp)) { ext = v; yield return 0; }
                hi = x0 + WindowStep * ext;
            }
        }
        else
        {
            for (int i = 1; i <= WindowSteps; i++)
            {
                float xx = x0 - i * WindowStep;
                if (xx < min) break;
                bool lands = ReplayLands(LaunchState(m, xx, m.RequiredVx, in pp, out _), m.Script, in pp, m.To, HalfHFor(m));
                yield return 0;
                if (!lands) break;
                lo = xx;
            }
            for (int i = 1; i <= WindowSteps; i++)
            {
                float xx = x0 + i * WindowStep;
                if (xx > max) break;
                bool lands = ReplayLands(LaunchState(m, xx, m.RequiredVx, in pp, out _), m.Script, in pp, m.To, HalfHFor(m));
                yield return 0;
                if (!lands) break;
                hi = xx;
            }
            // 粗探两侧都没走满一个步长：补一次细探，把真实有效带写进窗口（只外推，不回缩）
            if (hi - lo < WindowStep)
            {
                bool lStop = false, rStop = false;
                foreach (float d in FineProbe)
                {
                    if (!lStop && x0 - d < lo - 1e-3f)
                    {
                        float xl = x0 - d;
                        if (xl < min) lStop = true;
                        else
                        {
                            bool lands = ReplayLands(LaunchState(m, xl, m.RequiredVx, in pp, out _), m.Script, in pp, m.To, HalfHFor(m));
                            yield return 0;
                            if (lands) lo = xl; else lStop = true;
                        }
                    }
                    if (!rStop && x0 + d > hi + 1e-3f)
                    {
                        float xr = x0 + d;
                        if (xr > max) rStop = true;
                        else
                        {
                            bool lands = ReplayLands(LaunchState(m, xr, m.RequiredVx, in pp, out _), m.Script, in pp, m.To, HalfHFor(m));
                            yield return 0;
                            if (lands) hi = xr; else rStop = true;
                        }
                    }
                    if (lStop && rStop) break;
                }
            }
        }
        m.LaunchXMin = lo;
        m.LaunchXMax = hi;

        // 速度容差：窗口中心处 req±tol 都能落到同一段
        float c = (lo + hi) * 0.5f;
        float sign = m.RequiredVx != 0f ? Mathf.Sign(m.RequiredVx) : m.Dir;
        float[] tols = { 0.25f, 0.12f };
        m.VxTol = 0.05f * pp.MaxSpeed;
        foreach (var t in tols)
        {
            float tol = t * pp.MaxSpeed;
            float slow = m.RequiredVx - sign * tol;
            float fast = Mathf.Clamp(m.RequiredVx + sign * tol, -pp.MaxSpeed, pp.MaxSpeed);
            if (Mathf.Abs(m.RequiredVx) < 0.01f) { slow = -tol; fast = tol; } // 静止起跳：两个方向的残余速度都要验证
            bool slowOk = ReplayLands(LaunchState(m, c, slow, in pp, out _), m.Script, in pp, m.To, HalfHFor(m));
            yield return 0;
            if (!slowOk) continue; // 与原实现的 && 短路一致：慢速失败就不再验证快速
            bool fastOk = ReplayLands(LaunchState(m, c, fast, in pp, out _), m.Script, in pp, m.To, HalfHFor(m));
            yield return 0;
            if (fastOk) { m.VxTol = tol; break; }
        }
        if (m.VxTol < 0.1f * pp.MaxSpeed) m.Cost += 0.4f; // 容差很窄的边更容易失败
        if (hi - lo < 0.3f) m.Cost += 0.3f;              // 窗口很窄
    }

    /// <summary>
    /// 配置开关（Pathfinding.WindowBinarySearch，默认关）：起跳窗口用"指数探测 + 二分"求边界。
    /// 线性版每侧最多 10 次回放、遇首个失败即停；二分版常见 3–6 次。风险与校验见 <see cref="WindowExtentSteps"/>。
    /// </summary>
    public static bool BinaryWindow;


    /// <summary>
    /// 从 x0 朝 dir 方向、连续可用的最大步数（0..maxSteps）。
    ///
    /// 线性版的语义是"窗口从 x0 起必须连续"：执行层一旦进入 [LaunchXMin, LaunchXMax] 且速度达标就立刻起跳
    /// （PlanExecutor.ApproachLaunch），窗口内部不能有失败点。而"某点能否落到同一段"对起跳位置并不单调——
    /// 平移 0.25 格后轨迹可能擦到原本错开的方块，窗口中间出现"洞"。所以这里先指数探测 + 二分定位边界，
    /// 再回放校验边界内侧邻点与已接受区间中点；任一校验失败即判定不单调，整侧退回线性扫描（结果与线性版一致）。
    ///
    /// 残留风险：既不在边界邻点、也不在中点的"洞"不会被发现，窗口可能比线性版宽，NPC 从洞里起跳会落错段
    /// （计入该边的失败率代价并重规划）。开关默认关闭；开启后请用 npcnav stats 对比 landedOnTarget/launched，
    /// 并用 npcnav bench 看 window 阶段耗时，确认无回退再考虑改为默认开。
    /// </summary>
    /// <summary>
    /// WindowExtent 的分步版：每次探测（一次回放）让出一步，最后一次让出给出结果。
    /// 探测缓存改成局部数组——原来用共享静态数组，让出后别的建边任务会把它清掉。
    /// </summary>
    private static IEnumerable<int> WindowExtentSteps(Maneuver m, float x0, int dir, int maxSteps, Params p)
    {
        var pp = p; // 迭代器方法不能带 in 参数
        var probe = new sbyte[WindowSteps + 1];

        bool Lands(int step)
        {
            if (probe[step] != 0) return probe[step] == 1;
            float xx = x0 + dir * step * WindowStep;
            bool ok = ReplayLands(LaunchState(m, xx, m.RequiredVx, in pp, out _), m.Script, in pp, m.To, HalfHFor(m));
            probe[step] = ok ? (sbyte)1 : (sbyte)2;
            return ok;
        }

        // 无论成败都要让出：成功时下一步就是指数探测的第一次回放，中间不能夹两次仿真
        bool firstOk = Lands(1);
        yield return 0;
        if (!firstOk) yield break; // 最常见：窗口一步就断（与线性版同为 1 次回放）；最后一次让出的 0 即结果

        // 指数探测 2,4,8…：good = 最后一个成功步，bad = 第一个失败步（maxSteps+1 = 一直成功到上限）
        int good = 1, bad = maxSteps + 1;
        for (int step = 2; step <= maxSteps; step *= 2)
        {
            bool ok = Lands(step);
            yield return 0;
            if (ok) good = step;
            else { bad = step; break; }
        }
        while (bad - good > 1)
        {
            int mid = (good + bad) / 2;
            bool ok = Lands(mid);
            yield return 0;
            if (ok) good = mid; else bad = mid;
        }

        // 校验：边界内侧邻点 + 区间中点（step 1 已在上面测过）；保持原实现的短路顺序
        bool needLinear = false;
        if (good > 1)
        {
            needLinear = !Lands(good - 1);
            yield return 0;
            if (!needLinear)
            {
                needLinear = !Lands(good / 2);
                yield return 0;
            }
        }
        if (needLinear)
        {
            int lin = 0;
            for (int i = 1; i <= maxSteps; i++)
            {
                bool ok = Lands(i);
                yield return 0;
                if (!ok) break;
                lin = i;
            }
            yield return lin;
            yield break;
        }
        yield return good;
    }
}
