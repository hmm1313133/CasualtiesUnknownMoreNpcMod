using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 玩家实测走过的一段路径（"经验边"）。
///
/// 数据来源：PlayerTrailRecorder 采集的"落地 -> 离地 -> 再落地"腾空段。
/// 用途：NpcPathfinder.BuildLocalGraph 把它当作一条"已验证可行"的边注入图中，
/// 覆盖规划层因建模限制建不出边、但玩家确实通过的地形
/// （跳跃跨隙 / 落差 / 蹬墙 / 撞墙掉落——最后一类见 (502,990)->(496,989) 那次卡点）。
/// </summary>
public sealed class PlayerTrail
{
    /// <summary>连续执行失败达此值后停用：该走法多半依赖玩家的装备/操作精度，NPC 复制不了。</summary>
    public const int MaxFailCount = 3;

    public Vector2Int StartBlock;
    public Vector2Int EndBlock;
    public PathAction Action;
    public List<Vector2Int> Waypoints = new();
    public float Cost;
    public int FailCount;

    public bool IsUsable => FailCount < MaxFailCount;
}

/// <summary>
/// 经验边注册表（会话级内存，按起点 block 索引，便于建图时快速取用）。
/// </summary>
public static class PlayerTrailRegistry
{
    private const int MaxTrailsPerStart = 4;   // 同一起点最多保留几条，超出时淘汰代价最高的
    private const int MaxTotalTrails = 512;

    private static readonly Dictionary<Vector2Int, List<PlayerTrail>> _byStart = new();
    private static int _total;

    public static int Count => _total;

    /// <summary>记录一条玩家足迹。同起终点重复时保留代价更低的一条（并清掉旧的失败计数）。</summary>
    public static void Record(PlayerTrail trail)
    {
        if (trail == null || trail.Waypoints.Count == 0) return;

        if (!_byStart.TryGetValue(trail.StartBlock, out var list))
        {
            if (_total >= MaxTotalTrails) return;
            list = new List<PlayerTrail>();
            _byStart[trail.StartBlock] = list;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].EndBlock != trail.EndBlock) continue;
            if (trail.Cost < list[i].Cost) list[i] = trail;
            return;
        }

        if (list.Count >= MaxTrailsPerStart)
        {
            var worst = 0;
            for (var i = 1; i < list.Count; i++)
                if (list[i].Cost > list[worst].Cost) worst = i;
            if (trail.Cost >= list[worst].Cost) return;
            list[worst] = trail;
            return;
        }

        list.Add(trail);
        _total++;
    }

    /// <summary>枚举全部足迹（供建图注入使用）。</summary>
    public static IEnumerable<PlayerTrail> All()
    {
        foreach (var kv in _byStart)
            foreach (var t in kv.Value)
                yield return t;
    }

    /// <summary>
    /// 边执行失败上报（由 NpcPathfinder.DisableEdgeTemporarily 转发）。
    /// 足迹边反复失败说明它依赖玩家的装备/操作精度，NPC 复制不了——计数到上限后停用，
    /// 避免"禁用 8s -> 过期 -> 重新规划同一条 -> 再失败"的长周期循环。
    /// </summary>
    public static void NotifyEdgeFailed(Vector2Int from, Vector2Int to)
    {
        if (!_byStart.TryGetValue(from, out var list)) return;
        foreach (var t in list)
            if (t.EndBlock == to) t.FailCount++;
    }

    /// <summary>世界重建/换场景时清空（旧地形上的足迹对新世界无意义）。</summary>
    public static void Clear()
    {
        _byStart.Clear();
        _total = 0;
    }
}
