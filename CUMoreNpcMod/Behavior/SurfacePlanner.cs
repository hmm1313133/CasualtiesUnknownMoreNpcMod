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
    // P0 实测：3ms/8ms 时平均一次规划要跨 ~8 帧（674 次预算不足 / 85 次规划）
    // 建边已分步执行，预算是真实上限（超出量 ≤ 一步 ~2.5ms）。P1 第一版 10/5ms + 整段同步建边全程掉帧
    private const double FrameBudgetMs = 6.0;     // 全部 NPC 共享
    private const double PerSearchFrameMs = 3.5;  // 单个搜索每帧上限（防止先 Tick 的 NPC 饿死其他 NPC）
    private const int MaxExpansions = 900;
    private const float PartialMinGain = 3f;

    private static int _budgetFrame = -1;
    private static double _usedMs;

    public static int StatPlans, StatFound, StatPartial, StatNoPath, StatBudget;
    public static double StatPlanMs, StatMaxFrameMs;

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

    /// <summary>本帧规划已用时间（ms），预热据此让路。</summary>
    public static double UsedThisFrameMs => _budgetFrame == Time.frameCount ? _usedMs : 0;

    private static double GlobalLeft()
    {
        if (_budgetFrame != Time.frameCount) { _budgetFrame = Time.frameCount; _usedMs = 0; }
        return FrameBudgetMs - _usedMs;
    }

    /// <summary>
    /// 当前能力档（同时刷新绳索表；绳索变化时清空边缓存）。
    /// speedScale：行为层速度倍率的倒数（追赶冲刺 ×1.6 等）。规划按基础速度建边，冲刺不换档、不触发整组重建；
    /// 执行层在回放期间把实际最大速度压回档位值，保证空中加速上限与仿真一致。
    /// </summary>
    public static int BucketFor(Body body, out NpcTraversalSim.Params p, float speedScale = 1f)
    {
        NpcTraversalSim.SyncTimestep();
        if (NpcTraversalSim.RefreshRopes()) SurfaceGraph.ClearAllEdges();
        var raw = NpcTraversalSim.Params.FromBody(body);
        raw.MaxSpeed = Mathf.Max(1f, raw.MaxSpeed * Mathf.Clamp(speedScale, 0.2f, 1f));
        int b = SurfaceGraph.RegisterBucket(in raw);
        SurfaceGraph.TryGetBucketParams(b, out p);
        SurfacePrewarm.NoteBucket(b);
        return b;
    }

    /// <summary>
    /// 目标所在/下方的段。目标在空中、绳上或高处结构上时逐级放宽：先近处，再向下 40 格、左右 6 格
    /// （实测玩家在 94 格高处时 goal 为空，整段交给旧管线）。
    /// </summary>
    public static Span? GoalSpanFor(Vector2 target)
        => SurfaceGraph.SpanUnderBody(target)
           ?? SurfaceGraph.FindSpanNear(target, 3, 14, 3)
           ?? SurfaceGraph.FindSpanNear(target, 6, 40, 6);

    public void Cancel()
    {
        _active = false;
        _nodes.Clear();
        _heap.Clear();
        _emptyEdges.Clear();
        // _job 保留：同一段的分步建边可被下一次搜索接着用（Continue 里按 Span/Bucket 校验）
    }

    private ManeuverGen.BuildJob? _job;
    private readonly HashSet<Span> _emptyEdges = new();

    // ───────────────────────── 陷阱代价（NpcTrapAwareness 识别的原生陷阱） ─────────────────────────

    private const float TrapCost = 25f;   // 每次经过一个陷阱威胁范围：≈ 绕路 25 秒，不硬禁（有时无路可绕）
    private static readonly Collider2D[] _trapBuf = new Collider2D[128];
    private readonly List<NpcTrapThreat> _threats = new();
    private readonly HashSet<int> _threatIds = new();

    /// <summary>搜索开始时收集起点—目标包围圈内的陷阱（陷阱不随搜索变化，单次扫描）。主线程。</summary>
    private void CollectThreats(Vector2 a, Vector2 b)
    {
        _threats.Clear();
        _threatIds.Clear();
        var mid = (a + b) * 0.5f;
        float radius = Vector2.Distance(a, b) * 0.5f + 30f;
        int n = Physics2D.OverlapCircleNonAlloc(mid, radius, _trapBuf);
        for (int i = 0; i < n; i++)
            if (NpcTrapAwareness.TryIdentify(_trapBuf[i], out var t) && _threatIds.Add(t.Source.GetInstanceID())
                && t.Kind is NpcTrapKind.Contact or NpcTrapKind.Mine)
                _threats.Add(t);
    }

    private float TrapPenalty(Vector2 a, Vector2 b)
    {
        float cost = 0f;
        var seg = b - a;
        float len2 = seg.sqrMagnitude;
        foreach (var t in _threats)
        {
            float k = len2 < 1e-4f ? 0f : Mathf.Clamp01(Vector2.Dot(t.Position - a, seg) / len2);
            if (NpcTrapAwareness.IsPointThreatened(t, a + seg * k)) cost += TrapCost;
        }
        return cost;
    }

    /// <summary>
    /// 开始（或在起点段/目标段/能力档未变时沿用）一次搜索，并在本帧预算内推进。
    /// </summary>
    /// <param name="riskTolerance">落地受伤容忍度（1=默认；越大越愿意为抄近路受伤）。</param>
    public PlanResult Plan(Body body, Vector2 from, Vector2 target, out SurfacePlan? plan, float riskTolerance = 1f, float speedScale = 1f)
    {
        plan = null;
        if (!WorldGrid.Ready || body == null) { Cancel(); return PlanResult.Unavailable; }

        // 着地但脚下格不在任何段上：身体宽 1.8，常见于单边搭在台沿/斜角上，取最近的段作起点
        var start = SurfaceGraph.SpanUnderBody(from) ?? (body.grounded ? SurfaceGraph.FindSpanNear(from, 2, 2, 1) : null);
        var goal = GoalSpanFor(target);
        if (start == null || goal == null) { Cancel(); return PlanResult.Unavailable; }
        int bucket = BucketFor(body, out var p, speedScale);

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
        CollectThreats(start.BodyCenterAt(start.ClampWorldX(from.x)), _goalPos);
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

                // 目标段不需要出边：先判到达，避免为终点白建一次边
                if (!n.S.SameAs(_goal) && !SurfaceGraph.TryGetCachedEdges(n.S, _bucket, out _))
                {
                    // 分步建边：每步 ~0.5–2.5ms，预算用完就保留任务下帧继续（不再整段同步建）
                    if (_job == null || !ReferenceEquals(_job.Span, n.S) || _job.Bucket != _bucket)
                        _job = new ManeuverGen.BuildJob(n.S, _bucket);
                    while (!_job.Step())
                    {
                        double el = sw.Elapsed.TotalMilliseconds;
                        if (el >= PerSearchFrameMs || GlobalLeft() - el <= 0)
                        {
                            StatBudget++;
                            return PlanResult.Budget;
                        }
                    }
                    if (!SurfaceGraph.InstallEdges(_job.Span, _bucket, _job.Edges) && !SurfaceGraph.HasEdges(n.S, _bucket))
                        _emptyEdges.Add(n.S); // 段在建边期间作废：本次搜索视为无出边
                    _job = null;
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
            DebugTools.NpcDbg.Log($"[SurfacePlanner] noPath {_start}->{_goal} expanded={_expansions} reached={_nodes.Count} deadEnds={_emptyEdges.Count} " +
                                  $"best={_best.S} h={_bestH:F1}/{_startH:F1} bucket={_bucket} max={_p.MaxSpeed:F1}");
            Cancel();
            return PlanResult.NoPath;
        }
        finally
        {
            var ms = sw.Elapsed.TotalMilliseconds;
            _usedMs += ms;
            StatPlanMs += ms;
            if (_usedMs > StatMaxFrameMs) StatMaxFrameMs = _usedMs;
        }
    }

    private void Expand(Node n)
    {
        var p = _p;
        if (_emptyEdges.Contains(n.S) || !SurfaceGraph.TryGetCachedEdges(n.S, _bucket, out var edges)) return;
        foreach (var m in edges)
        {
            if (m.To.Stale) continue;
            if (SurfaceGraph.IsBanned(m)) continue; // 执行器已判定几何不可行（助跑不够），封禁期内不选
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
            if (_threats.Count > 0)
            {
                // 陷阱：段内步行区间 + 落点（接触型陷阱只在脚下触发，空中越过不计）
                g += TrapPenalty(n.S.BodyCenterAt(n.X), n.S.BodyCenterAt(lx));
                g += TrapPenalty(m.To.BodyCenterAt(m.LandX), m.To.BodyCenterAt(m.LandX));
            }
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
