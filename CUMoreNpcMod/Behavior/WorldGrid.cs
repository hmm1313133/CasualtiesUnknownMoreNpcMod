using System;
using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 规划层唯一的地形数据源（输入序列规划 第一阶段）。
///
/// - 直读 WorldGeneration.worldBlocks（publicized），不走 Physics2D 射线，可在非主线程读取已构建区块。
/// - 按 64×64 区块（与 WorldGeneration.CHUNKSIZE 对齐）缓存每格标志位，SetBlock/SetBlockNoUpdate
///   的 Harmony Postfix 调 <see cref="InvalidateCell"/> 使受影响区块失效。
/// - BuildingEntity 等非网格碰撞体按 <see cref="DynamicRescanInterval"/> 周期叠加为“动态障碍格”
///   （动态格只让行，不进入边失败统计）。
/// - 液体由 FluidManager 每帧流动且不走 SetBlock，不缓存，<see cref="GetLiquid"/> 实时查询。
///
/// 坐标约定：格坐标 = worldBlocks 下标；格中心世界坐标 = BlockToWorldPos(cell)。
/// “站立格”(x,y) = 脚所在的空气格，要求 (x,y-1) 实心。身体中心 = 格中心 + (0, StandToCenterY)。
/// </summary>
internal static class WorldGrid
{
    public const int ChunkShift = 6;
    public const int ChunkSize = 1 << ChunkShift; // 64，与 WorldGeneration.CHUNKSIZE 一致
    private const int ChunkMask = ChunkSize - 1;

    /// <summary>
    /// 站立格中心 → 身体中心的竖直偏移。碰撞盒核心 1.6×5、edgeRadius 0.1 → 接触盒 1.8×5.2，
    /// 站立中心 = 地面 + 2.6（simcheck 实测 2.59）= 格中心 + 2.1。
    /// </summary>
    public const float StandToCenterY = 2.1f;
    /// <summary>
    /// 站姿需要的净空格数：接触盒高 5.2 &gt; 5，且 Body 3670 用核心盒上半部检测强制蹲下
    /// （站立时核心顶 = 地面 + 5.1），所以 5 格高的通道里会被强制蹲下，站立需要 6 格。
    /// </summary>
    public const int StandClearance = 6;
    /// <summary>蹲姿需要的净空格数（碰撞盒高 2.5 → 3 格）。</summary>
    public const int CrouchClearance = 3;

    /// <summary>动态障碍（建筑等）重扫周期。</summary>
    public const float DynamicRescanInterval = 2f;

    [Flags]
    public enum Cell : byte
    {
        None = 0,
        Solid = 1 << 0,        // 地形方块或动态障碍
        Dynamic = 1 << 1,      // 实心来源为动态障碍（非网格）
        Standable = 1 << 2,    // 脚下实心 + 至少蹲姿净空
        CrouchOnly = 1 << 3,   // 可站立但只能蹲着（站姿净空不足）
        Toxic = 1 << 4,        // 脚下方块有毒（toxicity > 0）
        Slippery = 1 << 5,     // 脚下方块打滑
    }

    private sealed class Chunk
    {
        public readonly byte[] Flags = new byte[ChunkSize * ChunkSize];
        /// <summary>纯地形实心（不含动态叠加），用于动态重扫时恢复。</summary>
        public readonly bool[] TerrainSolid = new bool[ChunkSize * ChunkSize];
        public bool Dirty = true;
        public float DynamicStamp = float.NegativeInfinity;
        public long DynamicHash;
        /// <summary>每次重建 +1，供 SurfaceGraph 判定缓存是否过期。</summary>
        public int Version;
    }

    private static readonly Dictionary<long, Chunk> _chunks = new();
    private static readonly Dictionary<ushort, byte> _blockFlagCache = new();
    private static int _worldWidth = -1, _worldHeight = -1;

    /// <summary>区块重建或失效时触发（cx, cy）。SurfaceGraph 订阅以失效其节点/边。</summary>
    public static event Action<int, int>? ChunkInvalidated;

    private static long Key(int cx, int cy) => ((long)cx << 32) | (uint)cy;

    // ───────────────────────── 世界信息 ─────────────────────────

    public static bool Ready
    {
        get
        {
            var w = WorldGeneration.world;
            return w != null && w.worldBlocks != null;
        }
    }

    public static int Width => _worldWidth >= 0 ? _worldWidth : RefreshDims().w;
    public static int Height => _worldHeight >= 0 ? _worldHeight : RefreshDims().h;

    private static (int w, int h) RefreshDims()
    {
        var world = WorldGeneration.world;
        if (world == null || world.worldBlocks == null) return (0, 0);
        _worldWidth = world.worldBlocks.GetLength(0);
        _worldHeight = world.worldBlocks.GetLength(1);
        return (_worldWidth, _worldHeight);
    }

    public static bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;

    /// <summary>与 WorldGeneration.WorldToBlockPos 同公式（截断取整）。</summary>
    public static Vector2Int WorldToCell(Vector2 pos)
    {
        var world = WorldGeneration.world;
        return new Vector2Int((int)(pos.x + world.halfWidth), (int)(pos.y + world.halfHeight));
    }

    /// <summary>与 WorldGeneration.BlockToWorldPos 同公式（格中心）。</summary>
    public static Vector2 CellToWorld(int x, int y)
    {
        var world = WorldGeneration.world;
        return new Vector2(x - world.halfWidth + 0.5f, y - world.halfHeight + 0.5f);
    }

    /// <summary>世界坐标 → 连续格坐标（格左下角为整数）。仿真器用它做 AABB-网格相交。</summary>
    public static Vector2 WorldToGridF(Vector2 pos)
    {
        var world = WorldGeneration.world;
        return new Vector2(pos.x + world.halfWidth, pos.y + world.halfHeight);
    }

    public static Vector2 StandCellToBodyCenter(int x, int y) => CellToWorld(x, y) + new Vector2(0f, StandToCenterY);

    public static Vector2Int BodyCenterToStandCell(Vector2 center) => WorldToCell(center - new Vector2(0f, StandToCenterY));

    // ───────────────────────── 查询 ─────────────────────────

    // 单项快速缓存：仿真器每帧做多次盒体查询，绝大多数落在同一区块。每个渲染帧失效一次，保证动态重扫照常触发。
    private static long _fastKey = long.MinValue;
    private static Chunk? _fastChunk;
    private static int _fastFrame = -1;

    public static Cell Get(int x, int y)
    {
        if (!InBounds(x, y)) return Cell.Solid;
        int cx = x >> ChunkShift, cy = y >> ChunkShift;
        long key = Key(cx, cy);
        var chunk = _fastChunk;
        if (key != _fastKey || chunk == null || chunk.Dirty || _fastFrame != Time.frameCount)
        {
            chunk = EnsureChunk(cx, cy);
            _fastKey = key;
            _fastChunk = chunk;
            _fastFrame = Time.frameCount;
        }
        return (Cell)chunk.Flags[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)];
    }

    public static bool IsSolid(int x, int y) => (Get(x, y) & Cell.Solid) != 0;
    public static bool IsStandable(int x, int y) => (Get(x, y) & Cell.Standable) != 0;
    public static bool IsCrouchOnly(int x, int y) => (Get(x, y) & Cell.CrouchOnly) != 0;

    /// <summary>液体类型（0=无）。不缓存，实时读 FluidManager。</summary>
    public static byte GetLiquid(int x, int y)
    {
        var fm = FluidManager.main;
        return fm != null ? fm.GetLiquid(x, y) : (byte)0;
    }

    /// <summary>
    /// 世界坐标轴对齐盒是否与任何实心格重叠（仿真器碰撞查询，替代 Physics2D.OverlapBox）。
    /// 边界恰好接触不算重叠。
    /// </summary>
    public static bool BoxOverlapsSolid(Vector2 center, Vector2 halfExtents)
    {
        var g = WorldToGridF(center);
        const float eps = 1e-4f;
        var x0 = Mathf.FloorToInt(g.x - halfExtents.x + eps);
        var x1 = Mathf.FloorToInt(g.x + halfExtents.x - eps);
        var y0 = Mathf.FloorToInt(g.y - halfExtents.y + eps);
        var y1 = Mathf.FloorToInt(g.y + halfExtents.y - eps);
        for (var x = x0; x <= x1; x++)
        for (var y = y0; y <= y1; y++)
            if (IsSolid(x, y)) return true;
        return false;
    }

    /// <summary>区块版本号（未构建返回 -1）。</summary>
    public static int ChunkVersion(int cx, int cy)
        => _chunks.TryGetValue(Key(cx, cy), out var c) && !c.Dirty ? c.Version : -1;

    // ───────────────────────── 失效 ─────────────────────────

    /// <summary>
    /// 方块 (x,y) 变化。Standable/CrouchOnly 依赖 (x, y-1 .. y+StandClearance-1)，
    /// 且 1.6 宽碰撞盒会覆盖左右邻列，因此影响矩形为 [x-1,x+1]×[y-StandClearance+1, y+1]。
    /// </summary>
    public static void InvalidateCell(int x, int y)
    {
        // 实心性没变（换了一种实心方块、受损未碎）：只需重算毒性/打滑标志，不影响任何轨迹
        bool solidChanged = true;
        var blocks = WorldGeneration.world?.worldBlocks;
        if (blocks != null && InBounds(x, y) && _chunks.TryGetValue(Key(x >> ChunkShift, y >> ChunkShift), out var own) && !own.Dirty)
            solidChanged = own.TerrainSolid[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)] != (blocks[x, y] != 0);

        var cx0 = (x - 1) >> ChunkShift;
        var cx1 = (x + 1) >> ChunkShift;
        var cy0 = (y - StandClearance + 1) >> ChunkShift;
        var cy1 = (y + 1) >> ChunkShift;
        for (var cx = cx0; cx <= cx1; cx++)
        for (var cy = cy0; cy <= cy1; cy++)
            if (_chunks.TryGetValue(Key(cx, cy), out var c)) c.Dirty = true; // 懒重建：版本号 +1，SurfaceGraph 按几何复用段
        if (solidChanged) CellChanged?.Invoke(x, y);
    }

    /// <summary>单个方块的实心性变化（x, y）。SurfaceGraph 据此只丢弃轨迹经过该格的边。</summary>
    public static event Action<int, int>? CellChanged;

    public static void InvalidateChunk(int cx, int cy)
    {
        if (_chunks.TryGetValue(Key(cx, cy), out var c)) c.Dirty = true;
        ChunkInvalidated?.Invoke(cx, cy);
    }

    public static void ClearAll()
    {
        _chunks.Clear();
        _blockFlagCache.Clear();
        _worldWidth = _worldHeight = -1;
        _fastChunk = null;
        _fastKey = long.MinValue;
    }

    // ───────────────────────── 构建 ─────────────────────────

    private static Chunk EnsureChunk(int cx, int cy)
    {
        var key = Key(cx, cy);
        if (!_chunks.TryGetValue(key, out var chunk))
        {
            chunk = new Chunk();
            _chunks[key] = chunk;
        }

        if (chunk.Dirty)
        {
            BuildTerrain(chunk, cx, cy);
            ApplyDynamic(chunk, cx, cy, notify: false); // 重建本身已让版本号 +1，不再额外广播 3×3 失效
            chunk.Dirty = false;
            chunk.Version++;
        }
        else if (Time.time - chunk.DynamicStamp > DynamicRescanInterval)
        {
            if (ApplyDynamic(chunk, cx, cy)) chunk.Version++;
        }
        return chunk;
    }

    private static bool RawSolid(ushort[,] blocks, int x, int y)
        => x < 0 || y < 0 || x >= _worldWidth || y >= _worldHeight || blocks[x, y] != 0;

    private static void BuildTerrain(Chunk chunk, int cx, int cy)
    {
        var world = WorldGeneration.world;
        var blocks = world?.worldBlocks;
        if (blocks == null)
        {
            Array.Clear(chunk.Flags, 0, chunk.Flags.Length);
            return;
        }
        RefreshDims();
        chunk.DynamicHash = 0; // 地形重建后动态叠加已丢失，强制 ApplyDynamic 重新叠加

        var baseX = cx << ChunkShift;
        var baseY = cy << ChunkShift;
        for (var lx = 0; lx < ChunkSize; lx++)
        for (var ly = 0; ly < ChunkSize; ly++)
            chunk.TerrainSolid[(lx << ChunkShift) | ly] = RawSolid(blocks, baseX + lx, baseY + ly);

        RecomputeStanding(chunk, cx, cy, (x, y) => RawSolid(blocks, x, y));
    }

    /// <summary>
    /// 根据给定实心查询重算 Solid/Standable/CrouchOnly/Toxic/Slippery。
    /// solidAt 必须覆盖区块外的邻格（站立判定会读到 y-1 与 y+4）。
    /// </summary>
    private static void RecomputeStanding(Chunk chunk, int cx, int cy, Func<int, int, bool> solidAt)
    {
        var world = WorldGeneration.world;
        var blocks = world?.worldBlocks;
        var baseX = cx << ChunkShift;
        var baseY = cy << ChunkShift;

        for (var lx = 0; lx < ChunkSize; lx++)
        {
            var x = baseX + lx;
            for (var ly = 0; ly < ChunkSize; ly++)
            {
                var y = baseY + ly;
                var f = Cell.None;
                if (solidAt(x, y))
                {
                    f |= Cell.Solid;
                    if (!chunk.TerrainSolid[(lx << ChunkShift) | ly]) f |= Cell.Dynamic;
                }
                else if (solidAt(x, y - 1))
                {
                    var clear = 1;
                    while (clear < StandClearance && !solidAt(x, y + clear)) clear++;
                    if (clear >= CrouchClearance)
                    {
                        f |= Cell.Standable;
                        if (clear < StandClearance) f |= Cell.CrouchOnly;
                        if (blocks != null && y - 1 >= 0 && x >= 0 && x < _worldWidth)
                            f |= (Cell)GroundFlags(world!, blocks[x, y - 1]);
                    }
                }
                chunk.Flags[(lx << ChunkShift) | ly] = (byte)f;
            }
        }
    }

    private static byte GroundFlags(WorldGeneration world, ushort id)
    {
        if (id == 0) return 0;
        if (_blockFlagCache.TryGetValue(id, out var cached)) return cached;
        byte flags = 0;
        try
        {
            var info = world.GetBlockInfo(id);
            if (info != null)
            {
                if (info.toxicity > 0f) flags |= (byte)Cell.Toxic;
                if (info.slippery) flags |= (byte)Cell.Slippery;
            }
        }
        catch (Exception)
        {
            // 未知方块 id：按无危害处理
        }
        _blockFlagCache[id] = flags;
        return flags;
    }

    // ───────────────────────── 动态障碍 ─────────────────────────

    private static readonly HashSet<int> _dynScratch = new();
    private static readonly byte[] _flagsBefore = new byte[ChunkSize * ChunkSize];

    /// <summary>
    /// 叠加 BuildingEntity（Ground 层、非网格）为实心格。必须在主线程调用。
    /// 返回实心布局是否发生变化。
    /// </summary>
    private static bool ApplyDynamic(Chunk chunk, int cx, int cy, bool notify = true)
    {
        chunk.DynamicStamp = Time.time;
        var world = WorldGeneration.world;
        if (world == null || world.worldBlocks == null) return false;

        _dynScratch.Clear();
        var baseX = cx << ChunkShift;
        var baseY = cy << ChunkShift;
        // 多扫 StandClearance 格：区块外的建筑也会影响区块内的站立判定
        var pad = StandClearance;
        var min = CellToWorld(baseX - pad, baseY - pad) - Vector2.one * 0.5f;
        var max = CellToWorld(baseX + ChunkSize + pad, baseY + ChunkSize + pad) - Vector2.one * 0.5f;
        var cols = Physics2D.OverlapAreaAll(min, max, NavQuery.GroundMask);
        foreach (var col in cols)
        {
            if (col == null || !col.TryGetComponent<BuildingEntity>(out _)) continue;
            var b = col.bounds;
            var c0 = WorldToCell(b.min);
            var c1 = WorldToCell(b.max);
            for (var x = c0.x; x <= c1.x; x++)
            for (var y = c0.y; y <= c1.y; y++)
                _dynScratch.Add(PackLocal(x - baseX, y - baseY));
        }

        // 与上次动态集合比较（顺序无关哈希 + 数量），一致则跳过重算
        long hash = _dynScratch.Count;
        foreach (var p in _dynScratch)
            hash += (long)((uint)p * 2654435761u) ^ ((long)p << 21);
        if (hash == chunk.DynamicHash) return false;
        chunk.DynamicHash = hash;

        var blocks = world.worldBlocks;
        Buffer.BlockCopy(chunk.Flags, 0, _flagsBefore, 0, _flagsBefore.Length);
        RecomputeStanding(chunk, cx, cy, (x, y) =>
            RawSolid(blocks, x, y) || _dynScratch.Contains(PackLocal(x - baseX, y - baseY)));
        // 动态集合哈希变了但格标志没变（建筑在格内微动、区块外的建筑等）：不触发失效
        bool changed = false;
        for (int i = 0; i < _flagsBefore.Length; i++)
            if (_flagsBefore[i] != chunk.Flags[i]) { changed = true; break; }
        if (!changed) return false;
        if (notify) ChunkInvalidated?.Invoke(cx, cy);
        return true;
    }

    // 局部坐标偏移 1024 后打包到 int（建筑可能伸出区块外）
    private static int PackLocal(int lx, int ly) => ((lx + 1024) << 16) | ((ly + 1024) & 0xFFFF);
}
