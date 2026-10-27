using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>规划结果：从起点段出发的一串机动边，最后在 Goal 段内走到 GoalX。</summary>
internal sealed class SurfacePlan
{
    public readonly List<Maneuver> Steps;
    public readonly Span Start, Goal;
    public readonly float GoalX;
    public readonly bool Complete;
    public readonly int Bucket;

    public SurfacePlan(List<Maneuver> steps, Span start, Span goal, float goalX, bool complete, int bucket)
    {
        Steps = steps; Start = start; Goal = goal; GoalX = goalX; Complete = complete; Bucket = bucket;
    }

    public override string ToString() => $"plan[{Steps.Count}] {Start}->{Goal} x{GoalX:F1}{(Complete ? "" : " partial")}";
}

internal enum PlanResult
{
    Found,
    /// <summary>目标不可达，返回离目标最近的可达段。</summary>
    Partial,
    /// <summary>搜索穷尽且没有更近的可达段。</summary>
    NoPath,
    /// <summary>本帧预算用尽，搜索状态已保留，下帧 Continue。</summary>
    Budget,
    /// <summary>起点/目标不在任何地面段附近，规划器无法处理。</summary>
    Unavailable,
}

/// <summary>
/// 地面段图上的增量 A*。节点 = 地面段（入口 x 取最优入边落点），边 = <see cref="Maneuver"/>。
/// 代价 = 段内步行 + 助跑后退 + 边代价 × 历史失败率惩罚。
/// 预算用尽时保留 open/closed 集，下帧从断点继续（不再每帧从头搜、也不让 NPC 原地等）。
/// </summary>
internal sealed class SurfacePlanner
{
    private const double FrameBudgetMs = 8.0;     // 全部 NPC 共享
    private const double PerSearchFrameMs = 3.0;  // 单个搜索每帧上限（防止先 Tick 的 NPC 饿死其他 NPC）
    private const int MaxExpansions = 900;
    private const float PartialMinGain = 3f;

    private static int _budgetFrame = -1;
    private static double _usedMs;

    public static int StatPlans, StatFound, StatPartial, StatNoPath, StatBudget;
    public static double StatPlanMs;

    private sealed class Node
    {
        public Span S = null!;
        public float G = float.MaxValue, F, X;
        public Node? Parent;
        public Maneuver? Via;
        public bool Closed;
    }

    private Span _start = null!, _goal = null!;
    private float _goalX, _hSpeed, _bestH, _startH;
    private Vector2 _goalPos;
    private int _bucket, _expansions;
    private NpcTraversalSim.Params _p;
    private NpcTraversalSim.FallRisk _risk = NpcTraversalSim.FallRisk.Healthy;
    private readonly Dictionary<Span, Node> _nodes = new();
    private readonly MinHeap _heap = new();
    private Node _root = null!, _best = null!;
    private bool _active;

    public bool Active => _active;
    public Span? StartSpan => _active ? _start : null;
    public Span? GoalSpan => _active ? _goal : null;

    private static double GlobalLeft()
    {
        if (_budgetFrame != Time.frameCount) { _budgetFrame = Time.frameCount; _usedMs = 0; }
        return FrameBudgetMs - _usedMs;
    }

    /// <summary>当前能力档（同时刷新绳索表；绳索变化时清空边缓存）。</summary>
    public static int BucketFor(Body body, out NpcTraversalSim.Params p)
    {
        NpcTraversalSim.SyncTimestep();
        if (NpcTraversalSim.RefreshRopes()) SurfaceGraph.ClearAllEdges();
        var raw = NpcTraversalSim.Params.FromBody(body);
        int b = SurfaceGraph.RegisterBucket(in raw);
        SurfaceGraph.TryGetBucketParams(b, out p);
        return b;
    }

    public static Span? GoalSpanFor(Vector2 target)
        => SurfaceGraph.SpanUnderBody(target) ?? SurfaceGraph.FindSpanNear(target, 3, 14, 3);

    public void Cancel()
    {
        _active = false;
        _nodes.Clear();
        _heap.Clear();
    }

    /// <summary>
    /// 开始（或在起点段/目标段/能力档未变时沿用）一次搜索，并在本帧预算内推进。
    /// </summary>
    /// <param name="riskTolerance">落地受伤容忍度（1=默认；越大越愿意为抄近路受伤）。</param>
    public PlanResult Plan(Body body, Vector2 from, Vector2 target, out SurfacePlan? plan, float riskTolerance = 1f)
    {
        plan = null;
        if (!WorldGrid.Ready || body == null) { Cancel(); return PlanResult.Unavailable; }

        var start = SurfaceGraph.SpanUnderBody(from);
        var goal = GoalSpanFor(target);
        if (start == null || goal == null) { Cancel(); return PlanResult.Unavailable; }
        int bucket = BucketFor(body, out var p);

        bool reuse = _active && !_start.Stale && !_goal.Stale && _start.SameAs(start) && _goal.SameAs(goal) && _bucket == bucket;
        if (!reuse)
        {
            _risk = NpcTraversalSim.FallRisk.FromBody(body, riskTolerance);
            Begin(start, goal, from, target, bucket, in p);
        }
        else _goalX = goal.ClampWorldX(target.x);
        return Continue(out plan);
    }

    private void Begin(Span start, Span goal, Vector2 from, Vector2 target, int bucket, in NpcTraversalSim.Params p)
    {
        Cancel();
        _active = true;
        _start = start;
        _goal = goal;
        _bucket = bucket;
        _p = p;
        _goalX = goal.ClampWorldX(target.x);
        _goalPos = goal.BodyCenterAt(_goalX);
        _hSpeed = Mathf.Max(1f, p.MaxSpeed * 2f);
        _expansions = 0;
        _root = new Node { S = start, G = 0f, X = start.ClampWorldX(from.x) };
        _nodes[start] = _root;
        _root.F = Vector2.Distance(start.BodyCenterAt(_root.X), _goalPos) / _hSpeed;
        _heap.Push(_root.F, _root);
        _best = _root;
        _bestH = _startH = Vector2.Distance(start.BodyCenterAt(_root.X), _goalPos);
        StatPlans++;
    }

    private PlanResult Continue(out SurfacePlan? plan)
    {
        plan = null;
        if (GlobalLeft() <= 0) { StatBudget++; return PlanResult.Budget; }
        var sw = Stopwatch.StartNew();
        try
        {
            if (_start.SameAs(_goal))
                return Finish(out plan, _root, true);

            while (_heap.Count > 0)
            {
                var n = _heap.Peek();
                if (n.Closed) { _heap.Pop(); continue; }

                if (!SurfaceGraph.HasEdges(n.S, _bucket))
                {
                    double el = sw.Elapsed.TotalMilliseconds;
                    // 本帧至少推进一个需建边的节点，之后受单搜索/全局预算约束
                    if (el > 0.05 && (el >= PerSearchFrameMs || GlobalLeft() - el <= 0))
                    {
                        StatBudget++;
                        return PlanResult.Budget;
                    }
                }
                _heap.Pop();
                n.Closed = true;
                if (n.S.SameAs(_goal)) return Finish(out plan, n, true);

                float h = Vector2.Distance(n.S.BodyCenterAt(n.X), _goalPos);
                if (h < _bestH) { _bestH = h; _best = n; }
                if (++_expansions > MaxExpansions)
                {
                    DebugTools.NpcDbg.Log($"[SurfacePlanner] expansion limit {_start}->{_goal}");
                    break;
                }
                Expand(n);
            }

            if (!ReferenceEquals(_best, _root) && _startH - _bestH >= PartialMinGain)
            {
                var r = Finish(out plan, _best, false);
                return r;
            }
            StatNoPath++;
            Cancel();
            return PlanResult.NoPath;
        }
        finally
        {
            var ms = sw.Elapsed.TotalMilliseconds;
            _usedMs += ms;
            StatPlanMs += ms;
        }
    }

    private void Expand(Node n)
    {
        var p = _p;
        foreach (var m in SurfaceGraph.GetEdges(n.S, _bucket))
        {
            if (m.To.Stale) continue;
            if (!_risk.Allowed(m.Impact)) continue; // 按当前腿部伤情：会脱臼/骨折的落差不走
            float lx = Mathf.Clamp(n.X, m.LaunchXMin, m.LaunchXMax);
            float walk = Mathf.Abs(n.X - lx) / p.MaxSpeed;
            float runway = 0f;
            if (Mathf.Abs(m.RequiredVx) > 0.1f && m.VxTol < p.MaxSpeed)
            {
                // 需要助跑：入口不在助跑方向后方足够远时要先后退
                float need = SurfaceGraph.RunwayFor(_bucket, m.RequiredVx);
                float have = (lx - n.X) * Mathf.Sign(m.RequiredVx);
                if (have < need) runway = 2f * (need - Mathf.Max(0f, have)) / p.MaxSpeed + 0.2f;
            }
            float g = n.G + walk + runway + m.Cost * SurfaceGraph.FailurePenalty(m) + _risk.Cost(m.Impact);
            if (!_nodes.TryGetValue(m.To, out var t))
            {
                t = new Node { S = m.To };
                _nodes[m.To] = t;
            }
            if (t.Closed || g >= t.G) continue;
            t.G = g;
            t.X = m.LandX;
            t.Parent = n;
            t.Via = m;
            t.F = g + Vector2.Distance(m.To.BodyCenterAt(m.LandX), _goalPos) / _hSpeed;
            _heap.Push(t.F, t);
        }
    }

    private PlanResult Finish(out SurfacePlan plan, Node end, bool complete)
    {
        var steps = new List<Maneuver>();
        for (var n = end; n.Via != null; n = n.Parent!) steps.Add(n.Via);
        steps.Reverse();
        plan = complete
            ? new SurfacePlan(steps, _start, _goal, _goalX, true, _bucket)
            : new SurfacePlan(steps, _start, end.S, end.S.ClampWorldX(_goalX), false, _bucket);
        if (complete) StatFound++; else StatPartial++;
        Cancel();
        return complete ? PlanResult.Found : PlanResult.Partial;
    }

    /// <summary>二叉最小堆（net48 无 PriorityQueue）。</summary>
    private sealed class MinHeap
    {
        private readonly List<(float f, Node n)> _a = new();
        public int Count => _a.Count;
        public void Clear() => _a.Clear();
        public Node Peek() => _a[0].n;

        public void Push(float f, Node n)
        {
            _a.Add((f, n));
            int i = _a.Count - 1;
            while (i > 0)
            {
                int pi = (i - 1) >> 1;
                if (_a[pi].f <= _a[i].f) break;
                (_a[pi], _a[i]) = (_a[i], _a[pi]);
                i = pi;
            }
        }

        public Node Pop()
        {
            var top = _a[0].n;
            int last = _a.Count - 1;
            _a[0] = _a[last];
            _a.RemoveAt(last);
            int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < _a.Count && _a[l].f < _a[m].f) m = l;
                if (r < _a.Count && _a[r].f < _a[m].f) m = r;
                if (m == i) break;
                (_a[m], _a[i]) = (_a[i], _a[m]);
                i = m;
            }
            return top;
        }
    }
}
