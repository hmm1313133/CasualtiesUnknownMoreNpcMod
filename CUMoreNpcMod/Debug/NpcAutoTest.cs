using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// 一键自动测试（npcnav autotest start|stop|status|report）。
/// 玩家只负责跑路；本类按阶段自动切换开关、跑 bench、录 simcheck、快照 stats，
/// 全部阶段结束后写 Markdown 报告并恢复进入前的设置。
///
/// 阶段（全自动 A/B）：
///   A 规划器开 + 窗口线性 → B 规划器开 + 窗口二分 → C 规划器关（旧管线对照）
/// A/B 阶段开始时各跑一次冷启动 bench（清空寻路缓存）；C 阶段不跑 bench（旧管线不用 ManeuverGen）。
/// simcheck 全程开启（玩家 + NPC），每个阶段开始时清空。
/// </summary>
internal static class NpcAutoTest
{
    private sealed class Snap
    {
        public int Launches, Success, WrongSpan, Aborted, Recovered, Rejected;
        public int Plans, Found, Partial, NoPath, Budget;
        public double PlanMs, PlannerMaxFrameMs;
        public int NavTicks, FreeStarts;
        public int[] Unav = Array.Empty<int>();
        public int Queries, Yes, No, Pending, CacheHits;
        public int EdgeBuilds, Sims;
        public double EdgeBuildMs;
        public int PrewarmBuilt, PrewarmQueued;
        public double PrewarmMs, PrewarmMaxSliceMs;
        public double MaxStepMs;
        public int Chunks, Buckets, Ropes;
        public int CellChanges, EdgeListsDropped, ChunkRebuilds, SpansReused, DynInvalidations;
        public int[] LaunchW = Array.Empty<int>(), SuccessW = Array.Empty<int>(), WrongW = Array.Empty<int>(), AbortW = Array.Empty<int>();
        public int[] LaunchT = Array.Empty<int>(), SuccessT = Array.Empty<int>(), WrongT = Array.Empty<int>(), AbortT = Array.Empty<int>();

        public static Snap Take()
        {
            var s = new Snap
            {
                Launches = SurfaceGraph.StatLaunches,
                Success = SurfaceGraph.StatSuccess,
                WrongSpan = SurfaceGraph.StatWrongSpan,
                Aborted = SurfaceGraph.StatAborted,
                Recovered = SurfaceGraph.StatRecovered,
                Rejected = SurfaceGraph.StatRejected,
                Plans = SurfacePlanner.StatPlans,
                Found = SurfacePlanner.StatFound,
                Partial = SurfacePlanner.StatPartial,
                NoPath = SurfacePlanner.StatNoPath,
                Budget = SurfacePlanner.StatBudget,
                PlanMs = SurfacePlanner.StatPlanMs,
                PlannerMaxFrameMs = SurfacePlanner.StatMaxFrameMs,
                NavTicks = SurfaceNavigator.StatTicks,
                FreeStarts = SurfaceNavigator.StatFreeStarts,
                Queries = NavQuery.StatQueries,
                Yes = NavQuery.StatYes,
                No = NavQuery.StatNo,
                Pending = NavQuery.StatPending,
                CacheHits = NavQuery.StatCacheHits,
                EdgeBuilds = SurfaceGraph.StatEdgeBuilds,
                Sims = SurfaceGraph.StatSims,
                EdgeBuildMs = SurfaceGraph.StatEdgeBuildMs,
                PrewarmBuilt = SurfacePrewarm.StatBuilt,
                PrewarmQueued = SurfacePrewarm.QueueRemaining,
                PrewarmMs = SurfacePrewarm.StatMs,
                PrewarmMaxSliceMs = SurfacePrewarm.StatMaxSliceMs,
                MaxStepMs = ManeuverGen.StatMaxStepMs,
                Chunks = SurfaceGraph.ChunkCount,
                Buckets = SurfaceGraph.BucketCount,
                Ropes = NpcTraversalSim.Ropes != null ? NpcTraversalSim.Ropes.Length : 0,
                CellChanges = SurfaceGraph.StatCellChanges,
                EdgeListsDropped = SurfaceGraph.StatEdgeListsDropped,
                ChunkRebuilds = SurfaceGraph.StatChunkRebuilds,
                SpansReused = SurfaceGraph.StatSpansReused,
                DynInvalidations = SurfaceGraph.StatDynamicInvalidations,
            };
            s.LaunchW = (int[])SurfaceGraph.ByLaunchSpan.Launches.Clone();
            s.SuccessW = (int[])SurfaceGraph.ByLaunchSpan.Success.Clone();
            s.WrongW = (int[])SurfaceGraph.ByLaunchSpan.WrongSpan.Clone();
            s.AbortW = (int[])SurfaceGraph.ByLaunchSpan.Aborted.Clone();
            s.LaunchT = (int[])SurfaceGraph.ByLandSpan.Launches.Clone();
            s.SuccessT = (int[])SurfaceGraph.ByLandSpan.Success.Clone();
            s.WrongT = (int[])SurfaceGraph.ByLandSpan.WrongSpan.Clone();
            s.AbortT = (int[])SurfaceGraph.ByLandSpan.Aborted.Clone();
            var unav = SurfaceNavigator.StatUnavailable;
            s.Unav = unav != null ? (int[])unav.Clone() : Array.Empty<int>();
            return s;
        }
    }

    private sealed class Phase
    {
        public string Name = "";
        public bool Planner, Binary;
        public double Seconds;
        public readonly List<int> Layers = new();
        public Snap Start = null!;
        public Snap End = null!;
        public readonly List<string> SimLines = new();
        public readonly List<string> BenchLines = new();
        public bool BenchStarted, BenchFinished;
        public readonly List<string> Timeline = new();
        public double FrameAvgMs, FrameMaxMs;
        public long Frames;
        public int SimActive, SimClean;
        public float SimP50, SimP90, SimMax, SimSamePct;
        public string Note = "";
    }

    private static readonly (string Name, bool Planner, bool Binary)[] Plan =
    {
        ("A 规划器开 + 窗口线性", true, false),
        ("B 规划器开 + 窗口二分", true, true),
        ("C 规划器关（旧管线对照）", false, false),
    };

    private static bool _running;
    private static readonly List<Phase> _phases = new();
    private static readonly List<string> _benchBuffer = new();
    private static Phase? _cur;
    private static int _phaseIndex = -1;
    private static float _phaseSeconds = 300f;
    private static float _phaseElapsed;
    private static float _snapshotTimer;
    private static float _unreadySeconds;
    private static int _benchRadius;
    private static int _benchMaxSpans = 300;
    private static int _lastLayer = -1;
    private static DateTime _startedAt;
    private static double _frameSumMs, _frameMaxMs, _intervalSumMs;
    private static long _frameCount, _intervalFrames;
    private static bool _origPlanner, _origBinary, _origSim, _origSimNpcs;
    private static bool _awaitingBench;
    private static float _benchWaitSeconds;

    public static bool Running => _running;

    /// <summary>控制台入口：args[0] = start|stop|status|report。</summary>
    public static void Handle(string[] args)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        switch (sub)
        {
            case "start": Start(args.Skip(1).ToArray()); break;
            case "stop": Finish("手动停止"); break;
            case "report": WriteReport("手动导出"); break;
            default: Status(); break;
        }
    }

    private static void Start(string[] args)
    {
        if (_running)
        {
            Echo("已在运行；npcnav autotest stop 结束并写报告");
            Status();
            return;
        }

        _phaseSeconds = 300f;
        _benchRadius = 0;
        _benchMaxSpans = 300;
        if (args.Length > 0 && float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var mins) && mins > 0f)
            _phaseSeconds = Mathf.Clamp(mins, 0.1f, 60f) * 60f;
        if (args.Length > 1 && int.TryParse(args[1], out var rad)) _benchRadius = Mathf.Clamp(rad, 0, 4);
        if (args.Length > 2 && int.TryParse(args[2], out var spans)) _benchMaxSpans = Mathf.Clamp(spans, 1, 5000);

        _origPlanner = SurfaceNavigator.Enabled;
        _origBinary = ManeuverGen.BinaryWindow;
        _origSim = SimCheck.Enabled;
        _origSimNpcs = SimCheck.IncludeNpcs;

        _phases.Clear();
        _benchBuffer.Clear();
        _phaseIndex = -1;
        _startedAt = DateTime.Now;
        _unreadySeconds = 0f;
        _running = true;
        NavBench.OnEcho += OnBenchLine;

        Echo($"自动测试开始：{Plan.Length} 个阶段 × {_phaseSeconds / 60f:F1} 分钟（bench 半径 {_benchRadius}、上限 {_benchMaxSpans} 段）。玩家只管跑路，结束后自动写报告。");
        NextPhase();
    }

    private static void NextPhase()
    {
        ClosePhase();
        if (_phaseIndex + 1 >= Plan.Length)
        {
            Finish("全部阶段完成");
            return;
        }

        _phaseIndex++;
        var p = Plan[_phaseIndex];
        SurfaceNavigator.Enabled = p.Planner;
        ManeuverGen.BinaryWindow = p.Binary;

        var cur = new Phase { Name = p.Name, Planner = p.Planner, Binary = p.Binary, Start = Snap.Take() };
        _cur = cur;
        _phaseElapsed = 0f;
        _snapshotTimer = 0f;
        _frameSumMs = 0d;
        _frameMaxMs = 0d;
        _frameCount = 0;
        _intervalSumMs = 0d;
        _intervalFrames = 0;
        _lastLayer = CurrentLayer();
        if (_lastLayer >= 0) cur.Layers.Add(_lastLayer);

        SimCheck.Reset();
        SimCheck.Enabled = true;
        SimCheck.IncludeNpcs = true;

        cur.BenchStarted = false;
        _awaitingBench = false;
        _benchWaitSeconds = 0f;
        if (p.Planner && WorldGrid.Ready && PlayerCamera.main != null && PlayerCamera.main.body != null)
        {
            NavBench.Start(_benchRadius, _benchMaxSpans, true);
            cur.BenchStarted = NavBench.Running;
            // 冷启动 bench 会清空寻路缓存并把 SurfaceGraph 统计清零，基线必须等它跑完再取
            _awaitingBench = cur.BenchStarted;
        }
        if (!_awaitingBench) cur.Start = Snap.Take();

        Echo($"阶段 {_phaseIndex + 1}/{Plan.Length}：{p.Name}（planner={(p.Planner ? "ON" : "OFF")} windowBinary={(p.Binary ? "ON" : "OFF")}）" +
             (cur.BenchStarted ? "，冷启动 bench 已启动" : "，bench 未启动"));
    }

    private static void ClosePhase()
    {
        var cur = _cur;
        if (cur == null) return;
        _cur = null;

        if (NavBench.Running) NavBench.Stop();
        cur.BenchFinished = cur.BenchStarted;
        cur.BenchLines.AddRange(_benchBuffer);
        _benchBuffer.Clear();

        cur.Seconds = _phaseElapsed;
        cur.End = Snap.Take();
        RebaselineIfReset(cur, cur.End);
        cur.Frames = _frameCount;
        cur.FrameAvgMs = _frameCount > 0 ? _frameSumMs / _frameCount : 0d;
        cur.FrameMaxMs = _frameMaxMs;
        foreach (var line in SimCheck.Report()) cur.SimLines.Add(line);
        ComputeSim(cur);
        _phases.Add(cur);

        int launches = cur.End.Launches - cur.Start.Launches;
        int ok = cur.End.Success - cur.Start.Success;
        Echo($"阶段结束：{cur.Name}，{cur.Seconds:F0}s，落点 {ok}/{launches}" +
             (launches > 0 ? $"（{100.0 * ok / launches:F0}%）" : ""));
    }

    private static void ComputeSim(Phase p)
    {
        var results = SimCheck.Results;
        if (results == null || results.Count == 0) return;
        var active = results.Where(r => r.Mode == NpcTraversalSim.StepUp).ToList();
        p.SimActive = active.Count;
        var clean = active.Where(r => string.IsNullOrEmpty(r.Touched)).ToList();
        p.SimClean = clean.Count;
        var src = clean.Count > 0 ? clean : active;
        if (src.Count == 0) return;
        var land = src.Select(r => r.LandErr).OrderBy(v => v).ToList();
        p.SimP50 = Pct(land, 0.5f);
        p.SimP90 = Pct(land, 0.9f);
        p.SimMax = land[land.Count - 1];
        p.SimSamePct = 100f * src.Count(r => r.SameSpan) / src.Count;
    }

    private static float Pct(List<float> sorted, float q)
        => sorted.Count == 0 ? 0f : sorted[Mathf.Clamp(Mathf.CeilToInt(q * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static int CurrentLayer()
    {
        try { return WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : -1; }
        catch { return -1; }
    }

    private static void OnBenchLine(string line)
    {
        if (_running) _benchBuffer.Add(line);
    }

    public static void Tick()
    {
        if (!_running) return;

        float dtMs = Time.unscaledDeltaTime * 1000f;
        if (dtMs > 0f && dtMs < 1000f)
        {
            _frameSumMs += dtMs;
            _frameCount++;
            if (dtMs > _frameMaxMs) _frameMaxMs = dtMs;
            _intervalSumMs += dtMs;
            _intervalFrames++;
        }

        if (!WorldGrid.Ready)
        {
            _unreadySeconds += Time.unscaledDeltaTime;
            if (_unreadySeconds > 30f) Finish("世界未就绪超过 30 秒（可能回到主菜单）");
            return;
        }
        _unreadySeconds = 0f;

        if (_awaitingBench)
        {
            _benchWaitSeconds += Time.unscaledDeltaTime;
            if (!NavBench.Running)
            {
                _awaitingBench = false;
                var b = _cur;
                if (b != null)
                {
                    b.Start = Snap.Take();
                    _phaseElapsed = 0f;
                    _snapshotTimer = 0f;
                    _frameSumMs = 0d;
                    _frameMaxMs = 0d;
                    _frameCount = 0;
                    _intervalSumMs = 0d;
                    _intervalFrames = 0;
                    Echo("bench 完成，阶段计时与统计基线从此刻开始");
                }
            }
            else if (_benchWaitSeconds > 90f)
            {
                NavBench.Stop();
            }
            return;
        }

        var cur = _cur;
        if (cur == null) return;

        _phaseElapsed += Time.deltaTime;
        _snapshotTimer += Time.deltaTime;

        int layer = CurrentLayer();
        if (layer >= 0 && layer != _lastLayer)
        {
            _lastLayer = layer;
            if (!cur.Layers.Contains(layer)) cur.Layers.Add(layer);
            if (string.IsNullOrEmpty(cur.Note)) cur.Note = "阶段内发生换层，跨层数据混在一起，判定仅供参考";
            Echo($"换层：biomeDepth={layer}（本阶段数据跨层）");
        }

        if (_snapshotTimer >= 30f)
        {
            _snapshotTimer = 0f;
            AppendTimeline(cur);
        }

        if (_phaseElapsed >= _phaseSeconds) NextPhase();
    }

    private static void AppendTimeline(Phase cur)
    {
        var now = Snap.Take();
        RebaselineIfReset(cur, now);
        int launches = now.Launches - cur.Start.Launches;
        int ok = now.Success - cur.Start.Success;
        int ticks = now.NavTicks - cur.Start.NavTicks;
        int unav = 0;
        for (int i = 0; i < now.Unav.Length && i < cur.Start.Unav.Length; i++) unav += now.Unav[i] - cur.Start.Unav[i];
        double fb = ticks > 0 ? 100.0 * unav / ticks : 0.0;
        double frameAvg = _intervalFrames > 0 ? _intervalSumMs / _intervalFrames : 0.0;
        cur.Timeline.Add($"- {_phaseElapsed,5:F0}s layer={_lastLayer} launched={launches} landedOnTarget={ok} " +
                         $"({(launches > 0 ? 100.0 * ok / launches : 0):F0}%) fallback={fb:F1}% plans={now.Plans - cur.Start.Plans} frameAvg={frameAvg:F1}ms");
        _intervalSumMs = 0d;
        _intervalFrames = 0;
    }

    /// <summary>任一单调计数回退 = 统计被清零（bench 冷启动、换层、场景卸载都会调 ClearAllCaches）。</summary>
    private static bool Dropped(Snap now, Snap start)
        => now.Launches < start.Launches || now.Success < start.Success || now.WrongSpan < start.WrongSpan
        || now.Sims < start.Sims || now.EdgeBuilds < start.EdgeBuilds || now.Plans < start.Plans
        || now.NavTicks < start.NavTicks || now.Queries < start.Queries || now.PrewarmBuilt < start.PrewarmBuilt
        || WidthDropped(now.LaunchW, start.LaunchW) || WidthDropped(now.SuccessW, start.SuccessW)
        || WidthDropped(now.WrongW, start.WrongW) || WidthDropped(now.AbortW, start.AbortW)
        || WidthDropped(now.LaunchT, start.LaunchT) || WidthDropped(now.SuccessT, start.SuccessT)
        || WidthDropped(now.WrongT, start.WrongT) || WidthDropped(now.AbortT, start.AbortT);

    private static bool WidthDropped(int[] now, int[] start)
    {
        for (int i = 0; i < now.Length && i < start.Length; i++) if (now[i] < start[i]) return true;
        return false;
    }

    private static int Delta(int[] now, int[] start, int i)
        => i < now.Length && i < start.Length ? now[i] - start[i] : 0;

    private static void RebaselineIfReset(Phase p, Snap now)
    {
        if (p.Start == null || !Dropped(now, p.Start)) return;
        p.Start = now;
        p.Note = string.IsNullOrEmpty(p.Note)
            ? "阶段内统计被重置（清缓存/换层），已重新取基线，此前的增量作废"
            : p.Note + "；统计被重置，已重新取基线";
        Echo("检测到统计被重置，已重新取基线");
    }

    private static void Status()
    {
        if (!_running || _cur == null)
        {
            Echo($"自动测试未运行（已完成 {_phases.Count} 个阶段）。开始：npcnav autotest start [阶段分钟] [bench半径] [maxSpans]");
            return;
        }
        var now = Snap.Take();
        int launches = now.Launches - _cur.Start.Launches;
        int ok = now.Success - _cur.Start.Success;
        Echo($"自动测试进行中：阶段 {_phaseIndex + 1}/{Plan.Length}「{_cur.Name}」，{_phaseElapsed:F0}/{_phaseSeconds:F0}s，layer={_lastLayer}，" +
             $"落点 {ok}/{launches}，已完成阶段 {_phases.Count} 个");
    }

    private static void Finish(string reason)
    {
        if (!_running)
        {
            Echo("没有正在进行的自动测试");
            return;
        }

        _running = false;
        ClosePhase();
        NavBench.OnEcho -= OnBenchLine;

        SurfaceNavigator.Enabled = _origPlanner;
        ManeuverGen.BinaryWindow = _origBinary;
        SimCheck.Enabled = _origSim;
        SimCheck.IncludeNpcs = _origSimNpcs;

        WriteReport(reason);
        Echo($"已恢复进入前设置：planner={(_origPlanner ? "ON" : "OFF")} windowBinary={(_origBinary ? "ON" : "OFF")} simcheck={(_origSim ? "ON" : "OFF")}");
    }

    private static List<Phase> PhasesForReport()
    {
        var list = new List<Phase>(_phases);
        if (_cur != null)
        {
            var live = new Phase
            {
                Name = _cur.Name + "（进行中）",
                Planner = _cur.Planner,
                Binary = _cur.Binary,
                Seconds = _phaseElapsed,
                Start = _cur.Start,
                End = Snap.Take(),
                BenchStarted = _cur.BenchStarted,
                BenchFinished = false,
                Frames = _frameCount,
                FrameAvgMs = _frameCount > 0 ? _frameSumMs / _frameCount : 0d,
                FrameMaxMs = _frameMaxMs,
                Note = _cur.Note,
            };
            RebaselineIfReset(live, live.End);
            live.Layers.AddRange(_cur.Layers);
            live.Timeline.AddRange(_cur.Timeline);
            live.BenchLines.AddRange(_benchBuffer);
            foreach (var line in SimCheck.Report()) live.SimLines.Add(line);
            ComputeSim(live);
            list.Add(live);
        }
        return list;
    }

    private static void WriteReport(string reason)
    {
        try
        {
            var phases = PhasesForReport();
            var sb = new StringBuilder();
            uint cw = 0, ch = 0;
            int layers = -1, depth = -1;
            try
            {
                var w = WorldGeneration.world;
                if (w != null) { cw = w.chunkWidth; ch = w.chunkHeight; layers = w.amountOfLayers; depth = w.biomeDepth; }
            }
            catch { }

            sb.AppendLine("# CUMoreNpcMod 自动测试报告");
            sb.AppendLine();
            sb.AppendLine($"- 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}（{reason}）");
            sb.AppendLine($"- 会话开始：{_startedAt:yyyy-MM-dd HH:mm:ss}，阶段数 {phases.Count}/{Plan.Length}，每阶段 {_phaseSeconds / 60f:F1} 分钟");
            sb.AppendLine($"- 游戏版本 {Application.version}，Mod v{Plugin.ModVersion}，Together 已加载={NpcKrokMpCompat.Available}");
            sb.AppendLine($"- 世界：chunkWidth×chunkHeight = {cw}×{ch}（方案里的 16×16 以此为准），amountOfLayers = {layers}，当前 biomeDepth = {depth}");
            sb.AppendLine();

            foreach (var p in phases) AppendPhase(sb, p);

            AppendSummary(sb, phases);

            sb.AppendLine("## 需要人工确认");
            sb.AppendLine();
            sb.AppendLine("- NPC 机动能力有意强于玩家：仿真与原生公式的差异（贴墙下滑时间衰减、actualMaxSpeed 的 standLerpTime²/bonusMovement、hasCargo 倍率、蹲姿复位）按游戏性取舍，不作为待修缺陷。");
            sb.AppendLine("- hasCargo（Body 600-609 / 2668-2671）与 hasLegs（Body 2125 / 3357）仿真器未建模：背包、背人、断腿的 NPC 落点误差会偏大，仅作观测。");
            sb.AppendLine("- 若窄段（≤2 格）成功率明显低于宽段，优先查助跑距离与起跳窗口，而不是继续对齐公式。");
            sb.AppendLine("- 缓存失效计数用于判断 SetBlock 补丁失效（TerrainPatch+SetBlock_Patch 歧义未应用）是否影响本轮落点：cellChanges 高而 edgeListsDropped 为 0 时，说明单格变化没有丢弃任何出边列表。");
            sb.AppendLine("- 浅水打滑（liquidSlipTime）与蹲跳未实现，相关场景会走回退，看各阶段 fallback 原因。");
            sb.AppendLine("- B 阶段（窗口二分）若落点成功率不低于 A 且 bench 的 window 阶段耗时下降，才考虑把 Pathfinding.WindowBinarySearch 改为默认开。");
            sb.AppendLine("- 帧时间是整帧耗时（含渲染与物理），不是纯寻路开销；纯寻路看 planner max frame。");

            var path = Path.Combine(BepInEx.Paths.BepInExRootPath, $"CUMoreNpcMod_autotest_{DateTime.Now:yyyyMMdd_HHmmss}.md");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            Echo($"报告已写入：{path}");
        }
        catch (Exception ex)
        {
            Echo($"报告写入失败：{ex.Message}");
        }
    }

    private static void AppendPhase(StringBuilder sb, Phase p)
    {
        int launches = p.End.Launches - p.Start.Launches;
        int ok = p.End.Success - p.Start.Success;
        int wrongSpan = p.End.WrongSpan - p.Start.WrongSpan;
        int aborted = p.End.Aborted - p.Start.Aborted;
        int ticks = p.End.NavTicks - p.Start.NavTicks;
        int unavTotal = 0;
        var reasons = new List<string>();
        for (int i = 0; i < p.End.Unav.Length && i < p.Start.Unav.Length; i++)
        {
            int d = p.End.Unav[i] - p.Start.Unav[i];
            unavTotal += d;
            if (d > 0) reasons.Add($"{(SurfaceNavigator.UnavReason)i}={d}");
        }

        sb.AppendLine($"## 阶段 {p.Name}");
        sb.AppendLine();
        sb.AppendLine($"- 设置：planner={(p.Planner ? "ON" : "OFF")}，WindowBinarySearch={(p.Binary ? "ON" : "OFF")}");
        sb.AppendLine($"- 时长 {p.Seconds:F0}s，层 [{string.Join(",", p.Layers)}]，帧时间 avg {p.FrameAvgMs:F1}ms / max {p.FrameMaxMs:F1}ms（{p.Frames} 帧）");
        if (!string.IsNullOrEmpty(p.Note)) sb.AppendLine($"- 备注：{p.Note}");
        sb.AppendLine($"- 机动：launched={launches} landedOnTarget={ok} ({(launches > 0 ? 100.0 * ok / launches : 0):F0}%) wrongSpan={wrongSpan} aborted={aborted} " +
                      $"recovered={p.End.Recovered - p.Start.Recovered} rejected={p.End.Rejected - p.Start.Rejected}");
        sb.AppendLine($"- 规划：plans={p.End.Plans - p.Start.Plans} found={p.End.Found - p.Start.Found} partial={p.End.Partial - p.Start.Partial} " +
                      $"noPath={p.End.NoPath - p.Start.NoPath} budget={p.End.Budget - p.Start.Budget}，planMs={p.End.PlanMs - p.Start.PlanMs:F0}，" +
                      $"planner max frame {p.Start.PlannerMaxFrameMs:F2}→{p.End.PlannerMaxFrameMs:F2}ms");
        sb.AppendLine($"- 回退旧管线：ticks={ticks} unavailable={unavTotal} ({(ticks > 0 ? 100.0 * unavTotal / ticks : 0):F1}%) 原因：{(reasons.Count > 0 ? string.Join(" ", reasons) : "无")}");
        sb.AppendLine($"- NavQuery：queries={p.End.Queries - p.Start.Queries} yes={p.End.Yes - p.Start.Yes} no={p.End.No - p.Start.No} " +
                      $"pending={p.End.Pending - p.Start.Pending} cached={p.End.CacheHits - p.Start.CacheHits}");
        sb.AppendLine($"- 建边：builds={p.End.EdgeBuilds - p.Start.EdgeBuilds} sims={p.End.Sims - p.Start.Sims} ms={p.End.EdgeBuildMs - p.Start.EdgeBuildMs:F0}，" +
                      $"prewarm built={p.End.PrewarmBuilt - p.Start.PrewarmBuilt} ({p.End.PrewarmMs - p.Start.PrewarmMs:F0}ms, max slice {p.End.PrewarmMaxSliceMs:F1}ms) queued={p.End.PrewarmQueued}");
        sb.AppendLine($"- 图规模：chunks={p.End.Chunks} buckets={p.End.Buckets} ropes={p.End.Ropes}");
        sb.AppendLine($"- 缓存失效：cellChanges={p.End.CellChanges - p.Start.CellChanges} edgeListsDropped={p.End.EdgeListsDropped - p.Start.EdgeListsDropped} " +
                      $"chunkRebuilds={p.End.ChunkRebuilds - p.Start.ChunkRebuilds} dynamic={p.End.DynInvalidations - p.Start.DynInvalidations} " +
                      $"spansReused={p.End.SpansReused - p.Start.SpansReused}");
        AppendWidthTable(sb, "按起跳段宽度分组", p.Start, p.End, true);
        AppendWidthTable(sb, "按落点段宽度分组", p.Start, p.End, false);
        sb.AppendLine($"- simcheck：活跃模式 n={p.SimActive}（干净段 {p.SimClean}），落点误差 p50={p.SimP50:F2} p90={p.SimP90:F2} max={p.SimMax:F2}，同段落点 {p.SimSamePct:F0}%");
        if (p.SimLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<details><summary>simcheck 原始输出</summary>");
            sb.AppendLine();
            sb.AppendLine("```");
            foreach (var l in p.SimLines) sb.AppendLine(l);
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("</details>");
        }
        if (p.BenchLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"<details><summary>bench 原始输出（{(p.BenchFinished ? "已完成" : "未完成/进行中")}）</summary>");
            sb.AppendLine();
            sb.AppendLine("```");
            foreach (var l in p.BenchLines) sb.AppendLine(l);
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("</details>");
        }
        if (p.Timeline.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("每 30 秒快照：");
            sb.AppendLine();
            foreach (var l in p.Timeline) sb.AppendLine(l);
        }
        sb.AppendLine();
    }

    /// <summary>按段宽分组的落点统计：窄段助跑距离不足、落点容错小，是落点失败的主要假设。</summary>
    private static void AppendWidthTable(StringBuilder sb, string title, Snap start, Snap end, bool launchSide)
    {
        int[] l0 = launchSide ? start.LaunchW : start.LaunchT, l1 = launchSide ? end.LaunchW : end.LaunchT;
        int[] s0 = launchSide ? start.SuccessW : start.SuccessT, s1 = launchSide ? end.SuccessW : end.SuccessT;
        int[] w0 = launchSide ? start.WrongW : start.WrongT, w1 = launchSide ? end.WrongW : end.WrongT;
        int[] a0 = launchSide ? start.AbortW : start.AbortT, a1 = launchSide ? end.AbortW : end.AbortT;

        var rows = new List<string>();
        for (int i = 0; i < SurfaceGraph.WidthBucketCount; i++)
        {
            int l = Delta(l1, l0, i), ok = Delta(s1, s0, i), w = Delta(w1, w0, i), ab = Delta(a1, a0, i);
            if (l <= 0 && ok <= 0 && w <= 0 && ab <= 0) continue;
            rows.Add($"| {SurfaceGraph.WidthBucketName(i)} | {l} | {ok} | {w} | {ab} | {(l > 0 ? $"{100.0 * ok / l:F0}%" : "N/A")} |");
        }
        if (rows.Count == 0) return;

        sb.AppendLine();
        sb.AppendLine($"{title}（窄段助跑距离不足、落点容错小，是落点失败的主要假设）：");
        sb.AppendLine();
        sb.AppendLine("| 段宽 | launched | landedOnTarget | wrongSpan | aborted | 成功率 |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var r in rows) sb.AppendLine(r);
    }

    private static void AppendSummary(StringBuilder sb, List<Phase> phases)
    {
        sb.AppendLine("## 汇总判定");
        sb.AppendLine();
        sb.AppendLine("| 指标 | 目标 | " + string.Join(" | ", phases.Select(p => p.Name)) + " |");
        sb.AppendLine("|---|---|" + string.Concat(phases.Select(_ => "---|")));

        string Rate(Phase p)
        {
            int l = p.End.Launches - p.Start.Launches;
            int ok = p.End.Success - p.Start.Success;
            if (l <= 0) return "N/A";
            double r = 100.0 * ok / l;
            return $"{r:F0}% {(r >= 90 ? "PASS" : "FAIL")}";
        }
        string Bad(Phase p)
        {
            int l = p.End.Launches - p.Start.Launches;
            int bad = (p.End.WrongSpan - p.Start.WrongSpan) + (p.End.Aborted - p.Start.Aborted);
            if (l <= 0) return "N/A";
            double r = 100.0 * bad / l;
            return $"{r:F0}% {(r <= 10 ? "PASS" : "FAIL")}";
        }
        string Fallback(Phase p)
        {
            int t = p.End.NavTicks - p.Start.NavTicks;
            int u = 0;
            for (int i = 0; i < p.End.Unav.Length && i < p.Start.Unav.Length; i++) u += p.End.Unav[i] - p.Start.Unav[i];
            if (t <= 0) return "N/A";
            double r = 100.0 * u / t;
            return $"{r:F1}% {(r < 1 ? "PASS" : "FAIL")}";
        }
        string Sim(Phase p)
        {
            if (p.SimActive <= 0) return "N/A";
            return $"p90={p.SimP90:F2} {(p.SimP90 < 0.5f ? "PASS" : "FAIL")}";
        }
        string Planner(Phase p) => $"{p.End.PlannerMaxFrameMs:F2}ms（参考，目标 ≤2ms）";
        string WidthRate(Phase p, bool narrow)
        {
            int l = 0, ok = 0;
            for (int i = 0; i < SurfaceGraph.WidthBucketCount; i++)
            {
                if ((i == 0) != narrow) continue;
                l += Delta(p.End.LaunchW, p.Start.LaunchW, i);
                ok += Delta(p.End.SuccessW, p.Start.SuccessW, i);
            }
            if (l <= 0) return "N/A";
            return $"{100.0 * ok / l:F0}%（{ok}/{l}）";
        }

        sb.AppendLine("| 边落点成功率 | ≥90% | " + string.Join(" | ", phases.Select(Rate)) + " |");
        sb.AppendLine("| 中止 + 落错段 | ≤10% | " + string.Join(" | ", phases.Select(Bad)) + " |");
        sb.AppendLine("| 回退旧管线比例 | <1% | " + string.Join(" | ", phases.Select(Fallback)) + " |");
        sb.AppendLine("| simcheck 落点误差 p90 | <0.5 格 | " + string.Join(" | ", phases.Select(Sim)) + " |");
        sb.AppendLine("| planner 单帧最大 | 参考 | " + string.Join(" | ", phases.Select(Planner)) + " |");
        sb.AppendLine("| 起跳段 ≤2 格成功率 | 参考 | " + string.Join(" | ", phases.Select(p => WidthRate(p, true))) + " |");
        sb.AppendLine("| 起跳段 >2 格成功率 | 参考 | " + string.Join(" | ", phases.Select(p => WidthRate(p, false))) + " |");
        sb.AppendLine();
    }

    private static void Echo(string msg)
    {
        Plugin.Log.LogInfo($"[AutoTest] {msg}");
        try { ConsoleScript.instance?.Alert(msg); }
        catch (Exception ex) { Plugin.Log.LogDebug($"[AutoTest] Console echo failed: {ex.Message}"); }
    }
}
