using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 玩家足迹采集器：把玩家"落地 -> 离地 -> 再落地"的腾空段记成 PlayerTrail。
///
/// 采集口径：
///   起点 = 离地前最后一个稳定落点（地面或绳）；
///   终点 = 再次落地/抓绳的位置；
///   中间点 = 飞行途中经过的 block（变化时采样，单段上限 40 点）；
///   起终点位移不足 3 格的段丢弃——普通小跳对规划没有新增信息。
/// 动作标签：净下降 ≥2 格记 Drop，其余记 Jump（Motor 的 Jump 执行链本身就包含
/// 障碍跳/空中前压/贴墙蹬墙，足以覆盖跨隙与上行）。
/// 代价：实测耗时 × 0.8，表示"已被玩家验证可行"——供 A* 优先信任，但不无条件压过常规边。
/// </summary>
[HarmonyPatch(typeof(Body), "FixedUpdate")]
public static class PlayerTrailRecorder
{
    private static readonly List<Vector2Int> _waypoints = new();
    private static bool _active;
    private static Vector2Int _startBlock;
    private static Vector2Int _lastBlock;
    private static Vector2Int _lastStableBlock;
    private static float _startTime;

    [HarmonyPostfix]
    public static void Postfix(Body __instance)
    {
        if (__instance == null) return;
        if (__instance.GetComponent<NpcController>() != null) return;
        if (__instance.GetComponent<NpcEntityFactory.NpcMarker>() != null) return;

        var cam = PlayerCamera.main;
        if (cam == null || cam.body != __instance) return;

        var pos = (Vector2)__instance.transform.position;
        // v5.7: 足迹必须与路点图同口径——记录脚下可站立格，而不是身体中心格。
        // 旧版 EndBlock 比可站立格高 2 格，TrailStillPassable 的 IsStandableWide 恒 false。
        var block = NpcPathfinder.BodyCenterToStandableBlock(pos);
        // 抓绳同样视作"稳定"——绳顶/绳底也是合法的规划起终点
        var stable = __instance.grounded || __instance.currentClimbable != null;

        if (!_active)
        {
            if (stable) _lastStableBlock = block;
            else StartSegment(block);
            return;
        }

        if (block != _lastBlock)
        {
            _lastBlock = block;
            _waypoints.Add(block);
            if (_waypoints.Count > 40) { _active = false; return; }   // 异常长段直接丢弃
        }

        if (stable) EndSegment(block);
    }

    private static void StartSegment(Vector2Int block)
    {
        _active = true;
        _startBlock = _lastStableBlock;
        _lastBlock = _startBlock;
        _startTime = Time.time;
        _waypoints.Clear();
        _waypoints.Add(_startBlock);
        // 离地瞬间常常已经跨过一格，补上当前点保证轨迹含"实际离开位置"
        if (block != _startBlock)
        {
            _waypoints.Add(block);
            _lastBlock = block;
        }
    }

    private static void EndSegment(Vector2Int endBlock)
    {
        _active = false;

        var start = _startBlock;
        var dx = Mathf.Abs(endBlock.x - start.x);
        var dy = Mathf.Abs(endBlock.y - start.y);
        if (dx + dy < 3 || _waypoints.Count < 2) return;

        var action = endBlock.y <= start.y - 2 ? PathAction.Drop : PathAction.Jump;
        var cost = Mathf.Max(0.2f, Time.time - _startTime) * 0.8f;

        PlayerTrailRegistry.Record(new PlayerTrail
        {
            StartBlock = start,
            EndBlock = endBlock,
            Action = action,
            Cost = cost,
            Waypoints = new List<Vector2Int>(_waypoints)
        });

        DebugTools.NpcDbg.Log(
            $"[Trail] recorded {action} {start}->{endBlock} pts={_waypoints.Count} cost={cost:F1}");
    }
}
