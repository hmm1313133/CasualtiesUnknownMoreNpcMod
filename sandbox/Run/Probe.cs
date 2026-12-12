// 定点探针 v2（沙盒专用）：全部走 Mod 真实代码路径，用反射读私有内部状态，不复刻任何算法。
//   1) 真实采样点 Samples(src) + 逐格 FreeX / 身体能否放下 + 字符图 —— 没有采样点就没有任何机动边
//   2) 逐步推进真实 BuildJob，每步快照真实的 _targets（已过 AimX 的瞄准点）与 Cover（候选落点计数）
//   3) 对目标段真实出现过的每个瞄准点，用真实 SteerX + 真实 Step 重跑一次（站姿 / 蹲姿），打印落点与失败原因
//   4) 瞄准点扫描：把瞄准点扫过目标段范围，找出"物理上真能落到目标段"的瞄准点集合，与真实选中的瞄准点对比
//      —— 区分"瞄准点选错"与"物理上够不着"
//   5) 起跳点扫描：固定瞄准点，把起跳点扫过源段，看采样点是否漏掉了能起跳的位置
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using CUMoreNpcMod.Behavior;
using UnityEngine;
using Span = CUMoreNpcMod.Behavior.Span;
using Params = CUMoreNpcMod.Behavior.NpcTraversalSim.Params;

namespace NavSandbox;

internal static class Probe
{
    private const int MaxFrames = 300;
    private const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly MethodInfo MSamples = typeof(ManeuverGen).GetMethod("Samples", NP)!;
    private static readonly MethodInfo MBodyFits = typeof(ManeuverGen).GetMethod("BodyFitsAt", NP)!;
    private static readonly MethodInfo MNeedsCrouch = typeof(ManeuverGen).GetMethod("NeedsCrouchAt", NP)!;
    private static readonly MethodInfo MSteerX = typeof(ManeuverGen).GetMethod("SteerX", NP)!;
    private static readonly MethodInfo MHasRunway = typeof(ManeuverGen).GetMethod("HasRunway", NP)!;
    private static readonly MethodInfo MLaunchState = typeof(ManeuverGen).GetMethod("LaunchState", NP)!;
    private static readonly MethodInfo MHalfHFor = typeof(ManeuverGen).GetMethod("HalfHFor", NP)!;
    private static readonly FieldInfo FTargets = typeof(ManeuverGen).GetField("_targets", NP)!;
    private static readonly FieldInfo FCurPhase = typeof(ManeuverGen).GetField("_curPhase", NP)!;

    private sealed class Tgt
    {
        public float Pri;
        public Span S = null!;
        public float Tx;
    }

    public static void Run(int sx, int sy, int dx, int dy, Body body)
    {
        Console.WriteLine();
        Console.WriteLine($"── probe v2：源({sx},{sy}) → 目标({dx},{dy}) ──");
        SurfaceGraph.ClearAll();
        int bucket = SurfacePlanner.BucketFor(body, out _);
        if (!SurfaceGraph.TryGetBucketParams(bucket, out var p)) { Console.WriteLine("能力档未登记"); return; }
        var all = new List<Span>();
        const int pad = 40;
        SurfaceGraph.CollectSpans(Math.Min(sx, dx) - pad, Math.Max(sx, dx) + pad,
                                  Math.Min(sy, dy) - pad, Math.Max(sy, dy) + pad, all);
        var src = all.FirstOrDefault(s => s.Contains(sx, sy));
        var dst = all.FirstOrDefault(s => s.Contains(dx, dy));
        if (src == null || dst == null)
        {
            Console.WriteLine($"段缺失：src={src?.ToString() ?? "null"} dst={dst?.ToString() ?? "null"}（窗口内共 {all.Count} 段）");
            return;
        }

        float standHalf = NpcTraversalSim.StandHalfHeight;
        float crouchHalf = NpcTraversalSim.HalfHeightForCrouch(1f);
        float jv = p.JumpSpeed * p.JumpMult;
        Console.WriteLine($"源段={src} 宽={src.Width} 高[{src.YMin}..{src.YMax}] 含蹲姿={src.HasCrouch} x∈[{src.WorldXMin:F2},{src.WorldXMax:F2}]");
        Console.WriteLine($"目标段={dst} 宽={dst.Width} 高[{dst.YMin}..{dst.YMax}] 含蹲姿={dst.HasCrouch} x∈[{dst.WorldXMin:F2},{dst.WorldXMax:F2}]");
        Console.WriteLine($"身体：接触盒半宽={NpcTraversalSim.BodyHalfWidth + 0.1f:F2} 站姿半高={standHalf:F2} 蹲姿半高={crouchHalf:F2}  " +
                          $"max={p.MaxSpeed:F1} jump={p.JumpSpeed * p.JumpMult:F1} 重力={p.GravityY * p.GravityScale:F1}");

        // ── 1) 真实采样点 ──
        var samples = (MSamples.Invoke(null, new object[] { src }) as List<float>) ?? new List<float>();
        Console.WriteLine();
        Console.WriteLine($"【1】真实采样点 Samples(src) = {samples.Count} 个" +
                          (samples.Count > 0 ? "：[" + string.Join(", ", samples.Select(v => v.ToString("F2"))) + "]" : "  ← 没有采样点就不会生成任何 Jump/WalkOff/WallChain/Rope 边"));
        Console.WriteLine("     逐格：" + string.Join("  ", Enumerable.Range(src.XMin, src.Width).Select(cx =>
        {
            float wx = WorldGrid.CellToWorld(cx, 0).x;
            float fx = ManeuverGen.FreeX(src, wx);
            return $"x{cx}({wx:F2}) FreeX={(float.IsNaN(fx) ? "NaN" : fx.ToString("F2"))} 下半身放得下={Fits(src, wx, standHalf * 0.5f)} 站={Fits(src, wx, standHalf)} 蹲={Fits(src, wx, crouchHalf)}";
        })));
        Console.WriteLine("     目标段逐格：" + string.Join("  ", Enumerable.Range(dst.XMin, dst.Width).Select(cx =>
        {
            float wx = WorldGrid.CellToWorld(cx, 0).x;
            return $"x{cx}({wx:F2}) 站={Fits(dst, wx, standHalf)} 蹲={Fits(dst, wx, crouchHalf)}";
        })));
        PrintGrid(src, dst);

        // ── 2) 逐步推进真实 BuildJob ──
        var job = new ManeuverGen.BuildJob(src, bucket);
        var fanouts = new List<(int Step, List<Tgt> Targets, int CoverDst)>();
        // FanOut 识别：BuildSteps 每跑完一个 FanOut 就 Lap(PhWalkOff/PhJump) 再让出，所以"这一步的 _curPhase 落在
        // walkoff/jump 且 StatSkippedFanOuts 没涨"就说明这一步真的跑了一个 FanOut（跳过的那次不会刷新 _targets）
        long skipped0 = ManeuverGen.StatSkippedFanOuts;
        int steps = 0;
        while (!job.Step())
        {
            steps++;
            int phase = (int)FCurPhase.GetValue(null)!;
            long skipped = ManeuverGen.StatSkippedFanOuts;
            if ((phase == ManeuverGen.PhWalkOff || phase == ManeuverGen.PhJump) && skipped == skipped0)
            {
                var tg = ReadTargets();
                fanouts.Add((steps, tg, job.Cover.GetValueOrDefault(dst)));
            }
            skipped0 = skipped;
        }

        Console.WriteLine();
        Console.WriteLine($"【2】真实建边：{steps} 步，识别到 {fanouts.Count} 次 FanOut（按真实 _targets 变化识别）");
        var realTxs = new List<float>();
        foreach (var (step, tg, cov) in fanouts)
        {
            int idx = tg.FindIndex(t => t.S.SameAs(dst));
            if (idx < 0) continue;
            var t = tg[idx];
            if (!realTxs.Any(v => Mathf.Abs(v - t.Tx) < 1e-3f)) realTxs.Add(t.Tx);
            Console.WriteLine($"     step{step,3}：目标段排第 {idx + 1}/{tg.Count}  真实 tx={t.Tx:F2}  pri={t.Pri:F2}  已覆盖={cov}  " +
                              $"站={Fits(dst, t.Tx, standHalf)} 蹲={Fits(dst, t.Tx, crouchHalf)} 需要蹲姿={NeedsCrouch(dst, t.Tx)}");
        }
        if (realTxs.Count == 0)
            Console.WriteLine("     目标段从未进入任何 FanOut 的候选（可达性剪枝 / 已被覆盖满 / 没有采样点）");
        Console.WriteLine($"     最终 Cover[目标段]={job.Cover.GetValueOrDefault(dst)}（0 = 没有任何候选落在目标段上）");
        Console.WriteLine($"     出边 {job.Edges.Count} 条：");
        foreach (var m in job.Edges)
            Console.WriteLine($"        {m}{(m.To.SameAs(dst) ? "   ← 到目标段" : "")}{(m.CrouchLaunch ? "  [蹲姿起跳]" : "")}");
        Console.WriteLine($"     到目标段：{(job.Edges.Any(m => m.To.SameAs(dst)) ? "有" : "无")}");
        PrintRobustness(job.Edges, in p);

        if (samples.Count == 0) return;

        // 起跳状态：与真实驱动同一组（采样点 × 速度档 r∈{0,3,4,1,2}，助跑不够的档位跳过）
        var launches = new List<(float X, float Vx, string Tag)>();
        foreach (var x in samples)
            foreach (int r in new[] { 0, 3, 4, 1, 2 })
            {
                float vx = r == 0 ? 0f : (r <= 2 ? 0.5f : 1f) * p.MaxSpeed * ((r & 1) == 1 ? 1f : -1f);
                sbyte dir = vx > 0f ? (sbyte)1 : vx < 0f ? (sbyte)-1 : (sbyte)0;
                if (dir != 0 && !HasRunway(src, x, dir, vx, bucket)) continue;
                launches.Add((x, vx, $"r{r}"));
            }

        // ── 3) 真实瞄准点重放 ──
        Console.WriteLine();
        Console.WriteLine("【3】真实瞄准点重放（真实 SteerX + 真实 Step；halfH=站姿 / 蹲姿）：");
        if (realTxs.Count == 0) Console.WriteLine("     （没有真实瞄准点可重放）");
        foreach (var (x, vx, tag) in launches)
            foreach (float tx in realTxs)
                foreach (bool crouch in new[] { false, true })
                {
                    float halfH = crouch ? crouchHalf : -1f;
                    float ty = dst.BodyCenterAt(tx).y;
                    bool ok = TryLand(NpcTraversalSim.State.Standing(src.BodyCenterAt(x), vx), tx, ty, jv, in p, halfH,
                                      out var landed, out var end, out string why);
                    string hit = ok ? (landed != null && landed.SameAs(dst) ? "✔命中目标段" : $"✘落在 {landed?.ToString() ?? "(无段)"}") : $"✘{why}";
                    Console.WriteLine($"     x={x:F2} {tag} vx={vx,6:F1} tx={tx:F2} {(crouch ? "蹲" : "站")} → {hit}  末({end.Center.x:F2},{end.Center.y:F2}) v=({end.Vel.x:F1},{end.Vel.y:F1})");
                }

        // ── 4) 瞄准点扫描 ──
        Console.WriteLine();
        Console.WriteLine("【4】瞄准点扫描（每个起跳状态把 tx 扫过目标段 ±1.5 格 = AimOverhang；只列能落到目标段的）：");
        var okTx = new List<float>();
        foreach (var (x, vx, tag) in launches)
        {
            var good = new List<string>();
            for (float tx = dst.WorldXMin - 1.5f; tx <= dst.WorldXMax + 1.5f + 1e-3f; tx += 0.25f)
            {
                float ty = dst.BodyCenterAt(tx).y;
                foreach (bool crouch in new[] { false, true })
                {
                    float halfH = crouch ? crouchHalf : -1f;
                    if (TryLand(NpcTraversalSim.State.Standing(src.BodyCenterAt(x), vx), tx, ty, jv, in p, halfH,
                                out var landed, out _, out _) && landed != null && landed.SameAs(dst))
                    {
                        good.Add($"{tx:F2}{(crouch ? "(蹲)" : "")}");
                        if (!okTx.Any(v => Mathf.Abs(v - tx) < 1e-3f)) okTx.Add(tx);
                        break;
                    }
                }
            }
            Console.WriteLine($"     x={x:F2} {tag} vx={vx,6:F1} → {(good.Count > 0 ? string.Join(" ", good) : "无")}");
        }
        Console.WriteLine($"     物理可命中的瞄准点：{(okTx.Count > 0 ? string.Join(", ", okTx.OrderBy(v => v).Select(v => v.ToString("F2"))) : "无")}");
        Console.WriteLine($"     真实选中的瞄准点：{(realTxs.Count > 0 ? string.Join(", ", realTxs.Select(v => v.ToString("F2"))) : "无")}" +
                          (realTxs.Count > 0 && okTx.Count > 0
                              ? (realTxs.Any(t => okTx.Any(o => Mathf.Abs(o - t) < 1e-3f)) ? "  → 真实瞄准点在可命中集合内" : "  → 真实瞄准点不在可命中集合内：瞄准点选错")
                              : ""));

        // ── 5) 起跳点扫描 ──
        Console.WriteLine();
        Console.WriteLine("【5】起跳点扫描（固定瞄准点，把起跳点扫过源段；看采样点是否漏了能起跳的位置）：");
        var aimSet = new List<float>(realTxs);
        float center = dst.ClampWorldX((dst.WorldXMin + dst.WorldXMax) * 0.5f);
        if (!aimSet.Any(v => Mathf.Abs(v - center) < 1e-3f)) aimSet.Add(center);
        foreach (float tx in aimSet)
            foreach (int r in new[] { 0, 3, 4 })
            {
                float vx = r == 0 ? 0f : p.MaxSpeed * ((r & 1) == 1 ? 1f : -1f);
                var good = new List<string>();
                for (float x = src.WorldXMin; x <= src.WorldXMax + 1e-3f; x += 0.25f)
                {
                    sbyte dir = vx > 0f ? (sbyte)1 : vx < 0f ? (sbyte)-1 : (sbyte)0;
                    if (dir != 0 && !HasRunway(src, x, dir, vx, bucket)) continue;
                    float ty = dst.BodyCenterAt(tx).y;
                    foreach (bool crouch in new[] { false, true })
                    {
                        float halfH = crouch ? crouchHalf : -1f;
                        if (TryLand(NpcTraversalSim.State.Standing(src.BodyCenterAt(x), vx), tx, ty, jv, in p, halfH,
                                    out var landed, out _, out _) && landed != null && landed.SameAs(dst))
                        {
                            good.Add($"{x:F2}{(crouch ? "(蹲)" : "")}");
                            break;
                        }
                    }
                }
                Console.WriteLine($"     tx={tx:F2} r{r} vx={vx,6:F1} → 可命中起跳点：{(good.Count > 0 ? string.Join(" ", good) : "无")}" +
                                  (good.Count > 0 ? $"   （采样点：{string.Join(", ", samples.Select(v => v.ToString("F2")))}）" : ""));
            }
    }

    // ───────────────────────── 工具 ─────────────────────────

    private static NpcTraversalSim.State LaunchStateOf(Maneuver m, float x, float vx, in Params p, out bool ok)
    {
        var args = new object[] { m, x, vx, p, false };
        var st = (NpcTraversalSim.State)MLaunchState.Invoke(null, args)!;
        ok = (bool)args[4];
        return st;
    }

    private static float HalfHOf(Maneuver m) => (float)MHalfHFor.Invoke(null, new object[] { m })!;

    /// <summary>出边鲁棒性：起跳点偏移 dx 时是否仍落在 To（真实 ReplayLands + 真实 LaunchState）。</summary>
    private static void PrintRobustness(IEnumerable<Maneuver> edges, in Params p)
    {
        Console.WriteLine();
        Console.WriteLine("【6】出边鲁棒性（真实 ReplayLands + 真实 LaunchState）：列 = 起跳点偏移 dx∈{0,±0.05,±0.1,±0.2,±0.4}，✔=仍落在 To");
        float[] offs = { 0f, 0.05f, -0.05f, 0.1f, -0.1f, 0.2f, -0.2f, 0.4f, -0.4f };
        foreach (var m in edges)
        {
            if (m.Kind == ManeuverKind.Walk) continue;
            var sb = new StringBuilder();
            int okCount = 0;
            foreach (float dx in offs)
            {
                var st = LaunchStateOf(m, m.LaunchCenter + dx, m.RequiredVx, in p, out bool ok);
                bool lands = ok && ManeuverGen.ReplayLands(st, m.Script, in p, m.To, HalfHOf(m));
                if (lands) okCount++;
                sb.Append(lands ? '✔' : '✘');
            }
            Console.WriteLine($"     {sb} {okCount}/{offs.Length}  {m}");
        }
    }

    private static bool Fits(Span s, float x, float halfH)
        => (bool)MBodyFits.Invoke(null, new object[] { s, x, halfH })!;

    private static bool NeedsCrouch(Span s, float x)
        => (bool)MNeedsCrouch.Invoke(null, new object[] { s, x })!;

    private static bool HasRunway(Span s, float x, sbyte dir, float vx, int bucket)
        => (bool)MHasRunway.Invoke(null, new object[] { s, x, dir, vx, bucket })!;

    private static sbyte Steer(Vector2 c, Vector2 v, float tx, float ty, in Params p)
        => (sbyte)MSteerX.Invoke(null, new object[] { c, v, tx, ty, p })!;

    /// <summary>与 ManeuverGen.SwimJump 同式。</summary>
    private static bool SwimJump(in NpcTraversalSim.State st, float targetY)
        => st.Liquid != 0 && st.JumpCooldown <= 0f && (targetY > st.Center.y - 0.5f || st.Vel.y < -4f);

    /// <summary>
    /// 与 ManeuverGen.Simulate + FanOut 的定向转向策略同式（真实 Step / 真实 SteerX）：
    /// 首帧起跳，之后按剩余下落时间求所需 vx 做 bang-bang 转向，直到落地 / 起跳被拒 / 冲击超限。
    /// </summary>
    private static bool TryLand(NpcTraversalSim.State start, float tx, float ty, float jv, in Params p, float halfH,
        out Span? landed, out NpcTraversalSim.State end, out string why)
    {
        var s = start;
        bool left = !s.Grounded;
        landed = null;
        why = "";
        for (int i = 0; i < MaxFrames; i++)
        {
            var v = s.Vel;
            bool j = i == 0 || (i > 0 && SwimJump(in s, ty));
            if (j) v.y = jv;
            var inp = new InputFrame(Steer(s.Center, v, tx, ty, in p), j ? InputFrame.FlagJump : (byte)0);
            var ev = NpcTraversalSim.Step(ref s, inp, in p, halfH);
            if ((ev & NpcTraversalSim.StepEvent.JumpRejected) != 0) { why = "起跳被拒"; end = s; return false; }
            if ((ev & NpcTraversalSim.StepEvent.InLiquid) != 0 && NpcTraversalSim.LiquidHarmful(s.Liquid)) { why = "有害液体"; end = s; return false; }
            if (!s.Grounded) left = true;
            if (left && s.Rope < 0 && (ev & NpcTraversalSim.StepEvent.Landed) != 0)
            {
                landed = SurfaceGraph.SpanUnderBody(s.Center);
                end = s;
                return true;
            }
            if (s.Rope < 0 && NpcTraversalSim.FallImpactRatio(s.Vel.y, p.BaseJumpSpeed) > NpcTraversalSim.GenMaxImpact + 0.15f)
            { why = "下落冲击超限"; end = s; return false; }
            if (s.Center.y < start.Center.y - 200f) { why = "坠落过深"; end = s; return false; }
        }
        why = "帧数耗尽";
        end = s;
        return false;
    }

    private static List<Tgt> ReadTargets()
    {
        var list = new List<Tgt>();
        if (FTargets.GetValue(null) is not IEnumerable en) return list;
        foreach (var item in en)
        {
            if (item == null) continue;
            var t = item.GetType();
            var f1 = t.GetField("Item1");
            var f2 = t.GetField("Item2");
            var f3 = t.GetField("Item3");
            if (f1 == null || f2 == null || f3 == null) continue;
            if (f2.GetValue(item) is not Span s) continue;
            list.Add(new Tgt { Pri = (float)f1.GetValue(item)!, S = s, Tx = (float)f3.GetValue(item)! });
        }
        return list;
    }

    private static void PrintGrid(Span src, Span dst)
    {
        int x0 = Math.Min(src.XMin, dst.XMin) - 8, x1 = Math.Max(src.XMax, dst.XMax) + 8;
        int y0 = Math.Min(src.YMin, dst.YMin) - 4, y1 = Math.Max(src.YMax, dst.YMax) + 9;
        var sb = new StringBuilder();
        sb.Append("     ");
        for (int x = x0; x <= x1; x++) sb.Append(Math.Abs(x) % 10);
        sb.Append('\n');
        for (int y = y1; y >= y0; y--)
        {
            sb.Append($"  y{y,3} ");
            for (int x = x0; x <= x1; x++)
            {
                char c = WorldGrid.IsSolid(x, y) ? '#' : '.';
                if (src.Contains(x, y)) c = 'S';
                else if (dst.Contains(x, y)) c = 'D';
                sb.Append(c);
            }
            sb.Append('\n');
        }
        Console.WriteLine(sb.ToString());
        Console.WriteLine("     （#=实心 .=空气 S=源段格 D=目标段格；身体半宽 0.9，1 格宽的通道放不下身体）");
    }
}
