// 地图数据源：合成地图（回归用）或游戏里 npcnav dumpmap 导出的真实整层地图。
// 两者产出同一口径的数据：ushort[,] worldBlocks + 液体 + 竖直绳 + 方块属性 + 建筑碰撞体 AABB。
// 目标是复现真实世界里寻路最吃力的结构：窄段（≤2 格）、±1 台阶、竖井、悬空平台、水池、绳索，
// 以及实验舱这类非网格建筑（由桩物理按矩形还原成动态障碍）。
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace NavSandbox;

public sealed class SynthMap
{
    public const ushort Dirt = 1, Toxic = 2, Slippery = 3;

    public readonly int Width, Height;
    public readonly ushort[,] Blocks;
    public readonly byte[,] Liquids;
    public readonly List<Climbable> Ropes = new();

    // ── 真实地图才有的元数据（合成地图填等效默认值）──
    public float HalfWidth, HalfHeight;
    public int Layer, Layers = 12, ChunkW, ChunkH;
    public readonly Dictionary<ushort, (float toxicity, bool slippery)> BlockFlags = new();
    public readonly List<Bounds> Buildings = new();
    public string Source = "synth";

    private SynthMap(int w, int h)
    {
        Width = w; Height = h;
        Blocks = new ushort[w, h];
        Liquids = new byte[w, h];
        HalfWidth = w / 2f;
        HalfHeight = h / 2f;
        ChunkW = (w + 63) / 64;
        ChunkH = (h + 63) / 64;
    }

    public static SynthMap Generate(int seed, int w, int h)
    {
        var m = new SynthMap(w, h);
        var rnd = new Random(seed);
        m.BlockFlags[Toxic] = (1f, false);
        m.BlockFlags[Slippery] = (0f, true);

        // 1) 地表轮廓：多倍频噪声 + 台阶量化（制造大量 ±1 台阶，让段频繁断开）
        var surf = new int[w];
        double p1 = rnd.NextDouble() * 100, p2 = rnd.NextDouble() * 100;
        for (int x = 0; x < w; x++)
        {
            double n = Math.Sin((x + p1) * 0.045) * 6.0 + Math.Sin((x + p2) * 0.17) * 2.2 + Math.Sin(x * 0.61) * 0.9;
            surf[x] = Math.Clamp((int)(h * 0.38 + n), 12, h - 40);
        }
        for (int x = 0; x < w; x++)
            for (int y = 0; y < surf[x]; y++)
                m.Blocks[x, y] = y == surf[x] - 1 && rnd.NextDouble() < 0.06 ? Toxic : Dirt;

        // 2) 悬空平台：宽度分布刻意偏向窄段（≤2 格占多数），高度错落
        int platforms = Math.Max(12, w / 6);
        for (int i = 0; i < platforms; i++)
        {
            int pw = WeightedWidth(rnd);
            int px = rnd.Next(4, Math.Max(5, w - pw - 4));
            int py = surf[px] + rnd.Next(4, 26);
            if (py >= h - 12) continue;
            for (int x = px; x < px + pw && x < w - 2; x++)
                m.Blocks[x, py] = rnd.NextDouble() < 0.05 ? Slippery : Dirt;
        }

        // 3) 竖井/烟囱：两道高墙夹一条 3~5 格宽的通道，供蹬墙连跳
        int shafts = Math.Max(2, w / 48);
        for (int i = 0; i < shafts; i++)
        {
            int cx = rnd.Next(10, Math.Max(11, w - 20));
            int gap = rnd.Next(3, 6);
            int top = Math.Min(h - 8, surf[cx] + rnd.Next(14, 34));
            int bottom = surf[cx] - 2;
            for (int y = Math.Max(2, bottom); y < top; y++)
            {
                m.Blocks[cx - 1, y] = Dirt;
                m.Blocks[cx + gap, y] = Dirt;
                for (int x = cx; x < cx + gap; x++) m.Blocks[x, y] = 0;
            }
            // 井底留空地，井顶封口留缺口
            for (int x = cx - 1; x <= cx + gap; x++) m.Blocks[x, top] = Dirt;
            m.Blocks[cx + gap / 2, top] = 0;
        }

        // 4) 洞穴：地下噪声镂空，制造不规则通道与窄落脚点
        double cx0 = rnd.NextDouble() * 100, cy0 = rnd.NextDouble() * 100;
        for (int x = 2; x < w - 2; x++)
        for (int y = 2; y < surf[x] - 4; y++)
        {
            double n = Math.Sin((x + cx0) * 0.09) * Math.Cos((y + cy0) * 0.13) + Math.Sin((x * 0.31) + (y * 0.27)) * 0.35;
            if (n > 0.62) m.Blocks[x, y] = 0;
        }

        // 5) 水池：把地表以下的洼地灌水（一处烫水 type 6，验证"有害液体整条作废"）
        int pools = Math.Max(2, w / 64);
        for (int i = 0; i < pools; i++)
        {
            int px = rnd.Next(8, Math.Max(9, w - 28));
            int pw = rnd.Next(8, 22);
            int depth = rnd.Next(3, 8);
            byte type = i == 0 ? (byte)6 : (byte)1;
            for (int x = px; x < px + pw && x < w - 2; x++)
            {
                int top = surf[x];
                for (int y = top - depth; y < top; y++)
                {
                    if (y <= 2) continue;
                    m.Blocks[x, y] = 0;
                    m.Liquids[x, y] = type;
                }
                m.Blocks[x, Math.Max(1, top - depth - 1)] = Dirt; // 池底
            }
        }

        // 6) 绳索：平台边缘垂到地面的竖直绳
        int ropes = Math.Max(6, w / 8);   // 候选数；实际成绳取决于该列的净空长度
        for (int i = 0; i < ropes; i++)
        {
            int rx = rnd.Next(6, Math.Max(7, w - 6));
            int top = -1;
            for (int y = h - 10; y > 4; y--)
                if (m.Blocks[rx, y] != 0 && m.Blocks[rx, y + 1] == 0) { top = y; break; }
            if (top < 0) continue;
            int bottom = top;
            for (int y = top - 1; y > 2; y--)
            {
                if (m.Blocks[rx, y] != 0) break;
                bottom = y;
            }
            if (top - bottom < 4) continue;

            var rope = new Climbable { downwardsVelocity = 0f };
            float wx = rx - w / 2f + 0.5f, wy0 = bottom - h / 2f + 0.5f, wy1 = top - h / 2f + 0.5f;
            rope.points.Add(new Vector2(wx, wy0));
            rope.points.Add(new Vector2(wx, wy1));
            m.Ropes.Add(rope);
        }

        // 6b) 长绳竖坑：3 格宽、25~40 格深的竖坑挂一根长绳。
        //     长绳的出口数 = ceil(绳长/3)（上限 6），单根绳一步要仿真 采样×模式×出口×方向，
        //     是游戏里"单步可达 15ms"的重步来源，沙盒必须能复现它。
        int deep = Math.Max(2, w / 64);
        for (int i = 0; i < deep; i++)
        {
            int sx = rnd.Next(10, Math.Max(11, w - 14));
            int top = surf[sx];
            int bottom = Math.Max(3, top - rnd.Next(25, 41));
            if (top - bottom < 20) continue;
            for (int y = bottom; y < top; y++)
                for (int x = sx; x < sx + 3; x++) m.Blocks[x, y] = 0;
            for (int x = sx - 1; x <= sx + 3; x++) m.Blocks[x, bottom - 1] = Dirt;

            var longRope = new Climbable { downwardsVelocity = 0f };
            float wx = sx + 1 - w / 2f + 0.5f;
            longRope.points.Add(new Vector2(wx, bottom - h / 2f + 0.5f));
            longRope.points.Add(new Vector2(wx, top - h / 2f + 0.5f));
            m.Ropes.Add(longRope);
        }

        // 7) 边界封闭：四周与底部实心，避免 WorldGrid 走出地图
        for (int x = 0; x < w; x++) { m.Blocks[x, 0] = Dirt; m.Blocks[x, h - 1] = Dirt; }
        for (int y = 0; y < h; y++) { m.Blocks[0, y] = Dirt; m.Blocks[w - 1, y] = Dirt; }

        return m;
    }

    /// <summary>
    /// 读取 npcnav dumpmap 导出的整层地图（格式版本 1，整体 gzip）。
    /// 布局：magic 'CUMP' / version / width / height / halfWidth / halfHeight / biomeDepth / amountOfLayers /
    /// chunkWidth / chunkHeight / 方块属性表 / blocks(ushort, x*height+y) / liquids(byte, 同布局) / ropes / buildings。
    /// </summary>
    public static SynthMap Load(string path)
    {
        using var fs = File.OpenRead(path);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var br = new BinaryReader(gz);

        var magic = br.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != (byte)'C' || magic[1] != (byte)'U' || magic[2] != (byte)'M' || magic[3] != (byte)'P')
            throw new InvalidDataException("不是 CUMP 地图文件（magic 不符）");
        int version = br.ReadInt32();
        if (version != 1) throw new InvalidDataException($"不支持的地图版本 {version}（沙盒只认 1）");

        int w = br.ReadInt32(), h = br.ReadInt32();
        if (w <= 0 || h <= 0) throw new InvalidDataException($"地图尺寸非法：{w}x{h}");
        var m = new SynthMap(w, h) { Source = Path.GetFileName(path) };
        m.HalfWidth = br.ReadSingle();
        m.HalfHeight = br.ReadSingle();
        m.Layer = br.ReadInt32();
        m.Layers = br.ReadInt32();
        m.ChunkW = br.ReadInt32();
        m.ChunkH = br.ReadInt32();

        int nFlags = br.ReadInt32();
        for (int i = 0; i < nFlags; i++)
        {
            ushort id = br.ReadUInt16();
            float tox = br.ReadSingle();
            bool slip = br.ReadBoolean();
            m.BlockFlags[id] = (tox, slip);
        }

        int blockBytes = br.ReadInt32();
        var buf = br.ReadBytes(blockBytes);
        if (buf.Length != blockBytes || blockBytes != w * h * 2)
            throw new InvalidDataException($"方块数据长度不符：{buf.Length}（期望 {w * h * 2}）");
        var flat = new ushort[w * h];
        Buffer.BlockCopy(buf, 0, flat, 0, blockBytes);
        for (int x = 0; x < w; x++)
        for (int y = 0; y < h; y++)
            m.Blocks[x, y] = flat[x * h + y];

        int liqLen = br.ReadInt32();
        var liq = br.ReadBytes(liqLen);
        if (liq.Length != liqLen || liqLen != w * h)
            throw new InvalidDataException($"液体数据长度不符：{liq.Length}（期望 {w * h}）");
        for (int x = 0; x < w; x++)
        for (int y = 0; y < h; y++)
            m.Liquids[x, y] = liq[x * h + y];

        int nRopes = br.ReadInt32();
        for (int i = 0; i < nRopes; i++)
        {
            int id = br.ReadInt32();
            float rx = br.ReadSingle(), yb = br.ReadSingle(), yt = br.ReadSingle(), down = br.ReadSingle();
            var c = new Climbable { downwardsVelocity = down, FixedId = id };
            c.points.Add(new Vector2(rx, yb));
            c.points.Add(new Vector2(rx, yt));
            m.Ropes.Add(c);
        }

        int nB = br.ReadInt32();
        for (int i = 0; i < nB; i++)
        {
            float minX = br.ReadSingle(), minY = br.ReadSingle(), maxX = br.ReadSingle(), maxY = br.ReadSingle();
            m.Buildings.Add(new Bounds(new Vector3(minX, minY, 0f), new Vector3(maxX, maxY, 0f)));
        }

        return m;
    }

    /// <summary>
    /// 按 npcnav dumpmap 的同一布局写出一份地图文件。
    /// 用途：不用进游戏就能端到端验证 <see cref="Load"/>——把合成地图写成导出格式再读回，建边结果必须逐段一致。
    /// </summary>
    public void Save(string path)
    {
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Optimal);
        using var bw = new BinaryWriter(gz);

        bw.Write(new byte[] { (byte)'C', (byte)'U', (byte)'M', (byte)'P' });
        bw.Write(1);
        bw.Write(Width);
        bw.Write(Height);
        bw.Write(HalfWidth);
        bw.Write(HalfHeight);
        bw.Write(Layer);
        bw.Write(Layers);
        bw.Write(ChunkW);
        bw.Write(ChunkH);

        bw.Write(BlockFlags.Count);
        foreach (var kv in BlockFlags)
        {
            bw.Write(kv.Key);
            bw.Write(kv.Value.toxicity);
            bw.Write(kv.Value.slippery);
        }

        var flat = new ushort[Width * Height];
        var liq = new byte[Width * Height];
        for (int x = 0; x < Width; x++)
        for (int y = 0; y < Height; y++)
        {
            flat[x * Height + y] = Blocks[x, y];
            liq[x * Height + y] = Liquids[x, y];
        }
        var blockBytes = new byte[flat.Length * 2];
        Buffer.BlockCopy(flat, 0, blockBytes, 0, blockBytes.Length);
        bw.Write(blockBytes.Length);
        bw.Write(blockBytes);

        bw.Write(liq.Length);
        bw.Write(liq);

        bw.Write(Ropes.Count);
        foreach (var r in Ropes)
        {
            var a = r.points[0];
            var b = r.points[r.points.Count - 1];
            bw.Write(r.GetInstanceID());
            bw.Write((a.x + b.x) * 0.5f);
            bw.Write(a.y);
            bw.Write(b.y);
            bw.Write(r.downwardsVelocity);
        }

        bw.Write(Buildings.Count);
        foreach (var b in Buildings)
        {
            bw.Write(b.min.x);
            bw.Write(b.min.y);
            bw.Write(b.max.x);
            bw.Write(b.max.y);
        }
    }

    /// <summary>平台宽度分布：约 50% ≤2 格，25% 3-5，20% 6-15，5% &gt;15（贴合实测 73/142 段 ≤2）。</summary>
    private static int WeightedWidth(Random rnd)
    {
        double r = rnd.NextDouble();
        if (r < 0.50) return rnd.Next(1, 3);
        if (r < 0.75) return rnd.Next(3, 6);
        if (r < 0.95) return rnd.Next(6, 16);
        return rnd.Next(16, 34);
    }

    public int CountSolid()
    {
        int n = 0;
        for (int x = 0; x < Width; x++)
        for (int y = 0; y < Height; y++)
            if (Blocks[x, y] != 0) n++;
        return n;
    }
}
