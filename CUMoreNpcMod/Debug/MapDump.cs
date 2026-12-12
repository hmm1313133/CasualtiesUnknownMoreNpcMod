using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using CUMoreNpcMod.Behavior;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// 整层地形导出（npcnav dumpmap）：给离线沙盒用。
/// 内容 = 世界尺寸与层信息 + 方块网格 + 方块属性（毒性/打滑）+ 液体 + 绳索 + 建筑碰撞体矩形。
/// 建筑碰撞体（实验舱等非网格结构）在游戏里由 WorldGrid.ApplyDynamic 靠 Physics2D 扫出来当动态障碍，
/// 沙盒没有物理，所以把它们的包围盒一并导出，由桩物理还原。
/// 文件整体 gzip；布局见 <see cref="Version"/>。
/// </summary>
internal static class MapDump
{
    public const int Version = 1;

    /// <summary>最近一次导出的统计（控制台回显用）。</summary>
    public static int LastRopes, LastBuildings, LastClimbables, LastInactiveRopes;

    public static string Write(string? path = null)
    {
        var w = WorldGeneration.world;
        if (w == null || w.worldBlocks == null) throw new Exception("世界未就绪");
        var blocks = w.worldBlocks;
        int width = blocks.GetLength(0), height = blocks.GetLength(1);

        path ??= Path.Combine(BepInEx.Paths.BepInExRootPath, $"CUMoreNpcMod_map_layer{w.biomeDepth}_{DateTime.Now:yyyyMMdd_HHmmss}.bin");

        // 方块网格（按 x*height+y 展平）+ 出现过的方块 id 属性
        var flat = new ushort[width * height];
        var flags = new Dictionary<ushort, (float toxicity, bool slippery)>();
        for (int x = 0; x < width; x++)
        for (int y = 0; y < height; y++)
        {
            ushort id = blocks[x, y];
            flat[x * height + y] = id;
            if (id == 0 || flags.ContainsKey(id)) continue;
            float tox = 0f;
            bool slip = false;
            try
            {
                var info = w.GetBlockInfo(id);
                if (info != null) { tox = info.toxicity; slip = info.slippery; }
            }
            catch { /* 未知方块按无危害处理 */ }
            flags[id] = (tox, slip);
        }

        var liquids = new byte[width * height];
        var fm = FluidManager.main;
        if (fm != null)
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
                liquids[x * height + y] = fm.GetLiquid(x, y);

        // 绳索表是从 Climbable.allClimbables 懒刷新的；导出前必须强制刷一次，
        // 否则游戏里还没跑过 SurfacePlanner/SimCheck 时会导出 0 根（实测层 0 出现过：
        // NavBench 报 ropes=67，而 dumpmap 导出 0 根，沙盒因此完全没法验绳索）。
        NpcTraversalSim.RefreshRopes(force: true);
        var ropes = NpcTraversalSim.Ropes;

        // 诊断：RefreshRopes 不看对象是否激活，按层导出时可能把别层残留的绳子一起写出去。
        // 这里按同样条件统计「符合绳索条件但未激活」的数量，回显出来方便核对有没有混层。
        int climbables = 0, inactiveRopes = 0;
        var allClimbables = Climbable.allClimbables;
        if (allClimbables != null)
            foreach (var c in allClimbables)
            {
                if (c == null || c.points == null || c.points.Count < 2) continue;
                climbables++;
                var pa = c.points[0];
                var pb = c.points[c.points.Count - 1];
                if (pb.y <= pa.y + 0.5f || Mathf.Abs(pb.x - pa.x) > 0.5f) continue;
                try { if (c.gameObject == null || !c.gameObject.activeInHierarchy) inactiveRopes++; }
                catch { inactiveRopes++; }
            }
        LastClimbables = climbables;
        LastInactiveRopes = inactiveRopes;

        // 与 WorldGrid.ApplyDynamic 同口径：Ground 层、且所在物体带 BuildingEntity 的碰撞体，
        // 逐个取 col.bounds 的 AABB（游戏里也是逐碰撞体处理，多碰撞体的建筑必须全部导出，
        // 否则沙盒少一块障碍，建边结果与游戏内不一致）。
        int groundMask = UnityEngine.LayerMask.GetMask("Ground");
        var buildings = new List<(float minX, float minY, float maxX, float maxY)>();
        foreach (var b in UnityEngine.Object.FindObjectsOfType<BuildingEntity>())
        {
            if (b == null) continue;
            var cols = b.GetComponents<Collider2D>();
            if (cols == null) continue;
            foreach (var col in cols)
            {
                if (col == null || col.gameObject == null) continue;
                if (((1 << col.gameObject.layer) & groundMask) == 0) continue;
                var bb = col.bounds;
                buildings.Add((bb.min.x, bb.min.y, bb.max.x, bb.max.y));
            }
        }

        LastRopes = ropes.Length;
        LastBuildings = buildings.Count;

        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, System.IO.Compression.CompressionLevel.Optimal);
        using var bw = new BinaryWriter(gz);

        bw.Write(new byte[] { (byte)'C', (byte)'U', (byte)'M', (byte)'P' });
        bw.Write(Version);
        bw.Write(width);
        bw.Write(height);
        bw.Write((float)w.halfWidth);
        bw.Write((float)w.halfHeight);
        bw.Write(w.biomeDepth);
        bw.Write(w.amountOfLayers);
        bw.Write((int)w.chunkWidth);
        bw.Write((int)w.chunkHeight);

        bw.Write(flags.Count);
        foreach (var kv in flags)
        {
            bw.Write(kv.Key);
            bw.Write(kv.Value.toxicity);
            bw.Write(kv.Value.slippery);
        }

        var blockBytes = new byte[flat.Length * 2];
        Buffer.BlockCopy(flat, 0, blockBytes, 0, blockBytes.Length);
        bw.Write(blockBytes.Length);
        bw.Write(blockBytes);

        bw.Write(liquids.Length);
        bw.Write(liquids);

        bw.Write(ropes.Length);
        foreach (var r in ropes)
        {
            bw.Write(r.Id);
            bw.Write(r.X);
            bw.Write(r.YBottom);
            bw.Write(r.YTop);
            bw.Write(r.Down);
        }

        bw.Write(buildings.Count);
        foreach (var b in buildings)
        {
            bw.Write(b.minX);
            bw.Write(b.minY);
            bw.Write(b.maxX);
            bw.Write(b.maxY);
        }

        return path;
    }
}
