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
    // v4: 10 -> 36。反编译Body.OnCollisionEnter2D:2273：坠落Ragdoll阈值是
    // max(actualJumpSpeed*2, jumpSpeed*1.5)=52格/s（对应自由落体约138格），
    // 36格落差落地速度仅~26.6（≈jumpSpeed，Limb.ImpactDamage的伤害阈值），安全。
    // 注意：该常量只有在 v4.2 修好 CanDropBetween 的"起点列=站立平台"缺陷后
    // 才真正生效——旧版下落检查恒 false，改数值不会产生任何下落边。
    private const int MaxFallDepth = 36;
    // v4: 深落差兜底。超过MaxFallDepth但仍需跟随（玩家在深坑/竖井底部）时，
    // 允许建立带惩罚的Drop边（落地速度仍远低于Ragdoll阈值），
    // 保证"玩家下去的地方NPC也能跟"，而不是站在崖边发呆。
    private const int DeepFallMaxDepth = 96;
    // v5: 12 -> 30。CanWallClimbBetween 本身就是"整段路径级"检查（起点上方逐格
    // 身体列空气 + 墙列实心率≥60%/连续空腔≤1 + 落点平台），旧值12只是历史上的人为
    // 上限，导致13格以上的墙/竖井规划不出上行边（日志 astar-null/UNREACHABLE 全是
    // "目标在上方dy=17~24"）。上限与执行层动作超时（|dy|/1.2+2 封顶30s）对齐。
    private const int MaxWallClimbHeight = 30;
    // 复合动作（JumpWallClimb = 起跳+蹬墙）的硬顶：跳跃段(≤MaxJumpRise) + 蹬墙段，
    // 但总高不超过执行层30s超时对应的可完成高度。
    private const int MaxWallClimbCompound = 40;
    private const int MaxBounceHeight = 50;     // Fix 4.7: 弹射地形最大上升高度（y=65可达215格，实用上限50）
    private const int MaxSearchNodes = 800;
    private const int MaxScanRadius = 30;
    private const int MaxEdgeDistance = 8;      // 最大边水平距离（格）
    // v4: 跳跃窗口上限。真实jumpSpeed=26 -> 单跳理论~34格（gravityScale=1）。
    // v4.4: 12 -> 20。日志剩余astar-null全部是"目标在上方dy=8~24"，旧上限12
    // 让13~20格的上跳规划不出来（这类地形玩家一跳就上去）。轨迹盒体扫掠
    // （TrajectoryClearBlocks，12个采样点×5格净空）会拒绝撞天花板的跳跃，
    // 执行层CutJumpIfLowCeiling也会按实际天花板钳制速度，故进一步提高上限是安全的。
    private const int MaxJumpRise = 20;
    private const int MaxJumpArcSamples = 12;    // 跳跃弧线采样点数（v4: 8->12，高抛物线更少漏检）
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
    // v5.7: key 增加 body 能力档。跳跃/移动能力不同的 NPC 不能复用同一份路径
    // （受伤 NPC 拿到健康 NPC 的跳跃边会在执行层反复失败）。
    private static readonly LinkedList<(int, int, int)> _lruOrder = new();
    private static readonly Dictionary<(int, int, int), LinkedListNode<(int, int, int)>> _lruNodes = new();
    // Fix 8.8: 缓存值携带实际起终点，哈希冲突时校验，防止串路径
    private static readonly Dictionary<(int, int, int), CachedPath> _pathCache = new();
    private const int MaxCacheEntries = 64;
    private const float DisabledEdgeTtl = 8f;
    private static readonly Dictionary<DisabledEdgeKey, float> _disabledEdges = new();
    private static readonly Dictionary<DisabledEdgeKey, int> _edgeFailCounts = new();  // v2.4: 禁边TTL升级计数
    private static readonly Dictionary<DisabledEdgeKey, float> _edgeLastFail = new();  // v5.7: 失败计数衰减

    private readonly struct DisabledEdgeKey : System.IEquatable<DisabledEdgeKey>
    {
        public readonly Vector2Int From;
        public readonly Vector2Int To;
        public readonly PathAction Action;
        /// <summary>v5.7: 失败者 Body 实例 id（0=全局）。禁边按 NPC 隔离，
        /// 避免一个 NPC 被另一个 NPC/移动障碍堵住后把所有 NPC 的可行边一起废掉。</summary>
        public readonly int Owner;
        public DisabledEdgeKey(Vector2Int from, Vector2Int to, PathAction action, int owner = 0)
        { From = from; To = to; Action = action; Owner = owner; }

        public bool Equals(DisabledEdgeKey other)
            => From == other.From && To == other.To && Action == other.Action && Owner == other.Owner;
        public override bool Equals(object? obj) => obj is DisabledEdgeKey other && Equals(other);
        public override int GetHashCode()
            => ((From.GetHashCode() * 397) ^ To.GetHashCode()) * 397 ^ (int)Action * 31 ^ Owner;
    }

    private sealed class CachedPath
    {
        public readonly Vector2Int Start;
        public readonly Vector2Int Goal;
        public readonly int BodyHash;
        public readonly List<PathStep> Path;
        public CachedPath(Vector2Int start, Vector2Int goal, int bodyHash, List<PathStep> path)
        { Start = start; Goal = goal; BodyHash = bodyHash; Path = path; }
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
        private const int MaxBfsIterations = 6000;   // v5.7: 2000 在 32x32 region 大洞穴链上会提前耗尽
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

            // 2. flood fill分组。v3: 从"1格空气4邻域"升级为"身体可通过"连通：
            // 水平/垂直邻格只有在两格都满足 2列宽×3格高（蹲行最小截面）时才合并。
            // 旧版会把1格窄缝也flood成同一组 -> RegionGraph误判可达 -> relay指向
            // 身体根本过不去的portal -> 反复astar-null。跳/坠/蹬墙只是截面之间
            // 的连接方式，任何物理通道本身至少要有2×3的截面。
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
                    var wx = baseX + cx;
                    var wy = baseY + cy;
                    // 4邻域（身体截面感知）
                    if (cx > 0 && data.CellGroup[cur - 1] == -2 && CanStepHorizontal(wx, wy, -1))
                    { data.CellGroup[cur - 1] = group; queue.Enqueue(cur - 1); }
                    if (cx < RSize - 1 && data.CellGroup[cur + 1] == -2 && CanStepHorizontal(wx, wy, 1))
                    { data.CellGroup[cur + 1] = group; queue.Enqueue(cur + 1); }
                    if (cy > 0 && data.CellGroup[cur - RSize] == -2 && CanStepVertical(wx, wy, -1))
                    { data.CellGroup[cur - RSize] = group; queue.Enqueue(cur - RSize); }
                    if (cy < RSize - 1 && data.CellGroup[cur + RSize] == -2 && CanStepVertical(wx, wy, 1))
                    { data.CellGroup[cur + RSize] = group; queue.Enqueue(cur + RSize); }
                }
                group++;
            }

            // v3 body-aware helper：local函数捕获baseX/baseY
            bool ColumnAir(int x, int y)
            {
                return !TileCache.GetSolid(x, y) && !TileCache.GetSolid(x, y + 1) && !TileCache.GetSolid(x, y + 2);
            }
            bool IsBodyPassable(int x, int y)
                => ColumnAir(x, y) && (ColumnAir(x - 1, y) || ColumnAir(x + 1, y));
            bool CanStepHorizontal(int x, int y, int dx)
                => IsBodyPassable(x, y) && IsBodyPassable(x + dx, y);
            bool CanStepVertical(int x, int y, int dy)
                => IsBodyPassable(x, y) && IsBodyPassable(x, y + dy);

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

        /// <summary>
        /// 竖直边界portal提取：扫描(colA, colB)两列均满足2列宽×3格高截面（蹲行最小截面）
        /// 的连续段，段高≥PortalMinVerticalRun。v3起不再把只有1格宽/2格高的小孔当portal。
        /// </summary>
        private static void ExtractVerticalPortals(RegionData data, int ry, int colA, int colB)
        {
            var baseY = ry * RSize;
            var runStart = -1;
            for (var y = 0; y <= RSize; y++)
            {
                var open = y < RSize
                    && ColumnAirAt(colA, baseY + y)
                    && ColumnAirAt(colB, baseY + y);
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
                // v5.7: 旧版只查两行空气，2 行高但上方无头空间的缝隙也会被当成 portal；
                // 至少要求 rowA 起 3 格身体净空（蹲行最小截面）。
                var open = x < RSize
                    && !TileCache.GetSolid(baseX + x, rowA)
                    && !TileCache.GetSolid(baseX + x, rowB)
                    && ColumnAirAt(baseX + x, rowA);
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

        private static bool ColumnAirAt(int x, int y)
            => !TileCache.GetSolid(x, y) && !TileCache.GetSolid(x, y + 1) && !TileCache.GetSolid(x, y + 2);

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
            // v2.7: 同region不同flood组不再直接判false。蜂窝洞穴同一32x32 region内
            // 两点被实心岩隔开（组号不同）但物理连通路径绕出region边界再回来很常见
            // （日志实证：(488,950)->(511,957)同region(15,29)，局部图startOut=2
            // goalIn=6却不连通，绕行60+格出界）。BFS的portal扩展本身支持这种
            // "出界绕行"（经邻region的portal状态回到(ra,ry,gb)即命中），
            // 只有BFS耗尽才是真正的物理隔绝。
            if (ra == rb && ga == gb) return true;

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
            // v2.7: 同上ComputeReachable--同region不同组不再判死，
            // 落入BFS找"出界绕行"的portal链（否则v2.6 relay兜底在此场景拿不到
            // regionPath -> astar-null -> UNREACHABLE，NPC永远CliffGuard站桩）。
            if (ra == rb && ga == gb) return new List<Vector2Int> { a, b };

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
        LastFindPathReachedGoal = false;
        var world = WorldGeneration.world;
        if (world == null) return new List<PathStep>();

        // from/to 是 Body.transform.position（碰撞体中心）；路点图节点是脚下第一格空气。
        // 站立时身体底面在中心-2.5，脚下空气格中心在地表+0.5，因此固定相差2格。
        var rawStart = BodyCenterToStandableBlock(from);
        var rawGoal = BodyCenterToStandableBlock(to);
        var bodyHash = GetBodyCapabilityHash(body);
        var ownerId = body != null ? body.GetInstanceID() : 0;
        var negKey = (HashPos(rawStart), HashPos(rawGoal), bodyHash);
        if (_negCache.TryGetValue(negKey, out var neg) && neg.From == rawStart && neg.To == rawGoal
            && neg.BodyHash == bodyHash && Time.time - neg.Time < NegativeCacheTtl)
        {
            LastFindPathCachedFailure = true;
            DebugTools.NpcDbg.LogThrottled("fp_neg", 2f, $"[FindPath] negcache hit {from}->{to}");
            return new List<PathStep>();
        }

        // 所有失败出口统一写负缓存（预算不足除外——那是"没执行"而非"无解"）
        List<PathStep> Fail(string reason)
        {
            _negCache[negKey] = new NegativeEntry(rawStart, rawGoal, bodyHash, Time.time);
            DebugTools.NpcDbg.LogThrottled($"fp_{reason}", 1f, $"[FindPath] FAIL({reason}) {from}->{to} startBlk={rawStart} goalBlk={rawGoal}");
            return new List<PathStep>();
        }

        var startBlock = FindNearestNavigable(rawStart, 5, allowCrouch: true);
        if (startBlock == InvalidPos) return Fail("start-not-navigable");
        var goalBlock = FindNearestNavigable(rawGoal, 5, allowCrouch: true);
        var goalWasProjected = goalBlock != rawGoal;
        // v2.6: goal悬绳兜底。玩家沿绳下去后悬在绳中段，goal周围5格全是空气+绳
        // -> goal-not-navigable -> pathfail x3 -> UNREACHABLE（日志实证样例）。
        // 投影到最近绳列同高度块：BuildClimbableEdges的绳中段接入会给它建
        // Climb/Drop边到绳端点（空中节点+绳可达）。
        if (goalBlock == InvalidPos)
        {
            goalBlock = ProjectOntoNearestClimbable(rawGoal);
            goalWasProjected = goalBlock != InvalidPos;
        }
        if (goalBlock == InvalidPos) return Fail("goal-not-navigable");

        var dist = Vector2Int.Distance(startBlock, goalBlock);

        // v2架构: 长距离寻路走RegionGraph（portal+floodfill真实连通性，替换假连通的CoarseNavGrid）
        var actualGoalBlock = goalBlock;
        // v5.7: 目标被投影到附近可站立/悬绳点时，末点必须保持“实际图终点”的坐标，
        // 不能替换成请求坐标 to，否则 HasCompletePath 的距离校验永远为 0。
        var actualGoalWorld = goalWasProjected ? StandableBlockToBodyCenter(goalBlock) : to;
        var isPartialPath = false;
        var usedRegionRouting = false;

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

            usedRegionRouting = true;
            if (TryGetRegionRelay(startBlock, goalBlock, out var relayBlock, out var relayWorld))
            {
                actualGoalBlock = relayBlock;
                actualGoalWorld = relayWorld;
                isPartialPath = true;
            }
        }

        // 缓存检查（仅对完整路径）
        var cacheKey = (HashPos(startBlock), HashPos(actualGoalBlock), bodyHash);
        if (!isPartialPath && TryGetCached(cacheKey, startBlock, actualGoalBlock, bodyHash, out var cached))
        {
            LastFindPathReachedGoal = true;
            return new List<PathStep>(cached);
        }

        // 长距离搜索已经申请预算；短距离仅在确认未命中缓存后申请。
        if (dist <= MaxScanRadius && !TryAcquireBudget())
        {
            LastFindPathBudgetLimited = true;
            return new List<PathStep>();
        }

        // 构建局部路点图
        var graph = BuildLocalGraph(startBlock, actualGoalBlock, body);
        var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);

        // A*搜索（v4: 支持"部分路径"——目标不可达时返回最接近目标的可达节点路径）
        var nodePath = AStarSearch(graph, graph.StartIdx, graph.GoalIdx,
            maxSpeed, jumpSpeed, ownerId, out var reachedGoal);
        if (nodePath == null && !usedRegionRouting && dist > 12)
        {
            // v2.6: 短距离直连失败兜底。直线dist<=30未走RegionGraph，但蜂窝洞穴
            // "直线20格绕行60格"很常见（日志goalIn=0样例：目标块孤立在局部图）。
            // RegionGraph有全局空气连通性，用途径portal做中继点重建图。
            // 中继成功后走到的行为层会再次repath到最终目标（partial path协议）。
            usedRegionRouting = true;
            if (TryGetRegionRelay(startBlock, goalBlock, out var relayBlock, out var relayWorld))
            {
                actualGoalBlock = relayBlock;
                actualGoalWorld = relayWorld;
                isPartialPath = true;
                graph = BuildLocalGraph(startBlock, actualGoalBlock, body);
                nodePath = AStarSearch(graph, graph.StartIdx, graph.GoalIdx,
                    maxSpeed, jumpSpeed, ownerId, out reachedGoal);
            }
        }
        // v5.7: 第一个 relay 的局部图仍不连通时，换下一个 relay 再试一次。
        if (nodePath == null && usedRegionRouting &&
            TryGetRegionRelay(startBlock, goalBlock, 1, out var relay2Block, out var relay2World))
        {
            actualGoalBlock = relay2Block;
            actualGoalWorld = relay2World;
            isPartialPath = true;
            graph = BuildLocalGraph(startBlock, actualGoalBlock, body);
            nodePath = AStarSearch(graph, graph.StartIdx, graph.GoalIdx,
                maxSpeed, jumpSpeed, ownerId, out reachedGoal);
        }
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
            // v5.3: 起点出边方向分布——直接指出"哪个方向缺边"
            // （例：只连到右侧不连左侧 -> 左侧的跳跃/下落/蹲行判定有问题）。
            var outDirs = "";
            if (so != null && so.Count > 0)
            {
                var sb = new System.Text.StringBuilder();
                var shown = 0;
                foreach (var e in so)
                {
                    if (shown++ >= 8) { sb.Append("..."); break; }
                    var nb = graph.Nodes[e.Target].BlockPos;
                    sb.Append(sb.Length > 0 ? " " : "")
                      .Append(e.Action).Append('(').Append(nb.x - startBlock.x).Append(',')
                      .Append(nb.y - startBlock.y).Append(')');
                }
                outDirs = " outDirs=[" + sb + "]";
            }
            // v5.6: 可达性诊断——从起点 BFS 能触及多少节点。用来区分两类 astar-null：
            //   reach 很小（如 <20/165）=> 起点在局部封闭区（缺边/缺节点，是建模问题）；
            //   reach 接近 nodes 但目标不可达 => 图整体连通但目标所在分量孤立（目标侧问题）。
            var reach = CountReachable(graph, graph.StartIdx);
            DebugTools.NpcDbg.LogThrottled("fp_astar", 1f,
                $"[FindPath] astar-null: nodes={graph.Nodes.Count} edges={totalEdges} startOut={startOut} goalIn={goalIn} " +
                $"reach={reach}/{graph.Nodes.Count} {startBlock}->{actualGoalBlock}{outDirs}");
            return Fail("astar-null");
        }

        // 转换为PathStep
        var result = new List<PathStep>(nodePath.Count);
        for (var i = 0; i < nodePath.Count; i++)
        {
            var node = graph.Nodes[nodePath[i].Node];
            var edge = nodePath[i].Edge;
            var action = i == 0 ? PathAction.Walk : edge.Action;
            var worldPos = StandableBlockToBodyCenter(node.BlockPos);
            var fromBlock = i == 0
                ? graph.Nodes[nodePath[0].Node].BlockPos
                : graph.Nodes[nodePath[i - 1].Node].BlockPos;
            result.Add(new PathStep(worldPos, action, fromBlock, node.BlockPos,
                edge.WallSide, edge.WallDist, edge.RopeId));
        }

        // v4: 只有真正到达目标时才把末点替换为精确世界坐标。部分路径（最近可达点）
        // 保留节点自身坐标，让NPC走到该点后由行为层重新规划，避免朝到不了的目标硬走。
        if (result.Count > 0 && reachedGoal)
        {
            var last = result[result.Count - 1];
            result[result.Count - 1] = new PathStep(actualGoalWorld, last.Action,
                last.FromBlock, last.ToBlock, last.WallSide, last.WallDist, last.RopeId);
        }
        else if (result.Count > 0)
        {
            var endNode = graph.Nodes[nodePath[nodePath.Count - 1].Node];
            var goalNode = graph.Nodes[graph.GoalIdx];
            DebugTools.NpcDbg.LogThrottled("fp_partial", 1f,
                $"[FindPath] partial path -> {endNode.BlockPos}/{endNode.Stance} (goal {goalNode.BlockPos}/{goalNode.Stance} unreachable)");
        }

        // v5.7: 只有“完整路径 + 真正到达目标”才允许 HasCompletePath 通过。
        LastFindPathReachedGoal = reachedGoal && !isPartialPath;

        // v4: 部分路径不入LRU缓存（缓存语义是"到目标的完整路径"）。
        if (!isPartialPath && reachedGoal)
            AddToCache(cacheKey, startBlock, actualGoalBlock, bodyHash, result);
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
        if (LastFindPathBudgetLimited || path.Count == 0 || !LastFindPathReachedGoal) return false;
        return Vector2.Distance(path[path.Count - 1].Position, to) <= 3f;
    }

    /// <summary>路径动作执行失败时临时禁用该有向边（兼容旧调用：全局 owner=0）。</summary>
    public static void DisableEdgeTemporarily(Vector2 from, Vector2 to, PathAction action)
        => DisableEdgeTemporarily(BodyCenterToStandableBlock(from), BodyCenterToStandableBlock(to), action, 0);

    /// <summary>v5.7: 按真实图边（block+action）和失败者 Body 禁边。</summary>
    public static void DisableEdgeTemporarily(Vector2Int from, Vector2Int to, PathAction action, int ownerId = 0)
    {
        var key = new DisabledEdgeKey(from, to, action, ownerId);
        // v2.4: 失败计数升级TTL。固定8s会形成中周期循环：失败x3->UNREACHABLE(2s复查)
        // ->禁边过期->A*又规划同一条边->再失败x3。反复失败的边按 8s->20s->45s->100s
        // 升级，封顶后基本等效永久绕行（A*会找替代路径或保持UNREACHABLE驻守）。
        // v5.7: 超过 30s 没有再次失败则计数衰减，避免一次偶发卡住永久拉高 TTL。
        if (_edgeLastFail.TryGetValue(key, out var lastFail) && Time.time - lastFail > 30f)
            _edgeFailCounts.Remove(key);
        _edgeLastFail[key] = Time.time;

        _edgeFailCounts.TryGetValue(key, out var fails);
        fails = Mathf.Min(fails + 1, 4);
        _edgeFailCounts[key] = fails;
        var ttl = fails switch
        {
            1 => DisabledEdgeTtl,
            2 => 20f,
            3 => 45f,
            _ => 100f
        };
        _disabledEdges[key] = Time.time + ttl;
        ClearPathCacheOnly();
        // v5.6: 转发给足迹注册表——足迹边反复失败说明它依赖玩家的装备/操作精度，
        // NPC 复制不了；计数到上限后停用，避免"禁用8s->过期->重规划同一条->再失败"的长周期循环。
        PlayerTrailRegistry.NotifyEdgeFailed(from, to);
        DebugTools.NpcDbg.Log($"[Path] edge disabled {action} {from}->{to} owner={ownerId} fails={fails} ttl={ttl:F0}s");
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
    /// v5.7: 世界坐标两点之间是否存在连续可走地面（允许 ±1 格台阶）。
    /// 供 PathFollower 的 String Pull 使用——LOS 只看墙体，看不到地板缺口，
    /// 旧版会把 Walk 段拉直跨过坑/低障碍。
    /// </summary>
    public static bool HasWalkableLine(Vector2 from, Vector2 to)
    {
        if (WorldGeneration.world == null) return false;
        var a = BodyCenterToStandableBlock(from);
        var b = BodyCenterToStandableBlock(to);
        if (Mathf.Abs(b.y - a.y) > 1) return false;

        var step = b.x >= a.x ? 1 : -1;
        var prevY = a.y;
        for (var x = a.x + step; x != b.x + step; x += step)
        {
            var foundY = int.MinValue;
            var bestScore = int.MaxValue;
            for (var d = -1; d <= 1; d++)
            {
                var y = prevY + d;
                if (!IsStandableWideWorld(new Vector2Int(x, y))) continue;
                var score = Mathf.Abs(y - b.y);
                if (score < bestScore) { bestScore = score; foundY = y; }
            }
            if (foundY == int.MinValue) return false;
            prevY = foundY;
        }
        return prevY == b.y;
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
            // v5.7: 直扑不能绕过寻路的液体/辐射惩罚，否则会主动冲进深水/毒地。
            var feet = BodyCenterToStandableBlock(from);
            var step = to.x >= from.x ? 1 : -1;
            var endX = BodyCenterToStandableBlock(to).x;
            for (var x = feet.x; x != endX + step; x += step)
            {
                if (GetLiquid(x, feet.y) != 0) return false;
                if (GetGroundHazard(x, feet.y - 1) == 1) return false;
            }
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
    /// v4.2: 柱线起点列改为悬崖外侧（fromBlock.x+side）。旧版 i=1 采样
    /// (fromBlock.x, fromBlock.y-1) 正好是NPC脚下的站立平台（Body中心块-1=脚底地面），
    /// IsAir 必然 false -> 整个函数几乎恒 false -> 直扑时"崖边不下跳"（与
    /// CanDropBetween 同一类错误）。
    /// </summary>
    private static bool CanFallLandSafely(Vector2 from, Vector2 to)
    {
        var world = WorldGeneration.world;
        if (world == null) return false;
        // v5.7: from/to 是身体中心。旧版直接 WorldToBlockPos，得到的是比脚下可站立格
        // 高 2 格的“身体中心格”，IsStandableWideWorld(toBlock) 必然失败，整条直扑下落
        // 校验几乎恒 false（与足迹的坐标口径是同一个错误）。
        var fromBlock = BodyCenterToStandableBlock(from);
        var toBlock = BodyCenterToStandableBlock(to);

        // 落点双列可站立
        if (!IsStandableWideWorld(toBlock)) return false;

        // 落点无液体（FluidManager.GetLiquid本身O(1)数组查找）
        var fm = FluidManager.main;
        if (fm != null && fm.GetLiquid(toBlock.x, toBlock.y) != 0) return false;
        // v5.7: 直扑下落也不能落到辐射岩上（寻路会对 toxic 重罚，直扑不能绕过）。
        if (GetGroundHazard(toBlock.x, toBlock.y - 1) == 1) return false;

        var dropDist = fromBlock.y - toBlock.y;
        if (dropDist <= 0) return false;

        var dx = toBlock.x - fromBlock.x;
        if (dx != 0)
            return FallPathClear(fromBlock, toBlock, dx > 0 ? 1 : -1, dropDist);
        // 正下方：先水平移出平台，左右任一侧可通即可
        return FallPathClear(fromBlock, toBlock, -1, dropDist) || FallPathClear(fromBlock, toBlock, 1, dropDist);
    }

    /// <summary>v4.2: 下落柱线检查（起点列取悬崖外侧 fromBlock.x+side，身体宽1.8需双列）。</summary>
    private static bool FallPathClear(Vector2Int fromBlock, Vector2Int toBlock, int side, int dropDist)
    {
        var startX = fromBlock.x + side;
        for (var i = 1; i <= dropDist; i++)
        {
            var t = (float)i / dropDist;
            var checkX = Mathf.RoundToInt(Mathf.Lerp(startX, toBlock.x, t));
            var checkY = fromBlock.y - i;
            // v5.7: 站立碰撞体 5 格高，旧版只查 2 格空气会放过 3-4 格净空的缝隙。
            for (var k = 0; k < StandingClearance; k++)
            {
                if (!IsAir(new Vector2Int(checkX, checkY + k))) return false;
                if (!IsAir(new Vector2Int(checkX + side, checkY + k))) return false;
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
        BuildClimbableEdges(graph, bitmap, climbableEndpoints);

        // Fix 4.7: 添加弹射边（从弹射点向上找着陆平台）
        BuildBounceEdges(graph, bitmap, bouncePads);

        // v5 方案B-2: 墙面中继节点（OnWall状态）。放在常规建边之后——
        // 墙节点只由 BuildWallNodes 专门连接，不进 BuildEdges 的跨姿态分支。
        BuildWallNodes(graph, bitmap, minX, minY, maxX, maxY);

        // v5 方案B-3: 绳索状态节点（OnRope链 + 侧向出口）
        BuildRopeNodes(graph, bitmap, minX, minY, maxX, maxY);

        // v5 方案B-4: 悬空状态互连（绳<->墙 换乘等组合技）
        BuildSuspendedCrossLinks(graph, bitmap);

        // v5.6: 玩家足迹注入（经验边）。放在所有常规建边之后——用"玩家已用身体验证过"
        // 的走法补上建模层建不出的边（跳跃跨隙/落差/蹬墙/撞墙掉落）。
        InjectPlayerTrails(graph, bitmap);

        // v5.1 诊断：图结构统计（节流1s）。用于定位"某种动作边完全没生成"
        // （例如蹲行边为0 -> NPC不会下蹲通过隧道；墙/绳节点为0 -> 组合技无从触发）。
        var crouchNodes = 0;
        var wallNodes = 0;
        var ropeNodes = 0;
        foreach (var n in graph.Nodes)
        {
            if (n.Stance == WaypointStance.Crouched) crouchNodes++;
            else if (n.Stance == WaypointStance.OnWall) wallNodes++;
            else if (n.Stance == WaypointStance.OnRope) ropeNodes++;
        }
        var crouchEdges = 0;
        foreach (var kv in graph.Edges)
            foreach (var e in kv.Value)
                if (e.Action is PathAction.Crouch or PathAction.CrouchJump) crouchEdges++;
        DebugTools.NpcDbg.LogThrottled("fp_graph", 2f,
            $"[FindPath] graph nodes={graph.Nodes.Count} crouchNodes={crouchNodes} crouchEdges={crouchEdges} " +
            $"wallNodes={wallNodes} ropeNodes={ropeNodes} edges={graph.Edges.Count}");

        return graph;
    }

    /// <summary>
    /// v5.6: 玩家足迹注入（经验边）。
    ///
    /// 把玩家实测走过的腾空段作为一条"已验证可行"的边加进图，用于覆盖规划层因建模
    /// 限制建不出边、但玩家确实通过的地形。与常规边的三点区别：
    /// 1) 只做"起终点节点匹配 + 轨迹点仍可通行"校验，不重跑跳跃/下落可行性判定
    ///    ——玩家已经用身体验证过这条轨迹；
    /// 2) 代价是玩家实测时长（PlayerTrailRecorder 已打 0.8 折扣），保证 A* 在存在
    ///    常规路线时不会优先选它；
    /// 3) 失败由现有 DisableEdgeTemporarily 淘汰，同时累加 PlayerTrail.FailCount——
    ///    连续失败说明该走法依赖玩家的装备/操作精度，NPC 复制不了，应停用而非反复重试。
    /// </summary>
    private static void InjectPlayerTrails(WaypointGraph graph, in TerrainBitmap bitmap)
    {
        if (PlayerTrailRegistry.Count == 0) return;

        // BlockPos -> 节点索引（只含可行走姿态）。玩家实际站位的 block 未必恰好是图节点
        // （图只按 IsKeyNode 采样），所以先建精确索引，未命中再就近解析。
        var index = new Dictionary<Vector2Int, int>(graph.Nodes.Count);
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            var n = graph.Nodes[i];
            if (n.Stance is not (WaypointStance.Grounded or WaypointStance.Crouched)) continue;
            if (!index.ContainsKey(n.BlockPos)) index[n.BlockPos] = i;
        }

        var injected = 0;
        var noStart = 0;
        var noEnd = 0;
        var stale = 0;
        var unusable = 0;
        foreach (var trail in PlayerTrailRegistry.All())
        {
            if (!trail.IsUsable) { unusable++; continue; }

            var startIdx = ResolveNode(index, trail.StartBlock);
            if (startIdx < 0) { noStart++; continue; }
            var endIdx = ResolveNode(index, trail.EndBlock);
            if (endIdx < 0 || endIdx == startIdx) { noEnd++; continue; }
            if (!TrailStillPassable(bitmap, trail)) { stale++; continue; }

            graph.AddEdge(startIdx, endIdx, trail.Action, trail.Cost);
            injected++;
        }

        // 总是输出（含全部拒绝原因）——旧版只在 injected>0 时打日志，导致
        // "采集了 69 条却一条都没注入"这种失效完全不可见。
        DebugTools.NpcDbg.LogThrottled("fp_trail", 2f,
            $"[FindPath] trail inject={injected} reject: noStart={noStart} noEnd={noEnd} " +
            $"stale={stale} unusable={unusable} total={PlayerTrailRegistry.Count}");
    }

    /// <summary>
    /// v5.6: 从起点 BFS 统计可达节点数（诊断 astar-null 用）。
    /// 不跳过被禁用的边——这里要的是"图结构上能走多远"，而非"当前允许走多远"。
    /// </summary>
    private static int CountReachable(WaypointGraph graph, int from)
    {
        if (from < 0 || from >= graph.Nodes.Count) return 0;
        var seen = new HashSet<int> { from };
        var queue = new Queue<int>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!graph.Edges.TryGetValue(cur, out var list)) continue;
            foreach (var e in list)
                if (seen.Add(e.Target)) queue.Enqueue(e.Target);
        }
        return seen.Count;
    }

    /// <summary>把 block 解析为图节点索引：先精确命中，否则在 ±2 格内找最近的可站立节点。</summary>
    private static int ResolveNode(Dictionary<Vector2Int, int> index, Vector2Int block)
    {
        if (index.TryGetValue(block, out var exact)) return exact;
        for (var dx = -2; dx <= 2; dx++)
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                if (index.TryGetValue(new Vector2Int(block.x + dx, block.y + dy), out var near))
                    return near;
            }
        }
        return -1;
    }

    /// <summary>
    /// 足迹是否仍然可通过——地形可能已被挖掘/建造改变，必须重新校验而不能盲信记录。
    /// 检查轨迹点（身体占 2 格高）与落点（可站立）。
    /// </summary>
    private static bool TrailStillPassable(in TerrainBitmap bitmap, PlayerTrail trail)
    {
        // v5.7: 足迹坐标与图节点同为“脚下可站立格”。逐点检查蹲姿最小净空
        // （玩家可能蹲行/蹲跳），起终点必须至少可蹲立/站立。
        foreach (var wp in trail.Waypoints)
        {
            if (!bitmap.IsBodyFit(wp.x, wp.y, CrouchClearance)) return false;
        }
        if (!bitmap.IsCrouchStandableWide(trail.StartBlock.x, trail.StartBlock.y)
            && !bitmap.IsStandableWide(trail.StartBlock.x, trail.StartBlock.y)) return false;
        return bitmap.IsStandableWide(trail.EndBlock.x, trail.EndBlock.y)
            || bitmap.IsCrouchStandableWide(trail.EndBlock.x, trail.EndBlock.y);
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
                    // v5 方案B: 悬空状态节点（OnWall/OnRope）由各自的 Build*Nodes 专门连接，
                    // 不参与常规建边（否则会落进下面的跨姿态Crouch/Stand分支）。
                    if (a.Stance is not (WaypointStance.Grounded or WaypointStance.Crouched) ||
                        b.Stance is not (WaypointStance.Grounded or WaypointStance.Crouched)) continue;
                    if (a.BlockPos == b.BlockPos && a.Stance != b.Stance)
                    {
                        graph.AddEdge(i, j, b.Stance == WaypointStance.Crouched ? PathAction.Crouch : PathAction.Stand, 0.35f);
                        graph.AddEdge(j, i, a.Stance == WaypointStance.Crouched ? PathAction.Crouch : PathAction.Stand, 0.35f);
                        continue;
                    }
                    if (a.Stance != b.Stance)
                    {
                        // v3: Crouched -> Grounded 的蹲跳边。BuildEdges的主分支只处理同姿态节点对，
                        // 但CrouchJump最典型的落点就是"通道外可站立平台"，落点节点通常是Grounded。
                        // 这里在跳过跨姿态对之前显式补上，否则A*又看不到蹲跳出口。
                        var crouchJumpFrom = a.Stance == WaypointStance.Crouched ? i : j;
                        var crouchJumpTo = a.Stance == WaypointStance.Crouched ? j : i;
                        var ca = graph.Nodes[crouchJumpFrom].BlockPos;
                        var cb = graph.Nodes[crouchJumpTo].BlockPos;
                        var cdy = cb.y - ca.y;
                        var cdx = Mathf.Abs(cb.x - ca.x);
                        // v5.7: cdy=0 也允许——低顶通道被同高缺口截断时需要蹲跳。
                        if (cdy >= 0 && cdy <= GetMaxJumpDy(body) && cdx >= 1 && cdx <= 4 &&
                            CanCrouchJumpBetween(bitmap, ca, cb, body))
                        {
                            var cost = JumpPenalty + 0.25f + cdx / Mathf.Max(2.5f, GetCrouchSpeedEstimate()) +
                                       cdy * 0.3f + GetColumnHazardPenalty(bitmap, cb.x, cb.y);
                            graph.AddEdge(crouchJumpFrom, crouchJumpTo, PathAction.CrouchJump, cost);
                        }

                        // v2.2: 跨姿态Crouch入口边（蹲行通道口保险）：同高邻对Grounded<->Crouched
                        // 允许蹲行走廊边，不再完全依赖同坐标孪生节点链（IsKeyNode相邻
                        // crouchOnly判定覆盖不到的边缘布局下蹲行通道口直接断链）。
                        var g = a.Stance == WaypointStance.Grounded ? a.BlockPos : b.BlockPos;
                        var c = a.Stance == WaypointStance.Crouched ? a.BlockPos : b.BlockPos;
                        var gIdx = a.Stance == WaypointStance.Grounded ? i : j;
                        var cIdx = a.Stance == WaypointStance.Crouched ? i : j;

                        // v5.7: 站立 -> 下方蹲行洞的 Drop 边。旧跨姿态分支只建上行 CrouchJump
                        // 和同高 Crouch walk，进入低顶洞的唯一入口在下层时图里没有入边。
                        if (g.y > c.y && Mathf.Abs(g.x - c.x) <= 8 &&
                            CanDropBetween(bitmap, g, c, 1, CrouchClearance, crouchLanding: true))
                        {
                            var dropCost = Mathf.Abs(g.x - c.x) / GetWalkSpeedEstimate() + FallPenalty +
                                           (g.y - c.y) * 0.2f + GetColumnHazardPenalty(bitmap, c.x, c.y) +
                                           GetLiquidPenalty(bitmap, g, c);
                            graph.AddEdge(gIdx, cIdx, PathAction.Drop, dropCost);
                        }

                        if (g.y == c.y && Mathf.Abs(g.x - c.x) <= 4 &&
                            CanCrouchWalkBetween(bitmap, g, c))
                        {
                            var cost = CrouchWalkPenalty + Mathf.Abs(g.x - c.x) / GetCrouchSpeedEstimate() +
                                       GetLiquidPenalty(bitmap, g, c) + GetHazardPenalty(bitmap, g, c);
                            graph.AddEdge(gIdx, cIdx, PathAction.Crouch, cost);
                            graph.AddEdge(cIdx, gIdx, PathAction.Crouch, cost);
                        }
                        // v5.7: 站立 -> 蹲行李生节点的同高 CrouchJump（进入低顶洞的缺口/断台）。
                        if (g.y == c.y && Mathf.Abs(g.x - c.x) is >= 1 and <= 4 &&
                            CanCrouchJumpBetween(bitmap, g, c, body))
                        {
                            var cjCost = JumpPenalty + 0.25f + Mathf.Abs(g.x - c.x) / Mathf.Max(2.5f, GetCrouchSpeedEstimate()) +
                                         GetColumnHazardPenalty(bitmap, c.x, c.y) + GetLiquidPenalty(bitmap, g, c);
                            graph.AddEdge(gIdx, cIdx, PathAction.CrouchJump, cjCost);
                        }
                        continue;
                    }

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
    private static List<(int bottomIdx, int topIdx, float height, int ropeId)> ScanClimbables(
        WaypointGraph graph, in TerrainBitmap bitmap, int minX, int minY, int maxX, int maxY)
    {
        var result = new List<(int, int, float, int)>();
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

            result.Add((bottomIdx, topIdx, height, climbable.GetInstanceID()));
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
    /// 为攀爬绳添加Climb上行/下行边。v3.1: 下行改为沿绳下爬（原生HandleClimbing
    /// moveDir.y&lt;0即下降，Body.cs:2962），不再无条件Drop；短绳仍保留Drop作为
    /// 更快备选，长绳（超过安全下落深度）只能沿绳下。
    /// </summary>
    private static void BuildClimbableEdges(WaypointGraph graph, in TerrainBitmap bitmap,
        List<(int bottomIdx, int topIdx, float height, int ropeId)> climbableEndpoints)
    {
        foreach (var (bottomIdx, topIdx, height, ropeId) in climbableEndpoints)
        {
            graph.AddEdge(bottomIdx, topIdx, PathAction.Climb, height * 0.3f, ropeId: ropeId);   // 上爬
            graph.AddEdge(topIdx, bottomIdx, PathAction.Climb, height * 0.18f, ropeId: ropeId);  // 沿绳下降
            if (height <= MaxFallDepth)
                graph.AddEdge(topIdx, bottomIdx, PathAction.Drop, height * 0.15f); // 短绳可直落

            // v2.6: 绳中段接入。goal/start被强制AddNode在绳列上（玩家悬绳场景，
            // FindNearestNavigable周围5格无standable后投影到绳列）时，节点在
            // [bottom.y, top.y]范围内但不在端点 -> 零入边 -> goalIn=0 -> astar-null。
            // 与两端点建Climb/Drop边，让绳上任意高度的强制节点可达。
            var ropeX = graph.Nodes[topIdx].BlockPos.x;
            for (var n = 0; n < graph.Nodes.Count; n++)
            {
                if (n == bottomIdx || n == topIdx) continue;
                var np = graph.Nodes[n].BlockPos;
                if (Mathf.Abs(np.x - ropeX) > 1 || np.y < graph.Nodes[bottomIdx].BlockPos.y || np.y > graph.Nodes[topIdx].BlockPos.y)
                    continue;
                var toTop = graph.Nodes[topIdx].BlockPos.y - np.y;
                var toBottom = np.y - graph.Nodes[bottomIdx].BlockPos.y;
                if (toTop > 0) graph.AddEdge(n, topIdx, PathAction.Climb, toTop * 0.3f, ropeId: ropeId);
                if (toBottom > 0)
                {
                    graph.AddEdge(n, bottomIdx, PathAction.Climb, toBottom * 0.18f, ropeId: ropeId);  // 沿绳下
                    if (toBottom <= MaxFallDepth)
                        graph.AddEdge(n, bottomIdx, PathAction.Drop, toBottom * 0.15f);
                }
            }

            // v3.1: 绳中段侧向出口。扫描绳两侧1-4格内、位于绳跨度内的所有可站立
            // 表面节点；为每个出口在绳列同高度建立绳节点，并加"绳上跳离"边。
            // 这样A*可以规划：Climb到绳中段 -> Jump到旁边平台，而不是只能爬到
            // 绳顶再绕回来（这正是"NPC会爬绳但不会在绳上跳"的另一类场景）。
            var sideExits = new List<(int ledgeIdx, Vector2Int ropeBlock)>();
            var bottomY = graph.Nodes[bottomIdx].BlockPos.y;
            var topY = graph.Nodes[topIdx].BlockPos.y;
            for (var n = 0; n < graph.Nodes.Count; n++)
            {
                if (n == bottomIdx || n == topIdx) continue;
                var np = graph.Nodes[n].BlockPos;
                var lateral = Mathf.Abs(np.x - ropeX);
                if (lateral < 1 || lateral > 4) continue;
                if (np.y <= bottomY || np.y >= topY) continue;
                // 只连接可站立/蹲立表面（绳节点本身x==ropeX已被lateral<1排除）
                if (graph.Nodes[n].Stance is not (WaypointStance.Grounded or WaypointStance.Crouched)) continue;
                sideExits.Add((n, new Vector2Int(ropeX, np.y)));
            }

            foreach (var (ledgeIdx, ropeBlock) in sideExits)
            {
                var ledge = graph.Nodes[ledgeIdx].BlockPos;
                // v5.7: 绳上跳出同样要求中间空气通道，不能隔墙直接建 Jump。
                if (!HasClearTransferLine(bitmap, ropeBlock, ledge, CrouchClearance)) continue;

                var ropeIdx = graph.AddNode(ropeBlock);
                var ropeToTop = topY - ropeBlock.y;
                var ropeToBottom = ropeBlock.y - bottomY;
                if (ropeToTop > 0)
                {
                    graph.AddEdge(ropeIdx, topIdx, PathAction.Climb, ropeToTop * 0.3f, ropeId: ropeId);
                    graph.AddEdge(topIdx, ropeIdx, PathAction.Climb, ropeToTop * 0.18f, ropeId: ropeId);
                }
                if (ropeToBottom > 0)
                {
                    graph.AddEdge(bottomIdx, ropeIdx, PathAction.Climb, ropeToBottom * 0.3f, ropeId: ropeId);
                    graph.AddEdge(ropeIdx, bottomIdx, PathAction.Climb, ropeToBottom * 0.18f, ropeId: ropeId);
                }

                var exitDx = Mathf.Abs(ledge.x - ropeBlock.x);
                graph.AddEdge(ropeIdx, ledgeIdx, PathAction.Jump,
                    JumpPenalty + exitDx / GetWalkSpeedEstimate());
            }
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

    // ─── v5 方案B-2: 墙面中继节点（状态空间搜索的"中间态"） ───

    /// <summary>墙节点沿墙的插入间距（格）。</summary>
    private const int WallNodeSpacing = 12;
    /// <summary>低于此高度的墙不建中继节点（单段 WallClimb 已覆盖）。</summary>
    private const int WallNodeMinRun = 20;
    /// <summary>墙节点链首尾与地面节点的最大衔接距离（格）。</summary>
    private const int WallNodeGroundLink = 8;

    /// <summary>
    /// v5 方案B-2：为超长墙面建立"贴墙中继节点"（WaypointStance.OnWall）。
    ///
    /// 旧模型的节点只有可站立点：超过单段 MaxWallClimbHeight 的墙必须恰好有中间平台
    /// 才能通过；而玩家可以在一面连续墙上不断蹬跳到任意高度。本函数沿每面连续实心墙
    /// （≥WallNodeMinRun 格）每 WallNodeSpacing 格插入一个贴墙节点，节点间用
    /// WallClimb（上）/ Drop（下）连接，链首尾与附近地面节点衔接。
    ///
    /// 执行层：WallClimb 目标为这些节点时，Motor 的 plannedWallClimb 会主动靠墙并
    /// 持续蹬跳（蹬墙序列上限 28s）；PathFollower 的完成判定为"接近目标且高度达标"，
    /// 且 nextIsClimb 时允许空中直接续接下一段（连续蹬墙不落地）。
    /// </summary>
    private static void BuildWallNodes(WaypointGraph graph, in TerrainBitmap bitmap,
        int minX, int minY, int maxX, int maxY)
    {
        var sides = new[] { -1, 1 };
        for (var x = minX; x <= maxX; x++)
        {
            foreach (var side in sides)
            {
                var wallX = x + side;
                var runStart = -1;
                for (var y = minY; y <= maxY + 1; y++)
                {
                    var solid = y <= maxY && bitmap.IsSolid(wallX, y);
                    if (solid)
                    {
                        if (runStart < 0) runStart = y;
                        continue;
                    }
                    if (runStart >= 0 && y - runStart >= WallNodeMinRun)
                        AddWallNodeChain(graph, bitmap, x, runStart, y - 1, side);
                    runStart = -1;
                }
            }
        }
    }

    /// <summary>沿一面连续墙插入节点链并建边（上爬 WallClimb / 下落 Drop / 链首尾衔接地面）。</summary>
    private static void AddWallNodeChain(WaypointGraph graph, in TerrainBitmap bitmap,
        int x, int wallBottom, int wallTop, int side)
    {
        var wallSide = (sbyte)side;
        var prevIdx = -1;
        for (var y = wallBottom + WallNodeSpacing; y < wallTop - 2; y += WallNodeSpacing)
        {
            // 贴墙位置需要3格净空（身体+头部），且墙侧相邻格仍是墙（墙面连续）
            if (!bitmap.IsAir(x, y) || !bitmap.IsAir(x, y + 1) || !bitmap.IsAir(x, y + 2)) continue;
            if (!bitmap.IsSolid(x + side, y) || !bitmap.IsSolid(x + side, y + 1)) continue;

            var block = new Vector2Int(x, y);
            var idx = graph.AddNode(block, WaypointStance.OnWall);
            if (prevIdx >= 0)
            {
                var prevBlock = graph.Nodes[prevIdx].BlockPos;
                var span = y - prevBlock.y;
                // v5.7: 链内边也必须过墙面/身体列校验，不能只看两个端点。
                // 墙面连续可蹬时 CanWallClimbBetween 返回 true；遇到 >1 格缺口直接断链。
                if (span > MaxWallClimbHeight ||
                    !CanWallClimbBetween(bitmap, prevBlock, block, 1, wallSide, requireLanding: false))
                    break;
                graph.AddEdge(prevIdx, idx, PathAction.WallClimb, WallClimbPenalty + span * 0.5f,
                    wallSide, 1);
                graph.AddEdge(idx, prevIdx, PathAction.Drop, FallPenalty + span * 0.2f);
            }
            else
            {
                // 链首：从墙底附近的地面节点起步（靠近墙 -> 起跳贴墙 -> 连续蹬）
                var bottom = new Vector2Int(x, wallBottom);
                var ground = graph.FindNearest(bottom, WaypointStance.Grounded);
                if (ground < 0 || Vector2Int.Distance(graph.Nodes[ground].BlockPos, bottom) > WallNodeGroundLink)
                    break;

                var groundBlock = graph.Nodes[ground].BlockPos;
                // v5.7: 必须找“链条这一侧”的墙。窄烟囱两侧都有墙时，
                // FindWallDistance 可能返回对侧，导致链首/链尾被误判。
                var gd = FindWallDistanceAtSide(bitmap, groundBlock.x, groundBlock.y, side);
                var headMax = gd >= 2 ? MaxWallClimbCompound : MaxWallClimbHeight;
                if (gd <= 0 || block.y - groundBlock.y > headMax ||
                    !CanWallClimbBetween(bitmap, groundBlock, block, gd, wallSide, requireLanding: false))
                    break;
                var headAction = gd >= 2 ? PathAction.JumpWallClimb : PathAction.WallClimb;
                graph.AddEdge(ground, idx, headAction, WallClimbPenalty + 1.5f, wallSide, gd);
            }
            prevIdx = idx;
        }

        // 链尾：翻上墙顶附近的地面节点
        if (prevIdx >= 0)
        {
            var top = new Vector2Int(x, wallTop);
            var topGround = graph.FindNearest(top, WaypointStance.Grounded);
            if (topGround < 0 || Vector2Int.Distance(graph.Nodes[topGround].BlockPos, top) > WallNodeGroundLink)
                return;

            var prevBlock = graph.Nodes[prevIdx].BlockPos;
            var topBlock = graph.Nodes[topGround].BlockPos;
            var gd = FindWallDistanceAtSide(bitmap, prevBlock.x, prevBlock.y, side);
            var topMax = gd >= 2 ? MaxWallClimbCompound : MaxWallClimbHeight;
            if (gd <= 0 || topBlock.y - prevBlock.y > topMax) return;
            if (CanWallClimbBetween(bitmap, prevBlock, topBlock, gd, wallSide, requireLanding: true))
                graph.AddEdge(prevIdx, topGround, PathAction.WallClimb, WallClimbPenalty + 1.5f, wallSide, gd);
        }
    }

    // ─── v5 方案B-3: 绳索状态节点（OnRope） ───

    /// <summary>绳节点沿绳的插入间距（格）。</summary>
    private const int RopeNodeSpacing = 8;
    /// <summary>绳节点侧向出口的搜索范围（格）。</summary>
    private const int RopeExitRange = 4;
    /// <summary>绳节点链首尾与地面节点的衔接距离（格）。</summary>
    private const int RopeGroundLink = 8;

    /// <summary>
    /// v5 方案B-3：沿每根绳插入 OnRope 中继节点形成"绳链"，使 A* 能表达：
    /// 爬到绳中段 → 跳向侧面平台（RopeExitRange 内）/ 继续上爬 / 沿绳下降。
    ///
    /// 旧模型只有绳两端的地面节点（加上少量"goal投影"临时中段节点），
    /// 玩家"爬到一半跳到旁边平台"的常用操作规划不出来。
    ///
    /// 执行层已天然支持：Climb 动作的到达判定用 climbableProgress（沿绳弧长，
    /// v2.6 的绳中段接入就是为此设计）；侧向出口复用 Jump 动作，由 Motor 的
    /// JumpOffRope 执行（v4.1 已修正原生绳分支语义）。
    /// </summary>
    private static void BuildRopeNodes(WaypointGraph graph, in TerrainBitmap bitmap, int minX, int minY, int maxX, int maxY)
    {
        if (Climbable.allClimbables == null) return;
        var world = WorldGeneration.world;
        if (world == null) return;

        foreach (var rope in Climbable.allClimbables)
        {
            if (rope == null || rope.points == null || rope.points.Count < 2) continue;
            var ropeId = rope.GetInstanceID();
            if (rope.totalLength < RopeNodeSpacing * 1.5f) continue;

            var b = rope.bounds;
            if (b.max.x < minX - 2 || b.min.x > maxX + 2) continue;
            if (b.max.y < minY - 2 || b.min.y > maxY + 2) continue;

            var bottomBlock = world.WorldToBlockPos(rope.points[0]);
            var prevIdx = -1;

            for (var d = RopeNodeSpacing; d < rope.totalLength - 1f; d += RopeNodeSpacing)
            {
                var block = world.WorldToBlockPos(rope.GetPositionAtDistance(d));
                if (block.x < minX || block.x > maxX || block.y < minY || block.y > maxY) continue;

                var idx = graph.AddNode(block, WaypointStance.OnRope);
                if (prevIdx >= 0)
                {
                    var span = Mathf.Max(1, Mathf.Abs(block.y - graph.Nodes[prevIdx].BlockPos.y));
                    graph.AddEdge(prevIdx, idx, PathAction.Climb, span * 0.3f, ropeId: ropeId);   // 沿绳上爬
                    graph.AddEdge(idx, prevIdx, PathAction.Climb, span * 0.18f, ropeId: ropeId);  // 沿绳下降
                }
                else
                {
                    // 链首：与绳底地面节点衔接
                    var ground = graph.FindNearest(bottomBlock, WaypointStance.Grounded);
                    if (ground >= 0 && Vector2Int.Distance(
                            graph.Nodes[ground].BlockPos, bottomBlock) <= RopeGroundLink)
                        graph.AddEdge(ground, idx, PathAction.Climb, 0.6f, ropeId: ropeId);
                }

                AddRopeSideExits(graph, bitmap, idx);
                prevIdx = idx;
            }

            // 链尾：与绳顶地面节点衔接
            if (prevIdx >= 0)
            {
                var topBlock = world.WorldToBlockPos(rope.points[rope.points.Count - 1]);
                var topGround = graph.FindNearest(topBlock, WaypointStance.Grounded);
                if (topGround >= 0 && Vector2Int.Distance(
                        graph.Nodes[topGround].BlockPos, topBlock) <= RopeGroundLink)
                    graph.AddEdge(prevIdx, topGround, PathAction.Climb, 0.6f, ropeId: ropeId);
            }
        }
    }

    /// <summary>v5: 绳节点侧向出口——两侧 RopeExitRange 格内的可站立节点，用 Jump 跳离绳索。</summary>
    private static void AddRopeSideExits(WaypointGraph graph, in TerrainBitmap bitmap, int ropeIdx)
    {
        var rp = graph.Nodes[ropeIdx].BlockPos;
        for (var side = -1; side <= 1; side += 2)
        {
            for (var k = 1; k <= RopeExitRange; k++)
            {
                var target = new Vector2Int(rp.x + side * k, rp.y);
                var ground = graph.FindNearest(target, WaypointStance.Grounded);
                if (ground < 0 || graph.Nodes[ground].BlockPos != target) continue;
                if (!HasClearTransferLine(bitmap, rp, target, CrouchClearance)) continue;
                graph.AddEdge(ropeIdx, ground, PathAction.Jump,
                    JumpPenalty + k / GetWalkSpeedEstimate());
                break;   // 每侧只取最近的一个平台
            }
        }
    }

    // ─── v5 方案B-4: 悬空状态互连（组合技） ───

    /// <summary>悬空节点（绳/墙）互相换乘的最大距离（格）。</summary>
    private const int SuspendedCrossRange = 5;

    /// <summary>
    /// v5 方案B-4：悬空状态节点互连——"绳→墙"、"墙→绳"、"绳→绳"的换乘。
    ///
    /// 这是"组合技"的最小实现：玩家常见的"爬到绳顶跳向旁边墙面继续蹬"、
    /// "贴墙爬到绳子够得着的高度抓绳"、"从一根绳跳到另一根"，
    /// 在旧模型里没有任何一条边能表达（节点只有可站立点）。
    /// 现在两个悬空节点空间接近即建换乘边，动作按目标类型选择：
    /// 目标是墙 -> WallClimb（跳过去贴墙蹬）；目标是绳 -> Climb（跳过去抓绳）。
    /// 执行层复用既有能力：Motor.TryApproachClimbWall / TryGrabRope。
    /// </summary>
    private static void BuildSuspendedCrossLinks(WaypointGraph graph, in TerrainBitmap bitmap)
    {
        var suspended = new List<int>();
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            var st = graph.Nodes[i].Stance;
            if (st is WaypointStance.OnWall or WaypointStance.OnRope) suspended.Add(i);
        }
        if (suspended.Count < 2) return;

        for (var a = 0; a < suspended.Count; a++)
        {
            for (var b = a + 1; b < suspended.Count; b++)
            {
                var ia = suspended[a];
                var ib = suspended[b];
                var na = graph.Nodes[ia];
                var nb = graph.Nodes[ib];
                // 同一面墙的墙节点已由链连接，跳过
                if (na.Stance == WaypointStance.OnWall && nb.Stance == WaypointStance.OnWall) continue;

                var dist = Vector2Int.Distance(na.BlockPos, nb.BlockPos);
                if (dist > SuspendedCrossRange) continue;

                // v5.7: 换乘必须真的能从 A 飞到 B，不能隔着墙/地形直接加边。
                if (!HasClearTransferLine(bitmap, na.BlockPos, nb.BlockPos, CrouchClearance)) continue;

                var cost = WallClimbPenalty + dist * 0.6f;

                var bWallDist = 0;
                sbyte bWallSide = 0;
                if (nb.Stance == WaypointStance.OnWall)
                {
                    bWallDist = FindWallDistance(bitmap, nb.BlockPos.x, nb.BlockPos.y, out var bs);
                    bWallSide = (sbyte)bs;
                }
                var bRopeId = nb.Stance == WaypointStance.OnRope ? GetNearestRopeId(nb.BlockPos) : 0;
                graph.AddEdge(ia, ib,
                    nb.Stance == WaypointStance.OnWall ? PathAction.WallClimb : PathAction.Climb,
                    cost, bWallSide, bWallDist, bRopeId);

                var aWallDist = 0;
                sbyte aWallSide = 0;
                if (na.Stance == WaypointStance.OnWall)
                {
                    aWallDist = FindWallDistance(bitmap, na.BlockPos.x, na.BlockPos.y, out var asd);
                    aWallSide = (sbyte)asd;
                }
                var aRopeId = na.Stance == WaypointStance.OnRope ? GetNearestRopeId(na.BlockPos) : 0;
                graph.AddEdge(ib, ia,
                    na.Stance == WaypointStance.OnWall ? PathAction.WallClimb : PathAction.Climb,
                    cost, aWallSide, aWallDist, aRopeId);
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

            // v3: CrouchJump（蹲跳）。低顶通道内的台阶/出口不能用站立轨迹规划，
            // 旧图从蹲姿节点只有Crouch边，A*永远选不到"蹲着跳上1-2格台阶"的路线。
            // v5.7: dy=0 也允许——低顶通道被同高缺口/断台截断时，需要蹲姿跳过去；
            // 同高可蹲行时上面的 Crouch 边更便宜，A* 自然不会选它。
            if (dy >= 0 && dy <= GetMaxJumpDy(body) && Mathf.Abs(dx) >= 1 && Mathf.Abs(dx) <= 4 &&
                CanCrouchJumpBetween(bitmap, a, b, body))
            {
                var cost = JumpPenalty + 0.25f + Mathf.Abs(dx) / Mathf.Max(2.5f, GetCrouchSpeedEstimate()) +
                           dy * 0.3f + GetColumnHazardPenalty(bitmap, b.x, b.y);
                graph.AddEdge(i, j, PathAction.CrouchJump, cost);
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
                return;
            }
            if (CanCrouchWalkBetween(bitmap, a, b))
            {
                // 蹲下行走：速度减半 + 额外代价
                var cost = CrouchWalkPenalty + Mathf.Abs(dx) / GetCrouchSpeedEstimate() + GetLiquidPenalty(bitmap, a, b) + GetHazardPenalty(bitmap, a, b);
                graph.AddEdge(i, j, PathAction.Crouch, cost);
                graph.AddEdge(j, i, PathAction.Crouch, cost);
                return;
            }
            // v5.7: 同高但Walk/CrouchWalk都失败 => 缺口/断台，继续落到 JUMP 分支。
            // 旧版此处无条件 return，导致 1-4 格同高缺口在图中没有 Jump 边。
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
                var cost = JumpPenalty + Mathf.Abs(dx) / GetWalkSpeedEstimate() + dy * 0.3f
                           + GetColumnHazardPenalty(bitmap, b.x, b.y) + GetLiquidPenalty(bitmap, a, b);
                graph.AddEdge(i, j, PathAction.Jump, cost);
                // v5.7: dy=0 的同高跨隙跳没有“反向 Drop”语义（高度没变），
                // 旧版无条件加反向 Drop，会让 NPC 走出崖边直接掉进缺口。
                if (dy > 0)
                    graph.AddEdge(j, i, PathAction.Drop, Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty);
                return;
            }
            // v2架构: LEDGE_JUMP——物理可达但轨迹贴墙/被挡的侧上方高台（dx2-8,dy1-6）。
            // 修复R6：此前此类高台在图中不存在任何上行边，蹬墙/翻越永远规划不出来。
            // 动作类型仍为Jump，由Motor障碍跳起跳+空中前压翻越（原生TryStepUp收尾）执行。
            if (dy >= 1 && Mathf.Abs(dx) >= 2 && CanLedgeJumpBetween(bitmap, a, b, body))
            {
                var cost = JumpPenalty + 0.4f + Mathf.Abs(dx) / GetWalkSpeedEstimate() + dy * 0.4f
                           + GetColumnHazardPenalty(bitmap, b.x, b.y) + GetLiquidPenalty(bitmap, a, b);
                graph.AddEdge(i, j, PathAction.Jump, cost);
                graph.AddEdge(j, i, PathAction.Drop, Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty);
                return;
            }
            // v2: 继续落到WALL_CLIMB分支补救的门槛放宽到dx≤3（锯齿蹬墙终点横向偏移2-3格）
            if (dy <= 0 || Mathf.Abs(dx) > 3) return;
        }

        // DROP：目标更低（v2: 水平距放宽到8，斜下落柱线检查本身支持任意dx）
        // v4: 深落差（MaxFallDepth~DeepFallMaxDepth）也建边但按超出量重罚——
        // "玩家掉进深坑/竖井"（日志dy=-32出现16次）时NPC能跟下去，而不是站在崖边。
        // 惩罚保证A*有浅落差/正常路线可选时不会主动跳坑。
        if (dy < 0 && Mathf.Abs(dx) <= 8)
        {
            var dropDist = -dy;
            var deep = dropDist > MaxFallDepth;
            if (dropDist <= (deep ? DeepFallMaxDepth : MaxFallDepth) &&
                CanDropBetween(bitmap, a, b, deep ? 2 : 1))
            {
                var cost = Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty + Mathf.Abs(dy) * 0.2f
                           + GetColumnHazardPenalty(bitmap, b.x, b.y) + GetLiquidPenalty(bitmap, a, b)
                           + (deep ? (dropDist - MaxFallDepth) * 0.15f : 0f);
                graph.AddEdge(i, j, PathAction.Drop, cost);
            }

            // v5.4: 补建反向上行边。此处 dy<0 意味着 a 高、b 低，而 TryAddEdge 每个节点对
            // 只被调用一次（主循环 j>i 去重）：当"高节点"恰好是索引更小的 i 时，这一对
            // 只走到本分支就 return，上行方向（低->高）的 Jump/WallClimb 边永久缺失。
            // 日志实证：起点(511,987) 对目标(507,999)（左上12格）的 4 条出边全是 dy=-1 的
            // 右下向、一条向上都没有；玩家从 y≈496 的蹲行通道绕行，NPC 永远规划不到。
            AppendReverseUpwardEdges(graph, bitmap, b, a, j, i, body);
            return;
        }

        // WALL_CLIMB / JUMP_WALL_CLIMB：侧面有墙且目标更高。
        // v3: 起跳点离墙1格 -> WallClimb（原地起跳贴墙）；离墙2-3格 -> JumpWallClimb
        // （先朝墙起跳/助跑，空中再接连续蹬墙）。这是玩家最常用的二段操作，旧图只允许
        // 1-2格贴墙导致A*规划不出"跳到墙上继续蹬"的路线。
        if (dy > 0 && Mathf.Abs(dx) <= 3)
        {
            // v5.7: 旧版只取“最近墙”。脚边一个矮台阶(d=1)会把 d=2/3 的真正可爬高墙
            // 挡掉；现在按墙距/墙侧逐个尝试，直到找到能覆盖目标高度的墙。
            if (TryFindClimbWall(bitmap, a, b, body, out var wallDist, out var wallSide))
            {
                var compound = wallDist >= 2;
                var action = compound ? PathAction.JumpWallClimb : PathAction.WallClimb;
                var cost = WallClimbPenalty + (compound ? 0.35f : 0f) + dy * 0.5f;
                graph.AddEdge(i, j, action, cost, (sbyte)wallSide, wallDist);
                graph.AddEdge(j, i, PathAction.Drop, FallPenalty + dy * 0.2f);
            }
        }
    }

    /// <summary>
    /// v5.4: 为"高节点 -> 低节点"的 DROP 对补建反向（低 -> 高）的上行边：阶梯 / 跳跃 /
    /// 翻越 / 蹬墙。只建上行方向——下行 Drop 边由调用方写入，不能重复添加。
    ///
    /// 背景：BuildEdges 主循环对每个节点对只调用一次 TryAddEdge（j>i 去重），而 TryAddEdge
    /// 内 dy = b.y - a.y 的符号完全由节点索引顺序决定。上行分支（WALK_STAIR/JUMP/LEDGE）在
    /// JUMP 里是双向成对写入的（1884-1885：正向 Jump + 反向 Drop），但 DROP 分支只写了
    /// 单向就 return：当"较高节点"恰好是索引更小的 i 时，这一对既走不到上行分支、也没人补
    /// ——"从低处往上走"的边永久缺失，能否上行变成索引顺序的运气。
    ///
    /// 判定条件与 TryAddEdge 的上行分支保持逐条一致，避免两处口径漂移。
    /// </summary>
    private static void AppendReverseUpwardEdges(WaypointGraph graph, in TerrainBitmap bitmap,
        Vector2Int low, Vector2Int high, int lowIdx, int highIdx, Body? body = null)
    {
        var dy = high.y - low.y;
        var dx = high.x - low.x;
        if (dy <= 0) return;

        // WALK_STAIR：±1格高差，原生 TryStepUp 自动踏上
        if (dy == 1 && Mathf.Abs(dx) <= 4 &&
            CanWalkStairsBetween(bitmap, low, high, out var stairPenalty))
        {
            var stairCost = Mathf.Abs(dx) / GetWalkSpeedEstimate() + StairPenalty + stairPenalty;
            graph.AddEdge(lowIdx, highIdx, PathAction.Walk, stairCost);
            return;
        }

        // JUMP / LEDGE_JUMP
        if (dy <= GetMaxJumpDy(body) && Mathf.Abs(dx) <= 8)
        {
            if (CanJumpBetween(bitmap, low, high, body))
            {
                var cost = JumpPenalty + Mathf.Abs(dx) / GetWalkSpeedEstimate() + dy * 0.3f
                           + GetColumnHazardPenalty(bitmap, high.x, high.y) + GetLiquidPenalty(bitmap, low, high);
                graph.AddEdge(lowIdx, highIdx, PathAction.Jump, cost);
                return;
            }
            if (dy >= 1 && Mathf.Abs(dx) >= 2 && CanLedgeJumpBetween(bitmap, low, high, body))
            {
                var cost = JumpPenalty + 0.4f + Mathf.Abs(dx) / GetWalkSpeedEstimate() + dy * 0.4f
                           + GetColumnHazardPenalty(bitmap, high.x, high.y) + GetLiquidPenalty(bitmap, low, high);
                graph.AddEdge(lowIdx, highIdx, PathAction.Jump, cost);
                return;
            }
        }

        // WALL_CLIMB / JUMP_WALL_CLIMB
        if (Mathf.Abs(dx) <= 3)
        {
            if (TryFindClimbWall(bitmap, low, high, body, out var wallDist, out var wallSide))
            {
                var compound = wallDist >= 2;
                var action = compound ? PathAction.JumpWallClimb : PathAction.WallClimb;
                var cost = WallClimbPenalty + (compound ? 0.35f : 0f) + dy * 0.5f;
                graph.AddEdge(lowIdx, highIdx, action, cost, (sbyte)wallSide, wallDist);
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
        // ── 第一级：几何预筛（廉价）──
        // 起跳点+着陆点上方空间（Fix 7.1: 含宽度 - 本列+跳跃方向邻列）
        var jumpDirX = b.x >= a.x ? 1 : -1;
        if (!bitmap.IsAir(a.x, a.y + 1) || !bitmap.IsAir(a.x, a.y + 2) ||
            !bitmap.IsAir(a.x + jumpDirX, a.y + 1) || !bitmap.IsAir(a.x + jumpDirX, a.y + 2)) return false;
        if (!bitmap.IsAir(b.x, b.y + 1) || !bitmap.IsAir(b.x, b.y + 2) ||
            !bitmap.IsAir(b.x + jumpDirX, b.y + 1) || !bitmap.IsAir(b.x + jumpDirX, b.y + 2)) return false;
        if (!HasLandingZone(bitmap, b)) return false;

        var dy = b.y - a.y;
        var dx = Mathf.Abs(b.x - a.x);

        // v5.7: 同列上跳必然要穿过目标平台底面，先做廉价否决，避免把这种边送进
        // 几百步的物理仿真（同列目标在几何上几乎不可能落到平台顶面）。
        if (dx == 0)
        {
            for (var i = 1; i <= dy + 1; i++)
                if (!bitmap.IsAir(a.x, a.y + i)) return false;
        }

        var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);
        var g = GetGravity();  // Fix 7.3: 统一重力来源
        var vy = jumpSpeed;  // actualJumpSpeed已含1.45x倍率，不再额外乘
        var vx = Mathf.Sign(b.x - a.x) * maxSpeed;

        // ── 第二级：解析抛物线预筛（廉价，允许宽松）──
        // v5.2: 同时算出"保守估计"（水平速度按 70% 计）——保守估计也通过的直接接受，
        // 跳过昂贵的物理仿真。只有"边界情况"才进第三级，把建图开销从 O(全部候选)
        // 降到 O(边界候选)（这正是"仿真让建图变慢、NPC 看起来僵硬"的优化点）。
        var conservativeOk = false;
        var multipliers = new[] { 1.0f, 0.75f, 0.5f };
        foreach (var mult in multipliers)
        {
            var vyTry = vy * mult;
            var tx = dx / Mathf.Max(0.1f, Mathf.Abs(vx));
            var yAtTx = vyTry * tx + 0.5f * g * tx * tx;
            if (yAtTx < dy - 0.5f) continue;

            if (TrajectoryClearBlocks(bitmap, a, b, vx, vyTry, g, tx))
            {
                var txSlow = dx / Mathf.Max(0.1f, Mathf.Abs(vx) * 0.7f);
                var yAtTxSlow = vyTry * txSlow + 0.5f * g * txSlow * txSlow;
                if (yAtTxSlow >= dy - 0.5f) conservativeOk = true;
                break;
            }
        }
        // v5.7: 解析式失败不再直接否决。旧版此处 return false，导致仿真永远
        // 只在“解析通过但70%速度保守失败”的窄带运行——近垂直上跳（到达目标 x
        // 时身体还在平台下方）在解析式就已经被拒，第三级仿真根本到不了。
        // 先用“顶点+落点窗口”的廉价必要条件挡掉真正不可能的边，再交给仿真。
        if (!JumpArcCanReach(jumpSpeed, maxSpeed, dy, dx, Mathf.Abs(g))) return false;
        if (conservativeOk) return true;   // 保守估计可达：无需仿真

        // ── 第三级：统一物理仿真验证（方案B）──
        // 解析式假设水平速度瞬间达到 maxSpeed，而 Body.FixedUpdate 是逐步施加
        // actualMoveForce 加速的；仿真与执行层用同一套力模型。
        // v5.1: 起跳初速取两种候选——助跑（NPC 走到起跳点时通常已有速度）与原地起步，
        // 任一能落到目标即成立。只用原地起步会把大量"跑跳"误判为不可达
        // （实测仿真接入后 astar-null 由 8 升到 32、起点出度由 5~7 降到 4，即漏判助跑跳）。
        // 落点容差 x±2 / y±1（规划目标本身是格级近似）。
        var p = NpcTraversalSim.Params.FromBody(body);
        var startCenter = StandableBlockToBodyCenter(a);
        var targetCenter = StandableBlockToBodyCenter(b);
        foreach (var speedFactor in new[] { 0.7f, 0f })
        {
            var sim = NpcTraversalSim.Simulate(startCenter, jumpDirX, p.JumpSpeed, in p,
                false, jumpDirX * p.MaxSpeed * speedFactor, targetCenter.x);
            if (!sim.Grounded) continue;
            var endBlock = BodyCenterToStandableBlock(sim.EndCenter);
            if (Mathf.Abs(endBlock.x - b.x) <= 2 && Mathf.Abs(endBlock.y - b.y) <= 1) return true;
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
        // v5.7: 不再只看“到达目标 x 时的高度”。近垂直上跳在飞到目标 x 时
        // 身体还在平台下方，但继续上升后可以落上去，旧判定会误杀。
        var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);
        var dy = b.y - a.y;
        var dx = Mathf.Abs(b.x - a.x);
        // 起跳列在目标高度以下必须有连续净空，否则会顶到上方平台/天花板。
        for (var i = 1; i <= dy + 1; i++)
            if (!bitmap.IsAir(a.x, a.y + i)) return false;
        return JumpArcCanReach(jumpSpeed, maxSpeed, dy, dx, Mathf.Abs(GetGravity()));
    }

    /// <summary>
    /// v5.7: 跳跃窗口判定——顶点能超过目标高度，且水平到达时间不晚于
    /// “下降到目标高度”的时间（即落点窗口内能到目标 x）。
    /// </summary>
    private static bool JumpArcCanReach(float vy, float vxAbs, int dy, int dx, float gAbs)
    {
        if (vy <= 0f || gAbs <= 0.01f) return false;
        var dyEff = Mathf.Max(0, dy);
        var apex = vy * vy / (2f * gAbs);
        if (apex < dyEff - 0.5f) return false;

        var disc = vy * vy - 2f * gAbs * dyEff;
        var tLand = (vy + Mathf.Sqrt(Mathf.Max(0f, disc))) / gAbs;
        var tReach = dx / Mathf.Max(0.1f, vxAbs);
        return tReach <= tLand + 0.1f;
    }

    /// <summary>
    /// v3: CrouchJump（蹲跳）建边验证。低顶通道内站立净空不存在，必须用蹲姿碰撞盒
    /// （高2.7格，CrouchClearance=3）扫掠整条抛物线；水平速度按蹲姿真实上限
    /// actualMaxSpeed*0.5。原生actualJumpSpeed=legSpeedMult*jumpSpeed不受crouchAmount影响，
    /// 蹲跳高度不衰减，因此允许落点比起点高最多GetMaxJumpDy格。
    /// </summary>
    private static bool CanCrouchJumpBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b, Body? body = null)
    {
        if (!bitmap.IsCrouchStandableWide(a.x, a.y)) return false;
        if (!HasCrouchLandingZone(bitmap, b)) return false;

        var jumpDirX = b.x >= a.x ? 1 : -1;
        // 起跳方向列需有蹲姿宽度净空（身体宽1.8格）
        for (var i = 0; i < CrouchClearance; i++)
        {
            if (!bitmap.IsAir(a.x + jumpDirX, a.y + i)) return false;
        }

        var dy = b.y - a.y;
        var dx = Mathf.Abs(b.x - a.x);
        var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);
        var g = GetGravity();
        var vy = jumpSpeed;
        var vx = jumpDirX * Mathf.Max(2.5f, maxSpeed * 0.5f);

        var multipliers = new[] { 1.0f, 0.75f, 0.5f };
        foreach (var mult in multipliers)
        {
            var vyTry = vy * mult;
            var tx = dx / Mathf.Abs(vx);
            if (!JumpArcCanReach(vyTry, Mathf.Abs(vx), dy, dx, Mathf.Abs(g))) continue;

            if (TrajectoryClearBlocks(bitmap, a, b, vx, vyTry, g, tx, CrouchClearance))
                return true;
        }

        return false;
    }

    /// <summary>v3: 蹲姿着陆区验证（3格净空+2格宽通道+脚下地面，且左右有冗余）。</summary>
    private static bool HasCrouchLandingZone(in TerrainBitmap bitmap, Vector2Int pos)
    {
        if (!bitmap.IsCrouchStandableWide(pos.x, pos.y)) return false;
        return bitmap.IsCrouchStandableWide(pos.x + 1, pos.y) ||
               bitmap.IsCrouchStandableWide(pos.x - 1, pos.y) ||
               bitmap.IsSolid(pos.x, pos.y - 2);
    }

    private static bool CanDropBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b,
        int stride = 1, int clearance = StandingClearance, bool crouchLanding = false)
    {
        var dx = b.x - a.x;
        if (dx != 0)
            return CanDropPath(bitmap, a, b, dx > 0 ? 1 : -1, stride, clearance, crouchLanding);
        // v4.2: 正下方（同列）——NPC需先水平移出平台再落下，左右任一侧可通即可。
        return CanDropPath(bitmap, a, b, -1, stride, clearance, crouchLanding)
            || CanDropPath(bitmap, a, b, 1, stride, clearance, crouchLanding);
    }

    /// <summary>
    /// v4.2: 下落路径检查（起点列取悬崖外侧 a.x+side，随后斜线插值到 b.x）。
    ///
    /// 关键修正：可站立点 a 的正下方 (a.x, a.y-1) 是站立平台本身
    /// （IsStandableWide 要求 (wx,wy-1) 实心），而旧版第一次采样 i=1 恰好
    /// 检查该格 —— 必然命中地面返回 false。也就是说**旧版 CanDropBetween 对
    /// 平台边缘的正常下落几乎恒为 false**，所有垂直/深落差下落边都建不出来，
    /// 只能依赖 CanJumpBetween 的反向 Drop（且 dy 必须落在跳跃窗口内）。
    /// 日志中"目标在正下方20~35格 → goalIn=0/图不连通 → astar-null"全部源于此，
    /// 与 MaxFallDepth 取值无关（改大数值也不会生效）。
    /// </summary>
    private static bool CanDropPath(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b, int side, int stride,
        int clearance, bool crouchLanding)
    {
        var dropDist = a.y - b.y;
        if (dropDist <= 0) return false;
        var startX = a.x + side;

        // v5.5: 采样步数必须覆盖"水平跨度"，不能只按垂直落差循环。
        // 旧版循环 dropDist 次、checkX 由 t=i/dropDist 插值：当边是"几乎水平的长距离 Drop"
        // （日志实证 (502,990)->(496,989)：dx=-6 却 dy=-1，dropDist=1）时只采样 1 个点，
        // 且 t=1 直接落到终点列，中间 5 格里的墙完全漏检——于是建出"走出去必然撞墙"的
        // 乐观 Drop 边。NPC 在崖边反复 GapJump/WallJump 被弹回原点直到 jump/wallcap suppress，
        // 而玩家在同一缺口是跑出边缘、撞墙后沿墙垂直掉落 12 格下去。
        var steps = Mathf.Max(dropDist, Mathf.Abs(b.x - a.x));
        for (var i = 1; i <= steps; i += stride)
        {
            if (!DropColumnClear(bitmap, a, b, steps, side, startX, i, clearance)) return false;
        }
        // v4: 大步长（深落差）采样可能漏掉贴近落点的末段，补检
        if (stride > 1)
        {
            for (var i = Mathf.Max(1, steps - stride + 1); i <= steps; i++)
                if (!DropColumnClear(bitmap, a, b, steps, side, startX, i, clearance)) return false;
        }

        return crouchLanding ? HasCrouchLandingZone(bitmap, b) : HasLandingZone(bitmap, b);
    }

    /// <summary>v4.2: 下落柱线单点检查（本列+下落方向邻列各需 clearance 格空气）。</summary>
    private static bool DropColumnClear(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b,
        int steps, int step, int startX, int i, int clearance)
    {
        // v5.5: 沿"起点外侧 -> 落点"的直线参数化采样。旧版 checkY=a.y-i（按 i 逐格下移）、
        // checkX 按 i/dropDist 插值，等于把水平跨度压缩到垂直落差的尺度上：dy=1 的
        // 水平长边只采一个点且直接落在终点列，中段全部漏检。
        var t = (float)i / steps;
        var checkY = Mathf.RoundToInt(Mathf.Lerp(a.y, b.y, t));
        var checkX = Mathf.RoundToInt(Mathf.Lerp(startX, b.x, t));
        // v5.7: 旧版只查 2 格空气，5 格高身体的下落柱线可能穿过 3-4 格净空的缝隙；
        // 按姿态 clearance 全高检查，且双列宽度都查。
        for (var k = 0; k < clearance; k++)
        {
            if (!bitmap.IsAir(checkX, checkY + k)) return false;
            if (!bitmap.IsAir(checkX + step, checkY + k)) return false;
        }
        return true;
    }

    /// <summary>
    /// v3: 在起跳点脚下高度找最近可蹬踏墙列。返回1-3格水平距离与方向；
    /// 0=无墙。1格=贴墙原地蹬，2-3格=先朝墙起跳再接蹬墙（JumpWallClimb）。
    /// </summary>
    private static int FindWallDistance(in TerrainBitmap bitmap, int x, int y, out int side)
    {
        side = 0;
        for (var d = 1; d <= 3; d++)
        {
            if (FindWallDistanceAtSide(bitmap, x, y, -1) == d) { side = -1; return d; }
            if (FindWallDistanceAtSide(bitmap, x, y, 1) == d) { side = 1; return d; }
        }
        return 0;
    }

    /// <summary>v5.7: 在所有墙侧/墙距中找一面真正能覆盖 target 高度的墙。
    /// 旧版 FindWallDistance 只返回最近墙，脚边矮台阶会遮蔽后方高墙。</summary>
    private static bool TryFindClimbWall(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b,
        Body? body, out int wallDist, out int wallSide)
    {
        wallDist = 0;
        wallSide = 0;
        var dy = b.y - a.y;
        if (dy <= 0) return false;
        var maxJump = GetMaxJumpDy(body);

        for (var d = 1; d <= 3; d++)
        {
            for (var side = -1; side <= 1; side += 2)
            {
                if (FindWallDistanceAtSide(bitmap, a.x, a.y, side) != d) continue;

                var compound = d >= 2;
                var maxDy = compound
                    ? Mathf.Min(MaxWallClimbHeight + maxJump, MaxWallClimbCompound)
                    : MaxWallClimbHeight;
                if (dy > maxDy) continue;
                if (!CanWallClimbBetween(bitmap, a, b, d, side)) continue;

                wallDist = d;
                wallSide = side;
                return true;
            }
        }
        return false;
    }

    /// <summary>v3: 指定方向上的墙距离（0=无墙）。中间格必须全空气，保证起跳/助跑通道。</summary>
    private static int FindWallDistanceAtSide(in TerrainBitmap bitmap, int x, int y, int side)
    {
        for (var d = 1; d <= 3; d++)
        {
            var open = true;
            for (var k = 1; k < d; k++)
            {
                if (!bitmap.IsAir(x + side * k, y)) { open = false; break; }
            }
            if (open && bitmap.IsSolid(x + side * d, y)) return d;
        }
        return 0;
    }

    /// <summary>
    /// v3: 蹬墙爬升建边验证（wallDist=1为WallClimb，wallDist≥2为JumpWallClimb）。
    /// 反编译约束（Body.Jump + HandleGroundedState）：
    /// - 蹬墙窗口 timeSinceSlid &lt; 0.21s，要求 moveDir 持续压墙建立 sliding；
    /// - 攀爬爪 firstWallJump 允许同面墙连蹬；
    /// - 墙列实心率≥60%且连续空腔≤1格（1格凹陷可靠惯性+滑墙窗口滑过）。
    /// 起跳点到墙之间必须全空气（先跳过去不撞墙），身体列/摆动列全程净空，
    /// 落点必须有可站立平台。
    /// </summary>
    private static bool CanWallClimbBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b,
        int wallDist, int wallSide, bool requireLanding = true)
    {
        var dy = b.y - a.y;
        if (dy <= 0 || wallDist <= 0 || wallSide == 0) return false;

        // 落点应在蹬墙侧或墙顶附近，不允许规划"蹬右墙却落到左后方"。
        if ((b.x - a.x) * wallSide < -1) return false;

        var oppDist = FindWallDistanceAtSide(bitmap, a.x, a.y, -wallSide);
        var maxGap = Mathf.Max(wallDist, oppDist <= 2 ? oppDist : 0);

        // 身体列 + 起跳点到墙之间的通道（以及近距烟囱对侧通道），攀爬区间+头顶1格全空气
        for (var i = 1; i <= dy + 1; i++)
        {
            if (!bitmap.IsAir(a.x, a.y + i)) return false;
            for (var k = 1; k < maxGap; k++)
            {
                if (wallDist > k && !bitmap.IsAir(a.x + wallSide * k, a.y + i)) return false;
                if (oppDist <= 2 && oppDist > k && !bitmap.IsAir(a.x - wallSide * k, a.y + i)) return false;
            }
        }

        // 主墙列可蹬踏性检查（起点上方1格到目标高度）
        var wallX = a.x + wallSide * wallDist;
        if (!CheckWallColumn(bitmap, wallX, a.y + 1, a.y + dy)) return false;

        // v3: 近距烟囱（对侧墙≤2格）必须两侧都能蹬，否则左右交替连蹬会中断；
        // 远处偶发墙面不参与蹬墙循环，无需检查。
        if (oppDist <= 2 && !CheckWallColumn(bitmap, a.x - wallSide * oppDist, a.y + 1, a.y + dy))
            return false;

        // v5.7: 墙面中继节点（OnWall）本身不是可站立点，链内边只校验墙面/身体列，
        // 由链尾的“翻上地面”边负责 requireLanding=true 的落点检查。
        return !requireLanding || HasLandingZone(bitmap, b);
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

    /// <summary>v5.7: 悬空节点换乘/绳中段跳出的空气通道检查。沿 A→B 直线逐格检查
    /// clearance 格身体净空；隔墙/穿岩的换乘边不再生成（旧版只按距离建边）。</summary>
    private static bool HasClearTransferLine(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b, int clearance)
    {
        var steps = Mathf.Max(Mathf.Abs(b.x - a.x), Mathf.Abs(b.y - a.y));
        if (steps <= 0) return true;
        for (var i = 1; i < steps; i++)
        {
            var t = (float)i / steps;
            var x = Mathf.RoundToInt(Mathf.Lerp(a.x, b.x, t));
            var y = Mathf.RoundToInt(Mathf.Lerp(a.y, b.y, t));
            for (var k = 0; k < clearance; k++)
                if (!bitmap.IsAir(x, y + k)) return false;
        }
        return true;
    }

    /// <summary>
    /// 用位图采样轨迹，检查是否无碰撞（8点采样）。
    /// Fix 7.2: 盒体扫掠 - 每采样点检查身体覆盖的块区（本列+运动方向邻列 × 5格高），
    /// 抛物线顶点距天花板不足5格（站立碰撞体高5.2）时判失败，不再规划必撞头的跳跃。
    /// </summary>
    private static bool TrajectoryClearBlocks(in TerrainBitmap bitmap, Vector2Int fromBlock, Vector2Int toBlock,
        float vx, float vy, float g, float tx)
        => TrajectoryClearBlocks(bitmap, fromBlock, toBlock, vx, vy, g, tx, StandingClearance);

    /// <summary>v3: 带碰撞盒高度的轨迹扫掠（站立5格 / 蹲姿3格）。</summary>
    private static bool TrajectoryClearBlocks(in TerrainBitmap bitmap, Vector2Int fromBlock, Vector2Int toBlock,
        float vx, float vy, float g, float tx, int clearance)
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

            // 盒体扫掠：身体宽1.8覆盖本列+运动方向邻列，高度按当前姿态碰撞盒
            for (var cx = 0; cx <= 1; cx++)
            {
                var bx = blockPos.x + cx * dirX;
                for (var by = 0; by < clearance; by++)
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

    /// <summary>v4: 部分路径最少前进量（启发式时间秒）。低于此值视为"原地不动"，仍按不可达处理，
    /// 避免 NPC 在最近可达点反复规划出只有1-2个节点的碎片路径而抖动。</summary>
    private const float PartialPathMinGain = 1.0f;

    /// <summary>
    /// A*搜索。v4: 搜索耗尽（open空/节点上限）但已探索到明显更接近目标的节点时，
    /// 返回该节点的"部分路径"（reachedGoal=false），让NPC先走到最近可达点，
    /// 到达后行为层会重新规划。旧版直接返回null -> astar-null -> 直扑 -> 站桩，
    /// 是"玩家在NPC不可达处时NPC原地发呆"的主因（日志178次astar-null中goalIn=0占多数）。
    /// </summary>
    private static List<(int Node, WaypointEdge Edge)>? AStarSearch(
        WaypointGraph graph, int startIdx, int goalIdx, float walkSpeed, float jumpSpeed,
        int ownerId, out bool reachedGoal)
    {
        reachedGoal = false;
        if (startIdx < 0 || goalIdx < 0) return null;
        if (startIdx == goalIdx)
        {
            reachedGoal = true;
            return new List<(int, WaypointEdge)>
                { (startIdx, new WaypointEdge(startIdx, PathAction.Walk, 0f)) };
        }

        var open = new PriorityQueue();
        var cameFrom = new Dictionary<int, int>();
        var cameEdge = new Dictionary<int, WaypointEdge>();  // v3.1: 记录"从父节点到当前节点实际选择哪条边"
        var gScore = new Dictionary<int, float> { [startIdx] = 0 };
        var closed = new HashSet<int>();

        var startH = Heuristic(graph, startIdx, goalIdx, walkSpeed, jumpSpeed);
        var bestIdx = startIdx;
        var bestH = startH;

        open.Enqueue(new PathNode(startIdx, startH));

        var nodeCount = 0;
        while (open.Count > 0 && nodeCount < MaxSearchNodes)
        {
            nodeCount++;
            var current = open.Dequeue();

            // v4.3: 同坐标不同姿态（Grounded/Crouched孪生节点）也算到达。
            // 旧版只比较节点索引，A*走到目标坐标的"另一姿态"版本时不算到达
            // （日志实证：partial path -> (514,981) (target (514,981) unreachable)），
            // 导致每次寻路都返回部分路径 → 不入缓存 → 反复重规划。
            if (current.Pos == goalIdx ||
                graph.Nodes[current.Pos].BlockPos == graph.Nodes[goalIdx].BlockPos)
            {
                reachedGoal = true;
                return ReconstructPath(cameFrom, cameEdge, current.Pos);
            }

            if (closed.Contains(current.Pos)) continue;
            closed.Add(current.Pos);

            // v4: 记录已探索到的最接近目标节点（部分路径候选）
            var currentH = Heuristic(graph, current.Pos, goalIdx, walkSpeed, jumpSpeed);
            if (currentH < bestH)
            {
                bestH = currentH;
                bestIdx = current.Pos;
            }

            if (!graph.Edges.TryGetValue(current.Pos, out var edges)) continue;

            foreach (var edge in edges)
            {
                if (closed.Contains(edge.Target)) continue;

                var fromBlock = graph.Nodes[current.Pos].BlockPos;
                var toBlock = graph.Nodes[edge.Target].BlockPos;
                var edgeKey = new DisabledEdgeKey(fromBlock, toBlock, edge.Action, ownerId);
                if (_disabledEdges.TryGetValue(edgeKey, out var disabledUntil))
                {
                    if (disabledUntil > Time.time) continue;
                    _disabledEdges.Remove(edgeKey);
                }
                // 兼容全局禁边：owner=0 的条目对所有 NPC 生效。
                if (ownerId != 0)
                {
                    var globalKey = new DisabledEdgeKey(fromBlock, toBlock, edge.Action, 0);
                    if (_disabledEdges.TryGetValue(globalKey, out var globalUntil))
                    {
                        if (globalUntil > Time.time) continue;
                        _disabledEdges.Remove(globalKey);
                    }
                }

                var tentativeG = gScore[current.Pos] + edge.Cost;
                if (!gScore.TryGetValue(edge.Target, out var existingG) || tentativeG < existingG)
                {
                    gScore[edge.Target] = tentativeG;
                    cameFrom[edge.Target] = current.Pos;
                    cameEdge[edge.Target] = edge;  // 同节点对多条不同动作边时保留A*实际选中的那条（含墙/绳元数据）
                    var f = tentativeG + Heuristic(graph, edge.Target, goalIdx, walkSpeed, jumpSpeed);
                    open.Enqueue(new PathNode(edge.Target, f));
                }
            }
        }

        // v4: 搜索耗尽。有实质进展时返回部分路径（未达目标）。
        if (bestIdx != startIdx && bestH < startH - PartialPathMinGain)
            return ReconstructPath(cameFrom, cameEdge, bestIdx);

        return null;
    }

    /// <summary>
    /// v5.7: 与边代价一致的启发式下界。旧版竖直项用 sqrt(2dy/g)，对小 dy 是**高估**
    /// （阶梯 Walk 实际只加 0.15，而启发式加 0.45），A* 不可采纳。
    /// 上行用 dy/jumpSpeed（受重力减速，实际时间只会更长）；下行用自由落体时间。
    /// </summary>
    private static float Heuristic(WaypointGraph graph, int fromIdx, int toIdx, float walkSpeed, float jumpSpeed)
    {
        var a = graph.Nodes[fromIdx].BlockPos;
        var b = graph.Nodes[toIdx].BlockPos;
        var dx = Mathf.Abs(b.x - a.x);
        var dy = b.y - a.y;

        var g = Mathf.Abs(GetGravity());
        var hTime = dx / Mathf.Max(1f, walkSpeed);
        if (dy > 0)
            hTime += dy / Mathf.Max(1f, jumpSpeed);
        else
            hTime += Mathf.Sqrt(2f * Mathf.Abs(dy) / g);

        return hTime;
    }

    private static List<(int Node, WaypointEdge Edge)> ReconstructPath(
        Dictionary<int, int> cameFrom, Dictionary<int, WaypointEdge> cameEdge, int current)
    {
        var path = new List<(int, WaypointEdge)>
            { (current, new WaypointEdge(current, PathAction.Walk, 0f)) };
        while (cameFrom.TryGetValue(current, out var prev))
        {
            path.Add((prev, cameEdge[current]));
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
    /// NPC的endedJump恒为false -> gravityScale恒=1（Body.cs:2863），跳跃全程使用此重力。
    /// </summary>
    private static float GetGravity()
    {
        var g = Physics2D.gravity.y;
        return g < -0.01f ? g : -9.81f;
    }

    /// <summary>
    /// Fix 7.3: 动态跳跃高度窗口。maxDy = floor(vy²/2|g|) - 1格安全余量，clamp[1,MaxJumpRise]。
    /// v4: 上限 6 -> 12。反编译确认NPC恒全高跳（endedJump不会被原生设置，见Body.FixedUpdate:2863），
    /// jumpSpeed=26时理论跳高约34格；旧上限6把7~12格的平台跳跃全判成不可达。
    /// 天花板撞头风险由TrajectoryClearBlocks的5格盒体扫掠兜住（会拒绝顶不住的跳跃）。
    /// 受伤/超重NPC的actualJumpSpeed下降时窗口自动收缩。
    /// </summary>
    private static int GetMaxJumpDy(Body? body)
    {
        var (jumpSpeed, _) = GetActualJumpParams(body);
        var g = Mathf.Abs(GetGravity());
        var maxDy = Mathf.FloorToInt(jumpSpeed * jumpSpeed / (2f * g)) - 1;
        return Mathf.Clamp(maxDy, 1, MaxJumpRise);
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

    /// <summary>v5.7: 路径缓存的能力档 hash。跳跃/移动能力不同的 NPC 不能复用同一份路径。</summary>
    private static int GetBodyCapabilityHash(Body? body)
    {
        var (jumpSpeed, maxSpeed) = GetActualJumpParams(body);
        var jump = Mathf.RoundToInt(Mathf.Clamp(jumpSpeed, 0f, 100f) * 10f);
        var walk = Mathf.RoundToInt(Mathf.Clamp(maxSpeed, 0f, 100f) * 10f);
        return (jump * 397) ^ walk;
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

    /// <summary>
    /// v2.6: RegionGraph中继点统一解析（长距离主路径 + 短距离astar-null兜底共用）。
    /// 返回本次局部寻路应使用的软目标（途径portal附近可站立锚点）。
    /// 旧版三处静默断点（日志实证actualGoalBlock退化为远端原始目标后astar-null）：
    ///  1) 途径点全部超距时bestIdx=-1直接放弃 -> 兜底用regionPath[1]（相邻边界portal）
    ///  2) anchor半径8格在绳井/大开口场景找不到standable -> 放宽到12
    ///  3) anchor失败即放弃 -> 再用FindNearestNavigable(portal,12)兜底
    /// </summary>
    private static bool TryGetRegionRelay(Vector2Int startBlock, Vector2Int goalBlock,
        out Vector2Int relayBlock, out Vector2 relayWorld)
        => TryGetRegionRelay(startBlock, goalBlock, 0, out relayBlock, out relayWorld);

    /// <summary>v5.7: attempt=0 取最远可达 portal，失败后 attempt=1 取下一个，
    /// 让“第一个 relay 局部图仍不连通”的长绕行有第二次机会。</summary>
    private static bool TryGetRegionRelay(Vector2Int startBlock, Vector2Int goalBlock, int attempt,
        out Vector2Int relayBlock, out Vector2 relayWorld)
    {
        relayBlock = InvalidPos;
        relayWorld = default;
        var regionPath = RegionGraph.FindRegionPath(startBlock, goalBlock);
        if (regionPath == null || regionPath.Count <= 1)
        {
            // 诊断：portal配对断链/BFS耗尽都落这里，下次日志可精确定位
            DebugTools.NpcDbg.LogThrottled("fp_relay_null", 1f,
                $"[FindPath] region-relay null start={startBlock} goal={goalBlock}");
            return false;
        }

        // v2.7: 只在途径portal里选relay，排除终点b（最后一个元素）。短距兜底场景
        // 终点欧氏距离近（24格≤25）但局部图不连通（绕行出界），选b当relay等于
        // 没绕行->重建图仍astar-null。relay必须是绕行链上的portal，走到后行为层
        // repath下一段（此时已在goal连通侧，直连可达）。
        var candidates = new List<int>();
        for (var i = 1; i < regionPath.Count - 1; i++)
        {
            if (Vector2Int.Distance(startBlock, regionPath[i]) <= MaxScanRadius - 5)
                candidates.Add(i);
            else
                break;
        }
        if (candidates.Count == 0) candidates.Add(1);   // 兜底：最近的途径portal

        var pick = candidates.Count - 1 - attempt;
        if (pick < 0) return false;
        var portalIndex = candidates[pick];

        var relay = FindPortalApproachAnchor(startBlock, regionPath[portalIndex], 12);
        if (relay == InvalidPos)
            relay = FindNearestNavigable(regionPath[portalIndex], 12, allowCrouch: true);
        if (relay == InvalidPos)
        {
            DebugTools.NpcDbg.LogThrottled("fp_relay_anchor", 1f,
                $"[FindPath] region-relay anchor-fail portal={regionPath[portalIndex]} start={startBlock}");
            return false;
        }

        relayBlock = relay;
        relayWorld = StandableBlockToBodyCenter(relay);
        return true;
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

    /// <summary>
    /// v2.6: 目标块投影到最近攀爬绳（同高度、x对齐绳列）。玩家悬绳场景goal的
    /// 可达性兜底；BuildClimbableEdges的绳中段接入使该节点经Climb/Drop连到绳端点。
    /// 8格内无绳返回InvalidPos。
    /// </summary>
    /// <summary>v5.7: 悬空换乘边没有直接的 rope 引用时，按节点世界位置找最近绳索。</summary>
    private static int GetNearestRopeId(Vector2Int block)
    {
        var rope = Climbable.GetClosestClimbable(StandableBlockToBodyCenter(block));
        return rope != null ? rope.GetInstanceID() : 0;
    }

    /// <summary>v5.7: 按实例 id 找规划时选中的绳索。找不到返回 null（调用方回退最近绳）。</summary>
    public static Climbable? FindClimbableById(int id)
    {
        if (id == 0 || Climbable.allClimbables == null) return null;
        foreach (var climbable in Climbable.allClimbables)
            if (climbable != null && climbable.GetInstanceID() == id) return climbable;
        return null;
    }

    private static Vector2Int ProjectOntoNearestClimbable(Vector2Int center)
    {
        if (Climbable.allClimbables == null || WorldGeneration.world == null) return InvalidPos;
        var best = InvalidPos;
        var bestDist = float.MaxValue;
        foreach (var climbable in Climbable.allClimbables)
        {
            if (climbable == null || climbable.points == null || climbable.points.Count < 2) continue;
            var b = climbable.bounds;
            // 同高度范围内（y在绳span内），找x距center最近的绳
            if (center.y < b.min.y - 2 || center.y > b.max.y + 2) continue;
            var topBlock = WorldGeneration.world.WorldToBlockPos(climbable.points[climbable.points.Count - 1]);
            var bottomBlock = WorldGeneration.world.WorldToBlockPos(climbable.points[0]);
            var ropeX = (topBlock.x + bottomBlock.x) / 2;
            var candidate = new Vector2Int(ropeX, Mathf.Clamp(center.y, bottomBlock.y, topBlock.y));
            var d = Mathf.Abs(ropeX - center.x);
            if (d < bestDist)
            {
                bestDist = d;
                best = candidate;
            }
        }
        return bestDist <= 8 ? best : InvalidPos;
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
    private static readonly Dictionary<(int, int, int), NegativeEntry> _negCache = new();
    private const float NegativeCacheTtl = 3f;

    private readonly struct NegativeEntry
    {
        public readonly Vector2Int From;
        public readonly Vector2Int To;
        public readonly int BodyHash;
        public readonly float Time;
        public NegativeEntry(Vector2Int from, Vector2Int to, int bodyHash, float time)
        { From = from; To = to; BodyHash = bodyHash; Time = time; }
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

    /// <summary>v5.7: 上次FindPath是否真正到达请求目标（部分路径/预算不足均为 false）。
    /// 传送校验用它区分“走到目标附近的可达点”和“实际到达玩家”。</summary>
    public static bool LastFindPathReachedGoal { get; private set; }

    private static bool TryAcquireBudget()
    {
        if (Time.frameCount != _budgetFrame) { _budgetFrame = Time.frameCount; _budgetUsed = 0; }
        if (_budgetUsed >= MaxGraphBuildsPerFrame) return false;
        _budgetUsed++;
        return true;
    }

    // ─── LRU缓存管理 ───

    private static bool TryGetCached((int, int, int) key, Vector2Int start, Vector2Int goal, int bodyHash, out List<PathStep> path)
    {
        // Fix 8.8: 哈希冲突校验 - key相同但实际起终点/能力档不同视为未命中
        if (_pathCache.TryGetValue(key, out var entry) && entry.Start == start && entry.Goal == goal
            && entry.BodyHash == bodyHash)
        {
            _lruOrder.Remove(_lruNodes[key]);
            _lruOrder.AddFirst(_lruNodes[key]);
            path = entry.Path;
            return true;
        }
        path = null!;
        return false;
    }

    private static void AddToCache((int, int, int) key, Vector2Int start, Vector2Int goal, int bodyHash, List<PathStep> path)
    {
        // Fix 8.8: 已存在同key（哈希冲突或重复写入）-> 覆盖并复用LRU节点，避免_lruOrder重复节点
        if (_lruNodes.TryGetValue(key, out var existing))
        {
            _lruOrder.Remove(existing);
            _lruOrder.AddFirst(existing);
            _pathCache[key] = new CachedPath(start, goal, bodyHash, new List<PathStep>(path));
            return;
        }

        if (_pathCache.Count >= MaxCacheEntries)
        {
            var oldest = _lruOrder.Last!;
            _pathCache.Remove(oldest.Value);
            _lruNodes.Remove(oldest.Value);
            _lruOrder.RemoveLast();
        }

        var node = new LinkedListNode<(int, int, int)>(key);
        _lruOrder.AddFirst(node);
        _lruNodes[key] = node;
        _pathCache[key] = new CachedPath(start, goal, bodyHash, new List<PathStep>(path));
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
        _edgeFailCounts.Clear();  // v2.4: 地形已变，失败计数作废
        _edgeLastFail.Clear();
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
        WorldGrid.ClearAll();
        SurfaceGraph.ClearAll();
        SurfacePrewarm.Clear();
        NavQuery.ClearAll();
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

public enum PathAction { Walk, Stand, Jump, Drop, WallClimb, Crouch, Climb, Bounce, CrouchJump, JumpWallClimb }

public readonly struct PathStep
{
    public readonly Vector2 Position;
    public readonly PathAction Action;
    /// <summary>v5.7: 该动作在路点图中的真实源/目标方块。执行失败时按这对 block 禁边，
    /// 不再用"前一个路点世界坐标"反推（string pull/部分路径下会禁错边）。</summary>
    public readonly Vector2Int FromBlock;
    public readonly Vector2Int ToBlock;
    /// <summary>v5.7: 规划器选中的墙侧/墙距/绳索实例。执行层按此执行，不再重新找最近墙/绳。</summary>
    public readonly sbyte WallSide;
    public readonly int WallDist;
    public readonly int RopeId;

    public PathStep(Vector2 pos, PathAction action)
        : this(pos, action, default, default, 0, 0, 0) { }

    public PathStep(Vector2 pos, PathAction action, Vector2Int fromBlock, Vector2Int toBlock,
        sbyte wallSide = 0, int wallDist = 0, int ropeId = 0)
    {
        Position = pos;
        Action = action;
        FromBlock = fromBlock;
        ToBlock = toBlock;
        WallSide = wallSide;
        WallDist = wallDist;
        RopeId = ropeId;
    }
}

// ─── 路点图数据结构 ───

/// <summary>
/// 路点姿态（状态空间搜索的"状态"维度）。
/// v5 方案B-2: 新增 OnWall —— 贴墙悬空态，使"连续蹬墙任意高度"可被 A* 表达。
/// v5 方案B-3: 新增 OnRope —— 绳上中继态，使"爬到绳中段跳向平台/换绳"可被表达。
/// 这两类状态节点都不参与常规建边（BuildEdges），由各自的 Build*Nodes 专门连接。
/// </summary>
internal enum WaypointStance { Grounded, Crouched, OnWall, OnRope }

internal sealed class WaypointGraph
{
    public readonly List<WaypointNode> Nodes = new();
    public readonly Dictionary<int, List<WaypointEdge>> Edges = new();
    private readonly Dictionary<(Vector2Int, WaypointStance), int> _nodeIndex = new();
    public int StartIdx = -1;
    public int GoalIdx = -1;

    public int AddNode(Vector2Int blockPos, WaypointStance stance = WaypointStance.Grounded)
    {
        var key = (blockPos, stance);
        if (_nodeIndex.TryGetValue(key, out var existing)) return existing;
        Nodes.Add(new WaypointNode(blockPos, stance));
        var idx = Nodes.Count - 1;
        _nodeIndex[key] = idx;
        return idx;
    }

    public void AddEdge(int from, int to, PathAction action, float cost,
        sbyte wallSide = 0, int wallDist = 0, int ropeId = 0)
    {
        if (!Edges.TryGetValue(from, out var list))
        {
            list = new List<WaypointEdge>();
            Edges[from] = list;
        }
        foreach (var e in list)
            if (e.Target == to && e.Action == action) return;
        list.Add(new WaypointEdge(to, action, cost, wallSide, wallDist, ropeId));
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
    /// <summary>v5.7: 动作元数据——WallClimb/JumpWallClimb 的墙侧与墙距，Climb 的绳索实例 id。</summary>
    public readonly sbyte WallSide;
    public readonly int WallDist;
    public readonly int RopeId;
    public WaypointEdge(int target, PathAction action, float cost,
        sbyte wallSide = 0, int wallDist = 0, int ropeId = 0)
    {
        Target = target;
        Action = action;
        Cost = cost;
        WallSide = wallSide;
        WallDist = wallDist;
        RopeId = ropeId;
    }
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
    private float _standBeforeTimer;   // v4: "先站起再跳"等待计时，超时放弃等待（避免贴墙时死等）
    private const float WaypointReachDist = 1.2f;
    private const float StuckTimeout = 2.5f;
    private const float StuckTimeoutClimb = 4f;
    private const float BaseActionTime = 4f;
    // v4.4: 12 -> 30。爬绳/蹬墙按 |Δy|/1.2+2 计时，24格蹬墙需22s、36格绳需14s，
    // 旧上限12s会让长攀爬在完成前被判TIMEOUT（边禁用->重规划->再超时的死循环）。
    private const float MaxMobilityActionTime = 30f;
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

    // ─── v2.1: 操作链衔接（动作上下文跨路点存活） ───
    private bool _wpWasAirborne;      // 当前路点执行期间是否滞空过（空中动作必须真正起跳/下落过才算完成）
    private float _blockedTimer;      // Motor连续Blocked时长（快速失败反馈，不等满stuck超时）
    private const float BlockedFailTime = 1.5f;

    // ─── v2.2: 净进展检测（治左右晃/直扑站桩） ───
    // stuck检测看总位移量，「跳-掉-走回」「左右来回晃」位移大却无净逼近，永不触发。
    // 这里跟踪到当前目标的历史最小距离，采样窗内未创净新低则累计，
    // 连续3窗(约2.4s)无净进展 -> 位置纠正/失败重规划(Tick)或ForceRepath(直扑)。
    private Vector2 _progressTarget;
    private bool _progressActive;
    private float _bestDist;
    private float _progressTimer;
    private int _noProgressStreak;
    private const float ProgressSampleInterval = 0.8f;
    private const int ProgressFailLimit = 3;
    private const float ProgressNewLowMargin = 0.25f;

    public bool IsFinished => _path.Count == 0 || _currentIndex >= _path.Count;
    public Vector2 CurrentTarget => IsFinished ? _body.transform.position : _path[_currentIndex].Position;
    public Vector2 PathEnd => IsFinished ? _body.transform.position : _path[_path.Count - 1].Position;
    public PathAction CurrentAction => IsFinished ? PathAction.Walk : _path[_currentIndex].Action;
    // v2.4: ForceRepath时不算"执行中"--FailCurrentAction已终止动作(_motor.Stop)，
    // 但_currentIndex仍指着失败的移动动作，旧版此属性恒true会阻止行为层repath，
    // Tick又因_actionTimer未清零每帧再触发TIMEOUT（日志6071次同坐标死循环根因）。
    public bool IsCommittedMobilityAction => !IsFinished && !ForceRepath &&
        CurrentAction is PathAction.Jump or PathAction.Drop or PathAction.WallClimb or PathAction.Climb or PathAction.Bounce
            or PathAction.CrouchJump or PathAction.JumpWallClimb;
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
        _wpWasAirborne = false;
        _blockedTimer = 0f;
        _progressActive = false;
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
        _wpWasAirborne = false;
        _blockedTimer = 0f;
        _progressActive = false;
        _standBeforeTimer = 0f;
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
        _motor.SetPlannedAction(null);  // v3: 直扑是Auto模式，不由路点动作标签约束
        _motor.SetDestination(target);
        // v2.2: 直扑净进展检测。LOS判定可直扑但身体过不去（窄缝/隐形台阶）时，
        // Motor在障碍前反复尝试或站桩且无人反馈（行为层不看DriveDirect返回值），
        // 这里连续3窗无净逼近 -> ForceRepath让行为层切路径模式重规划。
        if (CheckNoProgress((Vector2)_body.transform.position, target, dt) && !IsCommittedMobilityAction)
        {
            ForceRepath = true;
            _noProgressStreak = 0;
            _progressTimer = 0f;
            DebugTools.NpcDbg.Log($"[PathFollower] direct no-progress pos={_body.transform.position} target={target} best={_bestDist:F1}");
        }
        return _motor.Tick(dt);
    }

    /// <summary>
    /// v2.2: 净进展检测。返回true=连续无净逼近超限（左右晃/原地横走/反复失败循环）。
    /// 滞空暂停累计（跳跃弧线中途距目标自然回升是正常物理，非无进展）；
    /// 换目标/路点自动重置基线。净新低=比历史最小距离再逼近0.25格以上。
    /// </summary>
    private bool CheckNoProgress(Vector2 pos, Vector2 target, float dt)
    {
        if (!_progressActive || _progressTarget != target)
        {
            _progressActive = true;
            _progressTarget = target;
            _bestDist = float.MaxValue;
            _noProgressStreak = 0;
            _progressTimer = 0f;
        }
        var d = Vector2.Distance(pos, target);
        if (d < _bestDist - ProgressNewLowMargin)
        {
            _bestDist = d;
            _noProgressStreak = 0;
            _progressTimer = 0f;
            return false;
        }
        if (!_body.grounded) return false;  // 滞空暂停累计
        _progressTimer += dt;
        if (_progressTimer < ProgressSampleInterval) return false;
        _progressTimer = 0f;
        return ++_noProgressStreak >= ProgressFailLimit;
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
            (step.Action is PathAction.Jump or PathAction.Drop or PathAction.Bounce
                or PathAction.WallClimb or PathAction.CrouchJump or PathAction.JumpWallClimb);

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

        // v3.1: 绳端处理。原生HandleClimbing到端点只会把progress钳住不动
        // （Body.cs:2971-2974），不会自动StopClimbing；而路点锚点可能离绳端
        // 1-2格（FindNearestStandable的3格搜索），dist<1.2可能永远不成立
        // -> NPC挂在绳端不跳，直到TIMEOUT。这里用climbableProgress直接判断绳端：
        // 上爬到底跳离绳索，下爬到底主动脱绳并推进。
        if (_body.currentClimbable != null && step.Action == PathAction.Climb)
        {
            var rope = _body.currentClimbable;
            var climbingUp = step.Position.y >= pos.y - 0.2f;
            var atRopeEnd = climbingUp
                ? _body.climbableProgress >= rope.totalLength - 0.25f
                : _body.climbableProgress <= 0.25f;

            if (atRopeEnd)
            {
                if (climbingUp)
                {
                    DebugTools.NpcDbg.Log($"[PathFollower] rope end up pos={pos} progress={_body.climbableProgress:F1}/{rope.totalLength:F1}");
                    if (TryJumpFromRope(pos)) return true;
                }
                else
                {
                    DebugTools.NpcDbg.Log($"[PathFollower] rope end down pos={pos} progress={_body.climbableProgress:F1}/{rope.totalLength:F1}");
                    try { _body.StopClimbing(); } catch { }
                    AdvanceWaypoint();
                    if (IsFinished) { _body.moveDir = Vector2.zero; return false; }
                    step = _path[_currentIndex];
                    target = step.Position;
                    dist = Vector2.Distance(pos, target);
                    _actionTimer = 0f;
                    _actionStartPos = pos;
                }
            }
        }

        // v3: 空中动作链推进——A*把"跳向墙->蹬墙"拆成两个路点时（起跳点离墙>3格），
        // 旧逻辑要求Jump落地后才允许切换，蹬墙机会在落地前已经错过。
        // 当Jump在空中已到达中间路点高度/横向位置时，直接切到下一段WallClimb，
        // IsSameActionFamily保证Motor的空中控制上下文不重置。
        if (!_body.grounded && step.Action == PathAction.Jump &&
            _currentIndex + 1 < _path.Count &&
            (_path[_currentIndex + 1].Action is PathAction.WallClimb or PathAction.JumpWallClimb) &&
            pos.y >= step.Position.y - 1.0f && Mathf.Abs(pos.x - step.Position.x) <= 2.0f)
        {
            DebugTools.NpcDbg.Log($"[PathFollower] airborne chain Jump->WallClimb pos={pos} wp={_currentIndex}/{_path.Count}");
            AdvanceWaypoint();
            if (IsFinished) { _body.moveDir = Vector2.zero; return false; }
            step = _path[_currentIndex];
            target = step.Position;
            dist = Vector2.Distance(pos, target);
            _actionTimer = 0f;
            _actionStartPos = pos;
        }

        // Fix 8.7: 到达半径按动作放宽 - Jump/Drop落点精度差(2.0)，Bounce弹射散布大(3.0)，
        // 避免NPC在目标点附近震荡等到超时才跳过
        // v2.1: 操作链衔接。滞空跟踪：空中动作必须真正经历过滞空（起跳/落下）才算执行过，
        // 防止起跳前就被距离误判"到达"而跳过起跳步骤。
        if (!_body.grounded) _wpWasAirborne = true;
        var mobilityAction = step.Action is PathAction.Jump or PathAction.Drop
            or PathAction.Bounce or PathAction.WallClimb or PathAction.CrouchJump or PathAction.JumpWallClimb;
        var reachOk = dist < GetReachDist(step.Action);

        // v3.1: 绳上Climb的到达判定改用climbableProgress（沿绳弧长），不再用世界距离。
        // 绳路点/绳端锚点可能离绳索路径1-2格（FindNearestStandable的3格搜索），
        // 世界距离<1.2可能永远不成立；而GetGrabInfo(target)给出目标在绳上的最近
        // pathDistance，progress追上它就是真正到达该高度。
        if (step.Action == PathAction.Climb && _body.currentClimbable != null)
        {
            var rope = _body.currentClimbable;
            var grab = rope.GetGrabInfo(target);
            reachOk = Mathf.Abs(_body.climbableProgress - grab.pathDistance) < 1.0f;
        }

        if (mobilityAction)
        {
            if (step.Action is PathAction.WallClimb or PathAction.JumpWallClimb)
            {
                // v3: 连续蹬墙类动作完成条件 = 接近目标且高度已达标（越过墙顶）。
                // 后面还接同类蹬墙动作时允许空中切换；否则必须落地（落点就是墙顶平台），
                // 避免刚擦过墙顶就切到Walk导致空中丢失蹬墙控制、摔回墙根。
                var nextIsClimb = _currentIndex + 1 < _path.Count &&
                    _path[_currentIndex + 1].Action is PathAction.WallClimb or PathAction.JumpWallClimb;
                reachOk = reachOk && pos.y >= target.y - 1.0f && (nextIsClimb || _body.grounded);
            }
            else if (step.Action == PathAction.Drop && _body.grounded && reachOk)
            {
                // v4.4: Drop允许"沿地面走到低处"完成。地形连续时NPC沿坡/台阶走过去，
                // 全程没有滞空，而旧版要求"曾滞空（_wpWasAirborne）"——导致这类Drop
                // 永远无法完成（日志实证：6/7次action failed都是Drop TIMEOUT，例如
                // (18.5,348.5)->(26.5,344.5)仅低4格横8格，NPC走到位但判不了完成，
                // 4s后TIMEOUT->禁用该边->重规划->再次超时）。距离已达标且在地面即视为完成。
                // （真正的悬空下落仍会置_wpWasAirborne，由下面的分支保证必须先滞空。）
            }
            else if (!_body.grounded || !_wpWasAirborne)
            {
                // 滞空期间不按距离切换（横越路点附近提前切换会掐断动作链）；
                // 未真正起跳/下落过也不切换（如Climb出绳后的接续Jump）。
                reachOk = false;
            }
        }
        if (reachOk)
        {
            if (step.Action == PathAction.Crouch && _body.crouchAmount < 0.85f)
            {
                ExecuteAction(step, dt);
                return true;
            }
            if (step.Action == PathAction.Stand && (!HasStandingHeadroom(pos) || _body.crouchAmount > 0.15f))
            {
                ExecuteAction(step, dt);
                return true;
            }
            // v3.1: 接近路点跳离绳索。
            // v4.1: 原条件要求路点不低于当前位置（target.y >= pos.y-0.2），导致
            // "路点在绳顶侧下方/绳中段侧出口"时只会推进路点、下一段松手掉落
            // （玩家反馈"不会通过跳跃离开绳索"）。现在路点有横向偏移也直接跳过去。
            if (step.Action == PathAction.Climb && _body.currentClimbable != null &&
                (target.y >= pos.y - 0.2f || Mathf.Abs(target.x - pos.x) >= 0.9f) &&
                TryJumpFromRope(pos))
                return true;

            AdvanceWaypoint();
            if (IsFinished) { _body.moveDir = Vector2.zero; return false; }
            step = _path[_currentIndex];
            target = step.Position;
            _actionTimer = 0f;
            _actionStartPos = pos;
        }

        var status = ExecuteAction(step, dt);
        if (status == MotorStatus.Blocked)
        {
            // v2.1: Motor持续Blocked快速反馈（跳跃抑制/崖边守护/无进展封顶），
            // 不等满stuck超时（2.5s按位移判，Blocked时站着不动同样累计但反馈更慢）
            _blockedTimer += dt;
            if (_blockedTimer >= BlockedFailTime)
            {
                _blockedTimer = 0f;
                DebugTools.NpcDbg.Log($"[PathFollower] motor blocked {BlockedFailTime:F1}s action={step.Action} wp={_currentIndex}/{_path.Count} pos={pos} target={target}");
                if (!TryPositionCorrection())
                {
                    // v5.7: Blocked 可能只是另一个 NPC/临时障碍挡住，不等于这条边几何不可执行。
                    // 只请求重规划，不调用 DisableEdgeTemporarily，避免把可行路线全局拉黑。
                    ForceRepath = true;
                    _actionTimer = 0f;
                    _body.moveDir = Vector2.zero;
                    _motor.Stop();
                    DebugTools.NpcDbg.Log($"[PathFollower] blocked -> repath (no edge disable) action={step.Action} wp={_currentIndex}/{_path.Count} pos={pos} target={target}");
                    return false;
                }
                _stuckTimer = 0f;
                _actionTimer = 0f;
            }
        }
        else _blockedTimer = 0f;

        // v2.2: 净进展检测（治左右晃/跳-掉-走回循环：位移大但无净逼近，stuck永不触发）
        if (CheckNoProgress(pos, target, dt) && !IsCommittedMobilityAction)
        {
            DebugTools.NpcDbg.Log($"[PathFollower] no-progress x{ProgressFailLimit} action={step.Action} wp={_currentIndex}/{_path.Count} pos={pos} target={target} best={_bestDist:F1}");
            _noProgressStreak = 0;
            _progressTimer = 0f;
            if (!TryPositionCorrection())
            {
                FailCurrentAction(step, "NOPROGRESS");
                return false;
            }
            _stuckTimer = 0f;
            _actionTimer = 0f;
        }

        return true;
    }

    /// <summary>Fix 8.7: 到达半径按动作类型放宽。Walk/Crouch/Climb保持1.2精确到达。</summary>
    private static float GetReachDist(PathAction action)
    {
        return action switch
        {
            PathAction.Jump or PathAction.Drop or PathAction.CrouchJump => 2.0f,
            PathAction.Bounce => 3.0f,
            PathAction.WallClimb or PathAction.JumpWallClimb => 1.5f,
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

    private MotorStatus ExecuteAction(PathStep step, float dt)
    {
        var pos = (Vector2)_body.transform.position;
        var target = step.Position;
        var dir = target - pos;
        var horizontalDir = Mathf.Sign(dir.x);
        if (horizontalDir == 0f) horizontalDir = 1f;

        // Fix 6.4: 智能蹲下管理 - 预蹲+延迟起身，确保crouchAmount有足够渐变时间
        // 游戏原生crouchAmount lerp速率6/s，达0.88（通过3格通道）需~0.35s，NPC约6格/s行走 -> 需2格预蹲
        var standingClearance = HasStandingHeadroom(pos);   // v5.4: 头顶净空口径（旧版整个身体盒恒 true，兜底永不触发）
        var wantsCrouch = step.Action != PathAction.Stand &&
                          (step.Action == PathAction.Crouch || step.Action == PathAction.CrouchJump || !standingClearance);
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

        var mobilityAction = step.Action is PathAction.Jump or PathAction.WallClimb or PathAction.Drop or PathAction.Bounce
            or PathAction.CrouchJump or PathAction.JumpWallClimb;
        // v3: CrouchJump必须保持蹲姿起跳，绝不进入"先站起再跳"流程。
        // v4: 等待加超时——贴墙/贴坡时原生OverlapBox会把crouchAmount持续顶到1，
        // 旧版无条件原地等待会永久冻结（与Motor侧同一死锁）。超时后直接交给Motor，
        // Motor现在允许蹲姿起跳（原生Jump()无蹲姿限制）。
        if (mobilityAction && step.Action != PathAction.CrouchJump &&
            standingClearance && _body.grounded && _body.crouchAmount > 0.3f)
        {
            _standBeforeTimer += dt;
            if (_standBeforeTimer < 0.35f)
            {
                // Postfix已收到取消蹲下请求；原生碰撞体以6/s恢复。站稳后再交给Motor起跳。
                _body.moveDir = Vector2.zero;
                _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
                DebugTools.NpcDbg.LogThrottled($"stand-jump-{_body.GetInstanceID()}", 0.5f,
                    $"[PathFollower] stand before {step.Action} crouch={_body.crouchAmount:F2} wait={_standBeforeTimer:F2} pos={pos} target={target}");
                return MotorStatus.Moving;
            }
        }
        else
        {
            _standBeforeTimer = 0f;
        }

        if (step.Action is PathAction.CrouchJump or PathAction.JumpWallClimb)
        {
            DebugTools.NpcDbg.LogThrottled($"mvr-{_body.GetInstanceID()}", 0.5f,
                $"[Motor] planned {step.Action} pos={pos} target={target}");
        }

        // v2架构: Walk/Jump/Drop/WallClimb/Crouch 统一由Motor反应式执行。
        // Motor根据目标相对方位自动选择：平走/障碍跳/跨隙跳/上跳/空中蹬墙/翻越前压/坠落保护。
        // 仅Climb（原生攀爬状态机）与Bounce（弹射只需水平走位）保留专用执行。
        switch (step.Action)
        {
            case PathAction.Climb:
                _motor.SetPlannedAction(null);
                ExecuteClimb(step, horizontalDir, pos, target);
                return MotorStatus.Moving;
            case PathAction.Bounce:
                _motor.SetPlannedAction(null);
                ExecuteBounce(horizontalDir, pos, target);
                return MotorStatus.Moving;
            case PathAction.Stand:
                _motor.SetPlannedAction(null);
                _body.moveDir = Vector2.zero;
                return MotorStatus.Moving;
            default:
                _motor.AutoCrouch = false;  // 路径跟随：蹲下由Crouch路点语义+预蹲逻辑管理
                // v3: 动作标签对Motor有约束力；v5.7: 同时把规划器选中的墙侧/墙距/绳索实例传下去。
                _motor.SetPlannedAction(step.Action, step.WallSide, step.WallDist, step.RopeId);
                _motor.SetDestination(target);
                return _motor.Tick(dt);
        }
    }

    private float GetActionTimeout(PathStep step)
    {
        var distance = Vector2.Distance(_actionStartPos, step.Position);
        return step.Action switch
        {
            PathAction.Climb => Mathf.Clamp(distance / 3.0f + 2f, BaseActionTime, MaxMobilityActionTime),
            PathAction.WallClimb or PathAction.JumpWallClimb =>
                Mathf.Clamp(Mathf.Abs(step.Position.y - _actionStartPos.y) / 1.2f + 2f,
                    BaseActionTime, MaxMobilityActionTime),
            PathAction.Bounce => Mathf.Clamp(distance / 5f + 3f, BaseActionTime, 8f),
            // v5.7: Jump/CrouchJump 的旧固定 4s 会把高空/长距跳跃在落地前判超时。
            // 按当前跳跃初速估算滞空时间（2*vy/g），并给 1s 余量。
            PathAction.Jump or PathAction.CrouchJump => Mathf.Clamp(
                Mathf.Max(BaseActionTime, 2f * Mathf.Abs(_body.actualJumpSpeed) / 9.81f + 1f),
                BaseActionTime, MaxMobilityActionTime),
            // v4: Drop按自由落体时间给超时。旧版恒4s，深落差（96格需4.4s+）
            // 会在落地前超时判失败 -> 边禁用 -> 重新寻路 -> 再次超时（死循环）。
            PathAction.Drop => Mathf.Clamp(
                Mathf.Sqrt(2f * Mathf.Abs(step.Position.y - _actionStartPos.y) / 9.81f) + 2.5f,
                BaseActionTime, MaxMobilityActionTime),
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
            PathAction.JumpWallClimb => 1.0f,
            PathAction.Jump => maxSpeed * 0.8f,
            PathAction.Drop => maxSpeed * 0.8f,
            PathAction.CrouchJump => maxSpeed * 0.5f,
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
        var bp = NpcPathfinder.BodyCenterToStandableBlock(pos);
        return fm.GetLiquid(bp.x, bp.y) != 0;
    }

    private bool TryJumpFromRope(Vector2 pos)
    {
        var exitTarget = _currentIndex + 1 < _path.Count
            ? _path[_currentIndex + 1].Position
            : (_path.Count > 0 ? _path[_path.Count - 1].Position : pos);
        var exitDir = Mathf.Sign(exitTarget.x - pos.x);
        if (exitDir == 0f) exitDir = Mathf.Sign(_body.moveDir.x);
        if (exitDir == 0f) exitDir = 1f;

        // v3.1: 出口在正下方时不需要跳，直接脱绳让Drop/下落接管。
        if (exitTarget.y < pos.y - 1.0f && Mathf.Abs(exitTarget.x - pos.x) < 1.5f)
        {
            try { _body.StopClimbing(); } catch { }
            _body.moveDir = new Vector2(exitDir, 0f);
            _body.targetLookPos = new Vector3(exitTarget.x, exitTarget.y, 0f);
            AdvanceWaypoint();
            _actionTimer = 0f;
            _actionStartPos = pos;
            _stuckTimer = 0f;
            DebugTools.NpcDbg.Log($"[PathFollower] rope exit release pos={pos} target={exitTarget}");
            return true;
        }

        // v4.1: 顺序修正——必须先设 moveDir 再 Jump()（currentClimbable 仍在，走原生
        // 绳分支：StopClimbing + 水平速度 + jumpCooldown=0.25 + 装备跳跃倍率），
        // 之后再用更强的水平速度覆盖 x、保留 Jump() 的 y 速度。旧版先 StopClimbing
        // 会让 Jump() 落到蹬墙分支（Body.Jump:2715 无墙时直接 return），丢失全部原生
        // 语义，只能靠手写速度兜底，且漏了 endedJump 的短跳残留清除。
        var ropeBefore = _body.currentClimbable;
        _body.moveDir = new Vector2(exitDir, 0f);
        _body.targetLookPos = new Vector3(exitTarget.x, exitTarget.y, 0f);
        _body.endedJump = false;
        try { _body.Jump(); } catch { }
        if (_body.currentClimbable != null) { try { _body.StopClimbing(); } catch { } }  // Jump未执行时的兜底
        _motor.NotifyJumpedOffRope(ropeBefore);  // v4.1: 只禁重抓这一根（允许空中换抓其他绳）
        if (_body.rb != null)
        {
            var v = _body.rb.velocity;
            var horizontalSpeed = Mathf.Max(4f, _body.actualMaxSpeed * 0.75f);
            v.x = exitDir * horizontalSpeed;
            if (v.y < 1f) v.y = _body.actualJumpSpeed;  // jumpCooldown导致Jump()未执行时的兜底
            _body.rb.velocity = v;
        }
        AdvanceWaypoint();
        _actionTimer = 0f;
        _actionStartPos = pos;
        _stuckTimer = 0f;
        DebugTools.NpcDbg.Log($"[PathFollower] rope exit jump dir={exitDir} pos={pos} target={exitTarget}");
        return true;
    }

    /// <summary>
    /// Fix 4.1: 攀爬绳执行。
    /// currentClimbable==null时：设moveDir.y触发原生StartClimbing（Body.cs:3665）
    /// currentClimbable!=null时：原生HandleClimbing按moveDir.y正负决定上/下爬
    /// （Body.cs:2962: moveDir.y*12*legSpeedMult，负值即沿绳下降）。
    /// v3.1: 同一PathAction.Climb按目标在上/下自动决定方向，A*可以规划"沿绳下降"
    /// 而不是只能Drop。
    /// </summary>
    private void ExecuteClimb(PathStep step, float horizontalDir, Vector2 pos, Vector2 target)
    {
        var climbDirY = target.y >= pos.y - 0.2f ? 1f : -1f;
        if (_body.currentClimbable != null)
        {
            // 已抓绳：朝目标方向沿绳上升/下降
            _body.moveDir = new Vector2(0f, climbDirY);
        }
        else
        {
            // 未抓绳：优先使用规划时选中的那根绳；找不到再退回最近绳。
            // v5.7: 旧版总是取最近绳，并排绳/多绳场景会抓错绳，progress目标对不上。
            var climbable = NpcPathfinder.FindClimbableById(step.RopeId)
                            ?? Climbable.GetClosestClimbable(pos);
            if (climbable != null)
            {
                var climbablePos = climbable.bounds.ClosestPoint(pos);
                var dirToClimbable = Mathf.Sign(climbablePos.x - pos.x);
                if (dirToClimbable == 0f) dirToClimbable = horizontalDir;
                // v4.1: 只有贴近绳索（<2格）才带向上输入触发抓取；远距离时正常走过去，
                // 避免长时间 moveDir.y=1 干扰其他移动语义（跳跃/落地/蹬墙判定）。
                var nearRope = Vector2.Distance(pos, climbablePos) < 2f;
                _body.moveDir = new Vector2(dirToClimbable, nearRope ? 1f : 0f);
            }
            else
            {
                // 附近无绳索，朝目标方向移动；无绳可抓时按目标方向给上下输入
                _body.moveDir = new Vector2(horizontalDir, climbDirY);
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

    /// <summary>
    /// v5.4: 头顶净空判定——只问"头顶之上是否有东西"，用于姿态（蹲/站）决策。
    /// 与原生 Body.HandlePhysics:3670 同源（判断"要不要蹲"用的是上半身净空），
    /// 但把探测盒收到身体中段宽度、抬到头顶之上：这样贴墙/贴坡时侧面的墙不算数，
    /// 只有真正的低矮天花板才算"站不起来"。
    /// 旧版直接复用 HasStandingClearance（整个身体盒无碰撞），在低顶隧道里永远返回
    /// true——导致 wantsCrouch 的兜底分支永不触发，日志实证 req=True 出现 0 次，
    /// 原生已把 crouchAmount 推到 0.96 却被 Postfix 按 req=False 强制站起（该蹲不蹲）。
    /// </summary>
    private bool HasStandingHeadroom(Vector2 bodyPos)
    {
        var height = _colSize.y;
        var aboveHead = bodyPos + new Vector2(0f, height * 0.65f);
        var size = new Vector2(_colSize.x * 0.8f, height * 0.3f);
        return Physics2D.OverlapBox(aboveHead, size, 0f, NpcPathfinder.GroundMask) == null;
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
        var owner = _body.GetInstanceID();
        // v5.7: 用路径自身的真实图边禁边，而不是用“前一个路点世界坐标”反推。
        if (step.FromBlock == default && step.ToBlock == default)
            NpcPathfinder.DisableEdgeTemporarily(
                NpcPathfinder.BodyCenterToStandableBlock(from),
                NpcPathfinder.BodyCenterToStandableBlock(step.Position), step.Action, owner);
        else
            NpcPathfinder.DisableEdgeTemporarily(step.FromBlock, step.ToBlock, step.Action, owner);
        ForceRepath = true;
        _actionTimer = 0f;   // v2.4: 清零防Tick立即再触发TIMEOUT（每帧刷失败日志的死循环）
        _body.moveDir = Vector2.zero;
        _motor.Stop();
        DebugTools.NpcDbg.Log($"[PathFollower] action failed reason={reason} action={step.Action} edge={step.FromBlock}->{step.ToBlock} from={from} target={step.Position}");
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
        _wpWasAirborne = !_body.grounded;  // v2.1: 继承当前滞空状态（Climb出绳跳等衔接场景）
        _blockedTimer = 0f;
        _standBeforeTimer = 0f;

        // v2.1: 操作链衔接--只在动作语义族变化时Reset Motor。
        // 旧版每次换路点都Reset，清掉蹬墙锁存(_wallClingTimer)与空中控制承诺
        // (_airControlTimer)，Jump->WallClimb、WallClimb->WallClimb等连续动作
        // 中途被掐断：爬到一半停止蹬墙滑落、跳跃后空中控制丢失，表现为
        // "不会一个操作接另一个操作"卡在原地或反复重试（鬼畜）。
        if (!IsSameActionFamily())
            _motor.Reset(); // 跨族切换：重置Motor反应状态（蹬墙/跳跃抑制/墙壁缓存）

        // Fix 5.4: Walk段路径平滑 - 跳过LOS可达的中间路点
        TryStringPull();
    }

    /// <summary>
    /// v2.1: 前后路点动作是否同族（执行上下文应当延续）。同类动作（含Walk->Walk）、
    /// 以及空中动作链（Jump/Drop/Bounce/WallClimb相互衔接）都视为同族：
    /// A*把一次物理动作切成多个路点时（如长WallClimb每4格一点），
    /// Motor的蹬墙节奏/空中承诺必须跨路点存活才能完成整个动作。
    /// </summary>
    private bool IsSameActionFamily()
    {
        if (_currentIndex <= 0 || _currentIndex >= _path.Count) return false;
        var prev = _path[_currentIndex - 1].Action;
        var next = _path[_currentIndex].Action;
        if (prev == next) return true;
        return (prev is PathAction.Jump or PathAction.Drop or PathAction.Bounce or PathAction.WallClimb
                or PathAction.CrouchJump or PathAction.JumpWallClimb)
            && (next is PathAction.Jump or PathAction.Drop or PathAction.Bounce or PathAction.WallClimb
                or PathAction.CrouchJump or PathAction.JumpWallClimb);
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
            // v5.7: LOS 看不到地板缺口/低障碍，可能把 Walk 段拉直跨过坑。
            // 必须同时确认整段仍是可走地形。
            if (!NpcPathfinder.HasWalkableLine(pos, _path[i].Position)) break;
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
