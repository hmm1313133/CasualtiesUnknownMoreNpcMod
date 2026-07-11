using System.Collections.Generic;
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
    private const int MaxJumpHeight = 3;
    private const int MaxFallDepth = 10;
    private const int MaxWallClimbHeight = 12;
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
    private static readonly Dictionary<(int, int), List<PathStep>> _pathCache = new();
    private const int MaxCacheEntries = 64;

    // ─── 公共接口 ───

    public static List<PathStep> FindPath(Vector2 from, Vector2 to, Body? body = null)
    {
        var world = WorldGeneration.world;
        if (world == null) return new List<PathStep>();

        var startBlock = world.WorldToBlockPos(from);
        var goalBlock = world.WorldToBlockPos(to);

        startBlock = FindNearestStandable(startBlock, 5);
        if (startBlock == InvalidPos) return new List<PathStep>();
        goalBlock = FindNearestStandable(goalBlock, 5);
        if (goalBlock == InvalidPos) return new List<PathStep>();

        // 缓存检查
        var cacheKey = (HashPos(startBlock), HashPos(goalBlock));
        if (TryGetCached(cacheKey, out var cached))
            return new List<PathStep>(cached);

        // 构建局部路点图
        var graph = BuildLocalGraph(startBlock, goalBlock);

        // A*搜索
        var nodePath = AStarSearch(graph, graph.StartIdx, graph.GoalIdx);
        if (nodePath == null) return new List<PathStep>();

        // 转换为PathStep
        var result = new List<PathStep>(nodePath.Count);
        for (var i = 0; i < nodePath.Count; i++)
        {
            var node = graph.Nodes[nodePath[i]];
            var action = i == 0 ? PathAction.Walk : graph.GetEdgeAction(nodePath[i - 1], nodePath[i]);
            var worldPos = world.BlockToWorldPos(node.BlockPos);
            result.Add(new PathStep(worldPos, action));
        }

        if (result.Count > 0)
            result[result.Count - 1] = new PathStep(to, result[result.Count - 1].Action);

        AddToCache(cacheKey, result);
        return result;
    }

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

        var dy = to.y - from.y;
        var dx = Mathf.Abs(to.x - from.x);

        if (Mathf.Abs(dy) < 1.5f && dx < 25f) return true;

        if (dy > 0.5f && dy < MaxJumpHeight + 0.5f && dx < 12f)
        {
            var jumpSpeed = GetJumpSpeed(body);
            var maxSpeed = GetMaxSpeed(body);
            return PredictJumpTrajectory(from, to, jumpSpeed, maxSpeed);
        }

        if (dy < -0.5f && dy > -MaxFallDepth && dx < 15f) return true;

        return false;
    }

    /// <summary>
    /// 跳跃轨迹预测：多弧线采样验证。
    /// 尝试3种弧线（full/mid/half），任一无碰撞通过即返回true。
    /// </summary>
    public static bool PredictJumpTrajectory(Vector2 from, Vector2 to, float jumpSpeed, float maxSpeed)
    {
        var g = Physics2D.gravity.y;
        if (g >= 0f) g = -9.81f;
        var dx = to.x - from.x;
        var dy = to.y - from.y;
        var dirX = Mathf.Sign(dx);
        if (dirX == 0f) dirX = 1f;

        var vy = Mathf.Abs(jumpSpeed) * 1.45f;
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
            _solid = new bool[_width * _height];

            var world = WorldGeneration.world;
            if (world == null) return;

            for (var x = 0; x < _width; x++)
            {
                for (var y = 0; y < _height; y++)
                {
                    _solid[x * _height + y] = world.GetBlock(new Vector2Int(minX + x, minY + y)) != 0;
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

        /// <summary>
        /// 站立可通行：角色碰撞体高度约5格(origColSize.y≈5.0, 运行时日志确认)，
        /// 需要上方5格空气 + 下方1格实心地面。
        /// </summary>
        public bool IsStandable(int wx, int wy)
        {
            if (!IsSolid(wx, wy - 1)) return false;  // 地面
            for (var i = 0; i < StandingClearance; i++)
                if (IsSolid(wx, wy + i)) return false;
            return true;
        }

        /// <summary>
        /// 蹲下可通行：蹲下碰撞体高度约2.5格(col.size.y*0.5)，
        /// 需要3格空气(ceil(2.5+0.2 edgeRadius)) + 1格实心地面。
        /// 蹲下是站立的超集：3格空气<5格，因此蹲下能通过更矮的通道。
        /// </summary>
        public bool IsCrouchStandable(int wx, int wy)
        {
            if (!IsSolid(wx, wy - 1)) return false;  // 地面
            for (var i = 0; i < CrouchClearance; i++)
                if (IsSolid(wx, wy + i)) return false;
            return true;
        }
    }

    // ─── 路点图构建 ───

    /// <summary>
    /// 构建局部路点图：自适应扫描半径 + TerrainBitmap + 空间网格建边。
    /// </summary>
    private static WaypointGraph BuildLocalGraph(Vector2Int startBlock, Vector2Int goalBlock)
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

        // 提取关键表面点（使用位图O(1)查询）
        var surfacePoints = new List<Vector2Int>();
        for (var x = minX; x <= maxX; x++)
        {
            for (var y = minY; y <= maxY; y++)
            {
                var standable = bitmap.IsStandable(x, y);
                var crouchStandable = bitmap.IsCrouchStandable(x, y);
                if (!standable && !crouchStandable) continue;

                if (!standable && crouchStandable)
                {
                    // 蹲下专用位置（低矮通道内部）- 始终作为关键节点
                    surfacePoints.Add(new Vector2Int(x, y));
                }
                else if (IsKeyNode(bitmap, x, y, startBlock, goalBlock))
                {
                    surfacePoints.Add(new Vector2Int(x, y));
                }
            }
        }

        if (!surfacePoints.Contains(startBlock)) surfacePoints.Add(startBlock);
        if (!surfacePoints.Contains(goalBlock)) surfacePoints.Add(goalBlock);

        foreach (var sp in surfacePoints)
            graph.AddNode(sp);

        graph.StartIdx = graph.FindNearest(startBlock);
        graph.GoalIdx = graph.FindNearest(goalBlock);

        // 空间网格建边
        BuildEdges(graph, bitmap);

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

        var leftStandable = bitmap.IsStandable(x - 1, y);
        var rightStandable = bitmap.IsStandable(x + 1, y);

        // 平台边缘
        if (leftStandable != rightStandable) return true;

        // 蹲下通道入口/出口：相邻位置是蹲下专用（有低矮天花板）
        var leftCrouchOnly = bitmap.IsCrouchStandable(x - 1, y) && !bitmap.IsStandable(x - 1, y);
        var rightCrouchOnly = bitmap.IsCrouchStandable(x + 1, y) && !bitmap.IsStandable(x + 1, y);
        if (leftCrouchOnly || rightCrouchOnly) return true;

        // 高低差拐角
        if (leftStandable && rightStandable)
        {
            var leftUp = bitmap.IsStandable(x - 1, y + 1);
            var rightUp = bitmap.IsStandable(x + 1, y + 1);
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
    private static void BuildEdges(WaypointGraph graph, in TerrainBitmap bitmap)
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

        // 对每个节点，只检查x±MaxEdgeDistance范围内的节点
        var checkedPairs = new HashSet<(int, int)>();

        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            var ax = graph.Nodes[i].BlockPos.x;

            for (var dx = -MaxEdgeDistance; dx <= MaxEdgeDistance; dx++)
            {
                if (!spatialGrid.TryGetValue(ax + dx, out var neighbors)) continue;

                foreach (var j in neighbors)
                {
                    if (j <= i) continue; // 避免重复对
                    var pairKey = (i, j);
                    if (checkedPairs.Contains(pairKey)) continue;
                    checkedPairs.Add(pairKey);

                    TryAddEdge(graph, bitmap, i, j);
                }
            }
        }
    }

    /// <summary>尝试在两个节点间添加边（WALK/JUMP/DROP/WALL_CLIMB）。</summary>
    private static void TryAddEdge(WaypointGraph graph, in TerrainBitmap bitmap, int i, int j)
    {
        var a = graph.Nodes[i].BlockPos;
        var b = graph.Nodes[j].BlockPos;
        var dx = b.x - a.x;
        var dy = b.y - a.y;

        // WALK：同高度、相邻可达
        if (dy == 0 && Mathf.Abs(dx) <= 4)
        {
            if (CanWalkBetween(bitmap, a, b))
            {
                var cost = Mathf.Abs(dx) / GetWalkSpeedEstimate();
                graph.AddEdge(i, j, PathAction.Walk, cost);
                graph.AddEdge(j, i, PathAction.Walk, cost);
            }
            else if (CanCrouchWalkBetween(bitmap, a, b))
            {
                // 蹲下行走：速度减半 + 额外代价
                var cost = CrouchWalkPenalty + Mathf.Abs(dx) / GetCrouchSpeedEstimate();
                graph.AddEdge(i, j, PathAction.Crouch, cost);
                graph.AddEdge(j, i, PathAction.Crouch, cost);
            }
            return;
        }

        // JUMP：目标更高或同高跨越间隙
        if (dy >= 0 && dy <= MaxJumpHeight && Mathf.Abs(dx) <= 8)
        {
            if (CanJumpBetween(bitmap, a, b))
            {
                var cost = JumpPenalty + Mathf.Abs(dx) / GetWalkSpeedEstimate() + dy * 0.3f;
                graph.AddEdge(i, j, PathAction.Jump, cost);
                graph.AddEdge(j, i, PathAction.Drop, Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty);
            }
            return;
        }

        // DROP：目标更低
        if (dy < 0 && dy >= -MaxFallDepth && Mathf.Abs(dx) <= 4)
        {
            if (CanDropBetween(bitmap, a, b))
            {
                var cost = Mathf.Abs(dx) / GetWalkSpeedEstimate() + FallPenalty + Mathf.Abs(dy) * 0.2f;
                graph.AddEdge(i, j, PathAction.Drop, cost);
            }
            return;
        }

        // WALL_CLIMB：侧面有墙且目标更高
        if (dy > 0 && dy <= MaxWallClimbHeight && Mathf.Abs(dx) <= 1)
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
        // 端点必须可正常站立（5格空气）
        if (!bitmap.IsStandable(a.x, a.y) || !bitmap.IsStandable(b.x, b.y)) return false;

        var step = b.x > a.x ? 1 : -1;
        for (var x = a.x + step; x != b.x; x += step)
        {
            if (!bitmap.IsStandable(x, a.y)) return false;
        }
        return true;
    }

    /// <summary>
    /// 蹲下行走验证：所有位置需3格空气（蹲下碰撞体高度2.7格）。
    /// 当正常行走(CanWalkBetween)因天花板过低(3-4格空气)失败时，尝试蹲下行走。
    /// </summary>
    private static bool CanCrouchWalkBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        // 端点必须至少可蹲下站立（3格空气）
        if (!bitmap.IsCrouchStandable(a.x, a.y) || !bitmap.IsCrouchStandable(b.x, b.y)) return false;

        var step = b.x > a.x ? 1 : -1;
        for (var x = a.x + step; x != b.x; x += step)
        {
            if (!bitmap.IsCrouchStandable(x, a.y)) return false;
        }
        return true;
    }

    private static bool CanJumpBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        // 起跳点+着陆点上方空间
        if (!bitmap.IsAir(a.x, a.y + 1) || !bitmap.IsAir(a.x, a.y + 2)) return false;
        if (!bitmap.IsAir(b.x, b.y + 1) || !bitmap.IsAir(b.x, b.y + 2)) return false;
        if (!HasLandingZone(bitmap, b)) return false;

        var dy = b.y - a.y;
        var dx = Mathf.Abs(b.x - a.x);

        var jumpSpeed = 12f;
        var maxSpeed = 8f;
        var g = -9.81f;
        var vy = jumpSpeed * 1.45f;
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
        }

        return HasLandingZone(bitmap, b);
    }

    private static bool CanWallClimbBetween(in TerrainBitmap bitmap, Vector2Int a, Vector2Int b)
    {
        var dy = b.y - a.y;
        if (dy <= 0) return false;

        var wallDir = 0;
        if (!bitmap.IsAir(a.x + 1, a.y)) wallDir = 1;
        else if (!bitmap.IsAir(a.x - 1, a.y)) wallDir = -1;
        if (wallDir == 0) return false;

        for (var i = 1; i <= dy; i++)
        {
            if (!bitmap.IsAir(a.x, a.y + i)) return false;
            if (!bitmap.IsAir(a.x + wallDir, a.y + i)) return false;
            if (!bitmap.IsAir(a.x, a.y + i + 1)) return false;
        }

        return HasLandingZone(bitmap, b);
    }

    private static bool HasLandingZone(in TerrainBitmap bitmap, Vector2Int pos)
    {
        if (!bitmap.IsStandable(pos.x, pos.y)) return false;
        return bitmap.IsStandable(pos.x + 1, pos.y) ||
               bitmap.IsStandable(pos.x - 1, pos.y) ||
               bitmap.IsSolid(pos.x, pos.y - 2);
    }

    /// <summary>用位图采样轨迹，检查是否无碰撞（8点采样）。</summary>
    private static bool TrajectoryClearBlocks(in TerrainBitmap bitmap, Vector2Int fromBlock, Vector2Int toBlock,
        float vx, float vy, float g, float tx)
    {
        var world = WorldGeneration.world;
        var from = world.BlockToWorldPos(fromBlock);

        for (var i = 1; i < MaxJumpArcSamples; i++)
        {
            var t = tx * i / MaxJumpArcSamples;
            var x = from.x + vx * t;
            var y = from.y + vy * t + 0.5f * g * t * t;
            var blockPos = world.WorldToBlockPos(new Vector2(x, y));

            if (blockPos == fromBlock || blockPos == toBlock) continue;
            if (blockPos == new Vector2Int(fromBlock.x, fromBlock.y + 1)) continue;

            if (!bitmap.IsAir(blockPos.x, blockPos.y)) return false;
        }
        return true;
    }

    /// <summary>用Physics2D采样轨迹（运行时直扑用，8点采样）。</summary>
    private static bool SampleTrajectoryClear(Vector2 from, float vx, float vy, float g, float tx)
    {
        for (var i = 1; i < MaxJumpArcSamples; i++)
        {
            var t = tx * i / MaxJumpArcSamples;
            var x = from.x + vx * t;
            var y = from.y + vy * t + 0.5f * g * t * t;
            if (Physics2D.OverlapPoint(new Vector2(x, y), GroundMask))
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
        var g = 9.81f;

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
    private static float GetWalkSpeedEstimate() => 6f;
    private static float GetCrouchSpeedEstimate() => 3f;  // 蹲下速度约为行走的一半

    // ─── 物理参数获取 ───
    private static float GetJumpSpeed(Body? body)
    {
        if (body != null) return body.jumpSpeed;
        var player = PlayerCamera.main?.body;
        return player != null ? player.jumpSpeed : 12f;
    }

    private static float GetMaxSpeed(Body? body)
    {
        if (body != null) return body.maxSpeed;
        var player = PlayerCamera.main?.body;
        return player != null ? player.maxSpeed : 8f;
    }

    // ─── 地形查询（非位图版，用于FindNearestStandable） ───

    private static readonly Vector2Int InvalidPos = new(int.MinValue, int.MinValue);

    public static bool IsStandable(Vector2Int blockPos)
    {
        var world = WorldGeneration.world;
        if (world == null) return false;
        // 站立需要5格空气（碰撞体高度≈5.0）
        for (var i = 0; i < StandingClearance; i++)
            if (!IsAir(blockPos + new Vector2Int(0, i))) return false;
        if (!IsAir(blockPos + new Vector2Int(0, -1))) return true;
        var worldPos = world.BlockToWorldPos(blockPos + new Vector2Int(0, -1));
        var col = Physics2D.OverlapPoint(worldPos, GroundMask);
        return col != null;
    }

    private static bool IsAir(Vector2Int pos)
    {
        var world = WorldGeneration.world;
        if (world == null) return false;
        return world.GetBlock(pos) == 0;
    }

    private static Vector2Int FindNearestStandable(Vector2Int center, int radius)
    {
        if (IsStandable(center)) return center;
        for (var r = 1; r <= radius; r++)
        {
            for (var dx = -r; dx <= r; dx++)
            {
                for (var dy = -r; dy <= r; dy++)
                {
                    if (Mathf.Abs(dx) != r && Mathf.Abs(dy) != r) continue;
                    var pos = center + new Vector2Int(dx, dy);
                    if (IsStandable(pos)) return pos;
                }
            }
        }
        return InvalidPos;
    }

    private static int HashPos(Vector2Int pos) => pos.x * 73856093 ^ pos.y * 19349663;

    // ─── LRU缓存管理 ───

    private static bool TryGetCached((int, int) key, out List<PathStep> path)
    {
        if (_pathCache.TryGetValue(key, out path))
        {
            _lruOrder.Remove(_lruNodes[key]);
            _lruOrder.AddFirst(_lruNodes[key]);
            return true;
        }
        path = null!;
        return false;
    }

    private static void AddToCache((int, int) key, List<PathStep> path)
    {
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
        _pathCache[key] = new List<PathStep>(path);
    }

    /// <summary>清除路径缓存（地形变化时调用）。</summary>
    public static void ClearCache()
    {
        _pathCache.Clear();
        _lruNodes.Clear();
        _lruOrder.Clear();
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

public enum PathAction { Walk, Jump, Drop, WallClimb, Crouch }

public readonly struct PathStep
{
    public readonly Vector2 Position;
    public readonly PathAction Action;
    public PathStep(Vector2 pos, PathAction action) { Position = pos; Action = action; }
}

// ─── 路点图数据结构 ───

internal sealed class WaypointGraph
{
    public readonly List<WaypointNode> Nodes = new();
    public readonly Dictionary<int, List<WaypointEdge>> Edges = new();
    public int StartIdx = -1;
    public int GoalIdx = -1;

    public int AddNode(Vector2Int blockPos)
    {
        for (var i = 0; i < Nodes.Count; i++)
            if (Nodes[i].BlockPos == blockPos) return i;
        Nodes.Add(new WaypointNode(blockPos));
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

    public int FindNearest(Vector2Int pos)
    {
        var bestIdx = -1;
        var bestDist = float.MaxValue;
        for (var i = 0; i < Nodes.Count; i++)
        {
            var d = Vector2Int.Distance(Nodes[i].BlockPos, pos);
            if (d < bestDist) { bestDist = d; bestIdx = i; }
        }
        return bestIdx;
    }
}

internal readonly struct WaypointNode
{
    public readonly Vector2Int BlockPos;
    public WaypointNode(Vector2Int pos) { BlockPos = pos; }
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
    private readonly float _baseSpeed;
    private List<PathStep> _path = new();
    private int _currentIndex;
    private float _repathTimer;
    private float _stuckTimer;
    private Vector2 _lastPos;
    private float _actionTimer;
    private const float WaypointReachDist = 1.2f;
    private const float RepathInterval = 2f;
    private const float StuckTimeout = 2.5f;
    private const float MaxActionTime = 4f;
    private const int MaxPositionCorrections = 2;

    // ─── Physics2D节流 ───
    private int _frameCounter;
    private const int ProbeRayInterval = 3;      // 探路射线每3帧1次
    private float _wallCheckTimer;
    private const float WallCheckCacheTime = 0.2f;
    private bool _cachedRightWall;
    private bool _cachedLeftWall;
    private bool _wallCacheValid;

    public bool IsFinished => _path.Count == 0 || _currentIndex >= _path.Count;
    public Vector2 CurrentTarget => IsFinished ? _body.transform.position : _path[_currentIndex].Position;
    public int RemainingWaypoints => Mathf.Max(0, _path.Count - _currentIndex);

    public NpcPathFollower(Body body, float baseSpeed)
    {
        _body = body;
        _baseSpeed = baseSpeed;
    }

    public void SetPath(List<PathStep> path)
    {
        _path = path ?? new List<PathStep>();
        _currentIndex = 0;
        _actionTimer = 0f;
    }

    public void Clear()
    {
        _path.Clear();
        _currentIndex = 0;
        NpcNativeSuppressor.SetCrouchRequested(_body, false);
    }

    public bool Tick(float dt, float speedMult = 1f)
    {
        if (IsFinished)
        {
            _body.moveDir = Vector2.zero;
            NpcNativeSuppressor.SetCrouchRequested(_body, false);
            return false;
        }

        _frameCounter++;
        var pos = (Vector2)_body.transform.position;
        var step = _path[_currentIndex];
        var target = step.Position;
        var dist = Vector2.Distance(pos, target);

        // 卡住检测
        _actionTimer += dt;
        var movedDist = Vector2.Distance(pos, _lastPos);
        if (movedDist < 0.05f)
        {
            _stuckTimer += dt;
            if (_stuckTimer >= StuckTimeout)
            {
                TryPositionCorrection();
                _stuckTimer = 0f;
                AdvanceWaypoint();
                if (IsFinished) { _body.moveDir = Vector2.zero; return false; }
                step = _path[_currentIndex];
                target = step.Position;
            }
        }
        else _stuckTimer = 0f;

        if (_actionTimer >= MaxActionTime)
        {
            _actionTimer = 0f;
            AdvanceWaypoint();
            if (IsFinished) { _body.moveDir = Vector2.zero; return false; }
            step = _path[_currentIndex];
            target = step.Position;
        }

        _lastPos = pos;

        if (dist < WaypointReachDist)
        {
            AdvanceWaypoint();
            if (IsFinished) { _body.moveDir = Vector2.zero; return false; }
            step = _path[_currentIndex];
            target = step.Position;
            _actionTimer = 0f;
        }

        ExecuteAction(step, dt, speedMult);

        _repathTimer += dt;
        return true;
    }

    private void ExecuteAction(PathStep step, float dt, float speedMult)
    {
        var pos = (Vector2)_body.transform.position;
        var target = step.Position;
        var dir = target - pos;
        var horizontalDir = Mathf.Sign(dir.x);
        if (horizontalDir == 0f) horizontalDir = 1f;
        var heightDiff = target.y - pos.y;

        // 蹲下状态管理：根据当前动作设置/清除蹲下请求
        NpcNativeSuppressor.SetCrouchRequested(_body, step.Action == PathAction.Crouch);

        switch (step.Action)
        {
            case PathAction.Walk:
                ExecuteWalk(horizontalDir, pos, dt);
                break;
            case PathAction.Jump:
                ExecuteJump(horizontalDir, heightDiff, pos);
                break;
            case PathAction.Drop:
                ExecuteDrop(horizontalDir, pos);
                break;
            case PathAction.WallClimb:
                ExecuteWallClimb(horizontalDir, heightDiff, pos);
                break;
            case PathAction.Crouch:
                ExecuteCrouch(horizontalDir, pos, dt);
                break;
        }

        // 探路射线节流：每3帧1次
        if ((_frameCounter % ProbeRayInterval) == 0)
            ProbeRayMicroJump(pos, horizontalDir);
    }

    private void ExecuteWalk(float horizontalDir, Vector2 pos, float dt)
    {
        var currentX = _body.moveDir.x;
        var newX = Mathf.Lerp(currentX, horizontalDir, dt * 10f);
        if (Mathf.Abs(newX) < 0.05f) newX = horizontalDir;
        _body.moveDir = new Vector2(newX, 0f);
        _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
    }

    /// <summary>
    /// 蹲下行走：与ExecuteWalk相同的移动逻辑，但通过NpcNativeSuppressor
    /// 设置crouching=true，游戏原生HandlePhysics会自动缩小碰撞体高度至一半
    /// （col.size.y = origColSize.y * 0.5），使NPC能通过1格高通道。
    /// 速度由游戏自动降低（actualMaxSpeed = maxSpeed * 0.5 when crouchAmount=1）。
    /// </summary>
    private void ExecuteCrouch(float horizontalDir, Vector2 pos, float dt)
    {
        var currentX = _body.moveDir.x;
        var newX = Mathf.Lerp(currentX, horizontalDir, dt * 10f);
        if (Mathf.Abs(newX) < 0.05f) newX = horizontalDir;
        _body.moveDir = new Vector2(newX, 0f);
        _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
    }

    private void ExecuteJump(float horizontalDir, float heightDiff, Vector2 pos)
    {
        _body.moveDir = new Vector2(horizontalDir, 0f);
        _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);

        var hasHeadroom = !Physics2D.Raycast(pos, Vector2.up, 2.6f, NpcPathfinder.GroundMask);

        if (_body.grounded && hasHeadroom)
        {
            try { _body.Jump(); } catch { }
        }
        else if (!_body.grounded && heightDiff > 0.5f)
        {
            TryWallJump(pos, horizontalDir);
        }
    }

    private void ExecuteDrop(float horizontalDir, Vector2 pos)
    {
        _body.moveDir = new Vector2(horizontalDir, 0f);
        _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
    }

    private void ExecuteWallClimb(float horizontalDir, float heightDiff, Vector2 pos)
    {
        var (rightWall, leftWall) = GetWallChecks(pos);

        if (rightWall || leftWall)
        {
            var wallDir = rightWall ? 1f : -1f;
            _body.moveDir = new Vector2(wallDir, 0f);
            try { _body.Jump(); } catch { }
        }
        else
        {
            _body.moveDir = new Vector2(horizontalDir, 0f);
            if (_body.grounded)
            {
                var hasHeadroom = !Physics2D.Raycast(pos, Vector2.up, 2.6f, NpcPathfinder.GroundMask);
                if (hasHeadroom) { try { _body.Jump(); } catch { } }
            }
        }
        _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
    }

    /// <summary>蹬墙跳辅助。</summary>
    private void TryWallJump(Vector2 pos, float horizontalDir)
    {
        var (rightWall, leftWall) = GetWallChecks(pos);
        if (rightWall || leftWall)
        {
            var wallDir = rightWall ? 1f : -1f;
            var moveDirX = Mathf.Abs(horizontalDir) > 0.1f ? horizontalDir : wallDir;
            _body.moveDir = new Vector2(moveDirX, 0f);
            try { _body.Jump(); } catch { }
        }
    }

    /// <summary>
    /// 缓存的墙壁检查：0.2s内复用结果，减少Physics2D.Raycast调用。
    /// </summary>
    private (bool right, bool left) GetWallChecks(Vector2 pos)
    {
        if (_wallCacheValid && _wallCheckTimer < WallCheckCacheTime)
            return (_cachedRightWall, _cachedLeftWall);

        var mask = NpcPathfinder.GroundMask;
        _cachedRightWall = Physics2D.Raycast(pos, Vector2.right, 0.8f, mask);
        _cachedLeftWall = Physics2D.Raycast(pos, Vector2.left, 0.8f, mask);
        _wallCacheValid = true;
        _wallCheckTimer = 0f;
        return (_cachedRightWall, _cachedLeftWall);
    }

    /// <summary>探路射线：检测前方微地形凸起，自动小跳（每3帧1次）。蹲下时不跳（避免撞天花板）。</summary>
    private void ProbeRayMicroJump(Vector2 pos, float horizontalDir)
    {
        if (!_body.grounded || horizontalDir == 0f) return;
        // 蹲下中不跳跃（低矮通道内跳跃会撞天花板）
        if (_body.crouchAmount > 0.3f) return;

        var mask = NpcPathfinder.GroundMask;
        var dir = new Vector2(horizontalDir, 0f);

        var frontHit = Physics2D.Raycast(pos, dir, 0.5f, mask);
        if (frontHit)
        {
            var hasHeadroom = !Physics2D.Raycast(pos, Vector2.up, 2.6f, mask);
            if (hasHeadroom) { try { _body.Jump(); } catch { } }
        }
    }

    private int _correctionCount;
    private void TryPositionCorrection()
    {
        if (_correctionCount >= MaxPositionCorrections) return;

        var pos = _body.transform.position;
        var mask = NpcPathfinder.GroundMask;

        var overlap = Physics2D.OverlapPoint(pos, mask);
        if (overlap != null)
        {
            _body.transform.position = new Vector3(pos.x, pos.y + 0.5f, pos.z);
            _correctionCount++;
            Plugin.Log.LogInfo($"[NpcPathFollower] Position correction #{_correctionCount}: moved up 0.5 at {pos}");
        }
        else
        {
            var right = Physics2D.Raycast(pos, Vector2.right, 0.4f, mask);
            var left = Physics2D.Raycast(pos, Vector2.left, 0.4f, mask);
            if (right && left)
            {
                _body.transform.position = new Vector3(pos.x, pos.y + 1f, pos.z);
                _correctionCount++;
                Plugin.Log.LogInfo($"[NpcPathFollower] Position correction #{_correctionCount}: squeezed out at {pos}");
            }
        }
    }

    private void AdvanceWaypoint()
    {
        _currentIndex++;
        _actionTimer = 0f;
        _correctionCount = 0;
        _wallCacheValid = false; // 新waypoint失效墙壁缓存
    }

    public bool NeedsRepath(float dt)
    {
        _repathTimer += dt;
        return _repathTimer >= RepathInterval;
    }

    public void ResetRepathTimer() => _repathTimer = 0f;
}
