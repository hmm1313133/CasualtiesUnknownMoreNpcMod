// 窄通道 / 斜上行诊断（沙盒专用，不进 Mod）。
// 在真实导出地图上量化：
//   1) 段内隐式行走是否物理可行 —— 建边（AddWalkLinks 不仿真）与执行器（段内只按方向推）今天都不校验
//   2) 窄段有没有采样点 —— 没有采样点就不可能生成 Jump/WallChain/Rope/WalkOff 边，只剩段两端的 Walk 链接
//   3) 相邻高段之间有没有上行边 —— 按台阶高度分组，并把"缺边"拆成三类：
//        源列净空不够（物理上跳不上去）/ 目标格站不下 1.8 宽的身体 / 两者都够却仍然没有边
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using CUMoreNpcMod.Behavior;
using UnityEngine;
using Span = CUMoreNpcMod.Behavior.Span;

namespace NavSandbox;

internal static class Narrow
{
    private static readonly float[] FreeOffsets = { 0f, 0.25f, -0.25f, 0.5f, -0.5f, 0.75f, -0.75f, 0.95f, -0.95f };
    private const int MaxSamples = 9;

    private sealed class SpanRow
    {
        public Span S = null!;
        public int Samples;
        public int Edges, UpEdges, Walk, Jump, Wall, Rope, WalkOff;
        public bool WalkRight, WalkLeft;
        public string WhyR = "", WhyL = "";
        public Vector2 StuckR, StuckL;
    }

    private sealed class StepStat
    {
        public int Total, WithEdge;
        public int TotalCrouch, WithEdgeCrouch;
        public int MissSrcBlocked, MissDstBlocked, MissBothOk, MissTargetHasOtherIn;
        public int FlagNoSample, FlagAimBlocked, FlagDstCrouch, FlagNone;
        public readonly List<string> Examples = new();
    }

    public static void Run(string outDir, int x0, int x1, int y0, int y1, Body body)
    {
        Console.WriteLine();
        Console.WriteLine("── narrow：窄通道 / 斜上行诊断 ──");
        SurfaceGraph.ClearAll();
        var spans = new List<Span>();
        SurfaceGraph.CollectSpans(x0, x1, y0, y1, spans);
        int bucket = SurfacePlanner.BucketFor(body, out _);
        if (!SurfaceGraph.TryGetBucketParams(bucket, out var p)) { Console.WriteLine("能力档未登记，退出"); return; }
        Console.WriteLine($"重新收集段：{spans.Count}（bucket={bucket}，max={p.MaxSpeed:F1} jump={p.JumpSpeed:F1} 重力={p.GravityY * p.GravityScale:F1}）");

        var sw = Stopwatch.StartNew();
        var rows = new List<SpanRow>(spans.Count);
        foreach (var s in spans)
        {
            var job = new ManeuverGen.BuildJob(s, bucket);
            while (!job.Step()) { }
            SurfaceGraph.InstallEdges(job.Span, job.Bucket, job.Edges);
            rows.Add(new SpanRow { S = s, Samples = SampleCount(s) });
        }
        Console.WriteLine($"建边完成：{spans.Count} 段 / {SurfaceGraph.StatSims} 次仿真 / {sw.Elapsed.TotalSeconds:F1}s");

        // ── 边统计 + 入边索引 + 段内行走可行性 ──
        sw.Restart();
        var inEdges = new Dictionary<Span, int>();
        foreach (var r in rows)
        {
            if (SurfaceGraph.TryGetCachedEdges(r.S, bucket, out var list))
            {
                r.Edges = list.Count;
                foreach (var m in list)
                {
                    inEdges[m.To] = inEdges.GetValueOrDefault(m.To) + 1;
                    switch (m.Kind)
                    {
                        case ManeuverKind.Walk: r.Walk++; break;
                        case ManeuverKind.Jump: r.Jump++; break;
                        case ManeuverKind.WallChain: r.Wall++; break;
                        case ManeuverKind.Rope: r.Rope++; break;
                        case ManeuverKind.WalkOff: r.WalkOff++; break;
                    }
                    float fromY = m.From.BodyCenterAt(m.LaunchCenter).y;
                    float toY = m.To.BodyCenterAt(m.LandX).y;
                    if (toY > fromY + 0.5f) r.UpEdges++;
                }
            }
            r.WalkRight = WalkSpan(r.S, 1, in p, out r.WhyR, out r.StuckR);
            r.WalkLeft = WalkSpan(r.S, -1, in p, out r.WhyL, out r.StuckL);
        }
        Console.WriteLine($"段内行走仿真：{sw.Elapsed.TotalSeconds:F1}s");

        // ── 1) 格子层 ──
        int cells = 0, crouchCells = 0, noFitLower = 0, noFitCrouch = 0;
        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        {
            var f = WorldGrid.Get(x, y);
            if ((f & WorldGrid.Cell.Standable) == 0) continue;
            cells++;
            if ((f & WorldGrid.Cell.CrouchOnly) != 0) crouchCells++;
            if (!CellFits(x, y, NpcTraversalSim.StandHalfHeight * 0.5f)) noFitLower++;
            if (!CellFits(x, y, NpcTraversalSim.HalfHeightForCrouch(1f))) noFitCrouch++;
        }
        Console.WriteLine();
        Console.WriteLine($"【格子】可站立格={cells}  其中蹲姿={crouchCells}（{Pct(crouchCells, cells)}）");
        Console.WriteLine($"        下半身（宽 1.8）放不下={noFitLower}（{Pct(noFitLower, cells)}）  " +
                          $"整个蹲姿身体（宽 1.8 高 2.7）放不下={noFitCrouch}（{Pct(noFitCrouch, cells)}）");

        // ── 2) 段层 ──
        Console.WriteLine();
        Console.WriteLine("【段】按宽度分组：段数 / 无采样点 / 零出边 / 零上行边 / 段内走不通（任一方向）/ 走不通且有出边");
        void Line(string name, List<SpanRow> g)
        {
            if (g.Count == 0) return;
            int bad = g.Count(r => !r.WalkRight || !r.WalkLeft);
            Console.WriteLine($"  {name,-8} {g.Count,6} {g.Count(r => r.Samples == 0),8} {g.Count(r => r.Edges == 0),8} " +
                              $"{g.Count(r => r.UpEdges == 0),8} {bad,10} {g.Count(r => (!r.WalkRight || !r.WalkLeft) && r.Edges > 0),12}");
        }
        for (int b = 0; b < SurfaceGraph.WidthBucketCount - 1; b++)
            Line(SurfaceGraph.WidthBucketName(b), rows.Where(r => SurfaceGraph.WidthBucket(r.S) == b).ToList());
        Line("含蹲姿格", rows.Where(r => r.S.HasCrouch).ToList());
        Line("合计", rows);

        var whyGroups = rows.Where(r => !r.WalkRight || !r.WalkLeft)
            .SelectMany(r => new[] { r.WalkRight ? null : r.WhyR, r.WalkLeft ? null : r.WhyL })
            .Where(w => w != null)
            .Select(w => w!.Split(' ')[0])
            .GroupBy(k => k).OrderByDescending(g => g.Count());
        if (whyGroups.Any())
            Console.WriteLine("  走不通原因（按方向计）：" + string.Join("  ", whyGroups.Select(g => $"{g.Key}={g.Count()}")));

        // ── 3) 相邻高段之间的上行边 ──
        var steps = new StepStat[5];
        for (int i = 0; i < 5; i++) steps[i] = new StepStat();
        foreach (var r in rows)
        {
            var s = r.S;
            foreach (sbyte dir in new sbyte[] { 1, -1 })
            {
                int ex = dir > 0 ? s.XMax : s.XMin;
                int y = s.HeightAt(ex);
                int nx = ex + dir;
                Span? t = null;
                int h = 0;
                for (int k = 1; k <= 4; k++)
                {
                    var c = SurfaceGraph.SpanAt(nx, y + k);
                    if (c != null && !ReferenceEquals(c, s)) { t = c; h = k; break; }
                }
                if (t == null) continue;
                bool has = false;
                if (SurfaceGraph.TryGetCachedEdges(s, bucket, out var list))
                    foreach (var m in list)
                        if (m.To.SameAs(t)) { has = true; break; }
                bool srcCrouch = WorldGrid.IsCrouchOnly(ex, y);
                bool dstCrouch = WorldGrid.IsCrouchOnly(nx, y + h);
                var st = steps[h];
                st.Total++;
                if (srcCrouch || dstCrouch) { st.TotalCrouch++; if (has) st.WithEdgeCrouch++; }
                if (has) { st.WithEdge++; continue; }

                int clear = 0;
                for (int k = 1; k <= 12; k++) { if (WorldGrid.IsSolid(ex, y + k)) break; clear++; }
                bool srcOk = clear >= h + 3;
                bool dstOk = CellFits(nx, y + h, NpcTraversalSim.HalfHeightForCrouch(1f));
                if (!srcOk) st.MissSrcBlocked++;
                else if (!dstOk) st.MissDstBlocked++;
                else
                {
                    st.MissBothOk++;
                    if (inEdges.ContainsKey(t)) st.MissTargetHasOtherIn++;
                    // 归因（可重叠）：源段无采样点 / 瞄准点不可达 / 目标格是蹲姿格
                    bool noSample = r.Samples == 0;
                    bool aimBlocked = !CellFits(nx, y + h, NpcTraversalSim.HalfHeightForCrouch(1f), exactCenter: true);
                    bool any = false;
                    if (noSample) { st.FlagNoSample++; any = true; }
                    if (aimBlocked) { st.FlagAimBlocked++; any = true; }
                    if (dstCrouch) { st.FlagDstCrouch++; any = true; }
                    if (!any) st.FlagNone++;
                    if (st.Examples.Count < 3)
                        st.Examples.Add($"h={h} 源({ex},{y}){(srcCrouch ? "蹲" : "站")} 净空={clear} 采样点={r.Samples} → 目标({nx},{y + h}){(dstCrouch ? "蹲" : "站")}" +
                                        $" 瞄准点{(aimBlocked ? "不可达" : "可达")} 源段={s} 目标段={t} 目标段入边={inEdges.GetValueOrDefault(t)}" + Environment.NewLine + Grid(ex, y, 5, 8, 3));
                }
            }
        }
        Console.WriteLine();
        Console.WriteLine("【相邻高段】段端外侧一列、向上 1~4 格内最近的另一段：有没有从本段到它的边");
        Console.WriteLine("  台阶高  总数  有边  无边 | 物理：源列净空不够 / 目标站不下 / 其余可补 | 含蹲姿(总数/有边)");
        for (int h = 1; h <= 4; h++)
        {
            var st = steps[h];
            if (st.Total == 0) continue;
            Console.WriteLine($"  +{h}     {st.Total,6} {st.WithEdge,5} {st.Total - st.WithEdge,5} | " +
                              $"{st.MissSrcBlocked,5} / {st.MissDstBlocked,5} / {st.MissBothOk,5} | {st.TotalCrouch}/{st.WithEdgeCrouch}");
        }
        Console.WriteLine();
        Console.WriteLine("  可补缺边的归因（可重叠）：源段无采样点 / 瞄准点（目标格中心）身体放不下 / 目标格是蹲姿格 / 三者都不沾");
        for (int h = 1; h <= 4; h++)
        {
            var st = steps[h];
            if (st.MissBothOk == 0) continue;
            Console.WriteLine($"  +{h}  可补={st.MissBothOk,5}  无采样点={st.FlagNoSample,5}  瞄准点不可达={st.FlagAimBlocked,5}  目标蹲姿={st.FlagDstCrouch,5}  都不沾={st.FlagNone,5}");
        }
        for (int h = 1; h <= 4; h++)
            foreach (var ex in steps[h].Examples.Take(2))
            {
                Console.WriteLine();
                Console.WriteLine($"  例（+{h} 源净空够、目标站得下、仍然无边）：{ex}");
            }

        // ── 4) 段内卡住现场 ──
        var stuck = rows.Where(r => r.WhyR.StartsWith("卡住") || r.WhyL.StartsWith("卡住")).Take(4).ToList();
        foreach (var r in stuck)
        {
            bool right = r.WhyR.StartsWith("卡住");
            var pos = right ? r.StuckR : r.StuckL;
            var cell = WorldGrid.WorldToCell(pos);
            Console.WriteLine();
            Console.WriteLine($"  例（段内卡住，{(right ? "向右" : "向左")}）：{r.S} 出边={r.Edges} 上行边={r.UpEdges} 采样点={r.Samples} " +
                              $"卡在 ({pos.x:F2},{pos.y:F2}) 格({cell.x},{cell.y})");
            Console.WriteLine(Grid(cell.x, cell.y, 6, 8, 3));
        }

        // ── CSV ──
        using (var w = new StreamWriter(Path.Combine(outDir, "narrow_spans.csv"), false, new UTF8Encoding(false)))
        {
            w.WriteLine("xMin,xMax,width,y,hasCrouch,samples,edges,upEdges,walk,jump,wall,rope,walkoff,walkRight,walkLeft,why");
            foreach (var r in rows)
                w.WriteLine(string.Join(",", r.S.XMin, r.S.XMax, r.S.Width, r.S.HeightAt(r.S.XMin), r.S.HasCrouch ? 1 : 0,
                    r.Samples, r.Edges, r.UpEdges, r.Walk, r.Jump, r.Wall, r.Rope, r.WalkOff,
                    r.WalkRight ? 1 : 0, r.WalkLeft ? 1 : 0,
                    $"\"{r.WhyR} | {r.WhyL}\""));
        }
        Console.WriteLine();
        Console.WriteLine($"CSV：{Path.Combine(outDir, "narrow_spans.csv")}");
    }

    private static string Pct(int a, int b) => b > 0 ? $"{100.0 * a / b:F1}%" : "-";

    /// <summary>与 ManeuverGen.Samples 同口径：这一段能拿到几个身体不嵌墙的采样点。</summary>
    private static int SampleCount(Span s)
    {
        int w = s.Width;
        int n = Mathf.Clamp(1 + (w + 2) / 4, 1, MaxSamples);
        if (n == 1)
        {
            float x1 = ManeuverGen.FreeX(s, WorldGrid.CellToWorld(s.XMin + w / 2, 0).x);
            return float.IsNaN(x1) ? 0 : 1;
        }
        int cnt = 0;
        float last = 0f;
        for (int i = 0; i < n; i++)
        {
            int cx = s.XMin + Mathf.RoundToInt(i * (w - 1) / (float)(n - 1));
            float x = ManeuverGen.FreeX(s, WorldGrid.CellToWorld(cx, 0).x);
            if (float.IsNaN(x)) continue;
            if (cnt == 0 || Mathf.Abs(last - x) > 0.1f) { cnt++; last = x; }
        }
        return cnt;
    }

    /// <summary>这一格里能不能放下半高 halfH 的身体（宽 1.8），与 FreeX 同一套偏移。</summary>
    private static bool CellFits(int x, int y, float halfH, bool exactCenter = false)
    {
        float e = NpcTraversalSim.EdgeRadius;
        var half = new Vector2(NpcTraversalSim.BodyHalfWidth + e, halfH + e);
        float foot = WorldGrid.CellToWorld(x, y).y - 0.5f;
        foreach (var o in exactCenter ? new[] { 0f } : FreeOffsets)
        {
            float xx = WorldGrid.CellToWorld(x, 0).x + o;
            var box = new Vector2(xx, foot + half.y + 0.02f);
            if (!WorldGrid.BoxOverlapsSolid(box, half)) return true;
        }
        return false;
    }

    /// <summary>从段的一端走到另一端（纯方向输入，蹲站由仿真按地形自动处理）。</summary>
    private static bool WalkSpan(Span s, sbyte dir, in NpcTraversalSim.Params p, out string why, out Vector2 stuckAt)
    {
        why = "";
        stuckAt = Vector2.zero;
        float startX = dir > 0 ? s.WorldXMin : s.WorldXMax;
        float x = ManeuverGen.FreeX(s, startX);
        if (float.IsNaN(x)) { why = "起点放不下身体"; return false; }
        var st = NpcTraversalSim.State.Standing(s.BodyCenterAt(x), 0f);
        float edgeX = dir > 0 ? s.WorldXMax : s.WorldXMin;
        float floorY = s.BodyCenterAt(startX).y;
        float vRef = Mathf.Max(0.5f, p.MaxSpeed * 0.5f * NpcTraversalSim.Dt);
        int maxFrames = Mathf.CeilToInt((s.Width + 6) / vRef) + 150;
        int stuck = 0;
        for (int i = 0; i < maxFrames; i++)
        {
            NpcTraversalSim.Step(ref st, new InputFrame(dir), in p);
            if ((st.Center.x - edgeX) * dir >= -0.45f) return true;
            if (st.Center.y < floorY - 8f) { why = $"掉出段外 y={st.Center.y:F1}"; return false; }
            if (Mathf.Abs(st.Vel.x) < 0.3f)
            {
                if (++stuck > 45) { why = $"卡住 x={st.Center.x:F2} y={st.Center.y:F2}"; stuckAt = st.Center; return false; }
            }
            else stuck = 0;
        }
        why = $"超时 x={st.Center.x:F2}";
        stuckAt = st.Center;
        return false;
    }

    /// <summary>地形字符图：# 实心 / s 可站立 / c 只能蹲 / . 空气。上=高 y。</summary>
    private static string Grid(int cx, int cy, int halfW, int up, int down)
    {
        var sb = new StringBuilder();
        for (int y = cy + up; y >= cy - down; y--)
        {
            for (int x = cx - halfW; x <= cx + halfW; x++)
            {
                if (WorldGrid.IsSolid(x, y)) sb.Append('#');
                else if (WorldGrid.IsStandable(x, y)) sb.Append(WorldGrid.IsCrouchOnly(x, y) ? 'c' : 's');
                else sb.Append('.');
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
