// 离线寻路沙盒：链接 Mod 真实算法源码，在合成地图（回归）或 npcnav dumpmap 导出的真实整层地图上
// 跑建边 / 规划 / 执行器，并输出表格、CSV 与地形路径图。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using CUMoreNpcMod.Behavior;
using UnityEngine;
using Span = CUMoreNpcMod.Behavior.Span;

namespace NavSandbox;

internal static class Program
{
    private sealed class Opts
    {
        public string Command = "all";
        public int Seed = 12345;
        public int W = 192, H = 96;
        public int Pairs = 40;
        public int RegionHalf = 48;
        public int MaxFrames = 4000;
        public int Scale = 4;
        public string Out = "out";
        public bool Verbose, Binary, NoAirCrouch, ForceAirCrouch;
        public float MaxSpeed = 25.4f, JumpSpeed = 25.4f, ForcePerMass = 81f;
        public float Slowdown = 0.2f, WallSlide = 0.1f, LegMult = 1f, Gravity = -55f;

        // ── 真实地图 ──
        public string? MapPath;
        public string? DumpPath;
        public int Cx = -1, Cy = -1;
        public int Buildings;
        public bool StartFree = true;
        public int SrcX = -1, SrcY = -1, DstX = -1, DstY = -1;

        // ── 区域窗口（CollectRegion 写入，渲染按它裁剪）──
        public int WinX0, WinY0, WinX1, WinY1;
    }

    private static int Main(string[] args)
    {
        var o = Parse(args);
        // 默认关；--aircrouch 打开，--noaircrouch 显式关闭（对照用）
        if (o.ForceAirCrouch) ManeuverGen.AirCrouchEnabled = true;
        if (o.NoAirCrouch) ManeuverGen.AirCrouchEnabled = false;
        Directory.CreateDirectory(o.Out);
        CUMoreNpcMod.DebugTools.NpcDbg.Verbose = o.Verbose;

        var map = SetupWorld(o);
        Console.WriteLine($"== NavSandbox ==  命令={o.Command} 输出={Path.GetFullPath(o.Out)}");
        Console.WriteLine($"地图来源：{map.Source}  尺寸={map.Width}x{map.Height}  halfW/H={map.HalfWidth}/{map.HalfHeight}  " +
                          $"层={map.Layer}/{map.Layers}  区块={map.ChunkW}x{map.ChunkH}");
        Console.WriteLine($"地图：实心格 {map.CountSolid()}，绳索 {map.Ropes.Count}，液体格 {CountLiquid(map)}，" +
                          $"建筑碰撞体 {map.Buildings.Count}，方块属性 {map.BlockFlags.Count} 种");

        if (!string.IsNullOrEmpty(o.DumpPath))
        {
            map.Save(o.DumpPath);
            Console.WriteLine($"已按 dumpmap 布局写出：{Path.GetFullPath(o.DumpPath)}（{new FileInfo(o.DumpPath).Length} B）");
        }

        var body = MakeBody(o);
        int bucket = SurfacePlanner.BucketFor(body, out var p);
        Console.WriteLine($"能力档 bucket={bucket}：max={p.MaxSpeed:F1} jump={p.JumpSpeed:F1} force/m={p.MoveForce / p.Mass:F1} " +
                          $"drag={p.LinearDrag:F2} dt={NpcTraversalSim.Dt:F3} 重力={p.GravityY * p.GravityScale:F1} " +
                          $"slowdown={p.SlowdownAmount:F2} wallSlide={p.WallSlideSlowdown:F2} legMult={p.LegSpeedMult:F2} " +
                          $"windowBinary={(o.Binary ? "ON" : "OFF")}");

        var spans = CollectRegion(o, map);
        Console.WriteLine($"区域窗口 x[{o.WinX0}..{o.WinX1}] y[{o.WinY0}..{o.WinY1}]，地面段：{spans.Count}（宽度 ≤2：{spans.Count(s => s.Width <= 2)}，" +
                          $"3-5：{spans.Count(s => s.Width is >= 3 and <= 5)}，6-15：{spans.Count(s => s.Width is >= 6 and <= 15)}，" +
                          $">15：{spans.Count(s => s.Width > 15)}）");

        RenderMap(Path.Combine(o.Out, "map.png"), map, o, spans, null, null, null);

        switch (o.Command)
        {
            case "gen": break;
            case "bench": RunBench(o, map, spans, bucket); break;
            case "plan": RunPlan(o, map, spans, body); break;
            case "exec": RunExec(o, map, spans, body, bucket); break;
            case "narrow": Narrow.Run(o.Out, o.WinX0, o.WinX1, o.WinY0, o.WinY1, body); break;
            case "audit": Audit.Run(o.WinX0, o.WinX1, o.WinY0, o.WinY1, body); break;
            case "probe": Probe.Run(o.SrcX, o.SrcY, o.DstX, o.DstY, body); break;
            default:
                RunBench(o, map, spans, bucket);
                RunPlan(o, map, spans, body);
                RunExec(o, map, spans, body, bucket);
                break;
        }

        Console.WriteLine($"完成。产物目录：{Path.GetFullPath(o.Out)}");
        return 0;
    }

    // ───────────────────────── 世界与身体 ─────────────────────────

    private static SynthMap SetupWorld(Opts o)
    {
        SynthMap map;
        if (!string.IsNullOrEmpty(o.MapPath))
        {
            map = SynthMap.Load(o.MapPath);
            if (Math.Abs(map.HalfWidth - map.Width / 2f) > 0.01f || Math.Abs(map.HalfHeight - map.Height / 2f) > 0.01f)
                Console.WriteLine($"[warn] halfWidth/halfHeight（{map.HalfWidth}/{map.HalfHeight}）与尺寸一半不符，坐标换算可能偏移");
        }
        else
        {
            map = SynthMap.Generate(o.Seed, o.W, o.H);
            if (o.Buildings > 0) AddTestBuildings(map, o.Buildings);
        }

        var world = new WorldGeneration
        {
            worldBlocks = map.Blocks,
            halfWidth = map.HalfWidth,
            halfHeight = map.HalfHeight,
            biomeDepth = map.Layer,
            amountOfLayers = map.Layers
        };
        foreach (var kv in map.BlockFlags)
            world.SetBlockInfo(kv.Key, kv.Value.toxicity, kv.Value.slippery);
        WorldGeneration.world = world;

        var fm = new FluidManager();
        fm.SetLiquids(map.Liquids);
        FluidManager.main = fm;

        Climbable.allClimbables = map.Ropes;
        Body.RopeById.Clear();
        foreach (var r in map.Ropes) Body.RopeById[r.GetInstanceID()] = r;

        // 建筑碰撞体交给桩物理：WorldGrid.ApplyDynamic 会像游戏里一样把它们叠加成动态障碍格
        SandboxPhysics.SetBuildings(map.Buildings);

        Physics2D.gravity = new Vector2(0f, o.Gravity);
        Time.Reset();
        Time.fixedDeltaTime = 0.02f;
        NpcTraversalSim.SyncTimestep();
        NpcTraversalSim.RefreshRopes(force: true);
        WorldGrid.ClearAll();
        SurfaceGraph.ClearAll();
        ManeuverGen.BinaryWindow = o.Binary;
        ManeuverGen.ResetPhaseStats();
        return map;
    }

    /// <summary>往合成地图里塞几块测试建筑 AABB，用来验证桩物理确实被 WorldGrid.ApplyDynamic 采信。</summary>
    private static void AddTestBuildings(SynthMap map, int n)
    {
        var rnd = new Random(4242);
        for (int i = 0; i < n; i++)
        {
            int cx = rnd.Next(8, map.Width - 8);
            int cy = rnd.Next(8, map.Height - 8);
            int hw = rnd.Next(1, 4), hh = rnd.Next(1, 4);
            float x0 = cx - map.HalfWidth, y0 = cy - map.HalfHeight;
            map.Buildings.Add(new Bounds(new Vector3(x0, y0, 0f), new Vector3(x0 + hw * 2f, y0 + hh * 2f, 0f)));
        }
    }

    private static Body MakeBody(Opts o)
    {
        var b = new Body
        {
            maxSpeed = o.MaxSpeed,
            jumpSpeed = o.JumpSpeed,
            moveForce = o.ForcePerMass * 10f,
            slowdownAmount = o.Slowdown,
            wallSlideSlowdown = o.WallSlide,
            legSpeedMult = o.LegMult
        };
        b.rb.mass = 10f;
        return b;
    }

    private static List<Span> CollectRegion(Opts o, SynthMap map)
    {
        var list = new List<Span>();
        int cx = o.Cx >= 0 ? o.Cx : map.Width / 2;
        int cy = o.Cy >= 0 ? o.Cy : map.Height / 2;
        int x0 = Math.Max(1, cx - o.RegionHalf), x1 = Math.Min(map.Width - 2, cx + o.RegionHalf);
        int y0 = Math.Max(1, cy - o.RegionHalf), y1 = Math.Min(map.Height - 2, cy + o.RegionHalf);
        if (x1 < x0) { x0 = 1; x1 = Math.Max(1, map.Width - 2); }
        if (y1 < y0) { y0 = 1; y1 = Math.Max(1, map.Height - 2); }
        o.WinX0 = x0; o.WinX1 = x1; o.WinY0 = y0; o.WinY1 = y1;
        SurfaceGraph.CollectSpans(x0, x1, y0, y1, list);
        return list;
    }

    private static int CountLiquid(SynthMap m)
    {
        int n = 0;
        for (int x = 0; x < m.Width; x++)
        for (int y = 0; y < m.Height; y++)
            if (m.Liquids[x, y] != 0) n++;
        return n;
    }

    // ───────────────────────── bench：建边 ─────────────────────────

    private sealed class BenchRow
    {
        public Span S = null!;
        public double Ms, MaxStepMs;
        public int Sims, Edges, MaxStepSims;
    }

    private static void RunBench(Opts o, SynthMap map, List<Span> spans, int bucket)
    {
        Console.WriteLine();
        Console.WriteLine("── bench：逐段建边 ──");
        // ClearAll 会把已有段标记 Stale 并清空能力档表：必须重新收集段、重新登记档位，否则 BuildJob 一步就结束
        SurfaceGraph.ClearAll();
        spans.Clear();
        spans.AddRange(CollectRegion(o, map));
        bucket = SurfacePlanner.BucketFor(MakeBody(o), out _);
        // JIT 预热：先完整建一段再清空重测，否则首次编译会把 ms/段 抬高 15% 以上
        if (spans.Count > 0)
        {
            var warmJob = new ManeuverGen.BuildJob(spans[0], bucket);
            while (!warmJob.Step()) { }
        }
        SurfaceGraph.ClearAll();
        spans.Clear();
        spans.AddRange(CollectRegion(o, map));
        bucket = SurfacePlanner.BucketFor(MakeBody(o), out _);
        ManeuverGen.ResetPhaseStats();
        Console.WriteLine($"重新收集段：{spans.Count}（已做一次 JIT 预热）");

        var rows = new List<BenchRow>(spans.Count);
        var sw = new Stopwatch();
        foreach (var s in spans)
        {
            var job = new ManeuverGen.BuildJob(s, bucket);
            int sims0 = SurfaceGraph.StatSims;
            double maxStep = 0;
            int maxStepSims = 0;
            sw.Restart();
            while (true)
            {
                long t0 = sw.ElapsedTicks;
                int s0 = SurfaceGraph.StatSims;
                bool done = job.Step();
                double ms = (sw.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
                if (ms > maxStep) maxStep = ms;
                int stepSims = SurfaceGraph.StatSims - s0;
                if (stepSims > maxStepSims) maxStepSims = stepSims;
                if (done) break;
            }
            double total = sw.Elapsed.TotalMilliseconds;
            SurfaceGraph.InstallEdges(job.Span, job.Bucket, job.Edges);
            rows.Add(new BenchRow { S = s, Ms = total, MaxStepMs = maxStep, Sims = SurfaceGraph.StatSims - sims0, Edges = job.Edges.Count, MaxStepSims = maxStepSims });
        }

        var msList = rows.Select(r => r.Ms).OrderBy(v => v).ToList();
        var simList = rows.Select(r => (double)r.Sims).OrderBy(v => v).ToList();
        double totalMs = rows.Sum(r => r.Ms);
        Console.WriteLine($"段数={rows.Count}  ms/段 avg={Avg(msList):F2} p50={Pct(msList, 0.5):F2} p90={Pct(msList, 0.9):F2} max={msList[^1]:F2}");
        Console.WriteLine($"仿真/段 avg={Avg(simList):F0} p90={Pct(simList, 0.9):F0}  ms/sim={(SurfaceGraph.StatSims > 0 ? totalMs / SurfaceGraph.StatSims : 0):F4}");
        Console.WriteLine($"单步最大 {rows.Max(r => r.MaxStepMs):F2}ms（规划预算 3.5ms / 预热 1.5ms；沙盒是 CoreCLR 全优化，比游戏内 Mono 快约 3 倍，绝对值不可跨运行时比）");
        Console.WriteLine($"单步最大仿真数 {rows.Max(r => r.MaxStepSims)}（与运行时无关的粒度指标：一次 yield 内做了多少次仿真）");

        Console.WriteLine("按段宽分组：");
        Console.WriteLine("  宽度      段数   ms/段avg   ms/段p90   仿真/段   边/段   最大单步ms");
        foreach (int b in Enumerable.Range(0, SurfaceGraph.WidthBucketCount - 1))
        {
            var g = rows.Where(r => SurfaceGraph.WidthBucket(r.S) == b).ToList();
            if (g.Count == 0) continue;
            var gm = g.Select(r => r.Ms).OrderBy(v => v).ToList();
            Console.WriteLine($"  {SurfaceGraph.WidthBucketName(b),-8} {g.Count,5} {Avg(gm),9:F2} {Pct(gm, 0.9),10:F2} {g.Average(r => r.Sims),9:F0} {g.Average(r => r.Edges),7:F1} {g.Max(r => r.MaxStepMs),11:F2}");
        }

        double phaseTotal = ManeuverGen.PhaseMs.Sum();
        Console.WriteLine("阶段占比：");
        for (int i = 0; i < ManeuverGen.PhaseCount; i++)
            Console.WriteLine($"  {ManeuverGen.PhaseNames[i],-10} {ManeuverGen.PhaseMs[i],9:F1}ms ({(phaseTotal > 0 ? 100 * ManeuverGen.PhaseMs[i] / phaseTotal : 0),5:F1}%)  仿真 {ManeuverGen.PhaseSims[i]}");

        Console.WriteLine("各阶段单步最大仿真数：" + string.Join("  ",
            Enumerable.Range(0, ManeuverGen.PhaseCount).Select(i => $"{ManeuverGen.PhaseNames[i]}={ManeuverGen.PhaseMaxStepSims[i]}")));

        using var w = new StreamWriter(Path.Combine(o.Out, "bench.csv"), false, new System.Text.UTF8Encoding(false));
        w.WriteLine("xMin,xMax,width,y,ms,sims,edges,maxStepMs,maxStepSims");
        foreach (var r in rows)
            w.WriteLine(string.Join(",", r.S.XMin, r.S.XMax, r.S.Width, r.S.HeightAt(r.S.XMin),
                r.Ms.ToString("F3", CultureInfo.InvariantCulture), r.Sims, r.Edges,
                r.MaxStepMs.ToString("F3", CultureInfo.InvariantCulture), r.MaxStepSims));
        Console.WriteLine($"CSV：{Path.Combine(o.Out, "bench.csv")}");

        CountRunwayDeficits(spans, bucket);

        var edges = new List<(Vector2 a, Vector2 b)>();
        foreach (var s in spans)
            if (SurfaceGraph.TryGetCachedEdges(s, bucket, out var list))
                foreach (var m in list)
                    edges.Add((s.BodyCenterAt(m.LaunchCenter), m.To.BodyCenterAt(m.LandX)));
        RenderMap(Path.Combine(o.Out, "bench.png"), map, o, spans, edges, null, null);
    }

    /// <summary>
    /// 统计"要求助跑、但从能退到的最远处助跑也跑不出所需速度"的边。
    /// 口径与 PlanExecutor.FailRunup 的判定完全一致：avail 从 ManeuverGen.ReachLimit（考虑身体半宽）量到起跳前沿，
    /// WalkOff 再加离地余量 WalkOffLiftMargin。这类边执行器会立刻判失败重规划，不再顶墙死循环。
    /// </summary>
    private static void CountRunwayDeficits(List<Span> spans, int bucket)
    {
        if (!SurfaceGraph.TryGetBucketParams(bucket, out var p)) return;
        int total = 0, narrow = 0, impossible = 0;
        var byKind = new Dictionary<string, int>();
        foreach (var s in spans)
        {
            if (!SurfaceGraph.TryGetCachedEdges(s, bucket, out var list)) continue;
            foreach (var m in list)
            {
                total++;
                if (Mathf.Abs(m.RequiredVx) < 0.01f) continue;   // 静止起跳：不需要助跑
                if (m.VxTol >= p.MaxSpeed * 0.5f) continue;        // 容差宽：不需要助跑
                narrow++;
                float runway = SurfaceGraph.RunwayFor(bucket, m.RequiredVx);
                float lim = ManeuverGen.ReachLimit(m.From, (sbyte)-m.Dir);
                bool off = m.Kind == ManeuverKind.WalkOff;
                float front = off ? (m.Dir > 0 ? m.From.WorldXMax : m.From.WorldXMin)
                                  : (m.Dir > 0 ? m.LaunchXMax : m.LaunchXMin);
                float avail = Mathf.Max(0f, m.Dir > 0 ? front - lim : lim - front);
                if (off) avail += ManeuverGen.WalkOffLiftMargin;
                if (runway > avail)
                {
                    impossible++;
                    byKind[m.Kind.ToString()] = byKind.GetValueOrDefault(m.Kind.ToString()) + 1;
                }
            }
        }
        Console.WriteLine($"助跑体检：边总数={total}  需要助跑（容差<半个最高速）={narrow}  助跑不可能（执行器会立刻判失败）={impossible}");
        if (impossible > 0)
            Console.WriteLine("  按类型：" + string.Join("  ", byKind.Select(kv => $"{kv.Key}={kv.Value}")));
    }

    // ───────────────────────── plan：规划器 ─────────────────────────

    private sealed class PlanRow
    {
        public Vector2 From, To;
        public string Result = "";
        public int Frames, Steps;
        public double Ms;
    }

    private static void RunPlan(Opts o, SynthMap map, List<Span> spans, Body body)
    {
        Console.WriteLine();
        Console.WriteLine("── plan：随机起终点对跑 A* ──");
        var rnd = new Random(o.Seed ^ 0x5F3759DF);
        var pairs = PickPairs(spans, o.Pairs, rnd);
        var rows = new List<PlanRow>();
        var sw = new Stopwatch();

        foreach (var (a, b) in pairs)
        {
            var from = a.BodyCenterAt(StartX(a, o));
            var to = b.BodyCenterAt(StartX(b, o));
            body.ResetTo(from);
            var planner = new SurfacePlanner();
            PlanResult res;
            SurfacePlan? plan = null;
            int frames = 0;
            sw.Restart();
            do
            {
                res = planner.Plan(body, body.rb.position, to, out plan, 1f, 1f);
                frames++;
                if (res == PlanResult.Budget) Time.Advance(NpcTraversalSim.Dt);
            } while (res == PlanResult.Budget && frames < 4000);
            sw.Stop();
            rows.Add(new PlanRow
            {
                From = from, To = to, Result = res.ToString(), Frames = frames,
                Steps = plan?.Steps.Count ?? 0, Ms = sw.Elapsed.TotalMilliseconds
            });
        }

        int found = rows.Count(r => r.Result == "Found"), partial = rows.Count(r => r.Result == "Partial");
        int noPath = rows.Count(r => r.Result == "NoPath"), unav = rows.Count(r => r.Result == "Unavailable");
        Console.WriteLine($"对数={rows.Count}  Found={found} ({100.0 * found / rows.Count:F0}%)  Partial={partial}  NoPath={noPath}  Unavailable={unav}");
        var f = rows.Where(r => r.Result == "Found").ToList();
        if (f.Count > 0)
            Console.WriteLine($"Found：跨帧 avg={f.Average(r => r.Frames):F1} max={f.Max(r => r.Frames)}  步数 avg={f.Average(r => r.Steps):F1}  " +
                              $"规划耗时 avg={f.Average(r => r.Ms):F1}ms max={f.Max(r => r.Ms):F1}ms");
        Console.WriteLine($"规划器统计：plans={SurfacePlanner.StatPlans} found={SurfacePlanner.StatFound} partial={SurfacePlanner.StatPartial} " +
                          $"noPath={SurfacePlanner.StatNoPath} budget={SurfacePlanner.StatBudget} 单帧最大={SurfacePlanner.StatMaxFrameMs:F2}ms");

        using var w = new StreamWriter(Path.Combine(o.Out, "plan.csv"), false, new System.Text.UTF8Encoding(false));
        w.WriteLine("fromX,fromY,toX,toY,result,frames,steps,ms");
        foreach (var r in rows)
            w.WriteLine(string.Join(",", F(r.From.x), F(r.From.y), F(r.To.x), F(r.To.y), r.Result, r.Frames, r.Steps, F(r.Ms)));
        Console.WriteLine($"CSV：{Path.Combine(o.Out, "plan.csv")}");
    }

    // ───────────────────────── exec：执行器模拟 ─────────────────────────

    private sealed class ExecRow
    {
        public Vector2 From, To;
        public string Outcome = "";
        public int Frames, Replans;
        public int Launched, Success, WrongSpan, Aborted, Recovered, Rejected;
        public List<Vector2> Traj = new();
        public SurfacePlan? Plan;
        public bool Planned;
        public string LastEvent = "";
    }

    private static void RunExec(Opts o, SynthMap map, List<Span> spans, Body body, int bucket)
    {
        Console.WriteLine();
        Console.WriteLine("── exec：规划 + 执行器回放（落点成功率）──");
        var rnd = new Random(o.Seed ^ 0x1234567);
        var pairs = PickPairs(spans, o.Pairs, rnd);
        var rows = new List<ExecRow>();
        var blocks = new List<BlockedInfo>();
        int runupFails = 0;
        var eventCounts = new Dictionary<string, int>();

        foreach (var (a, b) in pairs)
        {
            var from = a.BodyCenterAt(StartX(a, o));
            var to = b.BodyCenterAt(StartX(b, o));
            body.ResetTo(from);
            if (o.Verbose) Console.WriteLine($"== pair {rows.Count} from=({from.x:F1},{from.y:F1}) to=({to.x:F1},{to.y:F1}) ==");

            int l0 = SurfaceGraph.StatLaunches, s0 = SurfaceGraph.StatSuccess, w0 = SurfaceGraph.StatWrongSpan;
            int ab0 = SurfaceGraph.StatAborted, rc0 = SurfaceGraph.StatRecovered, rj0 = SurfaceGraph.StatRejected;

            var planner = new SurfacePlanner();
            var exec = new PlanExecutor(body);
            var row = new ExecRow { From = from, To = to };
            int frames = 0, noPathFrames = 0;
            string lastEvent = "";
            while (frames < o.MaxFrames)
            {
                if (!exec.HasPlan)
                {
                    body.moveDir = Vector2.zero;
                    var res = planner.Plan(body, body.rb.position, to, out var plan, 1f, 1f);
                    if (res is PlanResult.Found or PlanResult.Partial)
                    {
                        exec.SetPlan(plan!);
                        row.Plan ??= plan; row.Planned = true; noPathFrames = 0;
                        if (o.Verbose)
                        {
                            var u = SurfaceGraph.SpanUnderBody(body.rb.position);
                            string first = plan!.Steps.Count > 0 ? plan.Steps[0].From.ToString() : "-";
                            Console.WriteLine($"   [dbg] pos=({body.rb.position.x:F2},{body.rb.position.y:F2}) under={u} planStart={plan.Start} steps={plan.Steps.Count} firstFrom={first} goal={plan.Goal} complete={plan.Complete} cur={exec.CurrentStep} same={ReferenceEquals(exec.Plan, plan)}");
                        }
                    }
                    else if (res == PlanResult.Unavailable) { row.Outcome = "unavailable"; break; }
                    else if (res == PlanResult.NoPath && ++noPathFrames > 150) { row.Outcome = "nopath"; break; }
                    // Budget：预算用尽，下一帧继续推进同一个搜索
                }

                if (exec.HasPlan)
                {
                    var st = exec.Tick(NpcTraversalSim.Dt);
                    if (o.Verbose) Console.WriteLine($"   [dbg2] st={st} cur={exec.CurrentStep} hasPlan={exec.HasPlan} idx0={exec.Plan?.Steps[0].From}");
                    if (exec.LastEvent != lastEvent)
                    {
                        lastEvent = exec.LastEvent;
                        if (lastEvent.Length > 0)
                        {
                            var key = lastEvent.Split(' ')[0];
                            eventCounts[key] = eventCounts.GetValueOrDefault(key) + 1;
                        }
                        if (lastEvent.StartsWith("blocked")) blocks.Add(CaptureBlocked(rows.Count, frames, body, lastEvent));
                        else if (lastEvent.StartsWith("run-up")) runupFails++;
                    }
                    if (st == ExecStatus.Arrived) { row.Outcome = "arrived"; break; }
                    if (st == ExecStatus.Failed || st == ExecStatus.Replan) { row.Replans++; exec.Clear(); }
                }

                body.FixedUpdate();
                Time.Advance(NpcTraversalSim.Dt);
                frames++;
                if (frames % 2 == 0) row.Traj.Add(body.rb.position);
            }
            if (row.Outcome.Length == 0) row.Outcome = "timeout";
            row.LastEvent = exec.LastEvent;
            row.Frames = frames;
            row.Launched = SurfaceGraph.StatLaunches - l0;
            row.Success = SurfaceGraph.StatSuccess - s0;
            row.WrongSpan = SurfaceGraph.StatWrongSpan - w0;
            row.Aborted = SurfaceGraph.StatAborted - ab0;
            row.Recovered = SurfaceGraph.StatRecovered - rc0;
            row.Rejected = SurfaceGraph.StatRejected - rj0;
            if (o.Verbose) Console.WriteLine($"== pair {rows.Count} done outcome={row.Outcome} frames={row.Frames} replans={row.Replans} launched={row.Launched} success={row.Success} wrongSpan={row.WrongSpan} aborted={row.Aborted} recovered={row.Recovered} ==");
            rows.Add(row);
        }

        int arrived = rows.Count(r => r.Outcome == "arrived");
        int planned = rows.Count(r => r.Planned);
        Console.WriteLine($"可规划对数={planned}/{rows.Count}，其中到达={rows.Count(r => r.Outcome == "arrived" && r.Planned)} " +
                          $"({(planned > 0 ? 100.0 * rows.Count(r => r.Outcome == "arrived" && r.Planned) / planned : 0):F0}%)");
        var events = rows.Where(r => r.LastEvent.Length > 0)
            .Select(r => r.LastEvent.Split(' ')[0])
            .GroupBy(k => k)
            .OrderByDescending(g => g.Count());
        Console.WriteLine("末次事件分布：" + string.Join("  ", events.Select(g => $"{g.Key}={g.Count()}")));
        int launched = rows.Sum(r => r.Launched), ok = rows.Sum(r => r.Success);
        int wrong = rows.Sum(r => r.WrongSpan), aborted = rows.Sum(r => r.Aborted);
        Console.WriteLine($"对数={rows.Count}  到达={arrived} ({100.0 * arrived / rows.Count:F0}%)  超时={rows.Count(r => r.Outcome == "timeout")}  " +
                          $"不可规划={rows.Count(r => r.Outcome == "unavailable")}");
        Console.WriteLine($"机动：launched={launched} landedOnTarget={ok} ({(launched > 0 ? 100.0 * ok / launched : 0):F0}%) " +
                          $"wrongSpan={wrong} aborted={aborted} recovered={rows.Sum(r => r.Recovered)} rejected={rows.Sum(r => r.Rejected)}");
        Console.WriteLine($"中止+落错段占比={(launched > 0 ? 100.0 * (wrong + aborted) / launched : 0):F0}%  平均重规划={rows.Average(r => r.Replans):F1} 次");

        Console.WriteLine("按起跳段宽度分组（SurfaceGraph 计数）：");
        Console.WriteLine("  宽度      launched  landed  wrongSpan  aborted  成功率");
        for (int i = 0; i < SurfaceGraph.WidthBucketCount; i++)
        {
            int l = SurfaceGraph.ByLaunchSpan.Launches[i], s = SurfaceGraph.ByLaunchSpan.Success[i];
            int w = SurfaceGraph.ByLaunchSpan.WrongSpan[i], ab = SurfaceGraph.ByLaunchSpan.Aborted[i];
            if (l == 0 && s == 0 && w == 0 && ab == 0) continue;
            Console.WriteLine($"  {SurfaceGraph.WidthBucketName(i),-8} {l,8} {s,7} {w,10} {ab,8}  {(l > 0 ? $"{100.0 * s / l:F0}%" : "N/A")}");
        }

        Console.WriteLine("全部事件类型：" + string.Join("  ", eventCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
        Console.WriteLine($"助跑不可能（快速判失败）事件数={runupFails}");
        Console.WriteLine($"空中预蹲原语：尝试={ManeuverGen.StatAirCrouchTries} 候选边={ManeuverGen.StatAirCrouchCands} 入选边={ManeuverGen.StatAirCrouchKept}");
        ReportBlocked(o, blocks);

        using var w2 = new StreamWriter(Path.Combine(o.Out, "exec.csv"), false, new System.Text.UTF8Encoding(false));
        w2.WriteLine("fromX,fromY,toX,toY,outcome,frames,replans,launched,success,wrongSpan,aborted,recovered,rejected");
        foreach (var r in rows)
            w2.WriteLine(string.Join(",", F(r.From.x), F(r.From.y), F(r.To.x), F(r.To.y), r.Outcome, r.Frames, r.Replans,
                r.Launched, r.Success, r.WrongSpan, r.Aborted, r.Recovered, r.Rejected));
        Console.WriteLine($"CSV：{Path.Combine(o.Out, "exec.csv")}");

        for (int i = 0; i < Math.Min(3, rows.Count); i++)
            RenderMap(Path.Combine(o.Out, $"exec_{i + 1}.png"), map, o, spans, null, rows[i].Traj, rows[i].Plan);
        Console.WriteLine($"PNG：exec_1..{Math.Min(3, rows.Count)}.png（青线=实际轨迹，白线=规划路径）");
    }

    // ───────────────────────── blocked 现场抓取 ─────────────────────────

    private sealed class BlockedInfo
    {
        public int Pair, Frame;
        public string Event = "", Kind = "", Under = "", Grid = "";
        public Vector2 Pos, Vel;
        public bool Grounded, CrouchReq, Embedded;
        public float Crouch, MoveX;
    }

    /// <summary>起止点 x：默认用 ManeuverGen.FreeX 找身体不嵌墙的位置（真实 NPC 不可能站在墙里）。</summary>
    private static float StartX(Span s, Opts o)
    {
        float x = s.ClampWorldX(s.WorldXMin + 0.5f);
        if (!o.StartFree) return x;
        float fx = ManeuverGen.FreeX(s, x);
        return float.IsNaN(fx) ? x : fx;
    }

    private static BlockedInfo CaptureBlocked(int pair, int frame, Body body, string ev)
    {
        var pos = body.rb.position;
        float halfH = NpcTraversalSim.HalfHeightForCrouch(body.crouchAmount);
        // 与 NpcTraversalSim.Overlaps 同式：接触盒 = 核心盒 + edgeRadius
        var info = new BlockedInfo
        {
            Pair = pair, Frame = frame, Event = ev, Pos = pos, Vel = body.rb.velocity,
            Grounded = body.grounded, Crouch = body.crouchAmount, CrouchReq = body.CrouchRequested,
            MoveX = body.moveDir.x,
            Embedded = WorldGrid.BoxOverlapsSolid(pos + new Vector2(0f, halfH - NpcTraversalSim.StandHalfHeight),
                new Vector2(NpcTraversalSim.BodyHalfWidth + 0.1f, halfH + 0.1f)),
        };
        int i = ev.IndexOf("step=", StringComparison.Ordinal);
        if (i >= 0)
        {
            var rest = ev.Substring(i + 5);
            int sp = rest.IndexOf(' ');
            var kind = sp > 0 ? rest.Substring(0, sp) : rest;
            info.Kind = kind.Length > 0 ? kind : "(final)";
        }
        info.Under = SurfaceGraph.SpanUnderBody(pos)?.ToString() ?? "(none)";
        info.Grid = GridAround(pos, body.crouchAmount);
        return info;
    }

    /// <summary>身体周围地形：#=实心 .=空气 o=身体占据的空气格 X=身体嵌进实心格。上=高 y。</summary>
    private static string GridAround(Vector2 pos, float crouch)
    {
        var g = WorldGrid.WorldToGridF(pos);
        int cx0 = Mathf.FloorToInt(g.x), cy0 = Mathf.FloorToInt(g.y);
        float hw = NpcTraversalSim.BodyHalfWidth + 0.1f;
        float hh = NpcTraversalSim.HalfHeightForCrouch(crouch) + 0.1f;
        var sb = new System.Text.StringBuilder();
        for (int y = cy0 + 8; y >= cy0 - 3; y--)
        {
            for (int x = cx0 - 6; x <= cx0 + 6; x++)
            {
                bool solid = WorldGrid.IsSolid(x, y);
                bool inBody = Math.Abs(x + 0.5f - g.x) <= hw && Math.Abs(y + 0.5f - g.y) <= hh;
                sb.Append(solid ? (inBody ? 'X' : '#') : (inBody ? 'o' : '.'));
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static void ReportBlocked(Opts o, List<BlockedInfo> blocks)
    {
        Console.WriteLine();
        Console.WriteLine($"blocked 事件总数={blocks.Count}");
        if (blocks.Count == 0) return;
        foreach (var g in blocks.GroupBy(b => b.Kind).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key,-12} {g.Count()}");
        Console.WriteLine($"  身体已嵌进实心={blocks.Count(b => b.Embedded)}  蹲姿请求={blocks.Count(b => b.CrouchReq)}  离地={blocks.Count(b => !b.Grounded)}");
        Console.WriteLine($"  发生在第 0 帧（起点就卡住）={blocks.Count(b => b.Frame == 0)}");

        using var w = new StreamWriter(Path.Combine(o.Out, "blocked.txt"), false, new System.Text.UTF8Encoding(false));
        foreach (var b in blocks)
        {
            w.WriteLine($"pair={b.Pair} frame={b.Frame} kind={b.Kind} embedded={b.Embedded} pos=({b.Pos.x:F2},{b.Pos.y:F2}) vel=({b.Vel.x:F2},{b.Vel.y:F2}) grounded={b.Grounded} crouch={b.Crouch:F2} crouchReq={b.CrouchReq} moveX={b.MoveX:F1} under={b.Under}");
            w.WriteLine($"  {b.Event}");
            foreach (var line in b.Grid.Split('\n')) if (line.Length > 0) w.WriteLine("  |" + line + "|");
            w.WriteLine();
        }
        Console.WriteLine($"现场记录：{Path.Combine(o.Out, "blocked.txt")}");
        Console.WriteLine("前 4 个现场：");
        foreach (var b in blocks.Take(4))
        {
            Console.WriteLine($"  pair={b.Pair} frame={b.Frame} kind={b.Kind} embedded={b.Embedded} pos=({b.Pos.x:F2},{b.Pos.y:F2}) vel=({b.Vel.x:F2},{b.Vel.y:F2}) grounded={b.Grounded} crouch={b.Crouch:F2} crouchReq={b.CrouchReq} moveX={b.MoveX:F1} under={b.Under}");
            foreach (var line in b.Grid.Split('\n')) if (line.Length > 0) Console.WriteLine("    |" + line + "|");
        }
    }

    // ───────────────────────── 工具 ─────────────────────────

    private static List<(Span a, Span b)> PickPairs(List<Span> spans, int count, Random rnd)
    {
        var list = new List<(Span, Span)>();
        if (spans.Count < 2) return list;
        for (int i = 0; i < count; i++)
        {
            var a = spans[rnd.Next(spans.Count)];
            var b = spans[rnd.Next(spans.Count)];
            if (ReferenceEquals(a, b)) continue;
            list.Add((a, b));
        }
        return list;
    }

    private static double Avg(List<double> sorted) => sorted.Count == 0 ? 0 : sorted.Average();

    private static double Pct(List<double> sorted, double q)
        => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static string F(double v) => v.ToString("F3", CultureInfo.InvariantCulture);

    private static void RenderMap(string path, SynthMap map, Opts o, List<Span> spans,
        List<(Vector2 a, Vector2 b)>? edges, List<Vector2>? traj, SurfacePlan? plan)
    {
        int winW = Math.Max(1, o.WinX1 - o.WinX0 + 1);
        int winH = Math.Max(1, o.WinY1 - o.WinY0 + 1);
        // 真实整层可能上千格宽：按窗口自动缩放，避免 PNG 过大
        int s = Math.Max(1, o.Scale);
        if (winW * s > 4096) s = Math.Max(1, 4096 / winW);
        if (winH * s > 4096) s = Math.Max(1, Math.Min(s, 4096 / winH));
        var cv = new Canvas(winW * s, winH * s);

        for (int x = o.WinX0; x <= o.WinX1; x++)
        for (int y = o.WinY0; y <= o.WinY1; y++)
        {
            int px = (x - o.WinX0) * s, py = (o.WinY1 - y) * s;
            ushort id = map.Blocks[x, y];
            byte liq = map.Liquids[x, y];
            if (id != 0)
            {
                byte r = 70, g = 70, b = 78;
                if (map.BlockFlags.TryGetValue(id, out var f))
                {
                    if (f.toxicity > 0f) { r = 60; g = 110; b = 60; }
                    else if (f.slippery) { r = 60; g = 80; b = 130; }
                }
                cv.Rect(px, py, s, s, r, g, b);
            }
            else if (liq != 0)
            {
                if (liq == 6) cv.Rect(px, py, s, s, 130, 50, 40);
                else cv.Rect(px, py, s, s, 40, 80, 120);
            }
        }

        // 建筑碰撞体 AABB（紫框）：它们在算法里是动态障碍，画出来便于核对是否与地形对齐
        foreach (var bd in map.Buildings)
        {
            int x0 = Px(bd.min.x, map, o, s), x1 = Px(bd.max.x, map, o, s);
            int y0 = Py(bd.max.y, map, o, s), y1 = Py(bd.min.y, map, o, s);
            cv.Line(x0, y0, x1, y0, 190, 110, 220);
            cv.Line(x1, y0, x1, y1, 190, 110, 220);
            cv.Line(x1, y1, x0, y1, 190, 110, 220);
            cv.Line(x0, y1, x0, y0, 190, 110, 220);
        }

        foreach (var r in map.Ropes)
        {
            if (r.points.Count < 2) continue;
            int x = Px(r.points[0].x, map, o, s);
            int y0 = Py(r.points[0].y, map, o, s);
            int y1 = Py(r.points[^1].y, map, o, s);
            cv.Line(x, y0, x, y1, 220, 200, 80);
        }

        foreach (var sp in spans)
        {
            int b = SurfaceGraph.WidthBucket(sp);
            var (r, g, bl) = b switch
            {
                0 => ((byte)230, (byte)70, (byte)70),
                1 => ((byte)240, (byte)150, (byte)60),
                2 => ((byte)230, (byte)220, (byte)90),
                _ => ((byte)90, (byte)200, (byte)110)
            };
            for (int x = sp.XMin; x <= sp.XMax; x++)
            {
                int y = sp.HeightAt(x);
                int px = (x - o.WinX0) * s, py = (o.WinY1 - y) * s;
                cv.Rect(px, py, s, Math.Max(1, s / 2), r, g, bl);
            }
        }

        if (edges != null)
            foreach (var (a, b) in edges)
                cv.Line(Px(a.x, map, o, s), Py(a.y, map, o, s), Px(b.x, map, o, s), Py(b.y, map, o, s), 120, 120, 160);

        if (plan != null)
            foreach (var m in plan.Steps)
            {
                var a = m.From.BodyCenterAt(m.LaunchCenter);
                var b = m.To.BodyCenterAt(m.LandX);
                cv.Line(Px(a.x, map, o, s), Py(a.y, map, o, s), Px(b.x, map, o, s), Py(b.y, map, o, s), 240, 240, 240);
            }

        if (traj != null && traj.Count > 1)
            for (int i = 1; i < traj.Count; i++)
                cv.Line(Px(traj[i - 1].x, map, o, s), Py(traj[i - 1].y, map, o, s), Px(traj[i].x, map, o, s), Py(traj[i].y, map, o, s), 80, 220, 240);

        cv.Save(path);
    }

    private static int Px(float worldX, SynthMap map, Opts o, int s) => (int)((worldX + map.HalfWidth - o.WinX0) * s);
    private static int Py(float worldY, SynthMap map, Opts o, int s) => (int)((o.WinY1 + 1 - (worldY + map.HalfHeight)) * s);

    private static Opts Parse(string[] args)
    {
        var o = new Opts();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (a)
            {
                case "gen": case "bench": case "plan": case "exec": case "narrow": case "audit": case "probe": case "all": o.Command = a; break;
                case "--seed": o.Seed = int.Parse(Next()); break;
                case "--w": o.W = int.Parse(Next()); break;
                case "--h": o.H = int.Parse(Next()); break;
                case "--pairs": o.Pairs = int.Parse(Next()); break;
                case "--region": o.RegionHalf = int.Parse(Next()); break;
                case "--maxframes": o.MaxFrames = int.Parse(Next()); break;
                case "--scale": o.Scale = int.Parse(Next()); break;
                case "--out": o.Out = Next(); break;
                case "--map": o.MapPath = Next(); break;
                case "--dumpmap": o.DumpPath = Next(); break;
                case "--cx": o.Cx = int.Parse(Next()); break;
                case "--buildings": o.Buildings = int.Parse(Next()); break;
                case "--startcell": o.StartFree = false; break;
                case "--src": { var v = Next().Split(','); o.SrcX = int.Parse(v[0]); o.SrcY = int.Parse(v[1]); break; }
                case "--dst": { var v = Next().Split(','); o.DstX = int.Parse(v[0]); o.DstY = int.Parse(v[1]); break; }
                case "--cy": o.Cy = int.Parse(Next()); break;
                case "--maxspeed": o.MaxSpeed = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--jumpspeed": o.JumpSpeed = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--forcem": o.ForcePerMass = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--slowdown": o.Slowdown = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--wallslide": o.WallSlide = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--legmult": o.LegMult = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--gravity": o.Gravity = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--binary": o.Binary = true; break;
                case "--noaircrouch": o.NoAirCrouch = true; break;
                case "--aircrouch": o.ForceAirCrouch = true; break;
                case "--verbose": o.Verbose = true; break;
                default:
                    Console.WriteLine($"未知参数：{a}");
                    break;
            }
        }
        return o;
    }
}
