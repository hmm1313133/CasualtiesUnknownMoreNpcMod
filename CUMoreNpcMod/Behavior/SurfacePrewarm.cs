using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 空闲时预建边（P1）。P0 实测单段建边 ~10ms（p90 ~21ms），整层单线程 ~100s：
/// 不需要整层预计算，只要在 NPC 真正搜索之前把"会被搜到的段"建好，搜索就只剩纯 A*。
///
/// 范围：本地玩家所在区块 ±1（3×3）+ 下方 2 个区块（跟随以下潜为主）+ 每个活体 NPC 所在区块。
/// 能力档：最近 60 秒内被规划用过的档（SurfacePlanner.BucketFor 登记）。
/// 节流：主线程分步执行（ManeuverGen.BuildJob），每帧 ≤ FrameSliceMs；本帧规划已用 &gt; 4ms 或
/// 上一帧已超过 25ms 时整帧让路。第一版"每帧整段建 1 个"实测全程掉帧（3 分钟内 1905 段 / 24.6s 主线程）。
/// 后台线程版本需要先把 WorldGrid/SurfaceGraph 做成只读快照（见 寻路重构方案-v4 §3.1）。
/// </summary>
internal static class SurfacePrewarm
{
    public static bool Enabled = true;

    private const float BucketTtl = 60f;
    private const float RescanInterval = 1.0f;
    private const double MaxPlannerUseMs = 4.0;
    private const float MaxLastFrameSec = 0.025f;
    public static double FrameSliceMs = 1.5;

    private static ManeuverGen.BuildJob? _job;

    private static readonly Dictionary<int, float> _buckets = new();
    private static readonly List<(Span s, int bucket)> _queue = new();
    private static readonly List<Span> _scratch = new();
    private static readonly HashSet<long> _chunkSet = new();
    private static int _queueIdx;
    private static float _nextScan;

    public static int StatBuilt;
    public static double StatMs;
    public static int QueueRemaining => Mathf.Max(0, _queue.Count - _queueIdx);

    public static void NoteBucket(int bucket) => _buckets[bucket] = Time.time;

    public static void Clear()
    {
        _buckets.Clear();
        _queue.Clear();
        _queueIdx = 0;
        _job = null;
        StatBuilt = 0;
        StatMs = 0;
        StatMaxSliceMs = 0;
    }

    public static double StatMaxSliceMs;

    public static void Tick()
    {
        if (!Enabled || !SurfaceNavigator.Enabled || !WorldGrid.Ready) { _job = null; return; }
        if (Time.time >= _nextScan) { _nextScan = Time.time + RescanInterval; Rescan(); }
        if (Time.unscaledDeltaTime > MaxLastFrameSec) return;
        if (SurfacePlanner.UsedThisFrameMs > MaxPlannerUseMs) return;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalMilliseconds < FrameSliceMs)
        {
            if (_job == null)
            {
                if (_queueIdx >= _queue.Count) break;
                var (s, b) = _queue[_queueIdx++];
                if (s.Stale || SurfaceGraph.HasEdges(s, b)) continue;
                _job = new ManeuverGen.BuildJob(s, b);
            }
            if (_job.Step())
            {
                if (SurfaceGraph.InstallEdges(_job.Span, _job.Bucket, _job.Edges)) StatBuilt++;
                _job = null;
            }
            else if (_job.Span.Stale || SurfaceGraph.HasEdges(_job.Span, _job.Bucket))
            {
                _job = null; // 已被同步搜索建好或区块重建
            }
        }
        double ms = sw.Elapsed.TotalMilliseconds;
        StatMs += ms;
        if (ms > StatMaxSliceMs) StatMaxSliceMs = ms;
    }

    private static void Rescan()
    {
        // 过期档位
        var expired = new List<int>();
        foreach (var kv in _buckets) if (Time.time - kv.Value > BucketTtl) expired.Add(kv.Key);
        foreach (var k in expired) _buckets.Remove(k);

        _queue.Clear();
        _queueIdx = 0;
        if (_buckets.Count == 0) return;

        var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (player == null) return;
        Vector2 origin = player.transform.position;
        var pc = ChunkOf(origin);

        _chunkSet.Clear();
        var chunks = new List<Vector2Int>();
        void Add(Vector2Int c) { if (_chunkSet.Add(((long)c.x << 32) | (uint)c.y)) chunks.Add(c); }
        Add(pc);
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
            Add(new Vector2Int(pc.x + dx, pc.y + dy));
        Add(new Vector2Int(pc.x, pc.y - 2));
        Add(new Vector2Int(pc.x, pc.y - 3));
        foreach (var c in NpcController.Instances)
            if (c != null && c.Body != null && c.Body.alive
                && Vector2.Distance(c.Body.transform.position, origin) < 120f)
                Add(ChunkOf(c.Body.transform.position));

        foreach (var c in chunks)
        {
            int bx = c.x << WorldGrid.ChunkShift, by = c.y << WorldGrid.ChunkShift;
            SurfaceGraph.CollectSpans(bx, bx + WorldGrid.ChunkSize - 1, by, by + WorldGrid.ChunkSize - 1, _scratch);
            foreach (var s in _scratch)
            {
                if (s.Cx != c.x || s.Cy != c.y) continue; // 跨界段归属其所在区块
                foreach (var b in _buckets.Keys)
                    if (!SurfaceGraph.HasEdges(s, b)) _queue.Add((s, b));
            }
        }
        // 离玩家近的先建
        _queue.Sort((a, b) => Dist(a.s, origin).CompareTo(Dist(b.s, origin)));
    }

    private static float Dist(Span s, Vector2 o) => Vector2.Distance(s.BodyCenterAt(s.ClampWorldX(o.x)), o);

    private static Vector2Int ChunkOf(Vector2 world)
    {
        var cell = WorldGrid.WorldToCell(world);
        return new Vector2Int(cell.x >> WorldGrid.ChunkShift, cell.y >> WorldGrid.ChunkShift);
    }
}
