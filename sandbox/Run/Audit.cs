// 边质量体检（沙盒专用，不进 Mod）：统计整层已安装边的起跳窗口宽度与速度容差分布，
// 并对"窗口退化成单点"的边补做一次细探（0.05/0.1/0.2 逐级外推、遇失败即停），
// 看补探之后还剩多少条边真的窄到执行器打不中，以及丢弃它们会断多少连通。
// 用途：判断"窗口退化成单点、实际跑不出来的边"该在建边时丢弃，还是在执行器里快速判失败。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CUMoreNpcMod.Behavior;
using UnityEngine;
using Span = CUMoreNpcMod.Behavior.Span;
using Params = CUMoreNpcMod.Behavior.NpcTraversalSim.Params;

namespace NavSandbox;

internal static class Audit
{
    /// <summary>窗口宽度低于这个值，执行器（bang-bang 助跑 + 窗口 ±0.05 余量）实际上打不中。</summary>
    private const float Degenerate = 0.25f;
    /// <summary>ManeuverGen.EdgeOvershoot（私有常量）：窗口可越过段端格中心的余量。</summary>
    private const float EdgeOvershoot = 0.45f;
    private static readonly float[] Fine = { 0.05f, 0.1f, 0.2f };

    private static readonly BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly MethodInfo MLaunchState = typeof(ManeuverGen).GetMethod("LaunchState", NP)!;
    private static readonly MethodInfo MHalfHFor = typeof(ManeuverGen).GetMethod("HalfHFor", NP)!;

    private sealed class Row
    {
        public Span S = null!;
        public int All, Degenerate, UpAll, UpDegenerate;
    }

    public static void Run(int x0, int x1, int y0, int y1, Body body)
    {
        Console.WriteLine();
        Console.WriteLine("── audit：边质量体检 ──");
        SurfaceGraph.ClearAll();
        var spans = new List<Span>();
        SurfaceGraph.CollectSpans(x0, x1, y0, y1, spans);
        int bucket = SurfacePlanner.BucketFor(body, out _);
        if (!SurfaceGraph.TryGetBucketParams(bucket, out var p)) { Console.WriteLine("能力档未登记，退出"); return; }
        Console.WriteLine($"重新收集段：{spans.Count}（bucket={bucket}，max={p.MaxSpeed:F1}）");

        foreach (var s in spans)
        {
            var job = new ManeuverGen.BuildJob(s, bucket);
            while (!job.Step()) { }
            SurfaceGraph.InstallEdges(job.Span, job.Bucket, job.Edges);
        }
        Console.WriteLine($"建边完成：{spans.Count} 段 / {SurfaceGraph.StatSims} 次仿真");

        int total = 0, air = 0, single = 0, narrow = 0, mid = 0, wide = 0, tolTight = 0;
        int afterFine = 0;            // 细探后仍然 < Degenerate
        var afterHist = new int[4];   // [0,0.05) [0.05,0.1) [0.1,0.25) >=0.25
        var byKind = new Dictionary<string, (int all, int deg)>();
        var rows = new List<Row>(spans.Count);
        var examples = new List<string>();

        foreach (var s in spans)
        {
            var row = new Row { S = s };
            if (SurfaceGraph.TryGetCachedEdges(s, bucket, out var list))
                foreach (var m in list)
                {
                    total++;
                    bool isAir = m.Kind is ManeuverKind.Jump or ManeuverKind.WallChain or ManeuverKind.Rope;
                    float w = m.LaunchXMax - m.LaunchXMin;
                    bool up = m.To.BodyCenterAt(m.LandX).y > m.From.BodyCenterAt(m.LaunchCenter).y + 0.5f;
                    row.All++;
                    if (up) row.UpAll++;
                    var k = m.Kind.ToString();
                    var cur = byKind.GetValueOrDefault(k);
                    byKind[k] = (cur.all + 1, cur.deg);
                    if (!isAir) continue;
                    air++;
                    if (w < 1e-3f) single++;
                    else if (w < Degenerate) narrow++;
                    else if (w < 0.5f) mid++;
                    else wide++;
                    if (m.VxTol < 0.1f * p.MaxSpeed) tolTight++;
                    if (w >= Degenerate) continue;

                    // 细探：从窗口中心出发按 0.05/0.1/0.2 逐级外推（遇失败即停），看真实有效带
                    float c = m.LaunchCenter;
                    float min = m.From.WorldXMin - EdgeOvershoot, max = m.From.WorldXMax + EdgeOvershoot;
                    float lo = m.LaunchXMin, hi = m.LaunchXMax;
                    bool lStop = false, rStop = false;
                    foreach (float d in Fine)
                    {
                        if (!lStop && c - d >= min) { if (Lands(m, c - d, in p)) lo = c - d; else lStop = true; }
                        if (!rStop && c + d <= max) { if (Lands(m, c + d, in p)) hi = c + d; else rStop = true; }
                    }
                    float w2 = hi - lo;
                    afterHist[w2 < 0.05f ? 0 : w2 < 0.1f ? 1 : w2 < Degenerate ? 2 : 3]++;
                    if (w2 < Degenerate)
                    {
                        afterFine++;
                        row.Degenerate++;
                        if (up) row.UpDegenerate++;
                        byKind[k] = (byKind[k].all, byKind[k].deg + 1);
                        if (examples.Count < 8)
                            examples.Add($"{m}  原窗口宽={w:F2} → 细探后={w2:F2}  VxTol={m.VxTol:F2}");
                    }
                }
            rows.Add(row);
        }

        Console.WriteLine();
        Console.WriteLine($"边总数={total}  其中空中机动边（Jump/WallChain/Rope）={air}");
        Console.WriteLine($"空中边按当前起跳窗口宽度：单点(0)={single}  <{Degenerate:F2}={narrow}  [{Degenerate:F2},0.5)={mid}  ≥0.5={wide}");
        Console.WriteLine($"空中边里速度容差 < 0.1×最高速 的={tolTight}（{Pct(tolTight, air)}）");
        Console.WriteLine("按类型（总数 / 当前窗口退化）：" + string.Join("  ", byKind.Select(kv => $"{kv.Key}={kv.Value.all}/{kv.Value.deg}")));

        Console.WriteLine();
        Console.WriteLine($"【细探】对当前窗口 < {Degenerate:F2} 的 {single + narrow} 条边补探 0.05/0.1/0.2 后的窗口宽度：");
        Console.WriteLine($"  [0,0.05)={afterHist[0]}  [0.05,0.1)={afterHist[1]}  [0.1,{Degenerate:F2})={afterHist[2]}  ≥{Degenerate:F2}={afterHist[3]}");
        Console.WriteLine($"  细探后仍然 < {Degenerate:F2}（执行器打不中）的={afterFine} 条（占空中边 {Pct(afterFine, air)}）");

        int zeroOut = rows.Count(r => r.All > 0 && r.All == r.Degenerate);
        int zeroUp = rows.Count(r => r.UpAll > 0 && r.UpAll == r.UpDegenerate);
        Console.WriteLine();
        Console.WriteLine($"【假设】丢弃细探后仍 < {Degenerate:F2} 的空中边：丢 {afterFine} 条");
        Console.WriteLine($"  会变成零出边的段={zeroOut}（现有零出边段={rows.Count(r => r.All == 0)}）");
        Console.WriteLine($"  会失去全部上行边的段={zeroUp}（现有零上行边段={rows.Count(r => r.UpAll == 0)}）");

        if (examples.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("细探后仍然打不中的示例：");
            foreach (var e in examples) Console.WriteLine("  " + e);
        }
    }

    private static bool Lands(Maneuver m, float x, in Params p)
    {
        var args = new object[] { m, x, m.RequiredVx, p, false };
        var st = (NpcTraversalSim.State)MLaunchState.Invoke(null, args)!;
        if (!(bool)args[4]) return false;
        float halfH = (float)MHalfHFor.Invoke(null, new object[] { m })!;
        return ManeuverGen.ReplayLands(st, m.Script, in p, m.To, halfH);
    }

    private static string Pct(int a, int b) => b > 0 ? $"{100.0 * a / b:F1}%" : "N/A";
}
