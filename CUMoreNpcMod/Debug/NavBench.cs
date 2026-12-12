using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// P0 建边基准：对玩家周围 (2r+1)² 个区块里的地面段同步建边，统计耗时、仿真次数、边数、内存，
/// 并外推整层预计算成本。分帧执行（每帧 ~12ms，单段不拆分），避免长时间冻结。
/// 结果输出到控制台/日志，逐段明细写入 BepInEx/CUMoreNpcMod_navbench.csv。
/// </summary>
internal static class NavBench
{
    private const double FrameSliceMs = 12.0;
    private const int WorldChunks = 256; // 16×16（WorldGeneration chunkWidth/Height=16）

    private struct SpanRow
    {
        public int XMin, Y, Width, Cx, Cy, Sims, Edges;
        public double Ms;
        public long Bytes;
    }

    private sealed class Job
    {
        public int Bucket, Radius, MaxSpans, CenterCx, CenterCy;
        public NpcTraversalSim.Params P;
        public string BodyName = "";
        public Vector2 Origin;
        public int Phase;               // 0=建区块 1=建边 2=报告
        public int ChunkIdx;
        public readonly List<Vector2Int> Chunks = new();
        public double ChunkMs;
        public int ChunkSpans;
        public readonly List<Span> Spans = new();
        public int SpanIdx;
        public readonly List<SpanRow> Rows = new();
        public readonly int[] Kinds = new int[8];
        public readonly int[] ImpactBins = new int[4];
        public float ImpactMax;
        public long ScriptFrames, TrajPoints;
        public double WallMs;
        public Stopwatch Wall = Stopwatch.StartNew();
    }

    private static Job? _job;
    public static bool Running => _job != null;

    /// <summary>报告行回调（NpcAutoTest 用它把 bench 输出收进自动测试报告）。</summary>
    public static Action<string>? OnEcho;

    public static void Echo(string msg)
    {
        Plugin.Log.LogInfo($"[NavBench] {msg}");
        try { OnEcho?.Invoke(msg); } catch { }
        try { ConsoleScript.instance?.Alert(msg); } catch { }
    }

    public static void Stop()
    {
        if (_job == null) return;
        Echo($"bench stopped after {_job.Rows.Count} spans");
        Report(_job);
        _job = null;
    }

    /// <param name="fresh">清空全部寻路缓存后测冷启动（含 WorldGrid/地面段构建）。</param>
    public static void Start(int radius, int maxSpans, bool fresh)
    {
        if (_job != null) { Echo("bench already running (npcnav bench stop)"); return; }
        var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (player == null || !WorldGrid.Ready) { Echo("world/player not ready"); return; }

        // 能力档：离玩家最近的活体 NPC（没有则用玩家本体参数）
        Body body = player;
        float best = float.MaxValue;
        foreach (var c in NpcController.Instances)
        {
            if (c == null || c.Body == null || !c.Body.alive) continue;
            float d = Vector2.Distance(c.Body.transform.position, player.transform.position);
            if (d < best) { best = d; body = c.Body; }
        }

        if (fresh) NpcPathfinder.ClearAllCaches();
        ManeuverGen.ResetPhaseStats();

        var job = new Job { Radius = Mathf.Clamp(radius, 0, 4), MaxSpans = Mathf.Max(1, maxSpans), Origin = player.transform.position };
        job.Bucket = SurfacePlanner.BucketFor(body, out job.P);
        job.BodyName = body == player ? "player" : body.name;
        var cell = WorldGrid.WorldToCell(job.Origin);
        job.CenterCx = cell.x >> WorldGrid.ChunkShift;
        job.CenterCy = cell.y >> WorldGrid.ChunkShift;
        // 外扩一圈：边会落到相邻区块，先把它们建好，避免算进第一批段的建边耗时
        int r1 = job.Radius + 1;
        for (int dx = -r1; dx <= r1; dx++)
        for (int dy = -r1; dy <= r1; dy++)
            job.Chunks.Add(new Vector2Int(job.CenterCx + dx, job.CenterCy + dy));
        _job = job;
        Echo($"bench start: layer={WorldGeneration.world.biomeDepth} body={job.BodyName} radius={job.Radius} maxSpans={job.MaxSpans} fresh={fresh} " +
             $"max={job.P.MaxSpeed:F1} jump={job.P.JumpSpeed:F1} force/m={job.P.MoveForce / job.P.Mass:F0} drag={job.P.LinearDrag:F2} dt={NpcTraversalSim.Dt:F3} ropes={NpcTraversalSim.Ropes.Length}");
    }

    public static void Tick()
    {
        var job = _job;
        if (job == null) return;
        if (!WorldGrid.Ready) { Echo("world unloaded, bench aborted"); _job = null; return; }
        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalMilliseconds < FrameSliceMs)
            {
                if (job.Phase == 0)
                {
                    if (job.ChunkIdx >= job.Chunks.Count) { SelectSpans(job); job.Phase = 1; continue; }
                    var c = job.Chunks[job.ChunkIdx++];
                    int bx = c.x << WorldGrid.ChunkShift, by = c.y << WorldGrid.ChunkShift;
                    var t = Stopwatch.StartNew();
                    var tmp = new List<Span>();
                    SurfaceGraph.CollectSpans(bx, bx + WorldGrid.ChunkSize - 1, by, by + WorldGrid.ChunkSize - 1, tmp);
                    job.ChunkMs += t.Elapsed.TotalMilliseconds;
                }
                else if (job.Phase == 1)
                {
                    if (job.SpanIdx >= job.Spans.Count) { job.Phase = 2; continue; }
                    BuildOne(job, job.Spans[job.SpanIdx++]);
                }
                else
                {
                    Report(job);
                    _job = null;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Echo($"bench failed: {ex}");
            _job = null;
        }
    }

    private static void SelectSpans(Job job)
    {
        int r = job.Radius;
        int bx = (job.CenterCx - r) << WorldGrid.ChunkShift, by = (job.CenterCy - r) << WorldGrid.ChunkShift;
        int size = (2 * r + 1) << WorldGrid.ChunkShift;
        var all = new List<Span>();
        SurfaceGraph.CollectSpans(bx, bx + size - 1, by, by + size - 1, all);
        // CollectSpans 按矩形相交收集；只保留归属区块在范围内的段（跨界段只算一次）
        all = all.Where(s => Mathf.Abs(s.Cx - job.CenterCx) <= r && Mathf.Abs(s.Cy - job.CenterCy) <= r).Distinct().ToList();
        job.ChunkSpans = all.Count;
        var o = job.Origin;
        all.Sort((a, b) => Vector2.Distance(a.BodyCenterAt(a.ClampWorldX(o.x)), o).CompareTo(Vector2.Distance(b.BodyCenterAt(b.ClampWorldX(o.x)), o)));
        if (all.Count > job.MaxSpans) all.RemoveRange(job.MaxSpans, all.Count - job.MaxSpans);
        job.Spans.AddRange(all);
        Echo($"chunks built: {job.Chunks.Count} in {job.ChunkMs:F0}ms ({job.ChunkMs / job.Chunks.Count:F2}ms/chunk); spans in area={job.ChunkSpans}, benchmarking {job.Spans.Count}");
    }

    private static void BuildOne(Job job, Span s)
    {
        if (s.Stale) return;
        int sims0 = SurfaceGraph.StatSims;
        var t = Stopwatch.StartNew();
        var edges = ManeuverGen.Build(s, job.Bucket);
        double ms = t.Elapsed.TotalMilliseconds;
        s.Edges[job.Bucket] = edges; // 结果留给运行中的 NPC 使用
        job.WallMs += ms;

        long bytes = 0;
        foreach (var m in edges)
        {
            job.Kinds[(int)m.Kind]++;
            job.ScriptFrames += m.Script.Length;
            job.TrajPoints += m.Trajectory.Length;
            bytes += 160 + m.Script.Length * 2L + m.Trajectory.Length * 8L + m.WallJumpFrames.Length * 4L;
            if (m.Kind != ManeuverKind.Walk)
            {
                float im = m.Impact;
                job.ImpactBins[im <= 1f ? 0 : im <= 1.55f ? 1 : im <= 2.6f ? 2 : 3]++;
                if (im > job.ImpactMax) job.ImpactMax = im;
            }
        }
        job.Rows.Add(new SpanRow
        {
            XMin = s.XMin, Y = s.HeightAt(s.XMin), Width = s.Width, Cx = s.Cx, Cy = s.Cy,
            Sims = SurfaceGraph.StatSims - sims0, Edges = edges.Count, Ms = ms, Bytes = bytes,
        });
    }

    /// <summary>
    /// npcnav dump：最近 NPC（无则玩家）周围的网格 ASCII 图 + 脚下段的出边，写入 BepInEx 日志。
    /// # 地形  B 动态障碍  ~ 液体  s 可站立  c 只能蹲  . 空气  N NPC 站立格  P 玩家站立格
    /// </summary>
    public static void Dump(int halfW, int halfH)
    {
        if (!WorldGrid.Ready) { Echo("world not ready"); return; }
        var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        Body? npc = null;
        float best = float.MaxValue;
        foreach (var c in NpcController.Instances)
        {
            if (c == null || c.Body == null || !c.Body.alive || player == null) continue;
            float d = Vector2.Distance(c.Body.transform.position, player.transform.position);
            if (d < best) { best = d; npc = c.Body; }
        }
        var focus = npc ?? player;
        if (focus == null) { Echo("no body"); return; }
        var fc = WorldGrid.BodyCenterToStandCell(focus.transform.position);
        var pc = player != null ? WorldGrid.BodyCenterToStandCell(player.transform.position) : new Vector2Int(int.MinValue, 0);
        var nc = npc != null ? fc : new Vector2Int(int.MinValue, 0);

        var sb = new StringBuilder();
        sb.AppendLine($"[NavDump] focus={(npc != null ? npc.name : "player")} pos={focus.transform.position} cell={fc} grounded={focus.grounded} crouch={focus.crouchAmount:F2}");
        for (int y = fc.y + halfH; y >= fc.y - halfH; y--)
        {
            sb.Append($"{y,5} ");
            for (int x = fc.x - halfW; x <= fc.x + halfW; x++)
            {
                char ch;
                if (x == nc.x && y == nc.y) ch = 'N';
                else if (x == pc.x && y == pc.y) ch = 'P';
                else
                {
                    var f = WorldGrid.Get(x, y);
                    if ((f & WorldGrid.Cell.Dynamic) != 0) ch = 'B';
                    else if ((f & WorldGrid.Cell.Solid) != 0) ch = '#';
                    else if ((f & WorldGrid.Cell.CrouchOnly) != 0) ch = 'c';
                    else if ((f & WorldGrid.Cell.Standable) != 0) ch = 's';
                    else if (WorldGrid.GetLiquid(x, y) != 0) ch = '~';
                    else ch = '.';
                }
                sb.Append(ch);
            }
            sb.AppendLine();
        }
        sb.Append("      ");
        for (int x = fc.x - halfW; x <= fc.x + halfW; x++) sb.Append(x % 10 == 0 ? '|' : ' ');
        sb.AppendLine($"  (| = x mod 10, left x={fc.x - halfW})");

        var span = SurfaceGraph.SpanUnderBody(focus.transform.position);
        sb.AppendLine($"span under focus: {span?.ToString() ?? "none"}");
        if (span != null)
        {
            var samples = new List<string>();
            for (float x = span.WorldXMin; x <= span.WorldXMax + 0.01f; x += 1f)
            {
                float fx = ManeuverGen.FreeX(span, x);
                samples.Add(float.IsNaN(fx) ? "x" : $"{fx - x:+0.00;-0.00}");
            }
            sb.AppendLine($"  free-stand offsets per cell: {string.Join(" ", samples)}");
            foreach (var kv in span.Edges)
            {
                sb.AppendLine($"  bucket {kv.Key}: {kv.Value.Count} edges");
                foreach (var m in kv.Value.Take(25)) sb.AppendLine($"    {m}");
            }
            if (span.Edges.Count == 0) sb.AppendLine("  (no edges cached)");
        }
        Plugin.Log.LogInfo(sb.ToString());
        Echo($"dump written to BepInEx log ({2 * halfW + 1}x{2 * halfH + 1} around {(npc != null ? "NPC" : "player")})");
    }

    private static double Pct(List<double> sorted, double q)
        => sorted.Count == 0 ? 0 : sorted[Mathf.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static void Report(Job job)
    {
        var rows = job.Rows;
        if (rows.Count == 0) { Echo("no spans benchmarked"); return; }
        var ms = rows.Select(r => r.Ms).OrderBy(v => v).ToList();
        var sims = rows.Select(r => (double)r.Sims).OrderBy(v => v).ToList();
        double totalMs = ms.Sum();
        long totalSims = rows.Sum(r => (long)r.Sims);
        int totalEdges = rows.Sum(r => r.Edges);
        long totalBytes = rows.Sum(r => r.Bytes);
        int chunksInArea = (2 * job.Radius + 1) * (2 * job.Radius + 1);
        double spansPerChunk = job.ChunkSpans / (double)chunksInArea;
        double layerSpans = spansPerChunk * WorldChunks;
        double avgMs = totalMs / rows.Count;

        Echo($"spans={rows.Count} ms/span avg={avgMs:F1} p50={Pct(ms, .5):F1} p90={Pct(ms, .9):F1} max={ms[ms.Count - 1]:F1}  " +
             $"sims/span avg={totalSims / (double)rows.Count:F0} p90={Pct(sims, .9):F0}  ms/sim={(totalSims > 0 ? totalMs / totalSims : 0):F3}");
        Echo($"skipped half-speed fan-outs={ManeuverGen.StatSkippedFanOuts}");
        Echo($"edges/span={totalEdges / (double)rows.Count:F1} cands/span={ManeuverGen.StatCandidates / (double)rows.Count:F1} samples/span={ManeuverGen.StatSamples / (double)rows.Count:F1} " +
             $"width avg={rows.Average(r => r.Width):F1}  kinds: walk={job.Kinds[0]} jump={job.Kinds[1]} walkoff={job.Kinds[2]} wall={job.Kinds[3]} rope={job.Kinds[4]}");
        Echo($"impact bins (≤1 / ≤1.55 / ≤2.6 / >2.6) = {job.ImpactBins[0]} / {job.ImpactBins[1]} / {job.ImpactBins[2]} / {job.ImpactBins[3]}  max={job.ImpactMax:F2}");

        var sb = new StringBuilder("phases:");
        double phTotal = ManeuverGen.PhaseMs.Sum();
        for (int i = 0; i < ManeuverGen.PhaseCount; i++)
            sb.Append($" {ManeuverGen.PhaseNames[i]}={ManeuverGen.PhaseMs[i]:F0}ms({(phTotal > 0 ? 100 * ManeuverGen.PhaseMs[i] / phTotal : 0):F0}%,{ManeuverGen.PhaseSims[i]}sims)");
        Echo(sb.ToString());

        Echo($"memory: {totalBytes / 1024.0:F0}KB total, {(totalEdges > 0 ? totalBytes / (double)totalEdges : 0):F0}B/edge, script {job.ScriptFrames / Math.Max(1.0, totalEdges):F0} frames/edge");
        Echo($"layer extrapolation: spans/chunk={spansPerChunk:F1} → ~{layerSpans:F0} spans, precompute ≈ {avgMs * layerSpans / 1000.0:F0}s single-thread, " +
             $"memory ≈ {totalBytes / (double)rows.Count * layerSpans / (1024.0 * 1024.0):F0}MB (chunk build {job.ChunkMs / job.Chunks.Count:F2}ms/chunk)");
        WriteCsv(job);
    }

    private static void WriteCsv(Job job)
    {
        try
        {
            var path = Path.Combine(BepInEx.Paths.BepInExRootPath, "CUMoreNpcMod_navbench.csv");
            bool header = !File.Exists(path);
            using var w = new StreamWriter(path, append: true);
            if (header) w.WriteLine("time,layer,body,cx,cy,xmin,y,width,ms,sims,edges,bytes");
            string stamp = DateTime.Now.ToString("s");
            int layer = WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : -1;
            foreach (var r in job.Rows)
                w.WriteLine($"{stamp},{layer},{job.BodyName},{r.Cx},{r.Cy},{r.XMin},{r.Y},{r.Width},{r.Ms:F3},{r.Sims},{r.Edges},{r.Bytes}");
            Echo($"csv: {path}");
        }
        catch (Exception ex) { Echo($"csv write failed: {ex.Message}"); }
    }
}
