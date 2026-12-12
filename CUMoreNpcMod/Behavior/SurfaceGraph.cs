using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 地面段：x 连续、相邻列高度差 ≤1 且台阶可由原生 TryStepUp 通过的站立格链。
/// 段内移动隐式完成（朝目标按方向即可），规划层不生成段内 Walk 边。按 64×64 区块切分。
/// </summary>
internal sealed class Span
{
    public readonly int XMin, XMax, Cx, Cy;
    private readonly short[] _h;
    public bool Stale;          // 所在区块已重建，本对象作废
    public bool Toxic;          // 段内含有毒地面
    public bool HasCrouch;      // 段内含蹲姿格
    internal readonly Dictionary<int, List<Maneuver>> Edges = new(); // 按能力档缓存

    public readonly int YMin, YMax;

    public Span(int xMin, short[] heights, int cx, int cy)
    {
        XMin = xMin; XMax = xMin + heights.Length - 1; _h = heights; Cx = cx; Cy = cy;
        YMin = YMax = heights[0];
        foreach (var h in heights) { if (h < YMin) YMin = h; if (h > YMax) YMax = h; }
    }

    public int Width => _h.Length;
    public int HeightAt(int x) => _h[Mathf.Clamp(x - XMin, 0, _h.Length - 1)];
    public bool Contains(int x, int y) => x >= XMin && x <= XMax && _h[x - XMin] == y;

    /// <summary>段两端格中心的世界 x。</summary>
    public float WorldXMin => WorldGrid.CellToWorld(XMin, 0).x;
    public float WorldXMax => WorldGrid.CellToWorld(XMax, 0).x;
    public float ClampWorldX(float x) => Mathf.Clamp(x, WorldXMin, WorldXMax);

    /// <summary>世界 x 处站立的身体中心（x 超出段时按端点高度）。</summary>
    public Vector2 BodyCenterAt(float worldX)
    {
        int cx = WorldGrid.WorldToCell(new Vector2(worldX, 0f)).x;
        var c = WorldGrid.StandCellToBodyCenter(cx, HeightAt(cx));
        return new Vector2(worldX, c.y);
    }

    /// <summary>几何键（区块重建后新旧 Span 对象可比较）。</summary>
    public long GeoKey
    {
        get { unchecked { return ((long)XMin << 40) ^ ((long)_h[0] << 20) ^ XMax; } }
    }

    public bool SameAs(Span? o) => o != null && o.XMin == XMin && o.XMax == XMax && o._h[0] == _h[0];

    internal bool GeometryEquals(List<short> h)
    {
        if (h.Count != _h.Length) return false;
        for (int i = 0; i < _h.Length; i++) if (_h[i] != h[i]) return false;
        return true;
    }
    public override string ToString() => $"S(x{XMin}..{XMax} y{_h[0]}{(_h.Length > 1 ? $"~{_h[_h.Length - 1]}" : "")})";
}

internal enum ManeuverKind : byte { Walk, Jump, WalkOff, WallChain, Rope, Recover }

/// <summary>
/// 图边 = 一段可直接回放的逐 FixedUpdate 操作脚本。
/// Jump/WallChain/Rope：在 [LaunchXMin, LaunchXMax] 内、|vx-RequiredVx| ≤ VxTol 时从 Script[0] 开始回放。
/// WalkOff：持续朝 Dir 走，离地那一帧起回放 Script。
/// Walk：无脚本，朝 To 走（仅连接区块接缝或 TryStepUp 判定不通的相邻段）。
/// 所有脚本都经过仿真器回放验证：从窗口内任意采样点、容差内速度起跳都落在 To 上。
/// </summary>
internal sealed class Maneuver
{
    public Span From = null!, To = null!;
    public ManeuverKind Kind;
    public sbyte Dir;                  // 起跳/走出方向
    public byte Variant;               // 原语参数编码（统计与去重）
    public float LaunchXMin, LaunchXMax;
    public float RequiredVx, VxTol;
    public InputFrame[] Script = System.Array.Empty<InputFrame>();
    public Vector2[] Trajectory = System.Array.Empty<Vector2>(); // [0]=起跳前，[i+1]=第 i 帧后
    public int[] WallJumpFrames = System.Array.Empty<int>();
    public int GrabFrame = -1, ReleaseFrame = -1, RopeId;
    public int CorrectFromFrame;       // 此帧之后允许闭环纠偏（蹬墙/绳上阶段不纠偏）
    public float LandX;
    /// <summary>Cost 不含落地伤害；伤害按 Impact 与 NPC 当前伤情在搜索时计算（FallRisk）。</summary>
    public float Duration, Cost, Stamina;
    /// <summary>落地冲击比 |vy| / body.jumpSpeed。</summary>
    public float Impact;
    public int Bucket;
    /// <summary>蹲姿起跳并全程保持蹲姿（落点净空 3~5 格，站姿身体进不去）。</summary>
    public bool CrouchLaunch;
    /// <summary>空中预蹲：站姿起跳/走出后立刻请求蹲姿，身体在空中缩到蹲姿再钻进低顶（保留满速助跑）。</summary>
    public bool AirCrouch;

    public float LaunchCenter => (LaunchXMin + LaunchXMax) * 0.5f;

    private bool _hasBounds;
    private Vector2 _bMin, _bMax;

    /// <summary>
    /// 格中心 p 是否落在这条边可能用到的空间里：轨迹包围盒 + 起跳窗口，外扩接触盒半尺寸与 1.5 格余量
    /// （窗口内任意起跳点的平移、台阶抬升、着地探测都在余量内）。
    /// </summary>
    public bool Touches(Vector2 p)
    {
        if (!_hasBounds)
        {
            var a = From.BodyCenterAt(LaunchXMin);
            var b = To.BodyCenterAt(LandX);
            _bMin = Vector2.Min(a, b);
            _bMax = Vector2.Max(a, b);
            var c = From.BodyCenterAt(LaunchXMax);
            _bMin = Vector2.Min(_bMin, c);
            _bMax = Vector2.Max(_bMax, c);
            float shift = Mathf.Max(0f, LaunchXMax - LaunchXMin);
            foreach (var t in Trajectory) { _bMin = Vector2.Min(_bMin, t); _bMax = Vector2.Max(_bMax, t); }
            _bMax.x += shift;
            var pad = new Vector2(NpcTraversalSim.BodyHalfWidth + 1.5f, NpcTraversalSim.StandHalfHeight + 1.5f);
            _bMin -= pad;
            _bMax += pad;
            _hasBounds = true;
        }
        return p.x >= _bMin.x && p.x <= _bMax.x && p.y >= _bMin.y && p.y <= _bMax.y;
    }

    public long StatKey
    {
        get
        {
            unchecked
            {
                long h = From.GeoKey * 1000003L;
                h ^= To.GeoKey * 7919L;
                h ^= ((long)Kind << 56) ^ ((long)(Dir + 1) << 52) ^ ((long)Variant << 44) ^ ((long)Bucket << 8) ^ (CrouchLaunch ? 1L : 0L);
                return h;
            }
        }
    }

    public override string ToString() =>
        $"{Kind}{(Dir > 0 ? "R" : Dir < 0 ? "L" : "V")}v{Variant} {From}->{To} win[{LaunchXMin:F1},{LaunchXMax:F1}] vx{RequiredVx:F1}±{VxTol:F1} f{Script.Length} c{Cost:F2}";
}

/// <summary>
/// 表面图：WorldGrid → 地面段 + 带输入脚本的机动边（边由 <see cref="ManeuverGen"/> 仿真生成）。
/// 段按区块惰性构建并随 WorldGrid 区块版本失效；边按 (段, 能力档) 惰性生成并缓存。
/// </summary>
internal static class SurfaceGraph
{
    private const int CS = WorldGrid.ChunkSize;

    private sealed class ChunkSpans
    {
        public int Version = int.MinValue;
        public readonly List<Span> All = new();
        public readonly short[] Map = new short[CS * CS]; // 站立格 → 段下标+1
    }

    private static readonly Dictionary<long, ChunkSpans> _chunks = new();
    private static readonly Dictionary<int, NpcTraversalSim.Params> _bucketParams = new();
    private static readonly Dictionary<int, float[]> _runwayCache = new();
    private static readonly Dictionary<long, (int tries, int fails)> _outcomes = new();
    private static readonly List<short> _scratchH = new();

    // 全局执行统计（新旧对比用，npcnav 命令输出）
    public static int StatLaunches, StatSuccess, StatWrongSpan, StatRejected, StatAborted, StatRecovered;
    public static int StatEdgeBuilds, StatSims;
    public static double StatEdgeBuildMs;

    static SurfaceGraph()
    {
        WorldGrid.ChunkInvalidated += OnChunkInvalidated;
        WorldGrid.CellChanged += OnCellChanged;
    }

    private static long Key(int cx, int cy) => ((long)cx << 32) | (uint)cy;

    public static int ChunkCount => _chunks.Count;

    public static void ClearAll()
    {
        foreach (var c in _chunks.Values)
            foreach (var s in c.All) s.Stale = true;
        _chunks.Clear();
        _bucketParams.Clear();
        _runwayCache.Clear();
        _outcomes.Clear();
        _pairFails.Clear();
        _bans.Clear();
        _runupFails.Clear();
        StatLaunches = StatSuccess = StatWrongSpan = StatRejected = StatAborted = StatRecovered = 0;
        StatEdgeBuilds = StatSims = 0;
        StatEdgeBuildMs = 0;
        ByLaunchSpan.Clear();
        ByLandSpan.Clear();
    }

    /// <summary>清空全部边缓存（绳索表变化等全局事件）。</summary>
    public static void ClearAllEdges()
    {
        foreach (var c in _chunks.Values)
            foreach (var s in c.All) s.Edges.Clear();
    }

    private static readonly Dictionary<long, Span> _reuse = new();
    public static int StatChunkRebuilds, StatSpansReused, StatCellChanges, StatEdgeListsDropped, StatDynamicInvalidations;

    // ───────────────────────── 按段宽分组的机动统计 ─────────────────────────
    // 窄段（≤2 格，身体宽 1.8）助跑距离不足、落点容错也小，是落点失败的主要假设；
    // 分组只看宽度，不看边种类，launched 与三个结局各自计数（结局可能多于起跳，如中途 abort）。
    public const int WidthBucketCount = 5;

    public sealed class WidthCounters
    {
        public readonly int[] Launches = new int[WidthBucketCount];
        public readonly int[] Success = new int[WidthBucketCount];
        public readonly int[] WrongSpan = new int[WidthBucketCount];
        public readonly int[] Aborted = new int[WidthBucketCount];

        public void Clear()
        {
            System.Array.Clear(Launches, 0, Launches.Length);
            System.Array.Clear(Success, 0, Success.Length);
            System.Array.Clear(WrongSpan, 0, WrongSpan.Length);
            System.Array.Clear(Aborted, 0, Aborted.Length);
        }
    }

    public static readonly WidthCounters ByLaunchSpan = new WidthCounters();
    public static readonly WidthCounters ByLandSpan = new WidthCounters();

    /// <summary>段宽 → 分组：≤2 / 3-5 / 6-15 / &gt;15；段对象缺失记 4（未知）。</summary>
    public static int WidthBucket(Span? s)
        => s == null ? 4 : s.Width <= 2 ? 0 : s.Width <= 5 ? 1 : s.Width <= 15 ? 2 : 3;

    public static string WidthBucketName(int i)
    {
        switch (i)
        {
            case 0: return "≤2 格";
            case 1: return "3-5 格";
            case 2: return "6-15 格";
            case 3: return ">15 格";
            default: return "未知";
        }
    }

    private static void NoteWidth(Maneuver? m, int outcome)
    {
        if (m == null) return;
        int a = WidthBucket(m.From), b = WidthBucket(m.To);
        switch (outcome)
        {
            case 0: ByLaunchSpan.Launches[a]++; ByLandSpan.Launches[b]++; break;
            case 1: ByLaunchSpan.Success[a]++; ByLandSpan.Success[b]++; break;
            case 2: ByLaunchSpan.WrongSpan[a]++; ByLandSpan.WrongSpan[b]++; break;
            default: ByLaunchSpan.Aborted[a]++; ByLandSpan.Aborted[b]++; break;
        }
    }

    public static void NoteLaunch(Maneuver? m) => NoteWidth(m, 0);
    public static void NoteSuccess(Maneuver? m) => NoteWidth(m, 1);
    public static void NoteWrongSpan(Maneuver? m) => NoteWidth(m, 2);
    public static void NoteAborted(Maneuver? m) => NoteWidth(m, 3);

    /// <summary>动态障碍（建筑）布局改变：影响范围不可精确计算，3×3 区块的边全部重建。段对象由 GetChunk 按几何复用。</summary>
    private static void OnChunkInvalidated(int cx, int cy)
    {
        StatDynamicInvalidations++;
        ClearEdgesAround(cx, cy);
        if (_chunks.TryGetValue(Key(cx, cy), out var self)) self.Version = int.MinValue;
    }

    /// <summary>
    /// 单个方块变化（SetBlock）：只丢弃"轨迹包围盒覆盖到这个格"的出边列表。
    /// 旧版对每次方块变化都清空 3×3 区块全部边并作废整块的段——落地冲击/挖掘/地震时，
    /// 进行中的搜索节点成片失效，实测一局 4472 次重建、noPath 61/99。
    /// </summary>
    private static void OnCellChanged(int x, int y)
    {
        StatCellChanges++;
        var p = WorldGrid.CellToWorld(x, y);
        int cx = x >> WorldGrid.ChunkShift, cy = y >> WorldGrid.ChunkShift;
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
        {
            if (!_chunks.TryGetValue(Key(cx + dx, cy + dy), out var c)) continue;
            foreach (var s in c.All)
            {
                if (s.Edges.Count == 0) continue;
                _dropBuckets.Clear();
                foreach (var kv in s.Edges)
                    foreach (var m in kv.Value)
                        if (m.Touches(p)) { _dropBuckets.Add(kv.Key); break; }
                foreach (var b in _dropBuckets) { s.Edges.Remove(b); StatEdgeListsDropped++; }
            }
        }
    }

    private static readonly List<int> _dropBuckets = new();

    private static void ClearEdgesAround(int cx, int cy)
    {
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
            if (_chunks.TryGetValue(Key(cx + dx, cy + dy), out var c))
                foreach (var s in c.All) s.Edges.Clear();
    }

    // ───────────────────────── 地面段 ─────────────────────────

    private static ChunkSpans GetChunk(int cx, int cy)
    {
        var key = Key(cx, cy);
        if (!_chunks.TryGetValue(key, out var c))
        {
            c = new ChunkSpans();
            _chunks[key] = c;
        }
        int bx = cx << WorldGrid.ChunkShift, by = cy << WorldGrid.ChunkShift;
        WorldGrid.Get(bx, by); // 确保 WorldGrid 区块已构建（可能触发版本递增）
        int ver = WorldGrid.ChunkVersion(cx, cy);
        if (ver == c.Version) return c;

        // 几何不变的段沿用旧对象（保留出边缓存，进行中的搜索不会因此断链）；只有真正变化的段作废
        _reuse.Clear();
        foreach (var s in c.All) _reuse[s.XMin * 4096L + s.HeightAt(s.XMin)] = s;
        c.All.Clear();
        System.Array.Clear(c.Map, 0, c.Map.Length);

        for (int lx = 0; lx < CS; lx++)
        for (int ly = 0; ly < CS; ly++)
        {
            if (c.Map[lx * CS + ly] != 0) continue;
            int x = bx + lx, y = by + ly;
            var f = WorldGrid.Get(x, y);
            if ((f & WorldGrid.Cell.Standable) == 0) continue;

            // 向右延伸：同一列至多一个 ±1 邻格可站立（净空≥3 保证唯一），链是良定义的
            short id = (short)(c.All.Count + 1);
            _scratchH.Clear();
            bool toxic = false, crouch = false;
            int clx = lx, cy0 = y;
            while (true)
            {
                var cf = WorldGrid.Get(bx + clx, cy0);
                toxic |= (cf & WorldGrid.Cell.Toxic) != 0;
                crouch |= (cf & WorldGrid.Cell.CrouchOnly) != 0;
                _scratchH.Add((short)cy0);
                c.Map[clx * CS + (cy0 - by)] = id;
                if (clx + 1 >= CS) break;
                int next = int.MinValue;
                for (int k = 0; k < 3; k++)
                {
                    int y2 = cy0 + (k == 0 ? 0 : k == 1 ? 1 : -1);
                    if (y2 < by || y2 >= by + CS) continue;
                    if (c.Map[(clx + 1) * CS + (y2 - by)] != 0) continue;
                    if (!WorldGrid.IsStandable(bx + clx + 1, y2)) continue;
                    if (!StepPassable(bx + clx, cy0, y2)) continue;
                    next = y2;
                    break;
                }
                if (next == int.MinValue) break;
                clx++;
                cy0 = next;
            }
            long rk = x * 4096L + _scratchH[0];
            Span span;
            if (_reuse.TryGetValue(rk, out var old) && old.GeometryEquals(_scratchH))
            {
                span = old;
                _reuse.Remove(rk);
                span.Toxic = toxic;
                span.HasCrouch = crouch;
                StatSpansReused++;
            }
            else span = new Span(x, _scratchH.ToArray(), cx, cy) { Toxic = toxic, HasCrouch = crouch };
            c.All.Add(span);
        }
        foreach (var gone in _reuse.Values) gone.Stale = true; // 指向它们的边由 TryGetCachedEdges 按需丢弃
        _reuse.Clear();
        c.Version = WorldGrid.ChunkVersion(cx, cy);
        StatChunkRebuilds++;
        return c;
    }

    /// <summary>(x,y) → (x+1,y2) 能否靠原生 TryStepUp/自然下落连续走通（双向）。</summary>
    internal static bool StepPassable(int x, int y, int y2)
    {
        if (y2 == y) return true;
        // 上台阶需要抬升后的头顶净空（蹲姿高度即可，上半身被挡时原生会强制蹲下）
        if (y2 == y + 1) return !WorldGrid.IsSolid(x, y + WorldGrid.CrouchClearance);
        if (y2 == y - 1) return !WorldGrid.IsSolid(x + 1, y2 + WorldGrid.CrouchClearance);
        return false;
    }

    public static Span? SpanAt(int x, int y)
    {
        if (!WorldGrid.Ready || !WorldGrid.InBounds(x, y)) return null;
        var c = GetChunk(x >> WorldGrid.ChunkShift, y >> WorldGrid.ChunkShift);
        int v = c.Map[(x & (CS - 1)) * CS + (y & (CS - 1))];
        return v > 0 ? c.All[v - 1] : null;
    }

    /// <summary>收集与格矩形 [x0,x1]×[y0,y1]（站立格坐标）相交的地面段（会按需构建区块）。</summary>
    public static void CollectSpans(int x0, int x1, int y0, int y1, List<Span> result)
    {
        result.Clear();
        if (!WorldGrid.Ready) return;
        x0 = Mathf.Max(0, x0); y0 = Mathf.Max(0, y0);
        x1 = Mathf.Min(WorldGrid.Width - 1, x1); y1 = Mathf.Min(WorldGrid.Height - 1, y1);
        if (x0 > x1 || y0 > y1) return;
        for (int cx = x0 >> WorldGrid.ChunkShift; cx <= x1 >> WorldGrid.ChunkShift; cx++)
        for (int cy = y0 >> WorldGrid.ChunkShift; cy <= y1 >> WorldGrid.ChunkShift; cy++)
            foreach (var s in GetChunk(cx, cy).All)
                if (s.XMax >= x0 && s.XMin <= x1 && s.YMax >= y0 && s.YMin <= y1)
                    result.Add(s);
    }

    /// <summary>身体中心 → 所站地面段（碰撞盒宽 1.6，允许邻列与 ±1 台阶过渡）。</summary>
    public static Span? SpanUnderBody(Vector2 center)
    {
        if (!WorldGrid.Ready) return null;
        var cell = WorldGrid.BodyCenterToStandCell(center);
        var gx = WorldGrid.WorldToGridF(center).x;
        int side = gx - Mathf.Floor(gx) >= 0.5f ? 1 : -1;
        for (int k = 0; k < 3; k++)
        {
            int dy = k == 0 ? 0 : k == 1 ? 1 : -1;
            var s = SpanAt(cell.x, cell.y + dy) ?? SpanAt(cell.x + side, cell.y + dy) ?? SpanAt(cell.x - side, cell.y + dy);
            if (s != null) return s;
        }
        return null;
    }

    /// <summary>在 pos 附近（向下优先）找地面段。</summary>
    public static Span? FindSpanNear(Vector2 bodyCenter, int radiusX = 2, int down = 8, int up = 2)
    {
        if (!WorldGrid.Ready) return null;
        var cell = WorldGrid.BodyCenterToStandCell(bodyCenter);
        for (int dy = 0; dy <= down; dy++)
        for (int k = 0; k <= radiusX * 2; k++)
        {
            int dx = (k & 1) == 0 ? k / 2 : -(k + 1) / 2;
            var s = SpanAt(cell.x + dx, cell.y - dy);
            if (s != null) return s;
        }
        for (int dy = 1; dy <= up; dy++)
        for (int dx = -radiusX; dx <= radiusX; dx++)
        {
            var s = SpanAt(cell.x + dx, cell.y + dy);
            if (s != null) return s;
        }
        return null;
    }

    // ───────────────────────── 能力分档 ─────────────────────────

    // 对数网格量化：相邻档差 8%，伤情/负重/装备变化后自动落到对应档，同档 NPC 共享整套边缓存
    private const float BucketStep = 0.077f; // ln(1.08)

    private static int Q(float v) => Mathf.RoundToInt(Mathf.Log(Mathf.Max(v, 0.01f)) / BucketStep);
    private static float DQ(int q) => Mathf.Exp(q * BucketStep);

    public static int BucketOf(in NpcTraversalSim.Params p)
    {
        unchecked
        {
            int b = Q(p.MaxSpeed) & 0xFF;
            b = (b << 8) | (Q(p.JumpSpeed * p.JumpMult) & 0xFF);
            b = (b << 7) | (Q(p.MoveForce / p.Mass) & 0x7F);
            b = (b << 6) | (Q(p.LegSpeedMult * 4f) & 0x3F);
            b = b * 31 + Q(p.BaseJumpSpeed);
            return (b << 1) | (p.HasClimbingClaws ? 1 : 0);
        }
    }

    /// <summary>登记能力档，返回档号。档参数取量化中心值（仿真用档参数而不是个体参数）。</summary>
    public static int RegisterBucket(in NpcTraversalSim.Params p)
    {
        int b = BucketOf(in p);
        if (_bucketParams.ContainsKey(b)) return b;
        var q = p;
        q.MaxSpeed = DQ(Q(p.MaxSpeed));
        float jump = DQ(Q(p.JumpSpeed * p.JumpMult));
        q.JumpSpeed = jump;
        q.JumpMult = 1f;
        q.MoveForce = DQ(Q(p.MoveForce / p.Mass)) * p.Mass;
        q.LegSpeedMult = DQ(Q(p.LegSpeedMult * 4f)) / 4f;
        q.BaseJumpSpeed = DQ(Q(p.BaseJumpSpeed));
        _bucketParams[b] = q;
        return b;
    }

    public static bool TryGetBucketParams(int bucket, out NpcTraversalSim.Params p) => _bucketParams.TryGetValue(bucket, out p);
    public static int BucketCount => _bucketParams.Count;

    /// <summary>从静止加速到 |vx| 所需的跑道长度（世界单位）。</summary>
    public static float RunwayFor(int bucket, float vx)
    {
        vx = Mathf.Abs(vx);
        if (vx < 0.01f || !_bucketParams.TryGetValue(bucket, out var p)) return 0f;
        if (!_runwayCache.TryGetValue(bucket, out var table))
        {
            table = new float[11];
            float v = 0f, d = 0f, a = p.MoveForce / p.Mass * NpcTraversalSim.Dt;
            for (int i = 1; i <= 10; i++)
            {
                float target = p.MaxSpeed * i / 10f;
                int guard = 0;
                while (v < target - 1e-3f && guard++ < 2000)
                {
                    v = Mathf.Min(v + a, p.MaxSpeed);
                    d += v * NpcTraversalSim.Dt;
                }
                table[i] = d;
            }
            _runwayCache[bucket] = table;
        }
        int idx = Mathf.Clamp(Mathf.CeilToInt(vx / p.MaxSpeed * 10f), 0, 10);
        return table[idx];
    }

    // ───────────────────────── 临时封边（执行器判定几何不可行） ─────────────────────────

    // 失败惩罚只是代价乘数：段上没有替代出边时 A* 仍会选回同一条边，
    // 执行器每帧判失败 → 上层每帧重规划（实测层 6 / 层 10 各有一对空转 2400+ 次）。
    // 封边按 StatKey（起止段几何 + 类型 + 方向 + 变体 + 能力档）计时，过期自动恢复，不永久砍边。
    private static readonly Dictionary<long, float> _bans = new();
    private static readonly Dictionary<long, (int consec, float last)> _runupFails = new();
    public const float DefaultBanSeconds = 10f;
    /// <summary>同一条边连续多少次“助跑不可能”才封禁。单次失败往往只是当时速度不够，直接封会误伤之后能走通的同一条边。</summary>
    public const int RunupBanThreshold = 2;

    /// <summary>封禁一条边若干秒：规划器展开时跳过它。</summary>
    public static void BanEdge(Maneuver m, float seconds = DefaultBanSeconds)
    {
        if (m.Kind == ManeuverKind.Recover) return;
        _bans[m.StatKey] = Time.time + seconds;
    }

    /// <summary>记一次“助跑不可能”；连续达到 <see cref="RunupBanThreshold"/> 次才封边。返回这次是否已封禁。</summary>
    public static bool NoteRunupFail(Maneuver m, float seconds = DefaultBanSeconds)
    {
        if (m.Kind == ManeuverKind.Recover) return false;
        _runupFails.TryGetValue(m.StatKey, out var f);
        int c = f.consec + 1;
        _runupFails[m.StatKey] = (c, Time.time);
        if (c < RunupBanThreshold) return false;
        BanEdge(m, seconds);
        return true;
    }

    public static bool IsBanned(Maneuver m)
    {
        if (_bans.Count == 0) return false;
        if (!_bans.TryGetValue(m.StatKey, out float until)) return false;
        if (Time.time < until) return true;
        _bans.Remove(m.StatKey);
        return false;
    }

    // ───────────────────────── 成功率代价（不永久禁边） ─────────────────────────

    // 段对级连续失败：同一 From→To 有多条近似变体，只按单条边计会在变体间轮换、反复原地起跳
    private static readonly Dictionary<long, (int consec, float last)> _pairFails = new();
    private const float PairFailForget = 30f;

    private static long PairKey(Maneuver m) { unchecked { return m.From.GeoKey * 1000003L ^ m.To.GeoKey; } }

    public static float FailurePenalty(Maneuver m)
    {
        float mult = 1f;
        if (_outcomes.TryGetValue(m.StatKey, out var o) && o.fails > 0)
        {
            float rate = (o.fails + 0.5f) / (o.tries + 1f); // 拉普拉斯平滑
            mult = 1f + 6f * rate;
        }
        if (_pairFails.TryGetValue(PairKey(m), out var pf) && pf.consec > 0)
        {
            // 每过 PairFailForget 秒遗忘一次失败（不永久禁边）；连续 3 次 ≈ ×10
            int c = pf.consec - Mathf.FloorToInt((Time.time - pf.last) / PairFailForget);
            if (c > 0) mult *= 1f + c * c;
        }
        return mult;
    }

    public static void RecordOutcome(Maneuver m, bool success)
    {
        if (m.Kind == ManeuverKind.Recover) return;
        _outcomes.TryGetValue(m.StatKey, out var o);
        o.tries++;
        if (!success) o.fails++;
        // 衰减：成功逐步抵消旧失败，边不会被永久禁用
        if (success && o.fails > 0 && o.tries > 4) { o.fails--; o.tries--; }
        _outcomes[m.StatKey] = o;
        // 成功一次就清掉助跑失败计数与封禁：之前判“助跑不可能”多半只是当时站位/速度不对
        if (success) { _runupFails.Remove(m.StatKey); _bans.Remove(m.StatKey); }

        var pk = PairKey(m);
        if (success) _pairFails.Remove(pk);
        else
        {
            _pairFails.TryGetValue(pk, out var pf);
            _pairFails[pk] = (pf.consec + 1, Time.time);
        }
    }

    // ───────────────────────── 边 ─────────────────────────

    /// <summary>取段的出边（未缓存则同步仿真生成，调用方负责预算）。</summary>
    public static List<Maneuver> GetEdges(Span s, int bucket)
    {
        if (s.Stale) return new List<Maneuver>();
        if (s.Edges.TryGetValue(bucket, out var list))
        {
            // 目标段已作废（远距跨区块边）：丢弃整组，下次重建
            foreach (var m in list)
                if (m.To.Stale) { s.Edges.Remove(bucket); list = null; break; }
            if (list != null) return list;
        }
        list = ManeuverGen.Build(s, bucket); // 耗时由 BuildJob.Step 计入 StatEdgeBuildMs
        StatEdgeBuilds++;
        if (!s.Stale) s.Edges[bucket] = list;
        return list;
    }

    public static bool HasEdges(Span s, int bucket) => s.Edges.ContainsKey(bucket);

    /// <summary>只取缓存，不同步建边；缓存里有指向已作废段的边时整组丢弃并返回 false。</summary>
    public static bool TryGetCachedEdges(Span s, int bucket, out List<Maneuver> edges)
    {
        edges = null!;
        if (s.Stale || !s.Edges.TryGetValue(bucket, out var list)) return false;
        foreach (var m in list)
            if (m.To.Stale) { s.Edges.Remove(bucket); return false; }
        edges = list;
        return true;
    }

    /// <summary>安装分步建边任务的结果（段已作废或已被同步建好则丢弃）。</summary>
    public static bool InstallEdges(Span s, int bucket, List<Maneuver> edges)
    {
        if (s.Stale || s.Edges.ContainsKey(bucket)) return false;
        foreach (var m in edges) if (m.To.Stale) return false;
        s.Edges[bucket] = edges;
        StatEdgeBuilds++;
        return true;
    }
}
