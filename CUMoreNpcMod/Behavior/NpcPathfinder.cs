using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Patches;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 路点图寻路引擎：物理感知导航图（Physics-Aware Navigation Graph）。
///
/// 性能优化：
/// 1. TerrainBitmap：一次扫描建bool[]，后续所有地形查询O(1)数组查找
/// 2. 自适应扫描半径：短距离寻路扫描区域缩小10倍+
/// 3. 空间网格建边：按x坐标分桶，O(n²)->O(n×k)
/// 4. 缓存LayerMask + 降低弧线采样(8点) + LRU路径缓存
/// 5. PathFollower物理节流：探路射线每3帧1次，墙壁检查缓存0.2s
/// </summary>
public static class NpcPathfinder
{
    // ─── 常量 ───
    // Fix 7.3: MaxJumpHeight静态常量已移除，跳跃窗口改由GetMaxJumpDy按vy²/2g动态计算
    private const int MaxFallDepth = 10;
    private const int MaxWallClimbHeight = 12;
    private const int MaxBounceHeight = 50;     // Fix 4.7: 弹射地形最大上升高度（y=65可达215格，实用上限50）
    private const int MaxSearchNodes = 800;
    private const int MaxScanRadius = 30;
    private const int MaxEdgeDistance = 8;      // 最大边水平距离（格）
    private const int MaxJumpArcSamples = 8;     // 跳跃弧线采样点数（24->8）
    private const float LandingMargin = 0.6f;

    // ─── 碰撞体高度常量（运行时日志确认：origColSize.y≈5.0, edgeRadius=0.1） ───
    // 站立碰撞体高度: 5.0 + 2*0.1 = 5.2 -> 需要5格空气
    // 蹲下碰撞体高度: 2.5 + 2*0.1 = 2.7 -> 需要3格空气
    private const int StandingClearance = 5;
    private const int CrouchClearance = 3;

    // ─── 缓存的LayerMask（消除string查找开销） ───
    private static int _groundMask = -1;
    public static int GroundMask => _groundMask != -1 ? _groundMask : (_groundMask = LayerMask.GetMask("Ground"));

    // ─── LRU路径缓存 ───
    private static readonly LinkedList<(int, int)> _lruOrder = new();
    private static readonly Dictionary<(int, int), LinkedListNode<(int, int)>> _lruNodes = new();
    // Fix 8.8: 缓存值携带实际起终点，哈希冲突时校验，防止串路径
    private static readonly Dictionary<(int, int), CachedPath> _pathCache = new();
    private const int MaxCacheEntries = 64;
    private const float DisabledEdgeTtl = 8f;
    private static readonly Dictionary<DisabledEdgeKey, float> _disabledEdges = new();

    private readonly struct DisabledEdgeKey
    {
        public readonly Vector2Int From;
        public readonly Vector2Int To;
        public readonly PathAction Action;
        public DisabledEdgeKey(Vector2Int from, Vector2Int to, PathAction action)
        { From = from; To = to; Action = action; }
    }

    private sealed class CachedPath
    {
        public readonly Vector2Int Start;
        public readonly Vector2Int Goal;
        public readonly List<PathStep> Path;
        public CachedPath(Vector2Int start, Vector2Int goal, List<PathStep> path)
        { Start = start; Goal = goal; Path = path; }
    }

    // ─── Fix 5.1: 32x32分块地形持久化缓存 ───
    // 持久化缓存地形数据，仅在方块变化时增量更新（通过SetBlock patch触发）。
    // 消除多NPC同时寻路时重复扫描同一区域的性能浪费。
    // 世界最大1024x1024 -> 32x32=1024个tile，每个~1KB(solid)，总计~1MB。
    // Fix 7.7: 液体不缓存（流体流动不走SetBlock），GetLiquid直查FluidManager。

    private static class TileCache
    {
        private const int TileSize = 32;
        private static readonly Dictionary<(int tx, int ty), TileData> _tiles = new();

        private sealed class TileData
        {
            public readonly bool[] Solid = new bool[TileSize * TileSize];
            // Fix 8.4: 方块危害标志 (0=无, 1=有毒如toxirock, 2=冰面如ice/thinice)
            public readonly byte[] Hazard = new byte[TileSize * TileSize];
            public bool Dirty = true;

            public void Scan(int tx, int ty)
            {
                var world = WorldGeneration.world;
                if (world == null) return;
                var baseX = tx * TileSize;
                var baseY = ty * TileSize;

                for (var x = 0; x < TileSize; x++)
                {
                    for (var y = 0; y < TileSize; y++)
                    {
                        var idx = x * TileSize + y;
                        // GetBlock内部clamp，越界返回边缘方块（与原TerrainBitmap行为一致）
                        var id = world.GetBlock(new Vector2Int(baseX + x, baseY + y));
                        Solid[idx] = id != 0;
                        Hazard[idx] = GetBlockHazardFlag(world, id);
                    }
                }
                Dirty = false;
            }
        }

        // Fix 8.4: BlockInfo按方块id缓存。world.GetBlockInfo每次new BlockInfo+Locale查找，
        // id仅1~35种方块，缓存后每种方块只查一次。id越界或default分支返回null。
        private static readonly BlockInfo?[] _blockInfoCache = new BlockInfo?[36];

        private static BlockInfo? GetBlockInfoCached(WorldGeneration world, ushort id)
        {
            if (id >= _blockInfoCache.Length) return null;
            return _blockInfoCache[id] ??= world.GetBlockInfo(id);
        }

        /// <summary>Fix 8.4: 方块危害标志 (0=无, 1=有毒toxicity>0, 2=冰面slippery)。</summary>
        private static byte GetBlockHazardFlag(WorldGeneration world, ushort id)
        {
            if (id == 0) return 0;
            var info = GetBlockInfoCached(world, id);
            if (info == null) return 0;
            if (info.toxicity > 0f) return 1;
            if (info.slippery) return 2;
            return 0;
        }

        /// <summary>O(1)查询方块是否实心。dirty时lazy重扫该tile。</summary>
        public static bool GetSolid(int wx, int wy)
        {
            var tx = wx >> 5;  // 算术右移=地板除法，正确处理负数
            var ty = wy >> 5;
            if (!_tiles.TryGetValue((tx, ty), out var tile))
            {
                tile = new TileData();
                _tiles[(tx, ty)] = tile;
            }
            if (tile.Dirty) tile.Scan(tx, ty);

            var lx = wx - (tx << 5);
            var ly = wy - (ty << 5);
            return tile.Solid[lx * TileSize + ly];
        }

        /// <summary>
        /// O(1)查询液体类型。
        /// Fix 7.7: 液体不缓存 - FluidManager在FixedUpdate中直接写fluid数组流动，不走SetBlock，
        /// 缓存会永久陈旧。FluidManager.GetLiquid本身就是O(1) clamp数组查找，直接实时查询。
        /// </summary>
        public static byte GetLiquid(int wx, int wy)
        {
            var fm = FluidManager.main;
            return fm != null ? fm.GetLiquid(wx, wy) : (byte)0;
        }

        /// <summary>Fix 8.4: O(1)查询方块危害标志 (0=无, 1=有毒, 2=冰面)。dirty时lazy重扫该tile。</summary>
        public static byte GetGroundHazard(int wx, int wy)
        {
            var tx = wx >> 5;
            var ty = wy >> 5;
            if (!_tiles.TryGetValue((tx, ty), out var tile))
            {
                tile = new TileData();
                _tiles[(tx, ty)] = tile;
            }
            if (tile.Dirty) tile.Scan(tx, ty);

            var lx = wx - (tx << 5);
            var ly = wy - (ty << 5);
            return tile.Hazard[lx * TileSize + ly];
        }

        /// <summary>标记方块所在tile为dirty并清除路径缓存。</summary>
        public static void Invalidate(int blockX, int blockY)
        {
            var tx = blockX >> 5;
            var ty = blockY >> 5;
            if (_tiles.TryGetValue((tx, ty), out var tile))
                tile.Dirty = true;
            // Fix 5.5: 地形变化时清除路径缓存，避免NPC按旧路径移动
            ClearCache();
        }

        /// <summary>场景卸载时清空所有缓存。</summary>
        public static void ClearAll()
        {
            _tiles.Clear();
        }
    }

    // ─── Fix 5.3: 16x16粗粒度导航网格 ───
    // 长距离寻路时先在粗网格上BFS规划全局路由，再分段局部A*细化。
    // 突破MaxScanRadius=30的距离限制，避免远距离追击退化为无绕障的MoveDirectly。

    /// <summary>
    /// v2架构: RegionGraph全局导航层（HPA*分层寻路的粗层，替换CoarseNavGrid）。
    /// CoarseNavGrid的病根：只检查cell内"存在"可站立点，不验证cell间真实连通性，
    /// 蜂窝世界中粗路径会穿过5-10格厚实心岩层给出不可达的中间目标。
    ///
    /// 本实现：32×32格region为单位，提取region间真实可通行开口（portal），
    /// region内部对空气格做flood fill分组（空气不连通=物理隔绝=必然不可达），
    /// portal仅在同组（真实互通）间连接。全局图=portal节点图，BFS判定连通/求途径点。
    ///
    /// 坐标约定：block &gt;&gt; 5 = region坐标（算术右移天然处理负坐标），block &amp; 31 = 本地坐标。
    /// </summary>
    private static class RegionGraph
    {
        private const int RSize = 32;
        private const int PortalMinVerticalRun = 3;   // 竖直边界开口最小净空（蹲行3格可过）
        private const int PortalMinHorizontalRun = 2; // 水平边界开口最小宽度（碰撞体1.8需2格）
        private const int MaxBfsIterations = 2000;
        private const float ReachCacheTtl = 2f;

        private sealed class RegionData
        {
            // -1=实心；-2=未访问空气；≥0=flood组号（同组空气连通）
            public readonly int[] CellGroup = new int[RSize * RSize];
            public readonly List<Vector2Int> Portals = new();  // portal中点（世界block坐标，位于本region内）
            public readonly List<int> PortalGroup = new();     // 与Portals一一对应的flood组号
        }

        private static readonly Dictionary<(int rx, int ry), RegionData> _regions = new();
        // 全局portal索引：世界block坐标 → 所属(region, flood组)。portal配对时查4邻格。
        private static readonly Dictionary<Vector2Int, (int rx, int ry, int group)> _portalIndex = new();
        private static readonly Dictionary<(int, int), (Vector2Int a, Vector2Int b, bool ok, float time)> _reachCache = new();

        // ─── region计算 ───

        private static RegionData GetOrCompute(int rx, int ry)
        {
            if (_regions.TryGetValue((rx, ry), out var data)) return data;
            data = Compute(rx, ry);
            _regions[(rx, ry)] = data;
            return data;
        }

        private static RegionData Compute(int rx, int ry)
        {
            var data = new RegionData();
            var baseX = rx * RSize;
            var baseY = ry * RSize;

            // 1. 实心/空气标记
            for (var ly = 0; ly < RSize; ly++)
            for (var lx = 0; lx < RSize; lx++)
                data.CellGroup[ly * RSize + lx] = TileCache.GetSolid(baseX + lx, baseY + ly) ? -1 : -2;

            // 2. flood fill分组（4邻域空气连通）
            var group = 0;
            var queue = new Queue<int>();
            for (var i = 0; i < data.CellGroup.Length; i++)
            {
                if (data.CellGroup[i] != -2) continue;
                data.CellGroup[i] = group;
                queue.Enqueue(i);
                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    var cx = cur % RSize;
                    var cy = cur / RSize;
                    // 4邻域
                    if (cx > 0 && data.CellGroup[cur - 1] == -2) { data.CellGroup[cur - 1] = group; queue.Enqueue(cur - 1); }
                    if (cx < RSize - 1 && data.CellGroup[cur + 1] == -2) { data.CellGroup[cur + 1] = group; queue.Enqueue(cur + 1); }
                    if (cy > 0 && data.CellGroup[cur - RSize] == -2) { data.CellGroup[cur - RSize] = group; queue.Enqueue(cur - RSize); }
                    if (cy < RSize - 1 && data.CellGroup[cur + RSize] == -2) { data.CellGroup[cur + RSize] = group; queue.Enqueue(cur + RSize); }
                }
                group++;
            }

            // 3. portal提取（4条边界；对侧空气直查TileCache，不依赖邻region是否已计算）
            // 右边界(本region lx=31列 与 baseX+32列)、左边界(lx=0列 与 baseX-1列)：竖直连续空气段≥3
            ExtractVerticalPortals(data, ry, baseX + RSize - 1, baseX + RSize);
            ExtractVerticalPortals(data, ry, baseX, baseX - 1);
            // 上边界(ly=31行 与 baseY+32行)、下边界(ly=0行 与 baseY-1行)：水平连续空气段≥2
            ExtractHorizontalPortals(data, rx, baseY + RSize - 1, baseY + RSize);
            ExtractHorizontalPortals(data, rx, baseY, baseY - 1);

            // 4. 注册全局portal索引
            foreach (var p in data.Portals)
                _portalIndex[p] = (rx, ry, data.CellGroup[(p.y - baseY) * RSize + (p.x - baseX)]);

            return data;
        }

        /// <summary>竖直边界portal提取：扫描(colA, colB)两列均空气的连续段，段高≥PortalMinVerticalRun。</summary>
        private static void ExtractVerticalPortals(RegionData data, int ry, int colA, int colB)
        {
            var baseY = ry * RSize;
            var runStart = -1;
            for (var y = 0; y <= RSize; y++)
            {
                var open = y < RSize
                    && !TileCache.GetSolid(colA, baseY + y)
                    && !TileCache.GetSolid(colB, baseY + y);
                if (open)
                {
                    if (runStart < 0) runStart = y;
                }
                else
                {
                    if (runStart >= 0 && y - runStart >= PortalMinVerticalRun)
                        AddPortal(data, colA, baseY + (runStart + y - 1) / 2);
                    runStart = -1;
                }
            }
        }

        /// <summary>水平边界portal提取：扫描(rowA, rowB)两行均空气的连续段，段宽≥PortalMinHorizontalRun。</summary>
        private static void ExtractHorizontalPortals(RegionData data, int rx, int rowA, int rowB)
        {
            var baseX = rx * RSize;
            var runStart = -1;
            for (var x = 0; x <= RSize; x++)
            {
                var open = x < RSize
                    && !TileCache.GetSolid(baseX + x, rowA)
                    && !TileCache.GetSolid(baseX + x, rowB);
                if (open)
                {
                    if (runStart < 0) runStart = x;
                }
                else
                {
                    if (runStart >= 0 && x - runStart >= PortalMinHorizontalRun)
                        AddPortal(data, baseX + (runStart + x - 1) / 2, rowA);
                    runStart = -1;
                }
            }
        }

        private static void AddPortal(RegionData data, int wx, int wy)
        {
            var pos = new Vector2Int(wx, wy);
            if (data.Portals.Contains(pos)) return;
            data.Portals.Add(pos);
            data.PortalGroup.Add(0); // 占位，组号在注册索引时直接从CellGroup取
        }

        // ─── 连通性查询 ───

        /// <summary>查询世界block格所属region的flood组号（-1=实心/越界）。</summary>
        private static int GetGroup(Vector2Int pos)
        {
            var rx = pos.x >> 5;
            var ry = pos.y >> 5;
            var data = GetOrCompute(rx, ry);
            return data.CellGroup[(pos.y & (RSize - 1)) * RSize + (pos.x & (RSize - 1))];
        }

        /// <summary>
        /// 全局连通性判定：两block格在物理上是否空气连通（不挖掘可达的必要条件）。
        /// 空气不连通=物理隔绝 → 必然不可达（蜂窝世界孤立洞穴口袋被正确识别）。
        /// 结果缓存2s（region首次计算后BFS开销小）。
        /// </summary>
        public static bool IsReachable(Vector2Int a, Vector2Int b)
        {
            var key = (HashPos(a), HashPos(b));
            if (_reachCache.TryGetValue(key, out var cached) && cached.a == a && cached.b == b
                && Time.time - cached.time < ReachCacheTtl)
                return cached.ok;

            var ok = ComputeReachable(a, b);
            _reachCache[key] = (a, b, ok, Time.time);
            return ok;
        }

        private static bool ComputeReachable(Vector2Int a, Vector2Int b)
        {
            var ga = GetGroup(a);
            var gb = GetGroup(b);
            if (ga < 0 || gb < 0) return false;

            var ra = (a.x >> 5, a.y >> 5);
            var rb = (b.x >> 5, b.y >> 5);
            if (ra == rb) return ga == gb;

            // BFS over (region, group)：经portal跨region扩展
            var visited = new HashSet<(int rx, int ry, int group)> { (ra.Item1, ra.Item2, ga) };
            var queue = new Queue<(int rx, int ry, int group)>();
            queue.Enqueue((ra.Item1, ra.Item2, ga));

            var iter = 0;
            while (queue.Count > 0 && iter++ < MaxBfsIterations)
            {
                var cur = queue.Dequeue();
                if (cur.rx == rb.Item1 && cur.ry == rb.Item2 && cur.group == gb) return true;

                var data = GetOrCompute(cur.rx, cur.ry);
                for (var i = 0; i < data.Portals.Count; i++)
                {
                    var pg = data.CellGroup[(data.Portals[i].y & (RSize - 1)) * RSize + (data.Portals[i].x & (RSize - 1))];
                    if (pg != cur.group) continue;

                    // portal的4邻格若是其他region的portal → 扩展到对侧组
                    var p = data.Portals[i];
                    TryExpand(p + new Vector2Int(1, 0), cur.rx, cur.ry);
                    TryExpand(p + new Vector2Int(-1, 0), cur.rx, cur.ry);
                    TryExpand(p + new Vector2Int(0, 1), cur.rx, cur.ry);
                    TryExpand(p + new Vector2Int(0, -1), cur.rx, cur.ry);
                }
            }
            return false;

            void TryExpand(Vector2Int neighborPos, int curRx, int curRy)
            {
                var neighborRx = neighborPos.x >> 5;
                var neighborRy = neighborPos.y >> 5;
                if (neighborRx == curRx && neighborRy == curRy) return;
                GetOrCompute(neighborRx, neighborRy);
                if (!_portalIndex.TryGetValue(neighborPos, out var np)) return;
                var next = (np.rx, np.ry, np.group);
                if (visited.Add(next)) queue.Enqueue(next);
            }
        }

        /// <summary>
        /// 求从a到b的区域途径点列表（途经portal中点序列 + 终点b），供L1分段寻路。
        /// 不可达返回null。列表首元素为a所在的可达起点格（便于统一处理）。
        /// </summary>
        public static List<Vector2Int>? FindRegionPath(Vector2Int a, Vector2Int b)
        {
            var ga = GetGroup(a);
            var gb = GetGroup(b);
            if (ga < 0 || gb < 0) return null;

            var ra = (a.x >> 5, a.y >> 5);
            var rb = (b.x >> 5, b.y >> 5);
            if (ra == rb) return ga == gb ? new List<Vector2Int> { a, b } : null;

            // BFS记录路径：state → (prevState, viaPortal)
            var visited = new HashSet<(int rx, int ry, int group)> { (ra.Item1, ra.Item2, ga) };
            var cameFrom = new Dictionary<(int rx, int ry, int group), ((int, int, int) prev, Vector2Int via)>();
            var queue = QueuePool<(int rx, int ry, int group)>.Get();
            queue.Enqueue((ra.Item1, ra.Item2, ga));

            (int rx, int ry, int group) goalState = default;
            var found = false;
            var iter = 0;
            while (queue.Count > 0 && iter++ < MaxBfsIterations && !found)
            {
                var cur = queue.Dequeue();
                var data = GetOrCompute(cur.rx, cur.ry);
                for (var i = 0; i < data.Portals.Count && !found; i++)
                {
                    var p = data.Portals[i];
                    var pg = data.CellGroup[(p.y & (RSize - 1)) * RSize + (p.x & (RSize - 1))];
                    if (pg != cur.group) continue;

                    for (var d = 0; d < 4 && !found; d++)
                    {
                        var np = p + (d == 0 ? new Vector2Int(1, 0) : d == 1 ? new Vector2Int(-1, 0) : d == 2 ? new Vector2Int(0, 1) : new Vector2Int(0, -1));
                        var neighborRx = np.x >> 5;
                        var neighborRy = np.y >> 5;
                        if (neighborRx == cur.rx && neighborRy == cur.ry) continue;
                        GetOrCompute(neighborRx, neighborRy);
                        if (!_portalIndex.TryGetValue(np, out var dst)) continue;
                        var next = (dst.rx, dst.ry, dst.group);
                        if (!visited.Add(next)) continue;
                        cameFrom[next] = ((cur.rx, cur.ry, cur.group), p);
                        if (next.rx == rb.Item1 && next.ry == rb.Item2 && next.group == gb)
                        {
                            goalState = next;
                            found = true;
                        }
                        else queue.Enqueue(next);
                    }
                }
            }

            if (!found) return null;

            // 重建portal途径点序列
            var path = new List<Vector2Int> { b };
            var state = goalState;
            while (cameFrom.TryGetValue(state, out var entry))
            {
                path.Add(entry.via);
                state = entry.prev;
            }
            path.Reverse();
            return path;
        }

        /// <summary>地形变化时失效所在region及4邻居（portal跨边界，两侧都需重算）。</summary>
        public static void Invalidate(int blockX, int blockY)
        {
            var rx = blockX >> 5;
            var ry = blockY >> 5;
            for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
            {
                if (dx != 0 && dy != 0) continue; // 仅4邻居
                var key = (rx + dx, ry + dy);
                if (_regions.TryGetValue(key, out var data))
                {
                    _regions.Remove(key);
                    foreach (var p in data.Portals)
                        _portalIndex.Remove(p);
                }
            }
            _reachCache.Clear();
        }

        public static void ClearAll()
        {
            _regions.Clear();
            _portalIndex.Clear();
            _reachCache.Clear();
        }
    }

    /// <summary>简单队列池（避免FindRegionPath频繁分配）。</summary>
    private static class QueuePool<T>
    {
        private static readonly Queue<T> _instance = new();
        public static Queue<T> Get() { _instance.Clear(); return _instance; }
    }

    // ─── 公共接口 ───

    public static List<PathStep> FindPath(Vector2 from, Vector2 to, Body? body = null)
    {
        LastFindPathBudgetLimited = false;
        LastFindPathCachedFailure = false;
        var world = WorldGeneration.world;
        if (world == null) return new List<PathStep>();

        // from/to 是 Body.transform.position（碰撞体中心）；路点图节点是脚下第一格空气。
        // 站立时身体底面在中心-2.5，脚下空气格中心在地表+0.5，因此固定相差2格。
        var rawStart = BodyCenterToStandableBlock(from);
        var rawGoal = BodyCenterToStandableBlock(to);
        var negKey = (HashPos(rawStart), HashPos(rawGoal));
        if (_negCache.TryGetValue(negKey, out var neg) && neg.From == rawStart && neg.To == rawGoal
            && Time.time - neg.Time < NegativeCacheTtl)
        {
            LastFindPathCachedFailure = true;
            DebugTools.NpcDbg.LogThrottled("fp_neg", 2f, $"[FindPath] negcache hit {from}->{to}");
            return new List<PathStep>();
        }

        // 所有失败出口统一写负缓存（预算不足除外——那是"没执行"而非"无解"）
        List<PathStep> Fail(string reason)
        {
            _negCache[negKey] = new NegativeEntry(rawStart, rawGoal, Time.time);
            DebugTools.NpcDbg.LogThrottled($"fp_{reason}", 1f, $"[FindPath] FAIL({reason}) {from}->{to} startBlk={rawStart} goalBlk={rawGoal}");
            return new List<PathStep>();
        }

        var startBlock = FindNearestNavigable(rawStart, 5, allowCrouch: true);
        if (startBlock == InvalidPos) return Fail("start-not-navigable");
        var goalBlock = FindNearestNavigable(rawGoal, 5, allowCrouch: true);
        if (goalBlock == InvalidPos) return Fail("goal-not-navigable");

        var dist = Vector2Int.Distance(startBlock, goalBlock);

        // v2架构: 长距离寻路走RegionGraph（portal+floodfill真实连通性，替换假连通的CoarseNavGrid）
        var actualGoalBlock = goalBlock;
        var actualGoalWorld = to;
        var isPartialPath = false;

        if (dist > MaxScanRadius)
        {
            // 预算覆盖首次 RegionGraph 分块初始化，避免多个 NPC 在门控前同时产生尖峰。
            if (!TryAcquireBudget())
            {
                LastFindPathBudgetLimited = true;
                return new List<PathStep>();
            }

            // 全局不可达即时判定：空气都不连通=物理隔绝，无需浪费局部建图
            if (!RegionGraph.IsReachable(startBlock, goalBlock))
                return Fail("region-unreachable");

            var regionPath = RegionGraph.FindRegionPath(startBlock, goalBlock);
            if (regionPath != null && regionPath.Count > 1)
            {
                // 取区域路径上距起点MaxScanRadius范围内的最远途径点作为本次局部寻路目标
                var bestIdx = -1;
                for (var i = 1; i < regionPath.Count; i++)
                {
                    if (Vector2Int.Distance(startBlock, regionPath[i]) <= MaxScanRadius - 5)
                        bestIdx = i;
                    else
                        break;
                }
                if (bestIdx > 0)
                {
                    var intermediateBlock = FindPortalApproachAnchor(startBlock, regionPath[bestIdx], 8);
                    if (intermediateBlock != InvalidPos)
                    {
                        actualGoalBlock = intermediateBlock;
                        actualGoalWorld = StandableBlockToBodyCenter(intermediateBlock);
                        isPartialPath = true;
                    }
                }
            }
        }

        // 缓存检查（仅对完整路径）
        var cacheKey = (HashPos(startBlock), HashPos(actualGoalBlock));
        if (!isPartialPath && TryGetCached(cacheKey, startBlock, actualGoalBlock, out var cached))
            return new List<PathStep>(cached);

        // 长距离搜索已经申请预算；短距离仅在确认未命中缓存后申请。
        if (dist <= MaxScanRadius && !TryAcquireBudget())
        {
            LastFindPathBudgetLimited = true;
            return new List<PathStep>();
        }

        // 构建局部路点图
        var graph = BuildLocalGraph(startBlock, actualGoalBlock, body);

        // A*搜索
        var nodePath = AStarSearch(graph, graph.StartIdx, graph.GoalIdx);
        if (nodePath == null)
        {
            // 边诊断：总边数 / 起点出度 / 终点入度——定位"图建出来了但不连通"的原因
            var totalEdges = 0;
            foreach (var kv in graph.Edges) totalEdges += kv.Value.Count;
            var startOut = graph.Edges.TryGetValue(graph.StartIdx, out var so) ? so.Count : 0;
            var goalIn = 0;
            foreach (var kv in graph.Edges)
                foreach (var e in kv.Value)
                    if (e.Target == graph.GoalIdx) goalIn++;
            DebugTools.NpcDbg.LogThrottled("fp_astar", 1f,
                $"[FindPath] astar-null: nodes={graph.Nodes.Count} edges={totalEdges} startOut={startOut} goalIn={goalIn} {startBlock}->{actualGoalBlock}");
            return Fail("astar-null");
        }

        // 转换为PathStep
        var result = new List<PathStep>(nodePath.Count);
        for (var i = 0; i < nodePath.Count; i++)
        {
            var node = graph.Nodes[nodePath[i]];
            var action = i == 0 ? PathAction.Walk : graph.GetEdgeAction(nodePath[i - 1], nodePath[i]);
            var worldPos = StandableBlockToBodyCenter(node.BlockPos);
            result.Add(new PathStep(worldPos, action));
        }

        if (result.Count > 0)
            result[result.Count - 1] = new PathStep(actualGoalWorld, result[result.Count - 1].Action);

        if (!isPartialPath)
            AddToCache(cacheKey, startBlock, actualGoalBlock, result);
        return result;
    }

    /// <summary>
    /// 区域连通校验公开包装（RegionGraph 是 private 嵌套类）。
    /// 空气不连通 = 物理隔绝 = 必然不可达；用于离屏传送落点校验（NPC_REDESIGN §5.6）。
    /// </summary>
    public static bool IsRegionReachable(Vector2Int blockA, Vector2Int blockB)
        => RegionGraph.IsReachable(blockA, blockB);

    /// <summary>
    /// 传送等强可达性场景使用：路径必须实际搜索成功且末端到达请求目标，局部分段路径不算完成。
    /// BudgetLimited 为 true 时表示本帧没有执行搜索，调用方应延后重试。
    /// </summary>
    public static bool HasCompletePath(Vector2 from, Vector2 to, Body body, out List<PathStep> path)
    {
        path = FindPath(from, to, body);
        if (LastFindPathBudgetLimited || path.Count == 0) return false;
        return Vector2.Distance(path[path.Count - 1].Position, to) <= 3f;
    }

    /// <summary>路径动作执行失败时临时禁用该有向边，并清除可能包含它的路径缓存。</summary>
    public static void DisableEdgeTemporarily(Vector2 from, Vector2 to, PathAction action)
    {
        var key = new DisabledEdgeKey(BodyCenterToStandableBlock(from), BodyCenterToStandableBlock(to), action);
        _disabledEdges[key] = Time.time + DisabledEdgeTtl;
        ClearPathCacheOnly();
        DebugTools.NpcDbg.Log($"[Path] edge disabled {action} {key.From}->{key.To} ttl={DisabledEdgeTtl:F0}s");
    }

    /// <summary>世界坐标 → 方块坐标（WorldGeneration.world 转发，1:1 整数转换）。</summary>
    public static Vector2Int WorldToBlockPos(Vector2 worldPos)
        => WorldGeneration.world.WorldToBlockPos(worldPos);

    /// <summary>方块危害标志公开包装（TileCache 是 private 嵌套类）：0=无, 1=有毒, 2=冰面。</summary>
    public static byte GetGroundHazard(int blockX, int blockY)
        => TileCache.GetGroundHazard(blockX, blockY);

    /// <summary>方块液体类型公开包装（TileCache 是 private 嵌套类）：0=无液体。</summary>
    public static byte GetLiquid(int blockX, int blockY)
        => TileCache.GetLiquid(blockX, blockY);

    /// <summary>视线检查：两点间无Ground层遮挡。</summary>
    public static bool HasLineOfSight(Vector2 from, Vector2 to)
    {
        var hit = Physics2D.Linecast(from, to, GroundMask);
        return !hit;
    }

    /// <summary>
    /// 判断NPC能否直接冲向目标（LOS无遮挡 + 同平台或跳跃可达）。
    /// </summary>
    public static bool CanReachDirectly(Vector2 from, Vector2 to, Body? body)
    {
        if (!HasLineOfSight(from, to)) return false;
        if (body != null && !NpcTrapAwareness.SegmentIsSafe(from, to)) return false;

        var dy = to.y - from.y;
        var dx = Mathf.Abs(to.x - from.x);

        // Fix 6.1: 长距离同高度直扑需检查地面连续性，防止冲入深坑
        if (Mathf.Abs(dy) < 1.5f && dx < 25f)
        {
            if (dx > 5f && !HasGroundContinuity(from, to)) return false;
            return true;
        }

        if (dy > 0.5f && dy < GetMaxJumpDy(body) + 0.5f && dx < 12f)
        {
            var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);
            return PredictJumpTrajectory(from, to, jumpSpeed, maxSpeed);
        }

        // Fix 7.4: 下落直扑需落点校验（可站立+柱线无遮挡+无液体），杜绝跳坑自杀
        if (dy < -0.5f && dy > -MaxFallDepth && dx < 15f)
            return CanFallLandSafely(from, to);

        return false;
    }

    /// <summary>
    /// Fix 7.4: 直扑下落落点校验。
    /// 落点双列可站立 + 下落柱线双列无遮挡 + 落点无液体（type 6=水/岩浆无法区分，保守拒绝一切液体）。
    /// 仍受CanReachDirectly 0.3s节流，新增约数十次O(1)查询可接受。
    /// </summary>
    private static bool CanFallLandSafely(Vector2 from, Vector2 to)
    {
        var world = WorldGeneration.world;
        if (world == null) return false;
        var fromBlock = world.WorldToBlockPos(from);
        var toBlock = world.WorldToBlockPos(to);

        // 落点双列可站立
        if (!IsStandableWideWorld(toBlock)) return false;

        // 落点无液体（FluidManager.GetLiquid本身O(1)数组查找）
        var fm = FluidManager.main;
        if (fm != null && fm.GetLiquid(toBlock.x, toBlock.y) != 0) return false;

        // 下落柱线：起终点间插值，每格检查本列+下落方向邻列空气（盒体宽1.8）
        var dropDist = fromBlock.y - toBlock.y;
        if (dropDist <= 0) return false;
        var stepX = toBlock.x > fromBlock.x ? 1 : (toBlock.x < fromBlock.x ? -1 : 0);
        for (var i = 1; i <= dropDist; i++)
        {
            var t = (float)i / dropDist;
            var checkX = Mathf.RoundToInt(Mathf.Lerp(fromBlock.x, toBlock.x, t));
            var checkY = fromBlock.y - i;
            if (!IsAir(new Vector2Int(checkX, checkY))) return false;
            if (!IsAir(new Vector2Int(checkX, checkY + 1))) return false;
            if (stepX != 0)
            {
                if (!IsAir(new Vector2Int(checkX + stepX, checkY))) return false;
                if (!IsAir(new Vector2Int(checkX + stepX, checkY + 1))) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Fix 6.1: 检查两同高度点之间的地面连续性，防止直扑时冲入深坑。
    /// 沿x轴每2格采样，检查NPC脚下±1格是否有实心地面。
    /// 使用GetBlock（O(1)数组查找），CanReachDirectly已有0.3s节流。
    /// </summary>
    private static bool HasGroundContinuity(Vector2 from, Vector2 to)
    {
        var world = WorldGeneration.world;
        if (world == null) return true; // 无世界数据时保守返回true
        var fromBlock = world.WorldToBlockPos(from);
        var toBlock = world.WorldToBlockPos(to);
        var step = toBlock.x > fromBlock.x ? 1 : (toBlock.x < fromBlock.x ? -1 : 0);
        if (step == 0) return true;

        // NPC中心约在地面上方2.5格（碰撞体半高），地面层在脚下3格
        var groundY = fromBlock.y - 3;

        for (var x = fromBlock.x; x != toBlock.x; x += step)
        {
            if (Mathf.Abs(x - fromBlock.x) % 2 != 0) continue; // 每2格采样一次
            // Fix 7.1: 双列可站立检查（±1格容差适应微小高差），1格宽缝隙/坑洞判不可直扑
            var ok = IsStandableWideWorld(new Vector2Int(x, groundY + 1)) ||
                     IsStandableWideWorld(new Vector2Int(x, groundY + 2)) ||
                     IsStandableWideWorld(new Vector2Int(x, groundY));
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// 跳跃轨迹预测：多弧线采样验证。
    /// 尝试3种弧线（full/mid/half），任一无碰撞通过即返回true。
    /// </summary>
    public static bool PredictJumpTrajectory(Vector2 from, Vector2 to, float jumpSpeed, float maxSpeed)
    {
        var g = GetGravity();  // Fix 7.3: 统一重力来源
        var dx = to.x - from.x;
        var dy = to.y - from.y;
        var dirX = Mathf.Sign(dx);
        if (dirX == 0f) dirX = 1f;

        var vy = Mathf.Abs(jumpSpeed);
        var vx = dirX * Mathf.Abs(maxSpeed);

        var jumpMultipliers = new[] { 1.0f, 0.75f, 0.5f };

        foreach (var mult in jumpMultipliers)
        {
            var vyTry = vy * mult;
            var tx = Mathf.Abs(dx / vx);
            var yAtTx = from.y + vyTry * tx + 0.5f * g * tx * tx;

            if (yAtTx < to.y - 0.5f) continue;

            if (SampleTrajectoryClear(from, vx, vyTry, g, tx))
                return true;
        }

        return false;
    }

    // ─── 地形位图（核心优化：一次扫描，O(1)查询） ───

    /// <summary>
    /// 地形位图：一次遍历扫描区域内所有方块，后续查询全部O(1)数组查找。
    /// 消除了graph building阶段所有world.GetBlock和Physics2D.OverlapPoint重复调用。
    /// </summary>
    private readonly struct TerrainBitmap
    {
        private readonly bool[] _solid;
        private readonly byte[] _liquid;  // Fix 4.5: 液体类型 (0=无, 1=地下水, 2=发光藻, 3=油, 4=树液, 5=脏水, 6=水/岩浆)
        private readonly byte[] _groundHazard;  // Fix 8.4: 方块危害标志 (0=无, 1=有毒, 2=冰面)
        private readonly bool[] _entityHazard;  // Fix 8.4: 实体危害（尖刺/地雷/捕兽夹/铁丝网/枪雷）
        private readonly int _width;
        private readonly int _height;
        private readonly int _minX;
        private readonly int _minY;

        public TerrainBitmap(int minX, int minY, int maxX, int maxY)
        {
            _minX = minX;
            _minY = minY;
            _width = maxX - minX + 1;
            _height = maxY - minY + 1;
            var cellCount = _width * _height;
            _solid = new bool[cellCount];
            _liquid = new byte[cellCount];
            _groundHazard = new byte[cellCount];
            _entityHazard = new bool[cellCount];

            var world = WorldGeneration.world;
            if (world == null) return;

            // Fix 5.1: 从TileCache获取地形数据（持久化缓存，dirty时lazy重扫）
            for (var x = 0; x < _width; x++)
            {
                for (var y = 0; y < _height; y++)
                {
                    _solid[x * _height + y] = TileCache.GetSolid(minX + x, minY + y);
                    _liquid[x * _height + y] = TileCache.GetLiquid(minX + x, minY + y);
                    _groundHazard[x * _height + y] = TileCache.GetGroundHazard(minX + x, minY + y);
                }
            }

            // 一次无 mask 扫描同时处理动态障碍和实体危害，避免每次建图做两次大范围 Physics 查询。
            var center = world.BlockToWorldPos(new Vector2Int((minX + maxX) / 2, (minY + maxY) / 2));
            var size = new Vector2(_width, _height);
            var colliders = Physics2D.OverlapBoxAll(center, size, 0f);
            var scannedTraps = new HashSet<int>();
            foreach (var col in colliders)
            {
                if (col == null) continue;
                var isBuilding = ((1 << col.gameObject.layer) & GroundMask) != 0 &&
                                 col.TryGetComponent<BuildingEntity>(out _);
                var isHazard = NpcTrapAwareness.TryIdentify(col, out var trap);
                if (isHazard && !scannedTraps.Add(trap.Source.GetInstanceID())) isHazard = false;
                if (!isBuilding && !isHazard) continue;

                var b = col.bounds;
                if (isHazard)
                {
                    var extent = new Vector2(trap.Radius, trap.Radius);
                    b.SetMinMax(trap.Position - extent, trap.Position + extent);
                }
                var bMin = world.WorldToBlockPos(b.min);
                var bMax = world.WorldToBlockPos(b.max);

                for (var bx = bMin.x; bx <= bMax.x; bx++)
                {
                    for (var by = bMin.y; by <= bMax.y; by++)
                    {
                        var lx = bx - _minX;
                        var ly = by - _minY;
                        if (lx < 0 || lx >= _width || ly < 0 || ly >= _height) continue;
                        var index = lx * _height + ly;
                        if (isBuilding) _solid[index] = true;
                        if (isHazard)
                        {
                            var cellPos = world.BlockToWorldPos(new Vector2Int(bx, by));
                            if (NpcTrapAwareness.IsPointThreatened(trap, cellPos))
                                _entityHazard[index] = true;
                        }
                    }
                }
            }
        }

        public bool IsSolid(int wx, int wy)
        {
            var lx = wx - _minX;
            var ly = wy - _minY;
            if (lx < 0 || lx >= _width || ly < 0 || ly >= _height) return false;
            return _solid[lx * _height + ly];
        }

        public bool IsAir(int wx, int wy) => !IsSolid(wx, wy);

        /// <summary>Fix 4.5: 获取方块坐标处的液体类型 (0=无, 1=地下水, 2=发光藻, 3=油, 4=树液, 5=脏水, 6=水/岩浆)。</summary>
        public byte GetLiquid(int wx, int wy)
        {
            var lx = wx - _minX;
            var ly = wy - _minY;
            if (lx < 0 || lx >= _width || ly < 0 || ly >= _height) return 0;
            return _liquid[lx * _height + ly];
        }

        /// <summary>Fix 8.4: 获取方块危害标志 (0=无, 1=有毒, 2=冰面)。</summary>
        public byte GetGroundHazard(int wx, int wy)
        {
            var lx = wx - _minX;
            var ly = wy - _minY;
            if (lx < 0 || lx >= _width || ly < 0 || ly >= _height) return 0;
            return _groundHazard[lx * _height + ly];
        }

        /// <summary>Fix 8.4: 该格是否有危害实体（尖刺/地雷/捕兽夹/铁丝网/枪雷）。</summary>
        public bool IsEntityHazard(int wx, int wy)
        {
            var lx = wx - _minX;
            var ly = wy - _minY;
            if (lx < 0 || lx >= _width || ly < 0 || ly >= _height) return false;
            return _entityHazard[lx * _height + ly];
        }

        /// <summary>
        /// Fix 7.1: 碰撞体宽度检查。角色宽1.8格（1.6+0.2 edgeRadius），蹲下宽度不变，
        /// 需要2格宽通道：本列clearance格全空气 且 （左邻列同高度段全空气 或 右邻列同高度段全空气）。
        /// 不检查邻列地面（兼容平台边缘/悬崖边站位，悬空侧由物理引擎正常处理）。
        /// </summary>
        public bool IsBodyFit(int wx, int wy, int clearance)
        {
            var leftFit = true;
            var rightFit = true;
            for (var i = 0; i < clearance; i++)
            {
                if (IsSolid(wx, wy + i)) return false;  // 本列
                if (IsSolid(wx - 1, wy + i)) leftFit = false;
                if (IsSolid(wx + 1, wy + i)) rightFit = false;
                if (!leftFit && !rightFit) return false;  // 两侧都被堵 -> 1格宽竖井
            }
            return true;
        }

        /// <summary>Fix 7.1: 双列站立可通行（5格空气+2格宽通道+地面）。</summary>
        public bool IsStandableWide(int wx, int wy)
        {
            if (!IsSolid(wx, wy - 1)) return false;  // 地面
            return IsBodyFit(wx, wy, StandingClearance);
        }

        /// <summary>Fix 7.1: 双列蹲下可通行（3格空气+2格宽通道+地面）。</summary>
        public bool IsCrouchStandableWide(int wx, int wy)
        {
            if (!IsSolid(wx, wy - 1)) return false;  // 地面
            return IsBodyFit(wx, wy, CrouchClearance);
        }
    }

    // ─── 路点图构建 ───

    /// <summary>
    /// 构建局部路点图：自适应扫描半径 + TerrainBitmap + 空间网格建边。
    /// </summary>
    private static WaypointGraph BuildLocalGraph(Vector2Int startBlock, Vector2Int goalBlock, Body? body = null)
    {
        // 自适应扫描半径：短距离不需要扫30格
        var dist = Vector2Int.Distance(startBlock, goalBlock);
        var radius = Mathf.Min(MaxScanRadius, Mathf.CeilToInt(dist) + 8);

        var minX = Mathf.Min(startBlock.x, goalBlock.x) - radius;
        var maxX = Mathf.Max(startBlock.x, goalBlock.x) + radius;
        var minY = Mathf.Min(startBlock.y, goalBlock.y) - radius;
        var maxY = Mathf.Max(startBlock.y, goalBlock.y) + radius;

        // 一次扫描建位图
        var bitmap = new TerrainBitmap(minX, minY, maxX, maxY);

        var graph = new WaypointGraph();

        // 提取关键地面状态；同一坐标可同时存在站立与蹲伏节点。
        var surfacePoints = new List<(Vector2Int pos, WaypointStance stance)>();
        for (var x = minX; x <= maxX; x++)
        {
            for (var y = minY; y <= maxY; y++)
            {
                // Fix 7.1: 双列宽度检查，1格宽窄缝不再生成路点
                var standable = bitmap.IsStandableWide(x, y);
                var crouchStandable = bitmap.IsCrouchStandableWide(x, y);
                if (!standable && !crouchStandable) continue;

                var pos = new Vector2Int(x, y);
                if (!standable && crouchStandable)
                {
                    surfacePoints.Add((pos, WaypointStance.Crouched));
                }
                else if (IsKeyNode(bitmap, x, y, startBlock, goalBlock))
                {
                    surfacePoints.Add((pos, WaypointStance.Grounded));
                    // 低洞入口/出口保留同坐标蹲姿状态，供A*显式规划姿态转换。
                    var adjacentCrouchOnly =
                        bitmap.IsCrouchStandableWide(x - 1, y) && !bitmap.IsStandableWide(x - 1, y) ||
                        bitmap.IsCrouchStandableWide(x + 1, y) && !bitmap.IsStandableWide(x + 1, y);
                    if (adjacentCrouchOnly) surfacePoints.Add((pos, WaypointStance.Crouched));
                }
            }
        }

        var startStance = bitmap.IsStandableWide(startBlock.x, startBlock.y)
            ? WaypointStance.Grounded : WaypointStance.Crouched;
        var goalStance = bitmap.IsStandableWide(goalBlock.x, goalBlock.y)
            ? WaypointStance.Grounded : WaypointStance.Crouched;
        if (!surfacePoints.Contains((startBlock, startStance))) surfacePoints.Add((startBlock, startStance));
        if (!surfacePoints.Contains((goalBlock, goalStance))) surfacePoints.Add((goalBlock, goalStance));

        foreach (var sp in surfacePoints)
            graph.AddNode(sp.pos, sp.stance);

        graph.StartIdx = graph.FindNearest(startBlock, startStance);
        graph.GoalIdx = graph.FindNearest(goalBlock, goalStance);

        // Fix 4.1: 扫描攀爬绳，添加底部/顶部路点节点
        var climbableEndpoints = ScanClimbables(graph, bitmap, minX, minY, maxX, maxY);

        // Fix 4.7: 扫描弹射地形（跳跃垫/弹弹菇）
        var bouncePads = ScanBouncePads(graph, bitmap, minX, minY, maxX, maxY);

        // 空间网格建边
        BuildEdges(graph, bitmap, body);

        // Fix 4.1: 添加攀爬绳边（Climb上行/Drop下行）
        BuildClimbableEdges(graph, climbableEndpoints);

        // Fix 4.7: 添加弹射边（从弹射点向上找着陆平台）
        BuildBounceEdges(graph, bitmap, bouncePads);

        return graph;
    }

    /// <summary>
    /// 判断一个可站立位置是否为关键节点（使用位图O(1)查询）。
    /// </summary>
    private static bool IsKeyNode(in TerrainBitmap bitmap, int x, int y, Vector2Int start, Vector2Int goal)
    {
        var pos = new Vector2Int(x, y);

        // 起点终点附近总是保留
        if (Vector2Int.Distance(pos, start) <= 2) return true;
        if (Vector2Int.Distance(pos, goal) <= 2) return true;

        // Fix 7.1: 宽度感知查询（仅查询方式替换，节点取舍逻辑不变）
        var leftStandable = bitmap.IsStandableWide(x - 1, y);
        var rightStandable = bitmap.IsStandableWide(x + 1, y);

        // 平台边缘
        if (leftStandable != rightStandable) return true;

        // v2架构: 墙根节点（可站立且左/右列上方2格内实心）——蹬墙跳/翻越起点的可靠锚点，
        // 不再依赖x%3采样碰运气（修复R7：墙根经常没有节点导致WallClimb边无从建起）
        if (bitmap.IsSolid(x - 1, y + 1) || bitmap.IsSolid(x + 1, y + 1) ||
            bitmap.IsSolid(x - 1, y + 2) || bitmap.IsSolid(x + 1, y + 2)) return true;

        // 蹲下通道入口/出口：相邻位置是蹲下专用（有低矮天花板）
        var leftCrouchOnly = bitmap.IsCrouchStandableWide(x - 1, y) && !bitmap.IsStandableWide(x - 1, y);
        var rightCrouchOnly = bitmap.IsCrouchStandableWide(x + 1, y) && !bitmap.IsStandableWide(x + 1, y);
        if (leftCrouchOnly || rightCrouchOnly) return true;

        // 高低差拐角
        if (leftStandable && rightStandable)
        {
            var leftUp = bitmap.IsStandableWide(x - 1, y + 1);
            var rightUp = bitmap.IsStandableWide(x + 1, y + 1);
            if (leftUp != rightUp) return true;
        }

        // 每3格一个WalkNode采样
        if ((x % 3) == 0) return true;

        return false;
    }

    /// <summary>
    /// 空间网格建边：按x坐标分桶，每节点只查±MaxEdgeDistance格内邻居。
    /// O(n²)->O(n×k)，k为每列平均节点数×搜索宽度。
    /// </summary>
    private static void BuildEdges(WaypointGraph graph, in TerrainBitmap bitmap, Body? body = null)
    {
        // 按x坐标分桶
        var spatialGrid = new Dictionary<int, List<int>>();
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            var x = graph.Nodes[i].BlockPos.x;
            if (!spatialGrid.TryGetValue(x, out var list))
            {
                list = new List<int>();
                spatialGrid[x] = list;
            }
            list.Add(i);
        }

        // 对每个节点，只检查x±MaxEdgeDistance范围内的节点。
        // 每个节点只属于一个 x 桶，j <= i 已足以保证节点对只处理一次。
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            var ax = graph.Nodes[i].BlockPos.x;

            for (var dx = -MaxEdgeDistance; dx <= MaxEdgeDistance; dx++)
            {
                if (!spatialGrid.TryGetValue(ax + dx, out var neighbors)) continue;

                foreach (var j in neighbors)
                {
                    if (j <= i) continue; // 避免重复对

                    var a = graph.Nodes[i];
                    var b = graph.Nodes[j];
                    if (a.BlockPos == b.BlockPos && a.Stance != b.Stance)
                    {
                        graph.AddEdge(i, j, b.Stance == WaypointStance.Crouched ? PathAction.Crouch : PathAction.Stand, 0.35f);
                        graph.AddEdge(j, i, a.Stance == WaypointStance.Crouched ? PathAction.Crouch : PathAction.Stand, 0.35f);
                        continue;
                    }
                    if (a.Stance != b.Stance) continue;

                    // 跳跃、下落和蹬墙都是有向动作，节点扫描顺序不代表移动方向。
                    TryAddEdge(graph, bitmap, i, j, body);
                    TryAddEdge(graph, bitmap, j, i, body);
                }
            }
        }
    }

    // ─── Fix 4.1: 攀爬绳系统 ───

    /// <summary>
    /// 扫描扫描区域内的攀爬绳，将底部/顶部可站立点加入图。
    /// 返回(bottomIdx, topIdx, height)列表供BuildClimbableEdges使用。
    /// </summary>
    private static List<(int bottomIdx, int topIdx, float height)> ScanClimbables(
        WaypointGraph graph, in TerrainBitmap bitmap, int minX, int minY, int maxX, int maxY)
    {
        var result = new List<(int, int, float)>();
        if (Climbable.allClimbables == null) return result;

        var world = WorldGeneration.world;
        if (world == null) return result;

        foreach (var climbable in Climbable.allClimbables)
        {
            if (climbable == null || climbable.points == null || climbable.points.Count < 2) continue;

            // AABB预筛选：bounds与扫描区域相交
            var b = climbable.bounds;
            if (b.max.x < minX - 2 || b.min.x > maxX + 2) continue;
            if (b.max.y < minY - 2 || b.min.y > maxY + 2) continue;

            // points[0]=底部, points[last]=顶部
            var bottomWorld = climbable.points[0];
            var topWorld = climbable.points[climbable.points.Count - 1];

            var bottomBlock = world.WorldToBlockPos(bottomWorld);
            var topBlock = world.WorldToBlockPos(topWorld);

            // 查找底部和顶部附近可站立点
            var bottomStandable = FindNearestStandableInBitmap(bitmap, bottomBlock, 3);
            var topStandable = FindNearestStandableInBitmap(bitmap, topBlock, 3);

            if (bottomStandable == InvalidPos || topStandable == InvalidPos) continue;
            if (bottomStandable == topStandable) continue;

            var bottomIdx = graph.AddNode(bottomStandable);
            var topIdx = graph.AddNode(topStandable);
            var height = topStandable.y - bottomStandable.y;
            if (height <= 0) continue;

            result.Add((bottomIdx, topIdx, height));
        }

        return result;
    }

    /// <summary>使用TerrainBitmap的O(1)查询查找最近可站立点。</summary>
    private static Vector2Int FindNearestStandableInBitmap(in TerrainBitmap bitmap, Vector2Int center, int radius)
    {
        if (bitmap.IsStandableWide(center.x, center.y)) return center;  // Fix 7.1
        for (var r = 1; r <= radius; r++)
        {
            for (var dx = -r; dx <= r; dx++)
            {
                for (var dy = -r; dy <= r; dy++)
                {
                    if (Mathf.Abs(dx) != r && Mathf.Abs(dy) != r) continue;
                    var pos = new Vector2Int(center.x + dx, center.y + dy);
                    if (bitmap.IsStandableWide(pos.x, pos.y)) return pos;  // Fix 7.1
                }
            }
        }
        return InvalidPos;
    }

    /// <summary>
    /// 为攀爬绳添加Climb上行边和Drop下行边。
    /// </summary>
    private static void BuildClimbableEdges(WaypointGraph graph, List<(int bottomIdx, int topIdx, float height)> climbableEndpoints)
    {
        foreach (var (bottomIdx, topIdx, height) in climbableEndpoints)
        {
            var cost = height * 0.3f;  // 攀爬速度约3格/s
            graph.AddEdge(bottomIdx, topIdx, PathAction.Climb, cost);
            graph.AddEdge(topIdx, bottomIdx, PathAction.Drop, cost * 0.5f);  // 下行更快
        }
    }

    // ─── Fix 4.7: 弹射地形系统 ───

    /// <summary>
    /// 扫描扫描区域内的跳跃垫(JumpPadScript)和弹弹菇(BounceShroom)，
    /// 将弹射点附近可站立位置加入图。
    /// 返回(padIdx, padWorldPos)列表供BuildBounceEdges使用。
    /// 注意：FindObjectsOfType有开销，但BuildLocalGraph已有repath节流（0.5-1.5s），非每帧调用。
    /// </summary>
    private static List<(int padIdx, Vector2 padWorldPos)> ScanBouncePads(
        WaypointGraph graph, in TerrainBitmap bitmap, int minX, int minY, int maxX, int maxY)
    {
        var result = new List<(int, Vector2)>();
        var world = WorldGeneration.world;
        if (world == null) return result;

        // 扫描跳跃垫（OnCollisionEnter2D，y速度=65）
        var jumpPads = UnityEngine.Object.FindObjectsOfType<JumpPadScript>();
        if (jumpPads != null)
        {
            foreach (var pad in jumpPads)
            {
                if (pad == null || pad.disabled) continue;
                var padPos = (Vector2)pad.transform.position;
                // AABB预筛选
                if (padPos.x < minX - 2 || padPos.x > maxX + 2) continue;
                if (padPos.y < minY - 2 || padPos.y > maxY + 2) continue;

                var padBlock = world.WorldToBlockPos(padPos);
                var standable = FindNearestStandableInBitmap(bitmap, padBlock, 2);
                if (standable == InvalidPos) continue;

                var idx = graph.AddNode(standable);
                result.Add((idx, padPos));
            }
        }

        // 扫描弹弹菇（OnTriggerEnter2D，y速度=50-70）
        var shrooms = UnityEngine.Object.FindObjectsOfType<BounceShroom>();
        if (shrooms != null)
        {
            foreach (var shroom in shrooms)
            {
                if (shroom == null) continue;
                var shroomPos = (Vector2)shroom.transform.position;
                if (shroomPos.x < minX - 2 || shroomPos.x > maxX + 2) continue;
                if (shroomPos.y < minY - 2 || shroomPos.y > maxY + 2) continue;

                var shroomBlock = world.WorldToBlockPos(shroomPos);
                var standable = FindNearestStandableInBitmap(bitmap, shroomBlock, 2);
                if (standable == InvalidPos) continue;

                var idx = graph.AddNode(standable);
                result.Add((idx, shroomPos));
            }
        }

        return result;
    }

    /// <summary>
    /// 为弹射地形添加Bounce上行边：从弹射点向上扫描可站立平台。
    /// 弹射力y=65（JumpPad）/50-70（BounceShroom），max height=65²/(2*9.81)≈215格，
    /// 实用上限MaxBounceHeight=50格（受扫描范围限制）。
    /// NPC走上垫子/菇即自动弹射，ExecuteBounce只需朝目标水平移动。
    /// </summary>
    private static void BuildBounceEdges(WaypointGraph graph, in TerrainBitmap bitmap,
        List<(int padIdx, Vector2 padWorldPos)> bouncePads)
    {
        foreach (var (padIdx, _) in bouncePads)
        {
            var padBlock = graph.Nodes[padIdx].BlockPos;

            // 向上扫描可站立平台（±3格水平范围，每平台只取最近的一个）
            var foundPlatforms = 0;
            for (var dy = 3; dy <= MaxBounceHeight && foundPlatforms < 5; dy++)
            {
                for (var dx = -3; dx <= 3; dx++)
                {
                    var targetX = padBlock.x + dx;
                    var targetY = padBlock.y + dy;
                    if (!bitmap.IsStandableWide(targetX, targetY)) continue;  // Fix 7.1

                    // 检查垂直路径是否无遮挡（弹射轨迹基本垂直）
                    var clear = true;
                    for (var cy = padBlock.y + 2; cy < targetY; cy++)
                    {
                        if (bitmap.IsSolid(targetX, cy)) { clear = false; break; }
                    }
                    if (!clear) continue;

                    var targetIdx = graph.AddNode(new Vector2Int(targetX, targetY));
                    var cost = dy * 0.1f;  // 弹射上升时间约dy/32（平均速度32格/s）
                    graph.AddEdge(padIdx, targetIdx, PathAction.Bounce, cost);
                    foundPlatforms++;
                }
            }
        }
    }

    /// <summary>尝试在两个节点间添加边（WALK/JUMP/DROP/WALL_CLIMB）。</summary>
    private static void TryAddEdge(WaypointGraph graph, in TerrainBitmap bitmap, int i, int j, Body? body = null)
    {
        var nodeA = graph.Nodes[i];
        var nodeB = graph.Nodes[j];
        var a = nodeA.BlockPos;
        var b = nodeB.BlockPos;
        var dx = b.x - a.x;
        var dy = b.y - a.y;

        if (nodeA.Stance == WaypointStance.Crouched)
        {
            if (Mathf.Abs(dy) <= 2 && Mathf.Abs(dx) <= 5 &&
                CanCrouchTraverseBetween(bitmap, a, b, out var crouchPenalty))
            {
                var cost = CrouchWalkPenalty + Mathf.Abs(dx) / GetCrouchSpeedEstimate() +
                           Mathf.Abs(dy) * 0.25f + crouchPenalty;
                graph.AddEdge(i, j, PathAction.Crouch, cost);
            }
            return;
        }

        // WALK：同高度、相邻可达
        if (dy == 0 && Mathf.Abs(dx) <= 4)
        {
            if (CanWalkBetween(bitmap, a, b))
            {
                var cost = Mathf.Abs(dx) / GetWalkSpeedEstimate() + GetLiquidPenalty(bitmap, a, b) + GetHazardPenalty(bitmap, a, b);
                graph.AddEdge(i, j, PathAction.Walk, cost);
                graph.AddEdge(j, i, PathAction.Walk, cost);
            }
            else if (CanCrouchWalkBetween(bitmap, a, b))
            {
                // 蹲下行走：速度减半 + 额外代价
                var cost = CrouchWalkPenalty + Mathf.Abs(dx) / GetCrouchSpeedEstimate() + GetLiquidPenalty(bitmap, a, b) + GetHazardPenalty(bitmap, a, b);
                graph.AddEdge(i, j, PathAction.Crouch, cost);
                graph.AddEdge(j, i, PathAction.Crouch, cost);
            }
            return;
        }

        // Fix 8.1: WALK_STAIR - 相邻列±1高差阶梯走法。原生TryStepUp自动踏上≤1格台阶（探测1.3格），
        // 无需跳跃（省1体力/跳、更快、无失败风险）。阶梯走不通时继续落到JUMP/DROP分支。
        if (Mathf.Abs(dy) == 1 && Mathf.Abs(dx) <= 4)
        {
            if (CanWalkStairsBetween(bitmap, a, b, out var stairPenalty))
            {
                var cost = Mathf.Abs(dx) / GetWalkSpeedEstimate() + (dy > 0 ? StairPenalty : 0f) + stairPenalty;
                graph.AddEdge(i, j, PathAction.Walk, cost);
                graph.AddEdge(j, i, PathAction.Walk, cost);
                return;
            }
        }

        // JUMP：目标更高或同高跨越间隙（Fix 7.3: 动态跳跃窗口，健康~6格/受伤收缩）
        if (dy >= 0 && dy <= GetMaxJumpDy(body) && Mathf.Abs(dx) <= 8)
        {
            if (CanJumpBetween(bitmap, a, b, body))
            {
                // Fix 8.4: 落点危害代价（跳上陷阱/辐射岩需付出高代价）
                var cost = JumpPenalty + Mathf.Abs(dx) / GetWalkSpeedEstimate() + dy * 0.3f + GetColumnHazardPenalty(bitmap, b.x, b.y);
                graph.AddEdge(i, j, PathAction.Jump, cost);
                graph.AddEdge(j, i, PathAction.Drop, Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty);
                return;
            }
            // v2架构: LEDGE_JUMP——物理可达但轨迹贴墙/被挡的侧上方高台（dx2-8,dy1-6）。
            // 修复R6：此前此类高台在图中不存在任何上行边，蹬墙/翻越永远规划不出来。
            // 动作类型仍为Jump，由Motor障碍跳起跳+空中前压翻越（原生TryStepUp收尾）执行。
            if (dy >= 1 && Mathf.Abs(dx) >= 2 && CanLedgeJumpBetween(bitmap, a, b, body))
            {
                var cost = JumpPenalty + 0.4f + Mathf.Abs(dx) / GetWalkSpeedEstimate() + dy * 0.4f + GetColumnHazardPenalty(bitmap, b.x, b.y);
                graph.AddEdge(i, j, PathAction.Jump, cost);
                graph.AddEdge(j, i, PathAction.Drop, Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty);
                return;
            }
            // v2: 继续落到WALL_CLIMB分支补救的门槛放宽到dx≤3（锯齿蹬墙终点横向偏移2-3格）
            if (dy <= 0 || Mathf.Abs(dx) > 3) return;
        }

        // DROP：目标更低（v2: 水平距放宽到8，斜下落柱线检查本身支持任意dx）
        if (dy < 0 && dy >= -MaxFallDepth && Mathf.Abs(dx) <= 8)
        {
            if (CanDropBetween(bitmap, a, b))
            {
                var cost = Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty + Mathf.Abs(dy) * 0.2f + GetColumnHazardPenalty(bitmap, b.x, b.y);
                graph.AddEdge(i, j, PathAction.Drop, cost);
            }
            return;
        }

        // WALL_CLIMB：侧面有墙且目标更高
        // v2: |dx|≤1放宽到≤3——真实蹬墙轨迹是锯齿形，封顶落点相对墙根横向偏移2-3格（修复R8边模型与执行不匹配）
        if (dy > 0 && dy <= MaxWallClimbHeight && Mathf.Abs(dx) <= 3)
        {
            if (CanWallClimbBetween(bitmap, a, b))
            {
                var cost = WallClimbPenalty + dy * 0.5f;
                graph.AddEdge(i, j, PathAction.WallClimb, cost);
                graph.AddEdge(j, i, PathAction.Drop, FallPenalty + dy * 0.2f);
            }
        }
    }

    // ─── 边验证方法（全部使用位图O(1)查询） ───

    private static bool CanWalkBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        // 端点必须可正常站立（5格空气+2格宽，Fix 7.1）
        if (!bitmap.IsStandableWide(a.x, a.y) || !bitmap.IsStandableWide(b.x, b.y)) return false;

        var step = b.x > a.x ? 1 : -1;
        for (var x = a.x + step; x != b.x; x += step)
        {
            if (!bitmap.IsStandableWide(x, a.y)) return false;
        }
        return true;
    }

    /// <summary>
    /// 蹲下行走验证：所有位置需3格空气（蹲下碰撞体高度2.7格）。
    /// 当正常行走(CanWalkBetween)因天花板过低(3-4格空气)失败时，尝试蹲下行走。
    /// </summary>
    private static bool CanCrouchWalkBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        // 端点必须至少可蹲下站立（3格空气+2格宽，Fix 7.1）
        if (!bitmap.IsCrouchStandableWide(a.x, a.y) || !bitmap.IsCrouchStandableWide(b.x, b.y)) return false;

        var step = b.x > a.x ? 1 : -1;
        for (var x = a.x + step; x != b.x; x += step)
        {
            if (!bitmap.IsCrouchStandableWide(x, a.y)) return false;
        }
        return true;
    }

    private static bool CanCrouchTraverseBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b,
        out float penalty)
    {
        penalty = 0f;
        if (!bitmap.IsCrouchStandableWide(a.x, a.y) || !bitmap.IsCrouchStandableWide(b.x, b.y)) return false;
        if (a.x == b.x) return false;

        var step = b.x > a.x ? 1 : -1;
        var prevY = a.y;
        var encounteredCrouchOnly = !bitmap.IsStandableWide(a.x, a.y);
        for (var x = a.x + step; x != b.x + step; x += step)
        {
            var bestY = int.MinValue;
            var bestScore = int.MaxValue;
            for (var deltaY = -1; deltaY <= 1; deltaY++)
            {
                var candidateY = prevY + deltaY;
                if (!bitmap.IsCrouchStandableWide(x, candidateY)) continue;
                var score = Mathf.Abs(candidateY - b.y);
                if (score < bestScore) { bestScore = score; bestY = candidateY; }
            }
            if (bestY == int.MinValue) return false;

            encounteredCrouchOnly |= !bitmap.IsStandableWide(x, bestY);
            var drag = GetLiquidDrag(bitmap.GetLiquid(x, bestY));
            if (drag > 0f) penalty += LiquidPenaltyBase * (1f / drag - 1f);
            penalty += GetColumnHazardPenalty(bitmap, x, bestY);
            prevY = bestY;
        }

        // 只为确实需要蹲姿的走廊建边；开放楼梯继续使用更便宜的 Walk。
        return prevY == b.y && encounteredCrouchOnly;
    }

    /// <summary>
    /// Fix 8.1: 阶梯行走验证（相邻列±1高差，原生TryStepUp自动踏上≤1格台阶）。
    /// 从a逐列推进，每列在前一列地面高度±1范围内找双列可站立面（同列多解时取最接近b.y的），
    /// 断裂或终点不精确落在b则不可行走。penalty输出途径液体+危害代价（走楼梯同样趟水踩陷阱）。
    /// </summary>
    private static bool CanWalkStairsBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b, out float penalty)
    {
        penalty = 0f;
        if (!bitmap.IsStandableWide(a.x, a.y) || !bitmap.IsStandableWide(b.x, b.y)) return false;

        var step = b.x > a.x ? 1 : -1;
        var prevY = a.y;
        for (var x = a.x + step; x != b.x + step; x += step)
        {
            var surfaceY = int.MinValue;
            var bestScore = int.MaxValue;
            for (var d = -1; d <= 1; d++)
            {
                if (!bitmap.IsStandableWide(x, prevY + d)) continue;
                var score = Mathf.Abs(prevY + d - b.y);
                if (score < bestScore) { bestScore = score; surfaceY = prevY + d; }
            }
            if (surfaceY == int.MinValue) return false;

            var drag = GetLiquidDrag(bitmap.GetLiquid(x, surfaceY));
            if (drag > 0f) penalty += LiquidPenaltyBase * (1f / drag - 1f);
            penalty += GetColumnHazardPenalty(bitmap, x, surfaceY);
            prevY = surfaceY;
        }
        return prevY == b.y;
    }

    private static bool CanJumpBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b, Body? body = null)
    {
        // 起跳点+着陆点上方空间（Fix 7.1: 含宽度 - 本列+跳跃方向邻列）
        var jumpDirX = b.x >= a.x ? 1 : -1;
        if (!bitmap.IsAir(a.x, a.y + 1) || !bitmap.IsAir(a.x, a.y + 2) ||
            !bitmap.IsAir(a.x + jumpDirX, a.y + 1) || !bitmap.IsAir(a.x + jumpDirX, a.y + 2)) return false;
        if (!bitmap.IsAir(b.x, b.y + 1) || !bitmap.IsAir(b.x, b.y + 2) ||
            !bitmap.IsAir(b.x + jumpDirX, b.y + 1) || !bitmap.IsAir(b.x + jumpDirX, b.y + 2)) return false;
        if (!HasLandingZone(bitmap, b)) return false;

        var dy = b.y - a.y;
        var dx = Mathf.Abs(b.x - a.x);

        var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);
        var g = GetGravity();  // Fix 7.3: 统一重力来源
        var vy = jumpSpeed;  // actualJumpSpeed已含1.45x倍率，不再额外乘
        var vx = Mathf.Sign(b.x - a.x) * maxSpeed;

        var multipliers = new[] { 1.0f, 0.75f, 0.5f };
        foreach (var mult in multipliers)
        {
            var vyTry = vy * mult;
            var tx = dx / Mathf.Abs(vx);
            var yAtTx = vyTry * tx + 0.5f * g * tx * tx;
            if (yAtTx < dy - 0.5f) continue;

            if (TrajectoryClearBlocks(bitmap, a, b, vx, vyTry, g, tx))
                return true;
        }

        return false;
    }

    /// <summary>
    /// v2架构: LEDGE_JUMP验证（侧上方高台翻越，玩家经典"跳+空中前压上沿"操作）。
    /// 与CanJumpBetween的区别：不查中段轨迹盒体扫掠（允许顶点贴墙），只验证：
    /// 起跳点headroom + 落点平台可站立且上方净空 + 抛物线物理高度可达。
    /// 执行由Motor障碍跳+空中前压+反应式蹬墙兜底完成；误判由Motor跳跃抑制与
    /// PathFollower的MaxActionTime超时跳过路点兜底，不会无限尬跳。
    /// </summary>
    private static bool CanLedgeJumpBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b, Body? body)
    {
        var jumpDirX = b.x >= a.x ? 1 : -1;
        // 起跳点headroom（本列+跳跃方向邻列 4格空气）
        for (var i = 1; i <= 4; i++)
        {
            if (!bitmap.IsAir(a.x, a.y + i)) return false;
            if (!bitmap.IsAir(a.x + jumpDirX, a.y + i)) return false;
        }
        // 落点平台 + 上方净空（翻越后站立空间）
        if (!HasLandingZone(bitmap, b)) return false;
        for (var i = 1; i <= 2; i++)
        {
            if (!bitmap.IsAir(b.x, b.y + i)) return false;
            if (!bitmap.IsAir(b.x + jumpDirX, b.y + i)) return false;
        }
        // 抛物线物理高度校验（与CanJumpBetween同一公式：到达目标x时高度≥dy-0.5）
        var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);
        var g = GetGravity();
        var dy = b.y - a.y;
        var dx = Mathf.Abs(b.x - a.x);
        var tx = dx / maxSpeed;
        var yAtTx = jumpSpeed * tx + 0.5f * g * tx * tx;
        return yAtTx >= dy - 0.5f;
    }

    private static bool CanDropBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        var dropDist = a.y - b.y;
        var step = b.x > a.x ? 1 : (b.x < a.x ? -1 : 0);

        for (var i = 1; i <= dropDist; i++)
        {
            var checkY = a.y - i;
            var t = (float)i / dropDist;
            var checkX = Mathf.RoundToInt(Mathf.Lerp(a.x, b.x, t));
            if (!bitmap.IsAir(checkX, checkY)) return false;
            if (!bitmap.IsAir(checkX, checkY + 1)) return false;
            // Fix 7.1: 盒体宽度 - 下落方向邻列也需空气
            if (step != 0)
            {
                if (!bitmap.IsAir(checkX + step, checkY)) return false;
                if (!bitmap.IsAir(checkX + step, checkY + 1)) return false;
            }
        }

        return HasLandingZone(bitmap, b);
    }

    /// <summary>
    /// Fix 9.1: 蹬墙爬升建边验证（重写）。旧版要求墙所在列在攀爬区间全空气（逻辑写反），
    /// 只有1格孤立墙头能建边，≥2格连续高墙全部失败。
    /// 正确逻辑：蹬墙跳需要墙侧列实心作为蹬踏面（原生Jump蹬墙跳分支 + 攀爬爪同侧连蹬）。
    /// 模式：
    /// - 单侧墙：近壁(a.x±1实心)或凹槽远壁(a.x±2实心且近侧空气)任一侧存在，墙列实心率≥60%且最长连续空气≤1格
    /// - 烟囱/凹槽：两侧均有壁（1+1/1+2/2+1/2+2组合，覆盖1-3格宽凹槽），两侧墙列均达标，左右交替蹬墙爬出
    /// 凹陷容差(maxAirRun≤1)：蹬墙跳可靠惯性+0.21s滑墙窗口滑过1格深墙面凹陷，更大缺口则墙面中断无法连蹬。
    /// </summary>
    private static bool CanWallClimbBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        var dy = b.y - a.y;
        if (dy <= 0) return false;

        // NPC身体列：攀爬区间+头顶1格必须全空气（身体通道）
        for (var i = 1; i <= dy + 1; i++)
        {
            if (!bitmap.IsAir(a.x, a.y + i)) return false;
        }

        // 定位两侧墙壁：近壁距离1；近侧空气时探远壁距离2（2-3格宽凹槽的对侧壁）
        var leftDist = bitmap.IsSolid(a.x - 1, a.y) ? 1
            : (bitmap.IsAir(a.x - 1, a.y) && bitmap.IsSolid(a.x - 2, a.y)) ? 2 : 0;
        var rightDist = bitmap.IsSolid(a.x + 1, a.y) ? 1
            : (bitmap.IsAir(a.x + 1, a.y) && bitmap.IsSolid(a.x + 2, a.y)) ? 2 : 0;
        if (leftDist == 0 && rightDist == 0) return false;

        // 凹槽中间列（NPC列与远壁之间）攀爬区间也需空气（身体摆动空间）
        for (var i = 1; i <= dy; i++)
        {
            if (leftDist == 2 && !bitmap.IsAir(a.x - 1, a.y + i)) return false;
            if (rightDist == 2 && !bitmap.IsAir(a.x + 1, a.y + i)) return false;
        }

        // 墙列可蹬踏性检查：单侧模式只查有壁侧；烟囱模式两侧都查（任一侧中断则交替攀爬失败）
        if (leftDist > 0 && !CheckWallColumn(bitmap, a.x - leftDist, a.y + 1, a.y + dy)) return false;
        if (rightDist > 0 && !CheckWallColumn(bitmap, a.x + rightDist, a.y + 1, a.y + dy)) return false;

        return HasLandingZone(bitmap, b);
    }

    /// <summary>
    /// Fix 9.1: 统计墙列[yFrom..yTo]的可蹬踏性：实心率≥60%且最长连续空气段≤1格。
    /// 凹陷容差允许蹬墙跳靠惯性滑过1格深墙面凹陷；更大缺口意味着墙面中断无法连续蹬踏。
    /// </summary>
    private static bool CheckWallColumn(in TerrainBitmap bitmap, int wallX, int yFrom, int yTo)
    {
        var solid = 0;
        var total = 0;
        var airRun = 0;
        var maxAirRun = 0;
        for (var y = yFrom; y <= yTo; y++)
        {
            total++;
            if (bitmap.IsSolid(wallX, y)) { solid++; airRun = 0; }
            else { airRun++; if (airRun > maxAirRun) maxAirRun = airRun; }
        }
        return solid * 5 >= total * 3 && maxAirRun <= 1;
    }

    private static bool HasLandingZone(in TerrainBitmap bitmap, Vector2Int pos)
    {
        // Fix 7.1: 着陆区需双列可站立
        if (!bitmap.IsStandableWide(pos.x, pos.y)) return false;
        return bitmap.IsStandableWide(pos.x + 1, pos.y) ||
               bitmap.IsStandableWide(pos.x - 1, pos.y) ||
               bitmap.IsSolid(pos.x, pos.y - 2);
    }

    /// <summary>
    /// 用位图采样轨迹，检查是否无碰撞（8点采样）。
    /// Fix 7.2: 盒体扫掠 - 每采样点检查身体覆盖的块区（本列+运动方向邻列 × 5格高），
    /// 抛物线顶点距天花板不足5格（站立碰撞体高5.2）时判失败，不再规划必撞头的跳跃。
    /// </summary>
    private static bool TrajectoryClearBlocks(in TerrainBitmap bitmap, Vector2Int fromBlock, Vector2Int toBlock,
        float vx, float vy, float g, float tx)
    {
        var world = WorldGeneration.world;
        var from = world.BlockToWorldPos(fromBlock);
        var dirX = vx >= 0f ? 1 : -1;

        for (var i = 1; i < MaxJumpArcSamples; i++)
        {
            var t = tx * i / MaxJumpArcSamples;
            var x = from.x + vx * t;
            var y = from.y + vy * t + 0.5f * g * t * t;
            var blockPos = world.WorldToBlockPos(new Vector2(x, y));

            if (blockPos == fromBlock || blockPos == toBlock) continue;

            // 盒体扫掠：身体宽1.8覆盖本列+运动方向邻列，高5格（站立碰撞体）
            for (var cx = 0; cx <= 1; cx++)
            {
                var bx = blockPos.x + cx * dirX;
                for (var by = 0; by < StandingClearance; by++)
                {
                    if (!bitmap.IsAir(bx, blockPos.y + by)) return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// 用Physics2D采样轨迹（运行时直扑用，8点采样）。
    /// Fix 7.2: OverlapPoint改OverlapBox（≈1.6×4.8盒体），顶点撞天花板的跳跃判失败。
    /// </summary>
    private static bool SampleTrajectoryClear(Vector2 from, float vx, float vy, float g, float tx)
    {
        var boxSize = new Vector2(1.6f, 4.8f);
        for (var i = 1; i < MaxJumpArcSamples; i++)
        {
            var t = tx * i / MaxJumpArcSamples;
            var x = from.x + vx * t;
            var y = from.y + vy * t + 0.5f * g * t * t;
            // 采样点为脚底位置，盒体中心取上方半高
            if (Physics2D.OverlapBox(new Vector2(x, y + boxSize.y * 0.5f), boxSize, 0f, GroundMask))
                return false;
        }
        return true;
    }

    // ─── A*搜索 ───

    private static List<int>? AStarSearch(WaypointGraph graph, int startIdx, int goalIdx)
    {
        if (startIdx < 0 || goalIdx < 0) return null;
        if (startIdx == goalIdx) return new List<int> { startIdx };

        var open = new PriorityQueue();
        var cameFrom = new Dictionary<int, int>();
        var gScore = new Dictionary<int, float> { [startIdx] = 0 };
        var closed = new HashSet<int>();

        open.Enqueue(new PathNode(startIdx, Heuristic(graph, startIdx, goalIdx)));

        var nodeCount = 0;
        while (open.Count > 0 && nodeCount < MaxSearchNodes)
        {
            nodeCount++;
            var current = open.Dequeue();

            if (current.Pos == goalIdx)
                return ReconstructPath(cameFrom, current.Pos);

            if (closed.Contains(current.Pos)) continue;
            closed.Add(current.Pos);

            if (!graph.Edges.TryGetValue(current.Pos, out var edges)) continue;

            foreach (var edge in edges)
            {
                if (closed.Contains(edge.Target)) continue;
                var edgeKey = new DisabledEdgeKey(
                    graph.Nodes[current.Pos].BlockPos, graph.Nodes[edge.Target].BlockPos, edge.Action);
                if (_disabledEdges.TryGetValue(edgeKey, out var disabledUntil))
                {
                    if (disabledUntil > Time.time) continue;
                    _disabledEdges.Remove(edgeKey);
                }

                var tentativeG = gScore[current.Pos] + edge.Cost;
                if (!gScore.TryGetValue(edge.Target, out var existingG) || tentativeG < existingG)
                {
                    gScore[edge.Target] = tentativeG;
                    cameFrom[edge.Target] = current.Pos;
                    var f = tentativeG + Heuristic(graph, edge.Target, goalIdx);
                    open.Enqueue(new PathNode(edge.Target, f));
                }
            }
        }

        return null;
    }

    private static float Heuristic(WaypointGraph graph, int fromIdx, int toIdx)
    {
        var a = graph.Nodes[fromIdx].BlockPos;
        var b = graph.Nodes[toIdx].BlockPos;
        var dx = Mathf.Abs(b.x - a.x);
        var dy = b.y - a.y;

        var maxSpeed = GetWalkSpeedEstimate();
        var g = Mathf.Abs(GetGravity());  // Fix 7.3: 统一重力来源

        var hTime = dx / maxSpeed;
        if (dy > 0)
            hTime += Mathf.Sqrt(2f * dy / g);
        else
            hTime += Mathf.Sqrt(2f * Mathf.Abs(dy) / g);

        return hTime;
    }

    private static List<int> ReconstructPath(Dictionary<int, int> cameFrom, int current)
    {
        var path = new List<int> { current };
        while (cameFrom.TryGetValue(current, out var prev))
        {
            path.Add(prev);
            current = prev;
        }
        path.Reverse();
        return path;
    }

    // ─── 代价常量 ───
    private const float JumpPenalty = 0.5f;
    private const float FallPenalty = 0.3f;
    private const float WallClimbPenalty = 0.8f;
    private const float CrouchWalkPenalty = 0.3f;  // 蹲下行走额外代价（速度减半+起身过渡）
    private const float LiquidPenaltyBase = 2f;    // Fix 4.5: 液体代价惩罚基数
    private const float StairPenalty = 0.15f;      // Fix 8.1: 上阶梯轻微代价（偏好平地）
    // ─── Fix 8.4: 危害代价（参照：行走约0.17/格，JumpPenalty=0.5） ───
    private const float ToxicPenalty = 10f;        // 辐射岩（toxicity 2.5/s，极强惩罚宁绕远）
    private const float SlipperyPenalty = 1.5f;    // 冰面（推力x0.2摩擦失效，有冲撞/坠崖风险）
    private const float EntityHazardPenalty = 8f;  // 尖刺/地雷/捕兽夹/铁丝网/枪雷
    private static float GetWalkSpeedEstimate() => 6f;
    private static float GetCrouchSpeedEstimate() => 3f;  // 蹲下速度约为行走的一半

    /// <summary>Fix 4.5: 获取液体阻力系数 (0=无阻力, 0.7=水/岩浆最大阻力, 0.915=地下水最小阻力)。</summary>
    private static float GetLiquidDrag(byte liquidType)
    {
        return liquidType switch
        {
            1 => 0.915f,   // 地下水
            2 => 0.8f,     // 发光藻
            3 => 0.75f,    // 油
            4 => 0.8f,     // 树液
            5 => 0.915f,   // 脏水
            6 => 0.7f,     // 水/岩浆
            _ => 0f,       // 无液体
        };
    }

    /// <summary>Fix 4.5: 沿Walk/Crouch路径采样液体，计算代价惩罚。drag越低惩罚越大。</summary>
    private static float GetLiquidPenalty(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        var penalty = 0f;
        var step = b.x > a.x ? 1 : -1;
        for (var x = a.x; x != b.x + step; x += step)
        {
            var drag = GetLiquidDrag(bitmap.GetLiquid(x, a.y));
            if (drag > 0f)
                penalty += LiquidPenaltyBase * (1f / drag - 1f);
        }
        return penalty;
    }

    /// <summary>
    /// Fix 8.4: 单列危害代价。站立格实体危害（陷阱）+ 脚下地面方块危害（辐射/冰面，游戏按standingOn判定）。
    /// </summary>
    private static float GetColumnHazardPenalty(in TerrainBitmap bitmap, int x, int feetY)
    {
        var penalty = 0f;
        if (bitmap.IsEntityHazard(x, feetY)) penalty += EntityHazardPenalty;
        var gh = bitmap.GetGroundHazard(x, feetY - 1);
        if (gh == 1) penalty += ToxicPenalty;
        else if (gh == 2) penalty += SlipperyPenalty;
        return penalty;
    }

    /// <summary>Fix 8.4: 沿Walk/Crouch路径（同高度a.y）累计每列危害代价。</summary>
    private static float GetHazardPenalty(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        var penalty = 0f;
        var step = b.x > a.x ? 1 : -1;
        for (var x = a.x; x != b.x + step; x += step)
            penalty += GetColumnHazardPenalty(bitmap, x, a.y);
        return penalty;
    }

    // ─── 物理参数获取 ───
    /// <summary>
    /// Fix 7.3: 统一重力来源。游戏未重写Physics2D.gravity（反编译全库无赋值），
    /// NPC的endedJump恒为false -> gravityScale恒=1（Body.cs:2556），跳跃全程使用此重力。
    /// </summary>
    private static float GetGravity()
    {
        var g = Physics2D.gravity.y;
        return g < -0.01f ? g : -9.81f;
    }

    /// <summary>
    /// Fix 7.3: 动态跳跃高度窗口。maxDy = floor(vy²/2|g|) - 1格安全余量，clamp[1,6]。
    /// NPC恒全高跳（无法短跳），健康NPC理论跳高~7格 -> 窗口6格；受伤/超重NPC自动收缩。
    /// 天花板撞头风险由Fix 7.2盒体扫掠兜住。
    /// </summary>
    private static int GetMaxJumpDy(Body? body)
    {
        var (jumpSpeed, _) = GetActualJumpParams(body);
        var g = Mathf.Abs(GetGravity());
        var maxDy = Mathf.FloorToInt(jumpSpeed * jumpSpeed / (2f * g)) - 1;
        return Mathf.Clamp(maxDy, 1, 6);
    }

    /// <summary>
    /// 获取NPC实际跳跃/移动参数（含legSpeedMult/liquidSlipTime等状态修正）。
    /// actualJumpSpeed = legSpeedMult * jumpSpeed * Clamp01(1.45f - liquidSlipTime)
    /// 已包含1.45x倍率，调用方不再额外乘。
    /// </summary>
    private static (float jumpSpeed, float maxSpeed) GetActualJumpParams(Body? body)
    {
        if (body != null) return (body.actualJumpSpeed, body.actualMaxSpeed);
        var player = PlayerCamera.main?.body;
        if (player != null) return (player.actualJumpSpeed, player.actualMaxSpeed);
        return (12f * 1.45f, 8f);  // 健康NPC fallback
    }

    // ─── 地形查询（非位图版，用于FindNearestStandable） ───

    private static readonly Vector2Int InvalidPos = new(int.MinValue, int.MinValue);

    public static bool IsStandable(Vector2Int blockPos)
    {
        if (WorldGeneration.world == null) return false;
        return IsStandableWideWorld(blockPos);  // Fix 7.1: 含宽度检查
    }

    /// <summary>
    /// Fix 8.4: 查询世界位置脚下地面是否为冰面（slippery）。供MoveDirectly防冲崖。
    /// 站立碰撞体半高2.5，脚下地面方块取pos.y-2.6（踏入地面块0.1）。
    /// </summary>
    public static bool IsSlipperyGround(Vector2 worldPos)
    {
        var world = WorldGeneration.world;
        if (world == null) return false;
        var groundBlock = world.WorldToBlockPos(worldPos + new Vector2(0f, -2.6f));
        return TileCache.GetGroundHazard(groundBlock.x, groundBlock.y) == 2;
    }

    /// <summary>
    /// Fix 7.1: 世界坐标双列可站立（5格空气+2格宽通道+地面）。
    /// 供FindNearestStandable起终点修正、CanReachDirectly落点校验使用。
    /// </summary>
    private static bool IsStandableWideWorld(Vector2Int blockPos)
    {
        var world = WorldGeneration.world;
        // 地面：实心方块或Ground层碰撞体（BuildingEntity等）
        if (!IsAir(blockPos + new Vector2Int(0, -1)))
        {
            // 实心地面
        }
        else
        {
            var worldPos = world.BlockToWorldPos(blockPos + new Vector2Int(0, -1));
            if (Physics2D.OverlapPoint(worldPos, GroundMask) == null) return false;
        }
        // 本列5格空气
        for (var i = 0; i < StandingClearance; i++)
            if (!IsAir(blockPos + new Vector2Int(0, i))) return false;
        // 宽度：左列或右列同高度段全空气（碰撞体宽1.8需2格宽通道）
        var leftFit = true;
        var rightFit = true;
        for (var i = 0; i < StandingClearance; i++)
        {
            if (!IsAir(blockPos + new Vector2Int(-1, i))) leftFit = false;
            if (!IsAir(blockPos + new Vector2Int(1, i))) rightFit = false;
            if (!leftFit && !rightFit) return false;
        }
        return true;
    }

    private static bool IsAir(Vector2Int pos)
    {
        var world = WorldGeneration.world;
        if (world == null) return false;
        return world.GetBlock(pos) == 0;
    }

    private static Vector2Int FindPortalApproachAnchor(Vector2Int from, Vector2Int portal, int radius)
    {
        var approach = portal - from;
        var best = InvalidPos;
        var bestScore = float.MaxValue;
        for (var dx = -radius; dx <= radius; dx++)
        {
            for (var dy = -radius; dy <= radius; dy++)
            {
                var candidate = portal + new Vector2Int(dx, dy);
                if (!IsStandable(candidate) && !IsCrouchNavigableWorld(candidate)) continue;

                var toPortal = portal - candidate;
                // 候选必须位于来向一侧，不能穿过门户吸附到隔壁区域或平行洞室。
                if (approach.x * toPortal.x + approach.y * toPortal.y < -1) continue;
                var score = Vector2Int.Distance(candidate, portal) +
                            Vector2Int.Distance(candidate, from) * 0.05f +
                            (IsStandable(candidate) ? 0f : 0.5f);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }
        }
        return best;
    }

    private static Vector2Int FindNearestNavigable(Vector2Int center, int radius, bool allowCrouch)
    {
        if (IsStandable(center) || (allowCrouch && IsCrouchNavigableWorld(center))) return center;
        for (var r = 1; r <= radius; r++)
        {
            Vector2Int crouchFallback = InvalidPos;
            for (var dx = -r; dx <= r; dx++)
            {
                for (var dy = -r; dy <= r; dy++)
                {
                    if (Mathf.Abs(dx) != r && Mathf.Abs(dy) != r) continue;
                    var pos = center + new Vector2Int(dx, dy);
                    if (IsStandable(pos)) return pos;
                    if (allowCrouch && crouchFallback == InvalidPos && IsCrouchNavigableWorld(pos))
                        crouchFallback = pos;
                }
            }
            if (crouchFallback != InvalidPos) return crouchFallback;
        }
        return InvalidPos;
    }

    private static bool IsCrouchNavigableWorld(Vector2Int blockPos)
    {
        if (WorldGeneration.world == null || IsAir(blockPos + Vector2Int.down)) return false;
        for (var i = 0; i < CrouchClearance; i++)
            if (!IsAir(blockPos + new Vector2Int(0, i))) return false;
        var leftFit = true;
        var rightFit = true;
        for (var i = 0; i < CrouchClearance; i++)
        {
            if (!IsAir(blockPos + new Vector2Int(-1, i))) leftFit = false;
            if (!IsAir(blockPos + new Vector2Int(1, i))) rightFit = false;
        }
        return leftFit || rightFit;
    }

    private const float StandableToBodyCenterY = 2f;

    /// <summary>Body.transform.position（碰撞体中心）转脚下第一格空气的方块坐标。</summary>
    public static Vector2Int BodyCenterToStandableBlock(Vector2 bodyCenter)
    {
        var world = WorldGeneration.world;
        return world.WorldToBlockPos(bodyCenter - Vector2.up * StandableToBodyCenterY);
    }

    /// <summary>脚下第一格空气的方块坐标转站立 Body 中心。</summary>
    public static Vector2 StandableBlockToBodyCenter(Vector2Int block)
    {
        var world = WorldGeneration.world;
        return world.BlockToWorldPos(block) + Vector2.up * StandableToBodyCenterY;
    }

    /// <summary>v2架构: 公开的世界坐标可站立点修正（输入输出均为 Body 中心坐标）。</summary>
    public static bool TryFindStandableNear(Vector2 worldPos, int radius, out Vector2 result)
    {
        result = default;
        var world = WorldGeneration.world;
        if (world == null) return false;
        var block = FindNearestNavigable(BodyCenterToStandableBlock(worldPos), radius, allowCrouch: false);
        if (block == InvalidPos) return false;
        result = StandableBlockToBodyCenter(block);
        return true;
    }

    private static int HashPos(Vector2Int pos) => pos.x * 73856093 ^ pos.y * 19349663;

    // ─── v2架构: 寻路失败负缓存（修每帧全量寻路的性能炸弹） ───
    // FindPath失败后IsFinished恒true会导致上层每帧重试，蜂窝世界中失败是常态 →
    // 失败结果缓存3s，期间直接返回空；地形变化时InvalidateRegion连带清除。
    private static readonly Dictionary<(int, int), NegativeEntry> _negCache = new();
    private const float NegativeCacheTtl = 3f;

    private readonly struct NegativeEntry
    {
        public readonly Vector2Int From;
        public readonly Vector2Int To;
        public readonly float Time;
        public NegativeEntry(Vector2Int from, Vector2Int to, float time) { From = from; To = to; Time = time; }
    }

    // ─── v2架构: 全图构建帧预算（多NPC同帧repath不再叠加卡顿） ───
    // 每帧至多1个NPC执行完整建图+A*，其余下帧重试（缓存/负缓存命中不消耗预算）。
    private static int _budgetFrame = -1;
    private static int _budgetUsed;
    private const int MaxGraphBuildsPerFrame = 1;

    /// <summary>上次FindPath是否因帧预算不足而未执行（上层据此下帧重试，不计入失败次数）。</summary>
    public static bool LastFindPathBudgetLimited { get; private set; }

    /// <summary>上次FindPath是否命中已有失败缓存（不是一次新的搜索失败）。</summary>
    public static bool LastFindPathCachedFailure { get; private set; }

    private static bool TryAcquireBudget()
    {
        if (Time.frameCount != _budgetFrame) { _budgetFrame = Time.frameCount; _budgetUsed = 0; }
        if (_budgetUsed >= MaxGraphBuildsPerFrame) return false;
        _budgetUsed++;
        return true;
    }

    // ─── LRU缓存管理 ───

    private static bool TryGetCached((int, int) key, Vector2Int start, Vector2Int goal, out List<PathStep> path)
    {
        // Fix 8.8: 哈希冲突校验 - key相同但实际起终点不同视为未命中
        if (_pathCache.TryGetValue(key, out var entry) && entry.Start == start && entry.Goal == goal)
        {
            _lruOrder.Remove(_lruNodes[key]);
            _lruOrder.AddFirst(_lruNodes[key]);
            path = entry.Path;
            return true;
        }
        path = null!;
        return false;
    }

    private static void AddToCache((int, int) key, Vector2Int start, Vector2Int goal, List<PathStep> path)
    {
        // Fix 8.8: 已存在同key（哈希冲突或重复写入）-> 覆盖并复用LRU节点，避免_lruOrder重复节点
        if (_lruNodes.TryGetValue(key, out var existing))
        {
            _lruOrder.Remove(existing);
            _lruOrder.AddFirst(existing);
            _pathCache[key] = new CachedPath(start, goal, new List<PathStep>(path));
            return;
        }

        if (_pathCache.Count >= MaxCacheEntries)
        {
            var oldest = _lruOrder.Last!;
            _pathCache.Remove(oldest.Value);
            _lruNodes.Remove(oldest.Value);
            _lruOrder.RemoveLast();
        }

        var node = new LinkedListNode<(int, int)>(key);
        _lruOrder.AddFirst(node);
        _lruNodes[key] = node;
        _pathCache[key] = new CachedPath(start, goal, new List<PathStep>(path));
    }

    private static void ClearPathCacheOnly()
    {
        _pathCache.Clear();
        _lruNodes.Clear();
        _lruOrder.Clear();
    }

    /// <summary>清除路径缓存（地形变化时调用）。</summary>
    public static void ClearCache()
    {
        ClearPathCacheOnly();
        _negCache.Clear();
        _disabledEdges.Clear();
    }

    /// <summary>Fix 5.1: 标记方块变化区域为dirty，清除路径缓存。由TerrainPatch调用。
    /// v2架构: 连带清除负缓存（地形变化可能使原不可达目标变为可达）。</summary>
    public static void InvalidateRegion(int blockX, int blockY)
    {
        TileCache.Invalidate(blockX, blockY);
        RegionGraph.Invalidate(blockX, blockY);
        _negCache.Clear();
    }

    /// <summary>Fix 5.1: 清除所有缓存（TileCache+RegionGraph+路径缓存+负缓存），场景卸载时调用。</summary>
    public static void ClearAllCaches()
    {
        TileCache.ClearAll();
        RegionGraph.ClearAll();
        ClearCache();
    }

    // ─── 内部类型 ───

    private readonly struct PathNode
    {
        public readonly int Pos;
        public readonly float FScore;
        public PathNode(int pos, float fScore) { Pos = pos; FScore = fScore; }
    }

    private sealed class PriorityQueue
    {
        private readonly List<PathNode> _data = new();
        public int Count => _data.Count;

        public void Enqueue(PathNode item)
        {
            _data.Add(item);
            var ci = _data.Count - 1;
            while (ci > 0)
            {
                var pi = (ci - 1) / 2;
                if (_data[ci].FScore >= _data[pi].FScore) break;
                (_data[ci], _data[pi]) = (_data[pi], _data[ci]);
                ci = pi;
            }
        }

        public PathNode Dequeue()
        {
            var front = _data[0];
            _data[0] = _data[_data.Count - 1];
            _data.RemoveAt(_data.Count - 1);
            var ci = 0;
            while (true)
            {
                var left = ci * 2 + 1;
                if (left >= _data.Count) break;
                var right = left + 1;
                var min = left;
                if (right < _data.Count && _data[right].FScore < _data[left].FScore)
                    min = right;
                if (_data[ci].FScore <= _data[min].FScore) break;
                (_data[ci], _data[min]) = (_data[min], _data[ci]);
                ci = min;
            }
            return front;
        }
    }
}

// ─── 路径步骤与动作枚举 ───

public enum PathAction { Walk, Stand, Jump, Drop, WallClimb, Crouch, Climb, Bounce }

public readonly struct PathStep
{
    public readonly Vector2 Position;
    public readonly PathAction Action;
    public PathStep(Vector2 pos, PathAction action) { Position = pos; Action = action; }
}

// ─── 路点图数据结构 ───

internal enum WaypointStance { Grounded, Crouched }

internal sealed class WaypointGraph
{
    public readonly List<WaypointNode> Nodes = new();
    public readonly Dictionary<int, List<WaypointEdge>> Edges = new();
    public int StartIdx = -1;
    public int GoalIdx = -1;

    public int AddNode(Vector2Int blockPos, WaypointStance stance = WaypointStance.Grounded)
    {
        for (var i = 0; i < Nodes.Count; i++)
            if (Nodes[i].BlockPos == blockPos && Nodes[i].Stance == stance) return i;
        Nodes.Add(new WaypointNode(blockPos, stance));
        return Nodes.Count - 1;
    }

    public void AddEdge(int from, int to, PathAction action, float cost)
    {
        if (!Edges.TryGetValue(from, out var list))
        {
            list = new List<WaypointEdge>();
            Edges[from] = list;
        }
        foreach (var e in list)
            if (e.Target == to && e.Action == action) return;
        list.Add(new WaypointEdge(to, action, cost));
    }

    public PathAction GetEdgeAction(int from, int to)
    {
        if (Edges.TryGetValue(from, out var list))
            foreach (var e in list)
                if (e.Target == to) return e.Action;
        return PathAction.Walk;
    }

    public int FindNearest(Vector2Int pos, WaypointStance stance = WaypointStance.Grounded)
    {
        var bestIdx = -1;
        var bestDist = float.MaxValue;
        for (var i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Stance != stance) continue;
            var d = Vector2Int.Distance(Nodes[i].BlockPos, pos);
            if (d < bestDist) { bestDist = d; bestIdx = i; }
        }
        return bestIdx;
    }
}

internal readonly struct WaypointNode
{
    public readonly Vector2Int BlockPos;
    public readonly WaypointStance Stance;
    public WaypointNode(Vector2Int pos, WaypointStance stance)
    {
        BlockPos = pos;
        Stance = stance;
    }
}

internal readonly struct WaypointEdge
{
    public readonly int Target;
    public readonly PathAction Action;
    public readonly float Cost;
    public WaypointEdge(int target, PathAction action, float cost)
    { Target = target; Action = action; Cost = cost; }
}

// ─── 路径跟随器（优化：Physics2D节流 + 缓存墙壁检查） ───

/// <summary>
/// 路径跟随器：沿PathStep列表移动NPC。
/// 性能优化：探路射线每3帧1次、墙壁检查缓存0.2s、缓存GroundMask。
/// </summary>
public sealed class NpcPathFollower
{
    private readonly Body _body;
    private readonly NpcMotor _motor;   // v2架构: L0运动层，所有移动/跳跃/蹬墙统一由其反应式执行
    private List<PathStep> _path = new();
    private int _currentIndex;
    private float _stuckTimer;
    private Vector2 _lastPos;
    private float _actionTimer;
    private Vector2 _actionStartPos;
    private const float WaypointReachDist = 1.2f;
    private const float StuckTimeout = 2.5f;
    private const float StuckTimeoutClimb = 4f;
    private const float BaseActionTime = 4f;
    private const float MaxMobilityActionTime = 12f;
    private const int MaxPositionCorrections = 3;
    private const float CrouchPreDist = 2f;   // Fix 6.4: 预蹲距离（crouchAmount lerp 6/s，达0.88需~0.35s，6格/s行走->2格）
    private const float CrouchPostDist = 2f;  // Fix 6.4: 延迟起身距离（离开低矮区后保持蹲下直到安全距离）

    // ─── Fix 8.6: NPC间避让 ───
    private float _avoidCheckTimer;
    private float _yieldTimer;
    private const float AvoidCheckInterval = 0.2f;
    private const float YieldDuration = 0.35f;
    private const float AvoidDistX = 1.6f;  // 碰撞体宽1.8，间距<1.6视为互相堵路
    private const float AvoidDistY = 3f;

    public bool IsFinished => _path.Count == 0 || _currentIndex >= _path.Count;
    public Vector2 CurrentTarget => IsFinished ? _body.transform.position : _path[_currentIndex].Position;
    public Vector2 PathEnd => IsFinished ? _body.transform.position : _path[_path.Count - 1].Position;
    public PathAction CurrentAction => IsFinished ? PathAction.Walk : _path[_currentIndex].Action;
    public bool IsCommittedMobilityAction => !IsFinished &&
        CurrentAction is PathAction.Jump or PathAction.Drop or PathAction.WallClimb or PathAction.Climb or PathAction.Bounce;
    public int RemainingWaypoints => Mathf.Max(0, _path.Count - _currentIndex);
    public bool ForceRepath { get; private set; }  // Fix 6.2: 卡住且位置修正策略耗尽时请求强制重寻路
    public void ClearForceRepath() => ForceRepath = false;

    // ─── Fix 7.5: 碰撞体尺寸缓存（位置修正OverlapBox验证用） ───
    private readonly Vector2 _colSize;
    private readonly Vector2 _colOffset;  // bounds.center - transform.position

    public NpcPathFollower(Body body)
    {
        _body = body;
        _motor = new NpcMotor(body);
        _colSize = new Vector2(1.6f, 5.0f);  // 运行时日志确认值（origColSize）
        // 枢轴约定：transform.position = 碰撞体中心（col.offset站立时≈0）。
        // 不可用 col.bounds 捕获：克隆预制体激活前 bounds 是陈旧值（实测全部NPC
        // bounds.center=(0,-85)），位置修正盒体验证会查到百里之外恒失败。
        _colOffset = Vector2.zero;
    }

    public void SetPath(List<PathStep> path)
    {
        _path = RemoveShortWalkLoops(path ?? new List<PathStep>());
        _currentIndex = 0;
        _actionTimer = 0f;
        _stuckTimer = 0f;
        _correctionCount = 0;
        _lastPos = _body.transform.position;
        _actionStartPos = _lastPos;
        ForceRepath = false;
        _motor.Reset();
    }

    private static List<PathStep> RemoveShortWalkLoops(List<PathStep> source)
    {
        if (source.Count < 2) return source;
        var result = new List<PathStep>(source.Count);
        foreach (var step in source)
        {
            if (result.Count > 0 && step.Action == PathAction.Walk &&
                result[result.Count - 1].Action == PathAction.Walk &&
                Vector2.Distance(step.Position, result[result.Count - 1].Position) < 0.5f)
                continue;

            if (result.Count >= 2 && step.Action == PathAction.Walk &&
                result[result.Count - 1].Action == PathAction.Walk && result[result.Count - 2].Action == PathAction.Walk &&
                Vector2.Distance(step.Position, result[result.Count - 2].Position) < 1f)
            {
                result.RemoveAt(result.Count - 1);
                continue;
            }
            result.Add(step);
        }
        return result;
    }

    public void Clear()
    {
        _path.Clear();
        _currentIndex = 0;
        _actionTimer = 0f;
        _stuckTimer = 0f;
        _correctionCount = 0;
        _lastPos = _body.transform.position;
        _actionStartPos = _lastPos;
        ForceRepath = false;
        _motor.Reset();
        NpcNativeSuppressor.SetCrouchRequested(_body, false);
    }

    /// <summary>
    /// v2架构: 直扑模式驱动。绕过waypoint逻辑，直接由Motor朝世界坐标目标反应式移动
    /// （障碍跳/蹬墙/坠落保护全部生效）。供Behavior的LOS直扑与不可达协议使用。
    /// </summary>
    public MotorStatus DriveDirect(Vector2 target, float dt)
    {
        _motor.AutoCrouch = true;   // 直扑无路径语义，蹲下由Motor三段式自理
        _motor.SetDestination(target);
        return _motor.Tick(dt);
    }

    public bool Tick(float dt)
    {
        if (IsFinished)
        {
            _body.moveDir = Vector2.zero;
            NpcNativeSuppressor.SetCrouchRequested(_body, false);
            return false;
        }

        var pos = (Vector2)_body.transform.position;

        // Fix 8.6: NPC间避让（0.2s节流检测）。让行期间停下并豁免卡住检测
        _avoidCheckTimer += dt;
        if (_avoidCheckTimer >= AvoidCheckInterval)
        {
            _avoidCheckTimer = 0f;
            UpdateAvoidance(pos);
        }
        if (_yieldTimer > 0f)
        {
            _yieldTimer -= dt;
            _body.moveDir = Vector2.zero;
            _lastPos = pos;
            return true;
        }

        var step = _path[_currentIndex];
        var target = step.Position;
        var dist = Vector2.Distance(pos, target);

        // 卡住检测（Fix 7.6: 按动作期望速度设阈值，蹲行/攀爬/涉水/空中不再误判为卡住）
        _actionTimer += dt;
        var movedDist = Vector2.Distance(pos, _lastPos);
        var expectedSpeed = GetExpectedSpeed(step.Action);
        if (IsInLiquid(pos)) expectedSpeed *= 0.5f;  // 液体中移动显著减速，期望速度保守减半
        var stuckThreshold = expectedSpeed * 0.2f * dt;
        // 空中执行Jump/Drop/Bounce/WallClimb时豁免：滞空位移小属正常
        var exemptAirborne = !_body.grounded &&
            (step.Action == PathAction.Jump || step.Action == PathAction.Drop ||
             step.Action == PathAction.Bounce || step.Action == PathAction.WallClimb);

        if (!exemptAirborne && movedDist < stuckThreshold)
        {
            _stuckTimer += dt;
            var timeout = step.Action == PathAction.Climb ? StuckTimeoutClimb : StuckTimeout;
            if (_stuckTimer >= timeout)
            {
                DebugTools.NpcDbg.Log($"[PathFollower] stuck {timeout}s at {pos}, action={step.Action} wp={_currentIndex}/{_path.Count} target={target}");
                if (!TryPositionCorrection())
                {
                    FailCurrentAction(step, "STUCK");
                    return false;
                }
                _stuckTimer = 0f;
                _actionTimer = 0f;
                _lastPos = _body.transform.position;
                return true;
            }
        }
        else _stuckTimer = 0f;

        if (_actionTimer >= GetActionTimeout(step))
        {
            FailCurrentAction(step, "TIMEOUT");
            return false;
        }

        _lastPos = pos;

        // Fix 8.7: 到达半径按动作放宽 - Jump/Drop落点精度差(2.0)，Bounce弹射散布大(3.0)，
        // 避免NPC在目标点附近震荡等到超时才跳过
        if (dist < GetReachDist(step.Action))
        {
            if (step.Action == PathAction.Crouch && _body.crouchAmount < 0.85f)
            {
                ExecuteAction(step, dt);
                return true;
            }
            if (step.Action == PathAction.Stand && (!HasStandingClearance(pos) || _body.crouchAmount > 0.15f))
            {
                ExecuteAction(step, dt);
                return true;
            }
            if (step.Action == PathAction.Climb && _body.currentClimbable != null && TryJumpFromRope(pos))
                return true;

            AdvanceWaypoint();
            if (IsFinished) { _body.moveDir = Vector2.zero; return false; }
            step = _path[_currentIndex];
            target = step.Position;
            _actionTimer = 0f;
            _actionStartPos = pos;
        }

        ExecuteAction(step, dt);

        return true;
    }

    /// <summary>Fix 8.7: 到达半径按动作类型放宽。Walk/Crouch/Climb保持1.2精确到达。</summary>
    private static float GetReachDist(PathAction action)
    {
        return action switch
        {
            PathAction.Jump or PathAction.Drop => 2.0f,
            PathAction.Bounce => 3.0f,
            PathAction.WallClimb => 1.5f,
            _ => WaypointReachDist,
        };
    }

    /// <summary>
    /// Fix 8.6: NPC间轻量避让。前进方向近距离内有其他NPC时，InstanceID大者（低优先级）暂停让行，
    /// 小者继续通行 - 同向时后者让前者拉开间距，对向时双方互见由ID打破对称，
    /// 避免2格宽走廊（碰撞体宽1.8无法交错）内双向顶死。
    /// </summary>
    private void UpdateAvoidance(Vector2 pos)
    {
        if (!IsFinished && _path[_currentIndex].Action is not (PathAction.Walk or PathAction.Crouch))
        {
            _yieldTimer = 0f;
            return;
        }

        var moveX = _body.moveDir.x;
        var myId = _body.GetInstanceID();
        foreach (var ctrl in NpcController.Instances)
        {
            if (ctrl == null || !ctrl.IsAlive) continue;
            var other = ctrl.Body;
            if (other == null || other == _body) continue;

            var op = (Vector2)other.transform.position;
            if (Mathf.Abs(op.y - pos.y) > AvoidDistY) continue;
            var dx = op.x - pos.x;
            if (Mathf.Abs(dx) >= AvoidDistX) continue;

            // 只避让前进方向上的NPC；静止时任意方向都算前方
            if (Mathf.Abs(moveX) >= 0.1f && Mathf.Sign(dx) != Mathf.Sign(moveX)) continue;

            if (myId > other.GetInstanceID())
                _yieldTimer = YieldDuration;
            break;
        }
    }

    private void ExecuteAction(PathStep step, float dt)
    {
        var pos = (Vector2)_body.transform.position;
        var target = step.Position;
        var dir = target - pos;
        var horizontalDir = Mathf.Sign(dir.x);
        if (horizontalDir == 0f) horizontalDir = 1f;

        // Fix 6.4: 智能蹲下管理 - 预蹲+延迟起身，确保crouchAmount有足够渐变时间
        // 游戏原生crouchAmount lerp速率6/s，达0.88（通过3格通道）需~0.35s，NPC约6格/s行走 -> 需2格预蹲
        var standingClearance = HasStandingClearance(pos);
        var wantsCrouch = step.Action != PathAction.Stand &&
                          (step.Action == PathAction.Crouch || !standingClearance);
        // 预蹲/延迟起身属于地面姿态过渡；真实头顶净空不足时，无论路点语义都保持蹲姿。
        if (step.Action == PathAction.Walk)
        {
            if (_currentIndex + 1 < _path.Count && _path[_currentIndex + 1].Action == PathAction.Crouch)
            {
                var distToCrouch = Vector2.Distance(pos, _path[_currentIndex + 1].Position);
                if (distToCrouch <= CrouchPreDist)
                    wantsCrouch = true;
            }
            if (!wantsCrouch && _currentIndex > 0 && _path[_currentIndex - 1].Action == PathAction.Crouch)
            {
                var distFromCrouch = Vector2.Distance(pos, _path[_currentIndex - 1].Position);
                if (distFromCrouch <= CrouchPostDist)
                    wantsCrouch = true;
            }
        }
        NpcNativeSuppressor.SetCrouchRequested(_body, wantsCrouch);

        var mobilityAction = step.Action is PathAction.Jump or PathAction.WallClimb or PathAction.Drop or PathAction.Bounce;
        if (mobilityAction && standingClearance && _body.grounded && _body.crouchAmount > 0.3f)
        {
            // Postfix已收到取消蹲下请求；原生碰撞体以6/s恢复。站稳后再交给Motor起跳，
            // 避免蹲姿碰撞体尚未恢复时向墙内起跳或被canJump门控吞掉。
            _body.moveDir = Vector2.zero;
            _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
            DebugTools.NpcDbg.LogThrottled($"stand-jump-{_body.GetInstanceID()}", 0.5f,
                $"[PathFollower] stand before {step.Action} crouch={_body.crouchAmount:F2} pos={pos} target={target}");
            return;
        }

        // v2架构: Walk/Jump/Drop/WallClimb/Crouch 统一由Motor反应式执行。
        // Motor根据目标相对方位自动选择：平走/障碍跳/跨隙跳/上跳/空中蹬墙/翻越前压/坠落保护。
        // 仅Climb（原生攀爬状态机）与Bounce（弹射只需水平走位）保留专用执行。
        switch (step.Action)
        {
            case PathAction.Climb:
                ExecuteClimb(horizontalDir, pos, target);
                break;
            case PathAction.Bounce:
                ExecuteBounce(horizontalDir, pos, target);
                break;
            case PathAction.Stand:
                _body.moveDir = Vector2.zero;
                break;
            default:
                _motor.AutoCrouch = false;  // 路径跟随：蹲下由Crouch路点语义+预蹲逻辑管理
                _motor.SetDestination(target);
                _motor.Tick(dt);
                break;
        }
    }

    private float GetActionTimeout(PathStep step)
    {
        var distance = Vector2.Distance(_actionStartPos, step.Position);
        return step.Action switch
        {
            PathAction.Climb => Mathf.Clamp(distance / 3.0f + 2f, BaseActionTime, MaxMobilityActionTime),
            PathAction.WallClimb => Mathf.Clamp(Mathf.Abs(step.Position.y - _actionStartPos.y) / 1.2f + 2f,
                BaseActionTime, MaxMobilityActionTime),
            PathAction.Bounce => Mathf.Clamp(distance / 5f + 3f, BaseActionTime, 8f),
            _ => BaseActionTime,
        };
    }

    /// <summary>
    /// Fix 7.6: 按动作类型返回期望移动速度（格/s），用于卡住检测阈值。
    /// 蹲行速度减半（游戏原生actualMaxSpeed*0.5）、攀爬~3.3、蹬墙慢速。
    /// </summary>
    private float GetExpectedSpeed(PathAction action)
    {
        var maxSpeed = Mathf.Max(_body.actualMaxSpeed, 1f);
        return action switch
        {
            PathAction.Walk => maxSpeed,
            PathAction.Crouch => maxSpeed * 0.5f,
            PathAction.Climb => 3.3f,
            PathAction.WallClimb => 1.0f,
            PathAction.Jump => maxSpeed * 0.8f,
            PathAction.Drop => maxSpeed * 0.8f,
            PathAction.Bounce => maxSpeed,
            _ => maxSpeed,
        };
    }

    /// <summary>Fix 7.6: 检查所在格是否有液体（FluidManager.GetLiquid本身O(1)）。</summary>
    private static bool IsInLiquid(Vector2 pos)
    {
        var world = WorldGeneration.world;
        var fm = FluidManager.main;
        if (world == null || fm == null) return false;
        var bp = world.WorldToBlockPos(pos);
        return fm.GetLiquid(bp.x, bp.y) != 0;
    }

    private bool TryJumpFromRope(Vector2 pos)
    {
        if (_currentIndex + 1 >= _path.Count) return false;
        var exitTarget = _path[_currentIndex + 1].Position;
        var exitDir = Mathf.Sign(exitTarget.x - pos.x);
        if (exitDir == 0f) exitDir = Mathf.Sign(_body.moveDir.x);
        if (exitDir == 0f) exitDir = 1f;

        try { _body.StopClimbing(); } catch { }
        try { _body.Jump(); } catch { }
        if (_body.rb != null)
        {
            var horizontalSpeed = Mathf.Max(4f, _body.actualMaxSpeed * 0.75f);
            _body.rb.velocity = new Vector2(exitDir * horizontalSpeed, _body.jumpSpeed);
        }
        _body.moveDir = new Vector2(exitDir, 0f);
        _body.targetLookPos = new Vector3(exitTarget.x, exitTarget.y, 0f);
        AdvanceWaypoint();
        _actionTimer = 0f;
        _actionStartPos = pos;
        _stuckTimer = 0f;
        DebugTools.NpcDbg.Log($"[PathFollower] rope exit jump dir={exitDir} pos={pos} target={exitTarget}");
        return true;
    }

    /// <summary>
    /// Fix 4.1: 攀爬绳执行。
    /// currentClimbable==null时：设moveDir.y>0.5触发原生StartClimbing（Body.cs:3299）
    /// currentClimbable!=null时：设moveDir.y=1，原生攀爬物理自动上升
    /// </summary>
    private void ExecuteClimb(float horizontalDir, Vector2 pos, Vector2 target)
    {
        if (_body.currentClimbable != null)
        {
            // 已抓绳：持续向上攀爬
            _body.moveDir = new Vector2(0f, 1f);
        }
        else
        {
            // 未抓绳：朝最近绳索移动并向上，触发原生StartClimbing
            var climbable = Climbable.GetClosestClimbable(pos);
            if (climbable != null)
            {
                var climbablePos = climbable.bounds.ClosestPoint(pos);
                var dirToClimbable = Mathf.Sign(climbablePos.x - pos.x);
                if (dirToClimbable == 0f) dirToClimbable = horizontalDir;
                _body.moveDir = new Vector2(dirToClimbable, 1f);
            }
            else
            {
                // 附近无绳索，朝目标方向移动并向上
                _body.moveDir = new Vector2(horizontalDir, 1f);
            }
        }
        _body.targetLookPos = new Vector3(target.x, target.y, 0f);
    }

    /// <summary>
    /// Fix 4.7: 弹射地形执行。
    /// NPC走上垫子/菇时原生OnCollisionEnter2D/OnTriggerEnter2D自动弹射（y=65或50-70）。
    /// 地面时朝目标方向移动（走到垫子上触发弹射），空中时继续水平移动控制落点。
    /// </summary>
    private void ExecuteBounce(float horizontalDir, Vector2 pos, Vector2 target)
    {
        _body.moveDir = new Vector2(horizontalDir, 0f);
        _body.targetLookPos = new Vector3(target.x, target.y, 0f);
    }

    /// <summary>
    /// Fix 7.5: 碰撞盒体验证 - 传送目的地整个身体盒无Ground碰撞才可移动。
    /// 防止反复上移穿透天花板/楼板、宽体NPC被送进墙里。收缩10%避免边缘误触。
    /// </summary>
    private bool HasStandingClearance(Vector2 bodyPos)
    {
        var size = _colSize * 0.9f;
        var center = bodyPos + _colOffset;
        return Physics2D.OverlapBox(center, size, 0f, NpcPathfinder.GroundMask) == null;
    }

    private bool IsCorrectionTargetFree(Vector2 targetPos)
    {
        var size = _colSize;
        if (_body.crouchAmount > 0.5f) size.y *= 0.5f;  // 蹲下碰撞体高度减半（游戏原生行为）
        size *= 0.9f;
        var center = targetPos + _colOffset;
        return Physics2D.OverlapBox(center, size, 0f, NpcPathfinder.GroundMask) == null;
    }

    /// <summary>Fix 7.5: 梯度探测候选位置，传送到第一个盒体空闲位置，全部失败返回false。</summary>
    private bool TryTeleportToFree(Vector2 pos, float[] offsets, bool vertical, string tag)
    {
        foreach (var offset in offsets)
        {
            var candidate = vertical
                ? pos + new Vector2(0f, offset)
                : pos + new Vector2(offset, 0f);
            if (!IsCorrectionTargetFree(candidate)) continue;
            _body.transform.position = new Vector3(candidate.x, candidate.y, _body.transform.position.z);
            _correctionCount++;
            Plugin.Log.LogInfo($"[NpcPathFollower] Position correction #{_correctionCount}: {tag} {offset} at {pos}");
            return true;
        }
        return false;
    }

    private static readonly float[] LiftOffsets = { 0.5f, 1.0f, 1.5f };
    private static readonly float[] BackOffsets = { 1.0f, 1.5f, 2.0f };

    private int _correctionCount;
    private bool TryPositionCorrection()
    {
        if (_correctionCount >= MaxPositionCorrections)
        {
            Plugin.Log.LogInfo($"[NpcPathFollower] All corrections exhausted at {_body.transform.position}");
            return false;
        }

        var pos = (Vector2)_body.transform.position;
        var mask = NpcPathfinder.GroundMask;

        var hasStandingClearance = HasStandingClearance(pos);
        // 只在完整站立空间中允许向上纠正；低洞里上移会把身体顶进天花板并形成循环。
        var overlap = Physics2D.OverlapPoint(pos, mask);
        if (hasStandingClearance && overlap != null && TryTeleportToFree(pos, LiftOffsets, true, "moved up"))
            return true;

        var right = Physics2D.Raycast(pos, Vector2.right, 0.4f, mask);
        var left = Physics2D.Raycast(pos, Vector2.left, 0.4f, mask);
        if (hasStandingClearance && right && left && TryTeleportToFree(pos, LiftOffsets, true, "squeezed out"))
            return true;

        // Fix 6.2 策略3：后退脱困 - 反方向梯度后退1.0/1.5/2.0格（Fix 7.5: 目的地盒体验证）
        var moveDirX = _body.moveDir.x;
        var backDir = Mathf.Abs(moveDirX) > 0.01f ? -Mathf.Sign(moveDirX) : -1f;
        var backOffsets = new float[BackOffsets.Length];
        for (var i = 0; i < BackOffsets.Length; i++) backOffsets[i] = BackOffsets[i] * backDir;
        if (TryTeleportToFree(pos, backOffsets, false, "backed up"))
            return true;

        Plugin.Log.LogInfo($"[NpcPathFollower] All correction candidates blocked at {pos}");
        return false;
    }

    private void FailCurrentAction(PathStep step, string reason)
    {
        var from = _currentIndex > 0 ? _path[_currentIndex - 1].Position : (Vector2)_body.transform.position;
        NpcPathfinder.DisableEdgeTemporarily(from, step.Position, step.Action);
        ForceRepath = true;
        _body.moveDir = Vector2.zero;
        _motor.Stop();
        DebugTools.NpcDbg.Log($"[PathFollower] action failed reason={reason} action={step.Action} from={from} target={step.Position}");
    }

    private void AdvanceWaypoint()
    {
        // Fix 4.1: 离开Climb路点时释放攀爬绳
        if (_currentIndex < _path.Count && _path[_currentIndex].Action == PathAction.Climb)
        {
            if (_body.currentClimbable != null)
                _body.StopClimbing();
        }

        _currentIndex++;
        _actionTimer = 0f;
        _correctionCount = 0;
        _motor.Reset(); // 新waypoint重置Motor反应状态（蹬墙/跳跃抑制/墙壁缓存）

        // Fix 5.4: Walk段路径平滑 - 跳过LOS可达的中间路点
        TryStringPull();
    }

    /// <summary>
    /// Fix 5.4: Walk段路径平滑（String Pulling）。
    /// 从当前Walk路点向前看最多6个连续Walk路点，跳过LOS可达的中间路点，
    /// 消除直线平台上的Z字形移动。仅在AdvanceWaypoint时调用，非每帧。
    /// 仅平滑Walk段，不平滑Crouch段（蹲下段需精确控制）。
    /// </summary>
    private void TryStringPull()
    {
        if (_currentIndex >= _path.Count) return;
        if (_path[_currentIndex].Action != PathAction.Walk) return;

        var pos = (Vector2)_body.transform.position;
        var bestSkip = _currentIndex;
        const int maxLookAhead = 6;

        for (var i = _currentIndex + 1; i < _path.Count && i <= _currentIndex + maxLookAhead; i++)
        {
            if (_path[i].Action != PathAction.Walk) break;
            if (Mathf.Abs(_path[i].Position.y - pos.y) > 1.5f) break;
            if (!NpcPathfinder.HasLineOfSight(pos, _path[i].Position)) break;
            bestSkip = i;
        }

        if (bestSkip > _currentIndex)
        {
            _currentIndex = bestSkip;
            _actionTimer = 0f;
            _correctionCount = 0;
        }
    }
}
