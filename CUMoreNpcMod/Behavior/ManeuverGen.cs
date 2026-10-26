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
    private const float MaxFallHeight = 75f;   // 冲击比 2.0 约对应 60+ 格落差，由 MaxPlannableImpact 截断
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
        public int Frames, Grab, Release, Jumps;
        public State EndState;
    }

    private static byte F(bool jump, byte extra = 0) => (byte)((jump ? InputFrame.FlagJump : 0) | extra);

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
            var ev = Step(ref s, inp, in p);
            _script.Add(inp);
            _traj.Add(s.Center);
            if ((ev & StepEvent.JumpRejected) != 0) return o; // 脚本要求的跳原生不会执行：整条作废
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
            if (s.Center.y < start.Center.y - MaxFallHeight) return o;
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
            if (!s.Grounded) left = true;
            if (left && s.Rope < 0 && (ev & StepEvent.Landed) != 0)
                return to.SameAs(SurfaceGraph.SpanUnderBody(s.Center));
        }
        return false;
    }

    // ───────────────────────── 入口 ─────────────────────────

    public static List<Maneuver> Build(Span s, int bucket)
    {
        var edges = new List<Maneuver>();
        if (!WorldGrid.Ready || !SurfaceGraph.TryGetBucketParams(bucket, out var p)) return edges;

        AddWalkLinks(s, edges, in p, bucket);

        var cands = new List<Maneuver>();
        var samples = Samples(s);
        float rise = p.JumpSpeed * p.JumpMult * p.JumpSpeed * p.JumpMult / (2f * Mathf.Abs(p.GravityY * p.GravityScale));
        foreach (var x in samples)
        {
            for (sbyte dir = -1; dir <= 1; dir += 2)
            {
                for (int r = 0; r < 3; r++)
                {
                    float vx = dir * p.MaxSpeed * (r * 0.5f);
                    if (r > 0 && !HasRunway(s, x, dir, vx, bucket)) continue;
                    for (int air = 0; air < 3; air++)
                        TryJump(s, x, dir, vx, r, air, in p, bucket, cands);
                }
                TryWallChains(s, x, dir, rise, in p, bucket, cands);
            }
        }
        for (sbyte dir = -1; dir <= 1; dir += 2)
            for (int air = 0; air < 3; air++)
                TryWalkOff(s, dir, air, in p, bucket, cands);
        TryRopes(s, samples, rise, in p, bucket, cands);

        Select(cands, edges, in p, bucket);
        return edges;
    }

    private static List<float> Samples(Span s)
    {
        var list = new List<float>();
        int w = s.Width;
        int n = Mathf.Clamp(1 + (w + 2) / 4, 1, MaxSamples);
        if (n == 1) { list.Add(WorldGrid.CellToWorld(s.XMin + w / 2, 0).x); return list; }
        for (int i = 0; i < n; i++)
        {
            int cx = s.XMin + Mathf.RoundToInt(i * (w - 1) / (float)(n - 1));
            float x = WorldGrid.CellToWorld(cx, 0).x;
            if (list.Count == 0 || Mathf.Abs(list[list.Count - 1] - x) > 0.1f) list.Add(x);
        }
        return list;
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

    private static void TryJump(Span s, float x, sbyte dir, float vx, int runup, int air, in Params p, int bucket, List<Maneuver> cands)
    {
        Policy pol = air switch
        {
            0 => (int f, in State st) => new InputFrame(dir, F(f == 0)),
            1 => (int f, in State st) => f == 0 ? new InputFrame(dir, InputFrame.FlagJump) : new InputFrame(st.Vel.y > 0f ? dir : (sbyte)0),
            _ => (int f, in State st) => f == 0 ? new InputFrame(dir, InputFrame.FlagJump) : new InputFrame(st.Vel.y > 0f ? dir : (sbyte)-dir),
        };
        var o = Simulate(State.Standing(s.BodyCenterAt(x), vx), pol, in p, MaxFrames);
        if (!o.Ok) return;
        var to = SurfaceGraph.SpanUnderBody(o.End);
        if (to == null || to.SameAs(s)) return;
        var m = Make(s, to, ManeuverKind.Jump, dir, (byte)(runup * 4 + air), x, vx, in o, in p, bucket,
            _script.ToArray(), _traj.ToArray(), System.Array.Empty<int>());
        if (m == null) return;
        m.CorrectFromFrame = 1;
        cands.Add(m);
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

    private static void TryWalkOff(Span s, sbyte dir, int air, in Params p, int bucket, List<Maneuver> cands)
    {
        float edgeX = dir > 0 ? s.WorldXMax : s.WorldXMin;
        var st = State.Standing(s.BodyCenterAt(s.ClampWorldX(edgeX - dir * 1.5f)), dir * p.MaxSpeed);
        if (!PreWalkToLiftoff(ref st, s, dir, in p)) return;
        Policy pol = air switch
        {
            0 => (int f, in State x) => new InputFrame(dir),
            1 => (int f, in State x) => new InputFrame(0),
            _ => (int f, in State x) => new InputFrame((sbyte)-dir),
        };
        var o = Simulate(st, pol, in p, MaxFrames);
        if (!o.Ok) return;
        var to = SurfaceGraph.SpanUnderBody(o.End);
        if (to == null || to.SameAs(s)) return;
        var m = Make(s, to, ManeuverKind.WalkOff, dir, (byte)air, st.Center.x, st.Vel.x, in o, in p, bucket,
            _script.ToArray(), _traj.ToArray(), System.Array.Empty<int>());
        if (m == null) return;
        m.CorrectFromFrame = 0;
        cands.Add(m);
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

    private static void TryRopes(Span s, List<float> samples, float rise, in Params p, int bucket, List<Maneuver> cands)
    {
        var ropes = Ropes;
        if (ropes.Length == 0) return;
        var near = new List<float>(3);
        for (int ri = 0; ri < ropes.Length; ri++)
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
    }

    // ───────────────────────── 空中重规划 ─────────────────────────

    /// <summary>
    /// 从任意空中状态（State.FromBody）仿真一个简单空中策略，返回落点段与可回放脚本（Kind=Recover）。
    /// holdX：全程方向；wallJumpFirst：首帧蹬墙（仅在贴墙窗口内有效）。
    /// </summary>
    internal static Maneuver? RecoverCandidate(State start, sbyte holdX, bool wallJumpFirst, in Params p, int bucket)
    {
        Policy pol = (int f, in State st) => new InputFrame(holdX, F(f == 0 && wallJumpFirst));
        var o = Simulate(start, pol, in p, MaxFrames);
        if (!o.Ok) return null;
        var to = SurfaceGraph.SpanUnderBody(o.End);
        if (to == null) return null;
        float fall = FallCost(FallImpactRatio(o.LandVy, p.BaseJumpSpeed));
        return new Maneuver
        {
            From = to, To = to, Kind = ManeuverKind.Recover, Dir = holdX, Variant = (byte)(wallJumpFirst ? 1 : 0),
            Script = _script.ToArray(), Trajectory = _traj.ToArray(),
            WallJumpFrames = _wall.ToArray(), CorrectFromFrame = wallJumpFirst ? 1 : 0,
            LandX = o.End.x, Duration = o.Frames * Dt, FallDamage = fall, Bucket = bucket,
            Cost = o.Frames * Dt + fall,
        };
    }

    // ───────────────────────── 组装/筛选 ─────────────────────────

    private static Maneuver? Make(Span from, Span to, ManeuverKind kind, sbyte dir, byte variant, float x, float vx,
        in Outcome o, in Params p, int bucket, InputFrame[] script, Vector2[] traj, int[] wall)
    {
        float impact = FallImpactRatio(o.LandVy, p.BaseJumpSpeed);
        if (impact > MaxPlannableImpact) return null; // 要害受伤概率显著：不作为可规划边
        float fall = FallCost(impact);
        float stamina = (o.Jumps - wall.Length) * 1f + wall.Length * 0.7f;
        float dur = o.Frames * Dt;
        return new Maneuver
        {
            From = from, To = to, Kind = kind, Dir = dir, Variant = variant,
            LaunchXMin = x, LaunchXMax = x, RequiredVx = vx, VxTol = 0.05f * p.MaxSpeed,
            Script = script, Trajectory = traj, WallJumpFrames = wall,
            LandX = o.End.x, Duration = dur, FallDamage = fall, Stamina = stamina, Bucket = bucket,
            // 体力系数 0.3：跳一次≈0.3s 步行；下落本身只计时间（WalkOff 无体力），不再被当成"危险动作"
            Cost = dur + 0.3f * stamina + fall + (to.Toxic ? 4f : 0f) + (Mathf.Abs(vx) > 0.1f ? 0.1f : 0f),
        };
    }

    /// <summary>每个目标段保留代价最低的边，外加一条起跳位置明显不同的备选；再为入选边求窗口与容差。</summary>
    private static void Select(List<Maneuver> cands, List<Maneuver> edges, in Params p, int bucket)
    {
        cands.Sort((a, b) => a.Cost.CompareTo(b.Cost));
        var kept = new Dictionary<long, List<Maneuver>>();
        foreach (var m in cands)
        {
            var key = m.To.GeoKey;
            if (!kept.TryGetValue(key, out var list)) kept[key] = list = new List<Maneuver>(2);
            if (list.Count >= 2) continue;
            if (list.Count == 1 && list[0].Kind == m.Kind && Mathf.Abs(list[0].LaunchXMin - m.LaunchXMin) < 2f) continue;
            list.Add(m);
        }
        foreach (var list in kept.Values)
            foreach (var m in list)
            {
                ComputeWindow(m, in p, bucket);
                edges.Add(m);
            }
    }

    private static State LaunchState(Maneuver m, float x, float vx, in Params p, out bool ok)
    {
        ok = true;
        if (m.Kind != ManeuverKind.WalkOff) return State.Standing(m.From.BodyCenterAt(x), vx);
        float edgeX = m.Dir > 0 ? m.From.WorldXMax : m.From.WorldXMin;
        var st = State.Standing(m.From.BodyCenterAt(m.From.ClampWorldX(edgeX - m.Dir * x)), vx);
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
            if (Mathf.Abs(m.RequiredVx) < 0.01f) slow = -sign * tol;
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
