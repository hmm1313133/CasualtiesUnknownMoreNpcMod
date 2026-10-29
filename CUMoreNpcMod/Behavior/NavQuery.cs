using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 寻路查询统一入口（P3）。所有非移动系统（生成落点、离屏传送、拥抱任务、游荡选点……）只走这里，
/// 不再直接调用 NpcPathfinder。底层数据全部来自 WorldGrid / SurfaceGraph / SurfacePlanner。
///
/// 坐标约定：Body 中心（transform.position）与"站立格"（脚所在的空气格，WorldGrid 口径）。
/// </summary>
internal static class NavQuery
{
    // ───────────────────────── 坐标 ─────────────────────────

    private static int _groundMask = -1;
    /// <summary>Ground 层（地形区块与建筑碰撞体）。</summary>
    public static int GroundMask => _groundMask != -1 ? _groundMask : (_groundMask = LayerMask.GetMask("Ground"));

    /// <summary>两点间无 Ground 层遮挡。</summary>
    public static bool HasLineOfSight(Vector2 from, Vector2 to) => !Physics2D.Linecast(from, to, GroundMask);

    public static Vector2Int StandCell(Vector2 bodyCenter) => WorldGrid.BodyCenterToStandCell(bodyCenter);
    public static Vector2 BodyCenter(Vector2Int standCell) => WorldGrid.StandCellToBodyCenter(standCell.x, standCell.y);

    // ───────────────────────── 站立点 ─────────────────────────

    /// <summary>
    /// 站立格是否能放下一个身体：脚下实心、站姿净空（allowCrouch 时蹲姿净空即可），
    /// 且左右至少一侧邻列同样净空（身体宽 1.8 需要 2 列）。语义与旧 IsStandableWideWorld 一致。
    /// </summary>
    public static bool IsStandable(Vector2Int c, bool allowCrouch = false)
    {
        if (!WorldGrid.Ready || !WorldGrid.InBounds(c.x, c.y)) return false;
        var f = WorldGrid.Get(c.x, c.y);
        if ((f & WorldGrid.Cell.Standable) == 0) return false;
        if (!allowCrouch && (f & WorldGrid.Cell.CrouchOnly) != 0) return false;
        int rows = allowCrouch ? WorldGrid.CrouchClearance : WorldGrid.StandClearance;
        bool left = true, right = true;
        for (int i = 0; i < rows && (left || right); i++)
        {
            if (WorldGrid.IsSolid(c.x - 1, c.y + i)) left = false;
            if (WorldGrid.IsSolid(c.x + 1, c.y + i)) right = false;
        }
        return left || right;
    }

    /// <summary>
    /// 离 bodyCenter 最近的可站立点（方形邻域，按欧氏距离取最近；返回 Body 中心，已平移到不与墙重叠）。
    /// </summary>
    public static bool TryFindStandableNear(Vector2 bodyCenter, int radius, out Vector2 result, bool allowCrouch = false)
    {
        result = default;
        if (!WorldGrid.Ready) return false;
        var c0 = StandCell(bodyCenter);
        for (int r = 0; r <= radius; r++)
        {
            Vector2Int best = default;
            float bestD = float.MaxValue;
            for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                if (Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy)) != r) continue; // 只看第 r 圈
                var c = new Vector2Int(c0.x + dx, c0.y + dy);
                if (!IsStandable(c, allowCrouch)) continue;
                float d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = c; }
            }
            if (bestD < float.MaxValue)
            {
                result = BodyCenter(best);
                var span = SurfaceGraph.SpanAt(best.x, best.y);
                if (span != null)
                {
                    float fx = ManeuverGen.FreeX(span, result.x);
                    if (!float.IsNaN(fx)) result.x = fx;
                }
                return true;
            }
        }
        return false;
    }

    // ───────────────────────── 地面与液体 ─────────────────────────

    /// <summary>站立格脚下地面危害：0 无 / 1 有毒 / 2 打滑（与旧 GetGroundHazard 同编码）。</summary>
    public static byte GroundHazard(Vector2Int standCell)
    {
        if (!WorldGrid.Ready) return 0;
        var f = WorldGrid.Get(standCell.x, standCell.y);
        if ((f & WorldGrid.Cell.Toxic) != 0) return 1;
        if ((f & WorldGrid.Cell.Slippery) != 0) return 2;
        return 0;
    }

    /// <summary>格内液体类型（0 无；实时读 FluidManager）。</summary>
    public static byte Liquid(Vector2Int cell) => WorldGrid.Ready ? WorldGrid.GetLiquid(cell.x, cell.y) : (byte)0;

    // ───────────────────────── 空气连通 ─────────────────────────

    /// <summary>
    /// 两格是否空气连通（不挖掘的物理连通，与能力无关）。替代旧 RegionGraph.IsReachable：
    /// 生成/传送用它排除封闭口袋；"NPC 能否走到"请用 <see cref="CanReach"/>。
    /// </summary>
    public static bool IsAirConnected(Vector2Int a, Vector2Int b) => AirConnectivity.Connected(a, b);

    // ───────────────────────── 能力可达 ─────────────────────────

    public enum Reach { Yes, No, Pending }

    private sealed class Slot
    {
        public readonly SurfacePlanner Planner = new();
        public long Key;
        public float LastUse;
    }

    private const int MaxSlots = 8;
    private const float ResultTtl = 3f;
    private static readonly List<Slot> _slots = new();
    private static readonly Dictionary<long, (Reach r, float t)> _results = new();

    public static int StatQueries, StatYes, StatNo, StatPending, StatCacheHits;

    public static void ClearAll()
    {
        foreach (var s in _slots) s.Planner.Cancel();
        _slots.Clear();
        _results.Clear();
        AirConnectivity.ClearAll();
    }

    /// <summary>
    /// body 以当前能力与伤情，能否从 from（Body 中心）走到 to 附近（tolerance 内）。
    /// 用与路径跟随相同的规划器与预算：本帧预算不够时返回 Pending（搜索状态保留，下次同参数调用继续）。
    /// 结果按（起点段, 目标段, 能力档）缓存 3 秒。
    /// </summary>
    public static Reach CanReach(Body body, Vector2 from, Vector2 to, float tolerance = 3f)
    {
        StatQueries++;
        if (!WorldGrid.Ready || body == null) return Count(Reach.No);
        var start = SurfaceGraph.SpanUnderBody(from) ?? SurfaceGraph.FindSpanNear(from, 2, 3, 1);
        var goal = SurfacePlanner.GoalSpanFor(to);
        if (start == null || goal == null) return Count(Reach.No);
        if (Vector2.Distance(goal.BodyCenterAt(goal.ClampWorldX(to.x)), to) > tolerance + 1f) return Count(Reach.No);

        int bucket = SurfacePlanner.BucketFor(body, out _);
        long key;
        unchecked { key = (start.GeoKey * 1000003L) ^ (goal.GeoKey * 7919L) ^ ((long)bucket << 20); }
        if (_results.TryGetValue(key, out var cached) && Time.time - cached.t < ResultTtl) { StatCacheHits++; return Count(cached.r); }

        var slot = GetSlot(key);
        var pr = slot.Planner.Plan(body, start.BodyCenterAt(start.ClampWorldX(from.x)), to, out var plan);
        Reach result;
        switch (pr)
        {
            case PlanResult.Budget:
                return Count(Reach.Pending);
            case PlanResult.Found:
            case PlanResult.Partial:
                var end = plan!.Goal.BodyCenterAt(plan.GoalX);
                result = Vector2.Distance(end, to) <= tolerance ? Reach.Yes : Reach.No;
                break;
            default:
                result = Reach.No;
                break;
        }
        _results[key] = (result, Time.time);
        slot.Key = 0;
        return Count(result);
    }

    private static Reach Count(Reach r)
    {
        if (r == Reach.Yes) StatYes++;
        else if (r == Reach.No) StatNo++;
        else StatPending++;
        return r;
    }

    /// <summary>每个（起点, 目标, 档）一个规划器槽：调用方轮流查询多个候选时，各自的增量搜索互不打断。</summary>
    private static Slot GetSlot(long key)
    {
        Slot? free = null, oldest = null;
        foreach (var s in _slots)
        {
            if (s.Key == key) { s.LastUse = Time.time; return s; }
            if (s.Key == 0 && free == null) free = s;
            if (oldest == null || s.LastUse < oldest.LastUse) oldest = s;
        }
        var slot = free ?? (_slots.Count < MaxSlots ? null : oldest);
        if (slot == null) { slot = new Slot(); _slots.Add(slot); }
        if (slot.Key != key) slot.Planner.Cancel();
        slot.Key = key;
        slot.LastUse = Time.time;
        return slot;
    }
}

/// <summary>
/// 空气连通分量：每个 64×64 区块内做 4 邻接洪水填充得到局部分量号，查询时在（区块, 分量）图上 BFS，
/// 跨区块边由边界格两侧都是空气决定。区块分量随 WorldGrid 区块版本失效重算。主线程。
/// </summary>
internal static class AirConnectivity
{
    private const int CS = WorldGrid.ChunkSize;
    private const float CacheTtl = 2f;
    private const int MaxNodes = 4096;

    private sealed class ChunkLabels
    {
        public int Version = int.MinValue;
        public readonly short[] Label = new short[CS * CS]; // 0 = 实心
        public int Count;
    }

    private static readonly Dictionary<long, ChunkLabels> _chunks = new();
    private static readonly Dictionary<long, (bool ok, float t)> _cache = new();
    private static readonly Queue<int> _q = new();

    public static void ClearAll()
    {
        _chunks.Clear();
        _cache.Clear();
    }

    private static long Key(int cx, int cy) => ((long)cx << 32) | (uint)cy;
    private static long NodeKey(int cx, int cy, int label) => ((long)(cx & 0xFFFF) << 40) | ((long)(cy & 0xFFFF) << 20) | (uint)label;

    private static ChunkLabels Get(int cx, int cy)
    {
        var key = Key(cx, cy);
        if (!_chunks.TryGetValue(key, out var c)) { c = new ChunkLabels(); _chunks[key] = c; }
        int bx = cx * CS, by = cy * CS;
        WorldGrid.Get(bx, by);
        int ver = WorldGrid.ChunkVersion(cx, cy);
        if (ver == c.Version) return c;

        System.Array.Clear(c.Label, 0, c.Label.Length);
        short next = 0;
        for (int i = 0; i < CS * CS; i++)
        {
            if (c.Label[i] != 0) continue;
            int lx = i / CS, ly = i % CS;
            if (WorldGrid.IsSolid(bx + lx, by + ly)) continue;
            next++;
            c.Label[i] = next;
            _q.Clear();
            _q.Enqueue(i);
            while (_q.Count > 0)
            {
                int j = _q.Dequeue();
                int jx = j / CS, jy = j % CS;
                for (int k = 0; k < 4; k++)
                {
                    int nx = jx + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = jy + (k == 2 ? 1 : k == 3 ? -1 : 0);
                    if (nx < 0 || ny < 0 || nx >= CS || ny >= CS) continue;
                    int n = nx * CS + ny;
                    if (c.Label[n] != 0 || WorldGrid.IsSolid(bx + nx, by + ny)) continue;
                    c.Label[n] = next;
                    _q.Enqueue(n);
                }
            }
        }
        c.Count = next;
        c.Version = WorldGrid.ChunkVersion(cx, cy);
        return c;
    }

    private static int LabelAt(int x, int y)
    {
        if (!WorldGrid.InBounds(x, y)) return 0;
        var c = Get(x >> WorldGrid.ChunkShift, y >> WorldGrid.ChunkShift);
        return c.Label[(x & (CS - 1)) * CS + (y & (CS - 1))];
    }

    public static bool Connected(Vector2Int a, Vector2Int b)
    {
        if (!WorldGrid.Ready) return false;
        int la = LabelAt(a.x, a.y), lb = LabelAt(b.x, b.y);
        if (la == 0 || lb == 0) return false;
        int acx = a.x >> WorldGrid.ChunkShift, acy = a.y >> WorldGrid.ChunkShift;
        int bcx = b.x >> WorldGrid.ChunkShift, bcy = b.y >> WorldGrid.ChunkShift;
        long ka = NodeKey(acx, acy, la), kb = NodeKey(bcx, bcy, lb);
        if (ka == kb) return true;
        long ck = ka < kb ? ka * 31 + kb : kb * 31 + ka;
        if (_cache.TryGetValue(ck, out var hit) && Time.time - hit.t < CacheTtl) return hit.ok;

        var visited = new HashSet<long> { ka };
        var open = new Queue<(int cx, int cy, int label)>();
        open.Enqueue((acx, acy, la));
        bool ok = false;
        while (open.Count > 0 && visited.Count < MaxNodes && !ok)
        {
            var (cx, cy, label) = open.Dequeue();
            var c = Get(cx, cy);
            int bx = cx * CS, by = cy * CS;
            // 四条边界：本侧格属于 label 且对侧格是空气 → 连到对侧区块的那个分量
            for (int side = 0; side < 4 && !ok; side++)
            {
                for (int t = 0; t < CS; t++)
                {
                    int lx = side == 0 ? CS - 1 : side == 1 ? 0 : t;
                    int ly = side == 2 ? CS - 1 : side == 3 ? 0 : t;
                    if (c.Label[lx * CS + ly] != label) continue;
                    int ox = bx + lx + (side == 0 ? 1 : side == 1 ? -1 : 0);
                    int oy = by + ly + (side == 2 ? 1 : side == 3 ? -1 : 0);
                    int ol = LabelAt(ox, oy);
                    if (ol == 0) continue;
                    int ocx = ox >> WorldGrid.ChunkShift, ocy = oy >> WorldGrid.ChunkShift;
                    long nk = NodeKey(ocx, ocy, ol);
                    if (!visited.Add(nk)) continue;
                    if (nk == kb) { ok = true; break; }
                    open.Enqueue((ocx, ocy, ol));
                }
            }
        }
        _cache[ck] = (ok, Time.time);
        return ok;
    }
}
