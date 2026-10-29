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
        public State EndState;
    }

    /// <summary>
    /// 游泳：在液体里 Body.Jump 不要求着地（2380 wasWater），冷却 0.25s。目标高于身体或身体正在下沉时就跳，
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
    public static long StatCandidates, StatSamples, StatSkippedFanOuts;
    public static double StatMaxStepMs;
    private static readonly System.Diagnostics.Stopwatch _phaseSw = System.Diagnostics.Stopwatch.StartNew();
    private static double _mark;
    private static int _markSims;

    public static void ResetPhaseStats()
    {
        System.Array.Clear(PhaseMs, 0, PhaseCount);
        System.Array.Clear(PhaseSims, 0, PhaseCount);
        StatCandidates = StatSamples = StatSkippedFanOuts = 0;
    }

    private static void Mark()
    {
        _mark = _phaseSw.Elapsed.TotalMilliseconds;
        _markSims = SurfaceGraph.StatSims;
    }

    private static void Lap(int phase)
    {
        double now = _phaseSw.Elapsed.TotalMilliseconds;
        PhaseMs[phase] += now - _mark;
        PhaseSims[phase] += SurfaceGraph.StatSims - _markSims;
        _mark = now;
        _markSims = SurfaceGraph.StatSims;
    }

    // ───────────────────────── 仿真 ─────────────────────────

    private static Outcome Simulate(State start, Policy policy, in Params p, int maxFrames, bool stopOnGrab = false)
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
            var ev = Step(ref s, inp, in p);
            if (wetBefore && (ev & StepEvent.Jumped) != 0) o.SwimJumps++;
            _script.Add(inp);
            _traj.Add(s.Center);
            if ((ev & StepEvent.JumpRejected) != 0) return o; // 脚本要求的跳原生不会执行：整条作废
            if ((ev & StepEvent.InLiquid) != 0)
            {
                o.LiquidFrames++;
                if (LiquidHarmful(s.Liquid)) { o.Harmful = true; return o; } // 烫伤液体：整条作废
            }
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
    internal static bool ReplayLands(State s, InputFrame[] script, in Params p, Span to)
    {
        SurfaceGraph.StatSims++;
        bool left = !s.Grounded;
        sbyte tailX = script.Length > 0 ? script[script.Length - 1].X : (sbyte)0;
        int total = script.Length + ReplayTail;
        for (int i = 0; i < total; i++)
        {
            var inp = i < script.Length ? script[i] : new InputFrame(tailX);
            var ev = Step(ref s, inp, in p);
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
            if (!_it.MoveNext()) Done = true;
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
            for (sbyte dir = -1; dir <= 1; dir += 2)
            {
                TryWallChains(s, x, dir, rise, in p, bucket, cands);
                Lap(PhWall);
                yield return 0;
            }
        }
        // 每根绳一步（一根近处的绳要仿真 进入 × 出口高度 × 方向，实测单步可达 15ms）
        int ropeCount = Ropes.Length;
        for (int ri = 0; ri < ropeCount && ri < Ropes.Length; ri++)
        {
            if (!TryRopes(s, samples, rise, in p, bucket, cands, ri)) continue;
            Lap(PhRope);
            yield return 0;
        }

        StatCandidates += cands.Count;
        StatSamples += samples.Count;
        foreach (var m in SelectKept(cands))
        {
            ComputeWindow(m, in p, bucket);
            edges.Add(m);
            Lap(PhWindow);
            yield return 0;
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

    private static bool HasRunway(Span s, float x, sbyte dir, float vx, int bucket)
    {
        float dist = dir > 0 ? x - s.WorldXMin : s.WorldXMax - x;
        return SurfaceGraph.RunwayFor(bucket, vx) <= dist + 0.3f;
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
            float pri = covered * 1000f + Mathf.Abs(tx - natural) + Mathf.Abs(ty - launch.Center.y) * 0.25f;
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
        }
    }

    private static void AddAir(Span s, ManeuverKind kind, sbyte dir, byte variant, float x, float vx, bool jump,
        in Outcome o, in Params p, int bucket, List<Maneuver> cands)
    {
        var to = SurfaceGraph.SpanUnderBody(o.End);
        if (to == null || to.SameAs(s)) return;
        if (kind == ManeuverKind.Jump && dir == 0) dir = (sbyte)(o.End.x >= x ? 1 : -1);
        var m = Make(s, to, kind, dir, variant, x, vx, in o, in p, bucket,
            _script.ToArray(), _traj.ToArray(), System.Array.Empty<int>());
        if (m == null) return;
        m.CorrectFromFrame = jump ? 1 : 0;
        cands.Add(m);
        _cover.TryGetValue(to, out int c);
        _cover[to] = c + 1;
    }

    /// <summary>离地判定点：身体中心越过段端格中心 0.5 以上且已离地（执行层用同一判据定 t0）。</summary>
    internal const float WalkOffLiftMargin = 0.5f;

    private static bool PreWalkToLiftoff(ref State st, Span s, sbyte dir, in Params p)
    {
        float edgeX = dir > 0 ? s.WorldXMax : s.WorldXMin;
        for (int guard = 0; guard < 90; guard++)
        {
            if (!st.Grounded && (st.Center.x - edgeX) * dir >= WalkOffLiftMargin) return true;
            Step(ref st, new InputFrame(dir), in p);
            if (st.Center.y < s.BodyCenterAt(edgeX).y - 3f && (st.Center.x - edgeX) * dir < 0f) return false;
        }
        return false;
    }

    /// <summary>走出边缘：满速走到离地点，之后与跳跃共用包络 + 转向展开（空中可减速贴回崖壁下方，也可横飘到远处平台）。</summary>
    private static void TryWalkOff(Span s, sbyte dir, float rise, in Params p, int bucket, List<Maneuver> cands)
    {
        float edgeX = dir > 0 ? s.WorldXMax : s.WorldXMin;
        float sx = FreeX(s, s.ClampWorldX(edgeX - dir * 1.5f));
        if (float.IsNaN(sx)) return;
        var st = State.Standing(s.BodyCenterAt(sx), dir * p.MaxSpeed);
        if (!PreWalkToLiftoff(ref st, s, dir, in p)) return;
        FanOut(s, ManeuverKind.WalkOff, dir, 0, st.Center.x, st.Vel.x, st, false, rise, in p, bucket, cands);
    }

    private static void TryWallChains(Span s, float x, sbyte side, float rise, in Params p, int bucket, List<Maneuver> cands)
    {
        // 墙面锚点：side 方向 1~4 格内首个挡住胸口高度的实心列，且向上延伸超过普通跳 70% 的高度
        int cell = WorldGrid.WorldToCell(new Vector2(x, 0f)).x;
        int y = s.HeightAt(cell);
        int wallCol = int.MinValue;
        for (int d = 1; d <= 4; d++)
            if (WorldGrid.IsSolid(cell + side * d, y + 2)) { wallCol = cell + side * d; break; }
        if (wallCol == int.MinValue || !WorldGrid.IsSolid(wallCol, y + Mathf.CeilToInt(rise * 0.7f))) return;

        int modes = p.HasClimbingClaws ? 2 : 1;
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
                var o = Simulate(start, pol, in p, MaxFrames);
                if (jumps < n) break; // 没用满 n 次就落地：更大的 n 只会重复
                if (!o.Ok) continue;
                var to = SurfaceGraph.SpanUnderBody(o.End);
                if (to == null || to.SameAs(s)) continue;
                var wall = _wall.ToArray();
                var m = Make(s, to, ManeuverKind.WallChain, side,
                    (byte)((mode << 7) | (kk << 6) | (fi << 5) | n), x, 0f, in o, in p, bucket,
                    _script.ToArray(), _traj.ToArray(), wall);
                if (m == null) continue;
                m.CorrectFromFrame = wall.Length > 0 ? wall[wall.Length - 1] + 1 : 1;
                cands.Add(m);
            }
        }
    }

    /// <summary>只处理第 only 根绳；返回是否做了仿真（远处的绳直接跳过，不占一步）。</summary>
    private static bool TryRopes(Span s, List<float> samples, float rise, in Params p, int bucket, List<Maneuver> cands, int only)
    {
        var ropes = Ropes;
        if (only < 0 || only >= ropes.Length) return false;
        var near = new List<float>(3);
        bool worked = false;
        for (int ri = only; ri == only; ri++)
        {
            var r = ropes[ri];
            near.Clear();
            foreach (var x in samples)
                if (Mathf.Abs(r.X - x) <= 10f) near.Add(x);
            if (near.Count == 0) continue;
            worked = true;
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
                    var oe = Simulate(State.Standing(c, 0f), entry, in p, 120, stopOnGrab: true);
                    if (!oe.Ok || oe.EndState.Rope != ri) continue;
                    var entryScript = _script.ToArray();
                    var entryTraj = _traj.ToArray();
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
                            var o = Simulate(oe.EndState, climb, in p, MaxFrames);
                            if (!o.Ok) continue;
                            var to = SurfaceGraph.SpanUnderBody(o.End);
                            if (to == null || to.SameAs(s)) continue;

                            var script = new InputFrame[entryScript.Length + _script.Count];
                            entryScript.CopyTo(script, 0);
                            _script.CopyTo(script, entryScript.Length);
                            var traj = new Vector2[entryTraj.Length + _traj.Count - 1];
                            entryTraj.CopyTo(traj, 0);
                            for (int i = 1; i < _traj.Count; i++) traj[entryTraj.Length + i - 1] = _traj[i];
                            o.Frames += oe.Frames;
                            o.Jumps += entryJumps;
                            int release = o.Release >= 0 ? o.Release + entryScript.Length : -1;

                            var m = Make(s, to, ManeuverKind.Rope, dir, (byte)((ei << 2) | (xd << 1) | mode), x, 0f, in o, in p, bucket,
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
        return worked;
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
        in Outcome o, in Params p, int bucket, InputFrame[] script, Vector2[] traj, int[] wall)
    {
        float impact = FallImpactRatio(o.LandVy, p.BaseJumpSpeed);
        if (impact > GenMaxImpact) return null; // 超过健康腿部的脱臼起点：任何伤情下都不可走
        float wet = o.LiquidFrames * Dt;
        if (wet > MaxLiquidSeconds) return null; // 长时间泡在液体里（呼吸/体温）：不作为可规划边
        // 体力：地面跳 1、蹬墙 0.7、水中跳 0.35（Body 2395）
        float stamina = (o.Jumps - wall.Length - o.SwimJumps) * 1f + wall.Length * 0.7f + o.SwimJumps * 0.35f;
        float dur = o.Frames * Dt + wet * 0.5f; // 泡水（湿身、降温）按时间额外计价
        return new Maneuver
        {
            From = from, To = to, Kind = kind, Dir = dir, Variant = variant,
            LaunchXMin = x, LaunchXMax = x, RequiredVx = vx, VxTol = 0.05f * p.MaxSpeed,
            Script = script, Trajectory = traj, WallJumpFrames = wall,
            LandX = o.End.x, Duration = dur, Impact = impact, Stamina = stamina, Bucket = bucket,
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
        var kept = new Dictionary<long, List<Maneuver>>();
        foreach (var m in cands)
        {
            var key = m.To.GeoKey;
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
        ok = PreWalkToLiftoff(ref st, m.From, m.Dir, in p);
        return st;
    }

    private static void ComputeWindow(Maneuver m, in Params p, int bucket)
    {
        if (m.Kind == ManeuverKind.WalkOff)
        {
            // 走出边：窗口=离地点；容差=能否从边缘内侧 0.6 格静止起步走出后仍落到同一段
            var st = LaunchState(m, 0.6f, 0f, in p, out bool ok);
            m.VxTol = ok && ReplayLands(st, m.Script, in p, m.To) ? p.MaxSpeed : 0.15f * p.MaxSpeed;
            return;
        }

        float x0 = m.LaunchXMin;
        float min = m.From.WorldXMin - EdgeOvershoot, max = m.From.WorldXMax + EdgeOvershoot;
        float lo = x0, hi = x0;
        for (int i = 1; i <= WindowSteps; i++)
        {
            float xx = x0 - i * WindowStep;
            if (xx < min || !ReplayLands(LaunchState(m, xx, m.RequiredVx, in p, out _), m.Script, in p, m.To)) break;
            lo = xx;
        }
        for (int i = 1; i <= WindowSteps; i++)
        {
            float xx = x0 + i * WindowStep;
            if (xx > max || !ReplayLands(LaunchState(m, xx, m.RequiredVx, in p, out _), m.Script, in p, m.To)) break;
            hi = xx;
        }
        m.LaunchXMin = lo;
        m.LaunchXMax = hi;

        // 速度容差：窗口中心处 req±tol 都能落到同一段
        float c = (lo + hi) * 0.5f;
        float sign = m.RequiredVx != 0f ? Mathf.Sign(m.RequiredVx) : m.Dir;
        float[] tols = { 0.25f, 0.12f };
        m.VxTol = 0.05f * p.MaxSpeed;
        foreach (var t in tols)
        {
            float tol = t * p.MaxSpeed;
            float slow = m.RequiredVx - sign * tol;
            float fast = Mathf.Clamp(m.RequiredVx + sign * tol, -p.MaxSpeed, p.MaxSpeed);
            if (Mathf.Abs(m.RequiredVx) < 0.01f) { slow = -tol; fast = tol; } // 静止起跳：两个方向的残余速度都要验证
            if (ReplayLands(LaunchState(m, c, slow, in p, out _), m.Script, in p, m.To)
                && ReplayLands(LaunchState(m, c, fast, in p, out _), m.Script, in p, m.To))
            {
                m.VxTol = tol;
                break;
            }
        }
        if (m.VxTol < 0.1f * p.MaxSpeed) m.Cost += 0.4f; // 容差很窄的边更容易失败
        if (hi - lo < 0.3f) m.Cost += 0.3f;              // 窗口很窄
    }
}
