using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// P0 仿真校准：录制真实 Body（默认玩家，可含 NPC）的每段腾空——离地那一帧的完整状态 + 之后每个
/// FixedUpdate 的输入（moveDir.x、该帧之前是否执行了 Jump()、本帧 gravityScale）——落地时立刻在
/// NpcTraversalSim 里从同一状态回放同一输入，对比逐帧位置、落点、落地速度、是否落在同一地面段。
///
/// 时序对齐（Unity：FixedUpdate 脚本 → 物理步进 → … → Update）：
///   Prefix(FixedUpdate i) 读到的位置/速度 = 第 i-1 步物理之后、含 Update 里 Jump() 写入的速度；
///   仿真 Step(i) = [Jump] → FixedUpdate 速度修正 → 积分，结果对比 Prefix(i+1)。
///   起始帧速度已含起跳速度，所以第 0 帧不再给 Jump 标志；段内后续 Jump（蹬墙/二段）照常给。
/// gravityScale 逐帧取真实值：玩家松跳会进入 2.5 倍重力（NPC 永不松跳），这样空中物理误差与
/// 输入策略差异分开。抓绳/入水/倒地的段丢弃（分别计数）。
/// </summary>
[HarmonyPatch(typeof(Body), "FixedUpdate")]
internal static class SimCheck
{
    public static bool Enabled;
    public static bool IncludeNpcs;

    private const int MaxFrames = 600;
    private const int MinFrames = 8;
    private const float MinDisplacement = 1f;
    private const int SimTail = 90;

    private struct Frame
    {
        public Vector2 Pos, Vel;
        public sbyte X;
        public bool Jump;
        public float Gs;
        public float HalfH; // 本帧核心半高（蹲姿插值，Body 3684）
    }

    private sealed class Track
    {
        public bool InAir;
        public bool PendingJump;
        public NpcTraversalSim.State Start;
        public NpcTraversalSim.Params P;
        public string Kind = "";
        public bool Crouch, Wet;
        public readonly List<Frame> Frames = new();
        /// <summary>腾空期间碰到的非网格碰撞体（其他 Body、建筑、实体），WorldGrid 看不到它们。</summary>
        public readonly HashSet<string> Touched = new();
    }

    public struct Result
    {
        public string Who, Kind;
        public NpcTraversalSim.StepUpMode Mode;
        public int Frames, SimLandFrame, WallJumps, Rejected, RealJumps;
        public Vector2 Start, RealEnd, SimEnd;
        public float RealVy, SimVy, MaxErr, Err10, TravelSign;
        public bool SameSpan, Crouch, SimLanded;
        public string Touched;
        public float LandErr => (SimEnd - RealEnd).magnitude;
    }

    private static readonly Dictionary<int, Track> _tracks = new();
    private static readonly Dictionary<int, sbyte> _who = new(); // 1=玩家 2=NPC 0=其他
    public static readonly List<Result> Results = new();
    public static int DiscardRope, DiscardWater, DiscardDown, DiscardLong, DiscardShort;

    public static void Reset()
    {
        _tracks.Clear();
        _who.Clear();
        Results.Clear();
        DiscardRope = DiscardWater = DiscardDown = DiscardLong = DiscardShort = 0;
    }

    private static sbyte Classify(Body b)
    {
        int id = b.GetInstanceID();
        if (_who.TryGetValue(id, out var w)) return w;
        var cam = PlayerCamera.main;
        w = cam != null && cam.body == b ? (sbyte)1 : b.GetComponent<NpcController>() != null ? (sbyte)2 : (sbyte)0;
        _who[id] = w;
        return w;
    }

    /// <summary>Body.Jump 真正执行（冷却从 ≤0 变为 &gt;0）时标记，下一次 FixedUpdate 归入输入序列。</summary>
    internal static void NotifyJumped(Body b)
    {
        if (!Enabled) return;
        if (_tracks.TryGetValue(b.GetInstanceID(), out var t)) t.PendingJump = true;
        else if (Classify(b) != 0) _tracks[b.GetInstanceID()] = new Track { PendingJump = true };
    }

    [HarmonyPrefix]
    public static void Prefix(Body __instance)
    {
        if (!Enabled || __instance == null) return;
        try { Record(__instance); }
        catch (Exception ex) { Plugin.Log.LogDebug($"[SimCheck] {ex.Message}"); }
    }

    [HarmonyPostfix]
    public static void Postfix(Body __instance)
    {
        // gravityScale 由 FixedUpdate 本帧写入（2863），物理步进用的是写入后的值
        if (!Enabled || __instance == null || __instance.rb == null) return;
        if (!_tracks.TryGetValue(__instance.GetInstanceID(), out var t) || !t.InAir || t.Frames.Count == 0) return;
        var f = t.Frames[t.Frames.Count - 1];
        f.Gs = __instance.rb.gravityScale;
        t.Frames[t.Frames.Count - 1] = f;
    }

    private static void Record(Body b)
    {
        sbyte who = Classify(b);
        if (who == 0 || (who == 2 && !IncludeNpcs)) return;
        var rb = b.rb;
        if (rb == null) return;
        int id = b.GetInstanceID();
        if (!_tracks.TryGetValue(id, out var t)) _tracks[id] = t = new Track();

        bool jumped = t.PendingJump;
        t.PendingJump = false;
        var pos = rb.position;
        var vel = rb.velocity;
        sbyte x = b.moveDir.x > 0.1f ? (sbyte)1 : b.moveDir.x < -0.1f ? (sbyte)-1 : (sbyte)0;

        if (!t.InAir)
        {
            if (b.grounded && !jumped) return;
            if (b.currentClimbable != null || !b.standing) return;
            NpcTraversalSim.SyncTimestep();
            NpcTraversalSim.RefreshRopes();
            t.InAir = true;
            t.Kind = jumped ? "jump" : "walkoff";
            t.Wet = b.inWater;
            t.Crouch = b.crouching || b.crouchAmount > 0.3f;
            t.Start = NpcTraversalSim.State.FromBody(b);
            t.P = NpcTraversalSim.Params.FromBody(b);
            t.Frames.Clear();
            t.Touched.Clear();
            t.Frames.Add(new Frame { Pos = pos, Vel = vel, X = x, Jump = false, Gs = rb.gravityScale, HalfH = HalfH(b) });
            return;
        }
        ScanTouched(b, t);

        if (b.currentClimbable != null) { DiscardRope++; t.InAir = false; return; }
        if (b.inWater) t.Wet = true; // 液体已建模：不再丢弃，单独分组统计
        if (!b.standing) { DiscardDown++; t.InAir = false; return; }
        if (t.Frames.Count >= MaxFrames) { DiscardLong++; t.InAir = false; return; }

        // 原生 grounded 与速度无关（上升途中擦到台沿也为 true），落地还要求已不在上升
        if (b.grounded && !jumped && t.Frames.Count >= 2 && vel.y <= 0.5f)
        {
            t.InAir = false;
            Finish(who == 1 ? "player" : b.name, t, pos);
            return;
        }
        t.Frames.Add(new Frame { Pos = pos, Vel = vel, X = x, Jump = jumped, Gs = rb.gravityScale, HalfH = HalfH(b) });
    }

    private static float HalfH(Body b) => NpcTraversalSim.HalfHeightForCrouch(b.crouchAmount);

    private static readonly Collider2D[] _overlap = new Collider2D[16];

    /// <summary>接触盒外扩 0.15 的范围内，记录所有不是地形区块（tag BlockGround）、不是自身肢体的实心碰撞体。</summary>
    private static void ScanTouched(Body b, Track t)
    {
        if (t.Touched.Count >= 6 || b.col == null) return;
        var bounds = b.col.bounds;
        int n = Physics2D.OverlapBoxNonAlloc(bounds.center, (Vector2)bounds.size + new Vector2(0.3f + 2f * b.col.edgeRadius, 0.3f + 2f * b.col.edgeRadius), 0f, _overlap);
        for (int i = 0; i < n; i++)
        {
            var c = _overlap[i];
            if (c == null || c.isTrigger || c.CompareTag("BlockGround")) continue;
            // 只记真实接触：外扩范围内的植物/掉落物大多与身体层不碰撞（第四轮报告里的 glowplant/leadbush）
            if (!Physics2D.IsTouching(b.col, c)) continue;
            var owner = c.GetComponentInParent<Body>();
            if (owner == b) continue;
            var limb = c.GetComponent<Limb>();
            if (limb != null && limb.body == b) continue;
            string name = owner != null ? (owner == (PlayerCamera.main != null ? PlayerCamera.main.body : null) ? "Body:player" : "Body:npc")
                : $"{LayerMask.LayerToName(c.gameObject.layer)}:{c.gameObject.name}";
            t.Touched.Add(name);
        }
    }

    private static void Finish(string who, Track t, Vector2 realEnd)
    {
        var fr = t.Frames;
        Vector2 start = fr[0].Pos;
        if (fr.Count < MinFrames && (realEnd - start).magnitude < MinDisplacement) { DiscardShort++; return; }
        if (!WorldGrid.Ready) return;

        _segCounter++;
        // 同一段真实数据按三种上台阶模型各回放一次（A/B），报告按模型分组
        var saved = NpcTraversalSim.StepUp;
        try
        {
            for (int m = 0; m < ModeCount; m++)
            {
                var mode = (NpcTraversalSim.StepUpMode)m;
                NpcTraversalSim.StepUp = mode;
                Replay(who, t, realEnd, start, mode, mode == saved);
            }
        }
        finally { NpcTraversalSim.StepUp = saved; }
    }

    private const int ModeCount = 3;
    private static int _segCounter;

    private static void Replay(string who, Track t, Vector2 realEnd, Vector2 start, NpcTraversalSim.StepUpMode mode, bool log)
    {
        var fr = t.Frames;
        var s = t.Start;
        var r = new Result
        {
            Who = who, Mode = mode, Kind = t.Kind + (t.Wet ? "/water" : ""), Touched = string.Join("|", t.Touched),
            RealJumps = fr.Count(f => f.Jump), Frames = fr.Count, Start = start, RealEnd = realEnd, Crouch = t.Crouch,
            RealVy = fr[fr.Count - 1].Vel.y, SimLandFrame = -1,
            TravelSign = Mathf.Sign(realEnd.x - start.x),
        };
        bool left = !s.Grounded;
        int total = fr.Count + SimTail;
        sbyte tail = fr[fr.Count - 1].X;
        for (int i = 0; i < total; i++)
        {
            var p = t.P;
            InputFrame inp;
            if (i < fr.Count)
            {
                p.GravityScale = fr[i].Gs;
                inp = new InputFrame(fr[i].X, fr[i].Jump ? InputFrame.FlagJump : (byte)0);
            }
            else inp = new InputFrame(tail);
            float vyBefore = s.Vel.y;
            float hh = fr[Mathf.Min(i, fr.Count - 1)].HalfH;
            var ev = NpcTraversalSim.Step(ref s, inp, in p, hh > 0.1f ? hh : NpcTraversalSim.StandHalfHeight);
            if ((ev & NpcTraversalSim.StepEvent.WallJumped) != 0) r.WallJumps++;
            if ((ev & NpcTraversalSim.StepEvent.JumpRejected) != 0) r.Rejected++;
            if (i < fr.Count)
            {
                var real = i + 1 < fr.Count ? fr[i + 1].Pos : realEnd;
                float e = (s.Center - real).magnitude;
                if (e > r.MaxErr) r.MaxErr = e;
                if (i == 9) r.Err10 = e;
            }
            if (!s.Grounded) left = true;
            if (left && r.SimLandFrame < 0 && (ev & NpcTraversalSim.StepEvent.Landed) != 0)
            {
                r.SimLandFrame = i + 1;
                r.SimEnd = s.Center;
                r.SimVy = vyBefore;
                r.SimLanded = true;
                if (i >= fr.Count - 1) break;
            }
        }
        if (!r.SimLanded) r.SimEnd = s.Center;
        var realSpan = SurfaceGraph.SpanUnderBody(realEnd);
        var simSpan = SurfaceGraph.SpanUnderBody(r.SimEnd);
        r.SameSpan = realSpan != null && realSpan.SameAs(simSpan);
        Results.Add(r);
        AppendCsv(r);
        if (!log) return;

        Plugin.Log.LogInfo($"[SimCheck] {who} {r.Kind}{(r.Crouch ? "/crouch" : "")} f={r.Frames} simF={r.SimLandFrame} wj={r.WallJumps} " +
                           $"start={start} real={realEnd} sim={r.SimEnd} land={r.LandErr:F2} max={r.MaxErr:F2} " +
                           $"vy real={r.RealVy:F1} sim={r.SimVy:F1} span={(r.SameSpan ? "same" : $"{realSpan}/{simSpan}")}");
    }

    private static void AppendCsv(in Result r)
    {
        try
        {
            var path = Path.Combine(BepInEx.Paths.BepInExRootPath, "CUMoreNpcMod_simcheck3.csv");
            bool header = !File.Exists(path);
            using var w = new StreamWriter(path, append: true);
            if (header) w.WriteLine("time,layer,seg,mode,who,kind,crouch,frames,simFrames,wallJumps,sx,sy,rx,ry,simx,simy,landErr,maxErr,err10,realVy,simVy,sameSpan,touched,realAirJumps,simRejected");
            int layer = WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : -1;
            w.WriteLine($"{DateTime.Now:s},{layer},{_segCounter},{r.Mode},{r.Who},{r.Kind},{(r.Crouch ? 1 : 0)},{r.Frames},{r.SimLandFrame},{r.WallJumps}," +
                        $"{r.Start.x:F2},{r.Start.y:F2},{r.RealEnd.x:F2},{r.RealEnd.y:F2},{r.SimEnd.x:F2},{r.SimEnd.y:F2}," +
                        $"{r.LandErr:F3},{r.MaxErr:F3},{r.Err10:F3},{r.RealVy:F2},{r.SimVy:F2},{(r.SameSpan ? 1 : 0)},{r.Touched},{r.RealJumps},{r.Rejected}");
        }
        catch { /* 诊断工具：写盘失败不影响游戏 */ }
    }

    private static float Pct(List<float> sorted, float q)
        => sorted.Count == 0 ? 0f : sorted[Mathf.Clamp(Mathf.CeilToInt(q * sorted.Count) - 1, 0, sorted.Count - 1)];

    public static IEnumerable<string> Report()
    {
        yield return $"simcheck {(Enabled ? "ON" : "OFF")} npcs={IncludeNpcs} segments={Results.Count / ModeCount} (x{ModeCount} step-up models, active={NpcTraversalSim.StepUp}) discarded: rope={DiscardRope} water={DiscardWater} down={DiscardDown} long={DiscardLong} short={DiscardShort}";
        var pb = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (pb != null && pb.col != null)
            yield return $"collider size={pb.col.size} offset={pb.col.offset} edgeRadius={pb.col.edgeRadius:F3} (sim halfW={NpcTraversalSim.BodyHalfWidth} halfH={NpcTraversalSim.StandHalfHeight} edge={NpcTraversalSim.EdgeRadius:F3}) gravity={Physics2D.gravity.y:F2} drag={(pb.rb != null ? pb.rb.drag : 0f):F2}";
        // 1) 三种上台阶模型的总体对比（只用"干净"段：没碰到网格外碰撞体）
        foreach (var g in Results.Where(r => r.Touched.Length == 0).GroupBy(r => r.Mode).OrderBy(g => g.Key))
        {
            var land = g.Select(r => r.LandErr).OrderBy(v => v).ToList();
            yield return $"mode {g.Key}: n={land.Count} p50={Pct(land, .5f):F2} p90={Pct(land, .9f):F2} same={100f * g.Count(r => r.SameSpan) / land.Count:F0}%";
        }

        // 2) 当前模型按动作分组；touched = 腾空中碰到其他 Body/建筑等网格外碰撞体
        var active = Results.Where(r => r.Mode == NpcTraversalSim.StepUp).ToList();
        foreach (var g in active.GroupBy(r => r.Kind + (r.WallJumps > 0 ? "+wall" : "") + (r.Crouch ? "/crouch" : "") + (r.Touched.Length > 0 ? "/touched" : ""))
                     .OrderBy(g => g.Key))
        {
            var list = g.ToList();
            var land = list.Select(r => r.LandErr).OrderBy(v => v).ToList();
            // 有符号偏差：x 按行进方向（正=仿真飞得更远），y 正=仿真落点更高
            float biasX = list.Average(r => (r.SimEnd.x - r.RealEnd.x) * (r.TravelSign == 0f ? 1f : r.TravelSign));
            float biasY = list.Average(r => r.SimEnd.y - r.RealEnd.y);
            float same = 100f * list.Count(r => r.SameSpan) / list.Count;
            yield return $"[{g.Key}] n={list.Count} p50={Pct(land, .5f):F2} p90={Pct(land, .9f):F2} max={land[land.Count - 1]:F1} same={same:F0}%";
            int realJ = list.Sum(r => r.RealJumps), simJ = list.Sum(r => r.WallJumps), rej = list.Sum(r => r.Rejected);
            yield return $"   bias x={biasX:+0.00;-0.00} y={biasY:+0.00;-0.00}" +
                         (realJ > 0 ? $" airJumps real={realJ} sim={simJ} rejected={rej}" : "");
        }

        // 3) 网格外碰撞体统计：哪些东西让真实身体停住/挡住而仿真看不到
        var touchedNames = active.Where(r => r.Touched.Length > 0)
            .SelectMany(r => r.Touched.Split('|')).GroupBy(s => s).OrderByDescending(g => g.Count()).Take(6);
        var parts = touchedNames.Select(g => $"{g.Key}×{g.Count()}").ToList();
        if (parts.Count > 0) yield return "touched: " + string.Join(", ", parts);
    }
}

[HarmonyPatch(typeof(Body), nameof(Body.Jump))]
internal static class SimCheckJumpPatch
{
    [HarmonyPrefix]
    public static void Prefix(Body __instance, out float __state) => __state = __instance != null ? __instance.jumpCooldown : 1f;

    [HarmonyPostfix]
    public static void Postfix(Body __instance, float __state)
    {
        if (!SimCheck.Enabled || __instance == null) return;
        if (__state <= 0f && __instance.jumpCooldown > 0f) SimCheck.NotifyJumped(__instance);
    }
}
