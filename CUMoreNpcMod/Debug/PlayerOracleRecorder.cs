using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// 玩家操作记录器（对照分析用）。
///
/// 动机：NPC 移动系统的所有判定都建立在"玩家会怎么做"的假设上（能跳多高、什么姿势、
/// 蹬墙怎么操作），但这些假设散落在各处、从未用实测数据校准过。本记录器把玩家真实的
/// 反应式操作序列写进同一份日志，供与 [Motor] / [Suppress] / [FindPath] 日志逐条对照：
/// 同一地形下玩家做了什么，NPC 又做了什么。
///
/// 玩家输入来源（Assembly-CSharp PlayerCamera.Update）：
///   30071-30072 -> body.moveDir.x / .y（左右 / 上下键）
///   30089       -> body.crouching（下键；reversedControls 时为上键）
///   30123-30125 -> wantsJumpInput 为真时调用 body.Jump()
///
/// 输出格式（仅状态位变化时输出一行，避免逐帧刷屏）：
///   [Oracle] move=(x,y) jump=0 crouch=0 rope=0 grounded=1 standing=1 ended=0 amount=0.00 vx=0.0 vy=0.0 pos=(.., ..)
///   [Oracle] jump rise=12.34 from y=... land y=...   （每次起跳->落地实测净上升高度）
///
/// 与 NPC 侧日志的对应关系：
///   [Motor] WallJump side=1 pos=(14.75, 448.68) native=True vx=-26.0 vy=26.0
///   [Oracle] move=(1,0) jump=1 ... vx=-26.0 vy=26.0 pos=(14.75, 448.68)
/// </summary>
[HarmonyPatch(typeof(Body), "FixedUpdate")]
public static class PlayerOracleRecorder
{
    private static int _lastState = int.MinValue;

    // 轨迹心跳：状态未变时也定期输出位置，用于重建玩家的完整移动路径。
    // 场景：NPC 卡在 (-0.08,477.62) 时玩家已在 (-3.50,489.62)，只靠"状态变化"记录
    // 无法回答"玩家是怎么爬到上面那条通道的"——那正是 NPC 缺失的那条边。
    private const float HeartbeatInterval = 1.5f;
    private static float _lastHeartbeat;

    // 跳跃高度实测：离地快速上升 -> 落地，记录最高点（用于校准 GetMaxJumpDy）
    private static bool _jumpTracking;
    private static float _jumpStartY;
    private static float _jumpPeakY;

    [HarmonyPostfix]
    public static void Postfix(Body __instance)
    {
        if (__instance == null) return;
        if (!NpcDbg.Enabled) return;

        // 只记录玩家本体：NPC 由 NpcController / NpcMarker 标记
        if (__instance.GetComponent<NpcController>() != null) return;
        if (__instance.GetComponent<NpcEntityFactory.NpcMarker>() != null) return;

        var cam = PlayerCamera.main;
        if (cam == null || cam.body != __instance) return;

        var rb = __instance.rb;
        var pos = (Vector2)__instance.transform.position;
        var vx = rb != null ? rb.velocity.x : 0f;
        var vy = rb != null ? rb.velocity.y : 0f;
        var grounded = __instance.grounded;
        var rope = __instance.currentClimbable != null;

        // ─── 跳跃高度实测（起跳上升 -> 落地）───
        // vy>15 用于识别"起跳"，排除坠落与弹射台（弹射 vy 更高但无 jumpCooldown 语义，
        // 由 rise 数值本身区分）。
        if (!_jumpTracking && !grounded && !rope && vy > 15f)
        {
            _jumpTracking = true;
            _jumpStartY = pos.y;
            _jumpPeakY = pos.y;
        }
        else if (_jumpTracking)
        {
            if (pos.y > _jumpPeakY) _jumpPeakY = pos.y;
            if (grounded || rope)
            {
                NpcDbg.Log($"[Oracle] jump rise={_jumpPeakY - _jumpStartY:F2} from y={_jumpStartY:F2} land y={pos.y:F2}");
                _jumpTracking = false;
            }
        }

        // ─── 输入/状态序列（变化时输出）───
        var md = __instance.moveDir;
        var ix = Mathf.Clamp(Mathf.RoundToInt(md.x), -1, 1);
        var iy = Mathf.Clamp(Mathf.RoundToInt(md.y), -1, 1);
        var jumpKey = cam.wantsJumpInput ? 1 : 0;
        var crouch = __instance.crouching ? 1 : 0;
        var ropeBit = rope ? 1 : 0;
        var groundedBit = grounded ? 1 : 0;
        var standingBit = __instance.standing ? 1 : 0;
        var endedBit = __instance.endedJump ? 1 : 0;

        var state = (ix + 1)
                  | ((iy + 1) << 2)
                  | (jumpKey << 4)
                  | (crouch << 5)
                  | (ropeBit << 6)
                  | (groundedBit << 7)
                  | (standingBit << 8)
                  | (endedBit << 9);

        var stateChanged = state != _lastState;
        if (stateChanged) _lastState = state;

        // 轨迹心跳：仅移动中触发，静止时不刷屏。带 hb 标记便于过滤。
        var moving = ix != 0 || iy != 0 || Mathf.Abs(vx) > 0.3f || Mathf.Abs(vy) > 0.3f;
        var heartbeat = moving && Time.time - _lastHeartbeat >= HeartbeatInterval;
        if (heartbeat) _lastHeartbeat = Time.time;

        if (!stateChanged && !heartbeat) return;

        NpcDbg.Log(
            $"[Oracle]{(heartbeat && !stateChanged ? " hb" : "")} move=({ix},{iy}) jump={jumpKey} crouch={crouch} rope={ropeBit} " +
            $"grounded={groundedBit} standing={standingBit} ended={endedBit} " +
            $"amount={__instance.crouchAmount:F2} vx={vx:F1} vy={vy:F1} pos=({pos.x:F2}, {pos.y:F2})");
    }
}
