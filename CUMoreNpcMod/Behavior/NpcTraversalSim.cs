using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 统一寻路物理仿真器（方案B第一阶段：口径统一）。
///
/// 目标：让"规划可达性"与"执行层真实能力"使用同一套物理语义，
/// 消除"规划通过、执行必败"的乐观边（历史上 CanJumpBetween 用解析抛物线，
/// 假设水平速度瞬间达到 maxSpeed，而实际起跳时有加速过程 -> 规划通过但撞墙）。
///
/// 物理模型完全对照反编译 Body.FixedUpdate / Jump：
/// - 水平驱动: Body.FixedUpdate:2557-2564 —— |vx| &lt; actualMaxSpeed 时施加
///   rb.AddForce(moveDir.x * actualMoveForce)，即 dv = actualMoveForce/rb.mass * dt；
///   地面超过 actualMaxSpeed 时被钳制（:2565-2572）。
/// - 垂直: Body.FixedUpdate:2556 —— vy += Physics2D.gravity.y * rb.gravityScale * dt；
///   NPC 不使用 endedJump 短跳（NpcMotor 已保证），gravityScale 恒为 1。
/// - 起跳初速: Body.Jump:2393 —— vy = actualJumpSpeed * num（装备倍率，仿真按无装备计）。
/// - 台阶: Body.TryStepUp:2283 —— 站立时每物理帧自动抬升 ≤1 格（本仿真按"脚下浅探"近似）。
/// - 碰撞: 用 Physics2D.OverlapBox 直接查询（与运行时物理同一套碰撞体，
///   比位图更全面，可覆盖 BuildingEntity 等 Ground 层障碍）。
///
/// 性能：单次仿真最多 MaxSteps 步（每步 2 次 OverlapBox/探地），
/// 调用方必须先用廉价几何检查做预筛，只在"疑似可达"时才进入仿真。
/// </summary>
internal static class NpcTraversalSim
{
    /// <summary>仿真步长（与 Body 物理帧一致）。</summary>
    public const float Dt = 1f / 60f;

    /// <summary>
    /// 单次仿真的硬上限（7s）。v5.7: 旧版固定 50 步 = 0.83s，而正常跳跃滞空
    /// 约 2.5-3.5s+，仿真在顶点前就 TimedOut，导致所有需要进入仿真的边界跳跃
    /// （尤其近垂直上跳）被误判不可达。现在按 2*vy/g 动态算步数，只保留硬上限。
    /// </summary>
    public const int MaxSteps = 420;

    // 碰撞盒尺寸（运行时日志确认 origColSize≈(1.6, 5.0)）
    private const float BodyHalfWidth = 0.8f;
    private const float StandHalfHeight = 2.5f;
    private const float CrouchHalfHeight = 1.25f;
    /// <summary>蹲姿时碰撞盒中心相对站立中心的偏移（Body.HandlePhysics:3319）。</summary>
    private const float CrouchCenterOffset = -1.25f;
    /// <summary>盒体收缩比例：避免与脚下地面/贴墙的边缘接触被误判为重叠。</summary>
    private const float BoxShrink = 0.94f;

    /// <summary>运动参数（全部取自运行时 Body，是"能力"的唯一数据源）。</summary>
    public struct Params
    {
        public float MaxSpeed;      // actualMaxSpeed
        public float JumpSpeed;     // actualJumpSpeed
        public float MoveForce;     // actualMoveForce
        public float Mass;          // rb.mass
        public float GravityY;      // Physics2D.gravity.y
        public float GravityScale;  // 运行时 rb.gravityScale（NPC通常=1）

        public static Params FromBody(Body? body)
        {
            if (body == null)
                return new Params
                {
                    // 与 NpcPathfinder.GetActualJumpParams 的 fallback 对齐（12 * 1.45）。
                    MaxSpeed = 8f, JumpSpeed = 12f * 1.45f, MoveForce = 400f,
                    Mass = 10f, GravityY = -9.81f, GravityScale = 1f,
                };

            var rb = body.rb;
            return new Params
            {
                MaxSpeed = Mathf.Max(1f, body.actualMaxSpeed),
                JumpSpeed = Mathf.Max(1f, body.actualJumpSpeed),
                MoveForce = Mathf.Max(1f, body.actualMoveForce),
                Mass = rb != null ? Mathf.Max(0.1f, rb.mass) : 10f,
                GravityY = Physics2D.gravity.y < -0.01f ? Physics2D.gravity.y : -9.81f,
                GravityScale = rb != null ? Mathf.Max(0.1f, rb.gravityScale) : 1f,
            };
        }
    }

    /// <summary>仿真结果。</summary>
    public struct Result
    {
        /// <summary>是否已落地（含落到平台边缘）。</summary>
        public bool Grounded;
        /// <summary>结束位置（身体中心）。</summary>
        public Vector2 EndCenter;
        /// <summary>相对起点的最大上升格数。</summary>
        public int MaxRise;
        /// <summary>是否撞到天花板（上升被截断）。</summary>
        public bool HitCeiling;
        /// <summary>是否超时（未落地）。</summary>
        public bool TimedOut;
    }

    /// <summary>
    /// 仿真一次"起跳/下落"：从 startCenter（身体中心）出发，水平输入 dirX（0=无输入），
    /// 初始垂直速度 vy0（跳跃=+Params.JumpSpeed，自由下落=0）。
    /// initialVx：起跳时的水平初速（NPC 走到起跳点时通常已有速度；0 表示原地起跳）。
    /// targetX：可选，用于"越过目标且已在下落"时提前终止，省去无谓的全程仿真。
    /// </summary>
    public static Result Simulate(Vector2 startCenter, float dirX, float vy0, in Params p,
        bool crouched = false, float initialVx = 0f, float? targetX = null)
    {
        var halfH = crouched ? CrouchHalfHeight : StandHalfHeight;
        var center = crouched ? startCenter + new Vector2(0f, CrouchCenterOffset) : startCenter;

        var pos = center;
        var vel = new Vector2(initialVx, vy0);
        var startY = pos.y;
        var maxRise = 0;
        var hitCeiling = false;

        // v5.7: 按 2*vy/g 估算完整滞空时间，不再用固定 50 步（0.83s）截断。
        var gAbs = Mathf.Abs(p.GravityY * p.GravityScale);
        var flight = 2f * Mathf.Max(1f, Mathf.Abs(vy0)) / Mathf.Max(0.1f, gAbs);
        var maxSteps = Mathf.Clamp(Mathf.CeilToInt((flight + 1.5f) / Dt), 60, MaxSteps);

        for (var step = 0; step < maxSteps; step++)
        {
            // ── 水平驱动（Body.FixedUpdate:2557-2564）──
            // v5.3: 接近目标水平位置后停止推进并主动减速——模拟执行层到点时的
            // moveDir 修正。旧版全程按 dirX 全速推进，会让"目标就在旁边2格"的短跳
            // 飞过头而误判不可达（日志实证：partial path (459,963)->(457,968)，
            // 仅差2格水平5格高，玩家一跳就上，规划却 astar-null）。
            var driveX = dirX;
            if (targetX.HasValue && dirX != 0f)
            {
                var arrivedX = dirX > 0f
                    ? pos.x >= targetX.Value - 0.5f
                    : pos.x <= targetX.Value + 0.5f;
                if (arrivedX) driveX = 0f;
            }

            var accelStep = p.MoveForce / Mathf.Max(0.1f, p.Mass) * Dt;
            if (driveX != 0f)
            {
                var targetVx = driveX * p.MaxSpeed;
                var accelerate = (driveX > 0f && vel.x < p.MaxSpeed) || (driveX < 0f && vel.x > -p.MaxSpeed);
                if (accelerate)
                    vel.x = Mathf.MoveTowards(vel.x, targetVx, accelStep);
            }
            else if (targetX.HasValue)
            {
                // 已到位：主动制动（等价于反向输入/松手，避免滑过目标）
                vel.x = Mathf.MoveTowards(vel.x, 0f, accelStep);
            }

            // ── 垂直（Body.FixedUpdate:2556）──
            vel.y += p.GravityY * p.GravityScale * Dt;

            // ── 分轴推进 + 碰撞 ──
            var nextX = pos.x + vel.x * Dt;
            if (!BodyBlocked(new Vector2(nextX, pos.y), halfH))
                pos.x = nextX;
            else
                vel.x = 0f;   // 撞墙：水平速度清零（近似原生 sliding）

            var nextY = pos.y + vel.y * Dt;
            if (!BodyBlocked(new Vector2(pos.x, nextY), halfH))
            {
                pos.y = nextY;
            }
            else if (vel.y > 0f)
            {
                hitCeiling = true;   // 撞顶：垂直速度清零，继续水平
                vel.y = 0f;
            }
            else
            {
                // 下落中撞到地面 -> 落地
                return new Result
                {
                    Grounded = true, EndCenter = pos, MaxRise = maxRise, HitCeiling = hitCeiling,
                };
            }

            var rise = pos.y - startY;
            if (rise > maxRise) maxRise = (int)Mathf.Round(rise);

            // 下落段的落地检测（脚下浅探，等价于 TryStepUp/grounded 判定的保守版）
            if (vel.y <= 0f && HasGroundBelow(pos, halfH))
            {
                return new Result
                {
                    Grounded = true, EndCenter = pos, MaxRise = maxRise, HitCeiling = hitCeiling,
                };
            }

            // 提前终止：已越过目标水平位置且在下落 -> 不可能再落到目标，省去剩余步数
            if (targetX.HasValue && vel.y <= 0f)
            {
                var past = dirX > 0f
                    ? pos.x > targetX.Value + 2f
                    : pos.x < targetX.Value - 2f;
                if (past) break;
            }
        }

        return new Result
        {
            Grounded = false, EndCenter = pos, MaxRise = maxRise, HitCeiling = hitCeiling, TimedOut = true,
        };
    }

    /// <summary>身体盒（收缩后）是否与 Ground 层重叠。</summary>
    private static bool BodyBlocked(Vector2 center, float halfH)
    {
        var size = new Vector2(BodyHalfWidth * 2f * BoxShrink, halfH * 2f * BoxShrink);
        return Physics2D.OverlapBox(center, size, 0f, NpcPathfinder.GroundMask) != null;
    }

    /// <summary>脚下 0.15 格内是否有地面（落地判定）。</summary>
    private static bool HasGroundBelow(Vector2 center, float halfH)
    {
        var footY = center.y - halfH + 0.05f;
        return Physics2D.Raycast(new Vector2(center.x - 0.5f, footY), Vector2.down, 0.2f,
                   NpcPathfinder.GroundMask)
               || Physics2D.Raycast(new Vector2(center.x, footY), Vector2.down, 0.2f,
                   NpcPathfinder.GroundMask)
               || Physics2D.Raycast(new Vector2(center.x + 0.5f, footY), Vector2.down, 0.2f,
                   NpcPathfinder.GroundMask);
    }
}
