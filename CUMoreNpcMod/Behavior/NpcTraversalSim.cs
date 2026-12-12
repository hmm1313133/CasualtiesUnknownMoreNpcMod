using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>单帧输入（与 Body.moveDir / Body.Jump() 一一对应）。</summary>
public readonly struct InputFrame
{
    public const byte FlagJump = 1;   // 本帧调用 Body.Jump()
    public const byte FlagUp = 2;     // moveDir.y = 1（抓绳/爬绳）
    public const byte FlagDown = 4;   // moveDir.y = -1
    public const byte FlagCrouch = 8; // 本帧请求蹲姿（等价玩家按住下蹲键；NPC 由 NpcNativeSuppressor 代发）

    public readonly sbyte X;
    public readonly byte Flags;

    public InputFrame(sbyte x, byte flags = 0) { X = x; Flags = flags; }

    public bool Jump => (Flags & FlagJump) != 0;
    public bool Crouch => (Flags & FlagCrouch) != 0;
    public float MoveY => (Flags & FlagUp) != 0 ? 1f : (Flags & FlagDown) != 0 ? -1f : 0f;

    public InputFrame WithX(sbyte x) => new(x, Flags);
    public override string ToString() => $"{X}{(Jump ? "J" : "")}{(Crouch ? "c" : "")}";
}

/// <summary>
/// 前向物理仿真器——规划层与执行层共享的唯一运动模型。
///
/// 对照反编译 Body（行号为 decompiled/Body.decompiled.cs）：
/// - Jump() 2653：地面/土狼(timeSinceGrounded ≤ 0.11)起跳 vy = actualJumpSpeed，冷却 0.25；
///   否则蹬墙 2713-2766：canWalljump* = timeSinceSlid* &lt; 0.21，同墙连蹬需 firstWallJump（爪子），
///   蹬出速度 (±actualJumpSpeed, actualJumpSpeed)。
/// - FixedUpdate() 2855：|vx| &lt; max 时 AddForce(moveForce)；地面钳速；
///   无输入/反向输入时阻尼（地面 1-slowdown*leg，空中 1-slowdown*0.5*leg）；
///   TryStepUp ≤1 格；贴墙下滑 vy *= 1-wallSlideSlowdown。
/// - NPC 不松跳（endedJump 永不置位），gravityScale 恒 1。
///
/// 碰撞直接查 <see cref="WorldGrid"/>（不调用 Unity 物理 API），轴分离推进并贴边吸附。
/// - 绳索：StartClimbing 904（距离 &lt;1、同绳 1.25s、jumpCooldown=0.5）、HandleClimbing 2941
///   （climbVel Lerp 到 moveDir.y*12*leg - downwardsVelocity）、绳上 Jump 2675（vx = moveDir.x*max*0.5）。
/// 未建模：斜面法向力（2584）、液体。这些误差交给执行层纠偏 + 空中重规划。
/// </summary>
internal static class NpcTraversalSim
{
    /// <summary>仿真步长 = 运行时 Time.fixedDeltaTime（Unity 默认 0.02）。规划前调用 SyncTimestep()。</summary>
    public static float Dt { get; private set; } = 0.02f;
    public static void SyncTimestep()
    {
        var f = Time.fixedDeltaTime;
        Dt = f > 0.001f && f < 0.1f ? f : 0.02f;
    }
    public const int MaxSteps = 420;

    public const float BodyHalfWidth = 0.8f;
    public const float StandHalfHeight = 2.5f;
    private const float CrouchHalfHeight = 1.25f;
    private const float CrouchCenterOffset = -1.25f;

    private const float CoyoteTime = 0.11f;
    private const float WallJumpWindow = 0.21f;
    private const float JumpCooldown = 0.25f;

    public struct Params
    {
        public float MaxSpeed;          // actualMaxSpeed
        public float JumpSpeed;         // actualJumpSpeed
        public float JumpMult;          // 物品 jumpHeightMultChange 连乘（Body 2659）
        public float BaseJumpSpeed;     // body.jumpSpeed（Limb.ImpactDamage 摔伤阈值用基础值）
        public float MoveForce;         // actualMoveForce
        public float Mass;              // rb.mass
        public float GravityY;          // Physics2D.gravity.y
        public float GravityScale;      // rb.gravityScale
        public float SlowdownAmount;    // slowdownAmount
        public float LegSpeedMult;      // legSpeedMult
        public float WallSlideSlowdown; // wallSlideSlowdown * actualStaminaStrength
        public bool HasClimbingClaws;   // 同墙连蹬
        public float LinearDrag;        // rb.drag（Box2D：每步 v *= 1/(1+dt*drag)；源码未设置，取运行时预制体值）

        public static Params FromBody(Body? body)
        {
            if (body == null)
                return new Params
                {
                    MaxSpeed = 8f, JumpSpeed = 12f * 1.45f, BaseJumpSpeed = 12f * 1.45f, MoveForce = 400f,
                    Mass = 10f, GravityY = -9.81f, GravityScale = 1f,
                    SlowdownAmount = 0.2f, LegSpeedMult = 1f, WallSlideSlowdown = 0.1f, JumpMult = 1f,
                };

            var rb = body.rb;
            SyncCollider(body);
            float stamStr;
            try { stamStr = body.actualStaminaStrength; }
            catch { stamStr = 1f; }
            bool claws;
            try { claws = body.GetWearable("climbingclaws") != null; }
            catch { claws = false; }
            float jm = 1f;
            try
            {
                for (int i = 0; i < body.slots.Length; i++)
                {
                    var it = body.GetItem(i);
                    if (it != null && it.Stats.jumpHeightMultChange != 0f) jm *= it.Stats.jumpHeightMultChange + 1f;
                }
            }
            catch { jm = 1f; }

            return new Params
            {
                JumpMult = jm,
                BaseJumpSpeed = Mathf.Max(1f, body.jumpSpeed),
                // actualMaxSpeed（Body 589）去掉蹲姿与倒地起身两项：蹲姿减速由仿真器按 crouchAmount 自行建模，
                // 倒地起身是瞬态。否则 NPC 一蹲下就换能力档、整组边重建（实测 buckets=4）
                MaxSpeed = Mathf.Max(1f, Mathf.Min(body.legSpeedMult * body.maxSpeed * (body.forceWalk ? 0.5f : 1f),
                    body.maxSpeed * (1f + body.stimulantMultiplier))),
                JumpSpeed = Mathf.Max(1f, body.actualJumpSpeed),
                MoveForce = Mathf.Max(1f, body.actualMoveForce),
                Mass = rb != null ? Mathf.Max(0.1f, rb.mass) : 10f,
                GravityY = Physics2D.gravity.y < -0.01f ? Physics2D.gravity.y : -9.81f,
                GravityScale = rb != null ? Mathf.Max(0.1f, rb.gravityScale) : 1f,
                SlowdownAmount = Mathf.Clamp01(body.slowdownAmount),
                LegSpeedMult = Mathf.Max(0.05f, body.legSpeedMult),
                WallSlideSlowdown = Mathf.Clamp01(body.wallSlideSlowdown * stamStr),
                HasClimbingClaws = claws,
                LinearDrag = rb != null ? Mathf.Max(0f, rb.drag) : 0f,
            };
        }

        /// <summary>从实际碰撞体刷新 edgeRadius（全体 Body 共用同一预制体）。</summary>
        internal static void SyncCollider(Body body)
        {
            try
            {
                if (body != null && body.col != null) EdgeRadius = Mathf.Clamp(body.col.edgeRadius, 0f, 0.2f);
            }
            catch { /* 保留默认值 */ }
        }
    }

    /// <summary>仿真体完整状态（可从运行时 Body 快照，用于空中重规划）。</summary>
    public struct State
    {
        public Vector2 Center;
        public Vector2 Vel;
        public bool Grounded;
        public float TimeSinceGrounded;
        public float JumpCooldown;
        public float SinceSlidLeft, SinceSlidRight;
        public float TimeSlidFor;
        public bool SlidingLeft, SlidingRight;
        public bool FirstWallJump;
        public bool LastJumpedOnRightWall;
        /// <summary>当前所在绳索在 <see cref="Ropes"/> 中的下标（-1=不在绳上）。</summary>
        public int Rope;
        public float RopeProgress, ClimbVel;
        /// <summary>上一步身体中心所在格的液体类型（= LiquidAffect.wasWater；非 0 时可随时起跳）。</summary>
        public byte Liquid;
        /// <summary>蹲姿比例 crouchAmount（Body 3674-3684），决定碰撞盒高度与最大速度。</summary>
        public float Crouch;
        /// <summary>最近一次抓的绳 id 与剩余冷却（Climbable.lastStartedClimbing 1.25s）。</summary>
        public int RopeBan;
        public float RopeBanTimer;

        /// <summary>站在地面上的静止/助跑状态；头顶低于站姿净空时已处于蹲姿（原生会强制蹲下）。</summary>
        public static State Standing(Vector2 center, float vx = 0f) => new()
        {
            Center = center, Vel = new Vector2(vx, 0f), Grounded = true,
            SinceSlidLeft = 1f, SinceSlidRight = 1f, FirstWallJump = true, Rope = -1,
            Crouch = ForcedCrouch(center) ? 1f : 0f,
        };

        /// <summary>挂在绳 ropeIndex 上、身体中心位于 y 的静止状态。</summary>
        public static State OnRope(int ropeIndex, float centerY)
        {
            var r = Ropes[ropeIndex];
            float prog = Mathf.Clamp(centerY - r.YBottom, 0.05f, r.YTop - r.YBottom);
            return new State
            {
                Center = new Vector2(r.X, r.YBottom + prog), Rope = ropeIndex, RopeProgress = prog,
                SinceSlidLeft = 1f, SinceSlidRight = 1f, FirstWallJump = true, TimeSinceGrounded = 1f,
            };
        }

        public static State FromBody(Body body)
        {
            var rb = body.rb;
            int rope = -1;
            float prog = 0f, climbVel = 0f;
            if (body.currentClimbable != null)
            {
                rope = RopeIndexOf(body.currentClimbable.GetInstanceID());
                if (rope >= 0)
                {
                    prog = Mathf.Clamp(body.climbableProgress, 0f, Ropes[rope].YTop - Ropes[rope].YBottom);
                    climbVel = body.climbVelocity;
                }
            }
            var c = rb != null ? rb.position : (Vector2)body.transform.position;
            return new State
            {
                Liquid = body.bodyAffect != null && body.bodyAffect.wasWater ? LiquidAt(c) : (byte)0,
                Crouch = Mathf.Clamp01(body.crouchAmount),
                Rope = rope,
                RopeProgress = prog,
                ClimbVel = climbVel,
                Center = rb != null ? rb.position : (Vector2)body.transform.position,
                Vel = rb != null ? rb.velocity : Vector2.zero,
                Grounded = body.grounded,
                TimeSinceGrounded = body.timeSinceGrounded,
                JumpCooldown = body.jumpCooldown,
                SinceSlidLeft = body.timeSinceSlidLeft,
                SinceSlidRight = body.timeSinceSlidRight,
                TimeSlidFor = body.timeSlidfor,
                SlidingLeft = body.slidingLeft,
                SlidingRight = body.slidingRight,
                FirstWallJump = body.firstWallJump,
                LastJumpedOnRightWall = body.lastJumpedOnRightWall,
            };
        }
    }

    /// <summary>单步事件。</summary>
    [System.Flags]
    public enum StepEvent : ushort
    {
        None = 0,
        Jumped = 1,
        WallJumped = 2,
        Landed = 4,
        HitCeiling = 8,
        StepUp = 16,
        JumpRejected = 32, // 脚本要求 Jump 但原生条件不满足（规划不可信的信号）
        RopeGrab = 64,
        RopeRelease = 128,
        InLiquid = 256,
    }

    // ───────────────────────── 液体（FluidManager.WaterInfo 268） ─────────────────────────

    /// <summary>1 水 / 5 脏水：(0.6, 0.915)；2：(2, 0.8) 会浮起；3 油：(0.5, 0.75)；4：(1, 0.8)；6 烫：(3, 0.7) 且每秒皮肤 -50。</summary>
    public static (float buoyancy, float drag) LiquidCoeffs(byte type) => type switch
    {
        1 or 5 => (0.6f, 0.915f),
        2 => (2f, 0.8f),
        3 => (0.5f, 0.75f),
        4 => (1f, 0.8f),
        6 => (3f, 0.7f),
        _ => (0f, 1f),
    };

    /// <summary>该液体是否致伤（规划禁止进入）。</summary>
    public static bool LiquidHarmful(byte type) => type == 6;

    /// <summary>LiquidAffect 用 WorldToBlockPos(transform.position) 取液体：身体中心所在格。实时读 FluidManager。</summary>
    public static byte LiquidAt(Vector2 center)
    {
        if (!WorldGrid.Ready) return 0;
        var c = WorldGrid.WorldToCell(center);
        return WorldGrid.InBounds(c.x, c.y) ? WorldGrid.GetLiquid(c.x, c.y) : (byte)0;
    }

    // ───────────────────────── 绳索表 ─────────────────────────

    public const float RopeGrabDist = 1f;          // ClimbableGrabInfo.distanceToPlayer < 1
    public const float RopeGrabCooldown = 0.5f;    // StartClimbing: jumpCooldown = 0.5
    public const float RopeRegrabCooldown = 1.25f; // Time.time - lastStartedClimbing > 1.25

    /// <summary>竖直绳快照（世界坐标）。仅收录近似竖直、自下而上的 Climbable。</summary>
    public struct RopeInfo
    {
        public int Id;
        public float X, YBottom, YTop, Down;
    }

    public static RopeInfo[] Ropes { get; private set; } = System.Array.Empty<RopeInfo>();
    private static int _ropeSourceCount = -1;
    private static float _ropeStamp = float.NegativeInfinity;

    /// <summary>从 Climbable.allClimbables 刷新绳索表（主线程）。返回表是否变化。</summary>
    public static bool RefreshRopes(bool force = false)
    {
        var all = Climbable.allClimbables;
        int n = all?.Count ?? 0;
        if (!force && n == _ropeSourceCount && Time.time - _ropeStamp < 5f) return false;
        _ropeStamp = Time.time;
        var list = new List<RopeInfo>(n);
        if (all != null)
            foreach (var c in all)
            {
                if (c == null || c.points == null || c.points.Count < 2) continue;
                var a = c.points[0];
                var b = c.points[c.points.Count - 1];
                if (b.y <= a.y + 0.5f || Mathf.Abs(b.x - a.x) > 0.5f) continue;
                list.Add(new RopeInfo { Id = c.GetInstanceID(), X = (a.x + b.x) * 0.5f, YBottom = a.y, YTop = b.y, Down = c.downwardsVelocity });
            }
        bool changed = n != _ropeSourceCount || list.Count != Ropes.Length;
        if (!changed)
            for (int i = 0; i < list.Count; i++)
                if (list[i].Id != Ropes[i].Id || Mathf.Abs(list[i].YBottom - Ropes[i].YBottom) > 0.01f) { changed = true; break; }
        _ropeSourceCount = n;
        Ropes = list.ToArray();
        return changed;
    }

    public static int RopeIndexOf(int id)
    {
        var r = Ropes;
        for (int i = 0; i < r.Length; i++) if (r[i].Id == id) return i;
        return -1;
    }

    /// <summary>离 center 最近的绳（对应 GetClosestClimbable + GetGrabInfo 的距离）。</summary>
    public static int ClosestRope(Vector2 center, out float dist)
    {
        var r = Ropes;
        int best = -1;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < r.Length; i++)
        {
            float dx = center.x - r[i].X;
            float dy = center.y < r[i].YBottom ? r[i].YBottom - center.y : center.y > r[i].YTop ? center.y - r[i].YTop : 0f;
            float d2 = dx * dx + dy * dy;
            if (d2 < bestD2) { bestD2 = d2; best = i; }
        }
        dist = best >= 0 ? Mathf.Sqrt(bestD2) : float.MaxValue;
        return best;
    }

    // ───────────────────────── 单步 ─────────────────────────

    /// <summary>推进一帧。语义顺序：Jump()（Update 内）→ FixedUpdate 速度修正 → 积分 → 接地/贴墙判定。</summary>
    /// <param name="halfH">核心半高；&lt;0（默认）= 按地形自动蹲站（规划/回放用），≥0 = 固定（simcheck 用录制值）。</param>
    public static StepEvent Step(ref State s, InputFrame input, in Params p, float halfH = -1f)
    {
        var ev = StepEvent.None;
        float mx = input.X;
        bool wasSettled = s.Grounded && s.Vel.y <= 0.5f && s.Rope < 0;

        // ── 绳索：HandlePhysics 3665 抓绳 / Jump 2675 离绳 / HandleClimbing 2941 爬绳 ──
        if (s.Rope < 0 && input.MoveY > 0.5f && s.JumpCooldown <= 0f && Ropes.Length > 0)
        {
            int idx = ClosestRope(s.Center, out float dist);
            if (idx >= 0 && dist < RopeGrabDist && (Ropes[idx].Id != s.RopeBan || s.RopeBanTimer <= 0f))
            {
                ref readonly var r = ref Ropes[idx];
                s.Rope = idx;
                s.RopeBan = r.Id;                 // Climbable.lastStartedClimbing：同绳 1.25s 内不可再抓
                s.RopeBanTimer = RopeRegrabCooldown;
                s.RopeProgress = Mathf.Clamp(s.Center.y - r.YBottom, 0f, r.YTop - r.YBottom);
                s.ClimbVel = s.Vel.y;
                s.JumpCooldown = RopeGrabCooldown;
                ev |= StepEvent.RopeGrab;
            }
        }
        if (s.Rope >= 0)
        {
            if (input.Jump && s.JumpCooldown <= 0f)
            {
                // 绳上起跳：StopClimbing + vx = moveDir.x * maxSpeed * 0.5，vy = jumpSpeed
                s.Rope = -1;
                s.JumpCooldown = JumpCooldown;
                s.Vel = new Vector2(mx * p.MaxSpeed * 0.5f, p.JumpSpeed * p.JumpMult);
                s.TimeSinceGrounded = CoyoteTime + Dt;
                ev |= StepEvent.Jumped | StepEvent.RopeRelease;
                input = new InputFrame(input.X); // 本帧剩余部分按普通空中帧处理
            }
            else
            {
                ref readonly var r = ref Ropes[s.Rope];
                float my = input.MoveY;
                if (my > -0.1f || s.ClimbVel > -6f)
                    s.ClimbVel = Mathf.Lerp(s.ClimbVel, my * 12f * p.LegSpeedMult - r.Down,
                        s.ClimbVel > -12f ? Dt * 7f : Dt * 2f);
                else
                    s.ClimbVel += Dt * p.GravityY * 0.7f;
                s.RopeProgress += s.ClimbVel * Dt;
                float len = r.YTop - r.YBottom;
                if (s.RopeProgress >= len) { s.RopeProgress = len; s.ClimbVel = 0f; }
                s.JumpCooldown -= Dt;
                s.RopeBanTimer -= Dt;
                s.TimeSlidFor = 0f;
                s.FirstWallJump = true;
                if (s.RopeProgress <= 0f)
                {
                    s.Rope = -1; // 滑出绳底
                    ev |= StepEvent.RopeRelease;
                    return ev;
                }
                s.Center = new Vector2(r.X, r.YBottom + s.RopeProgress);
                s.Vel = new Vector2(0f, s.ClimbVel);
                s.Grounded = false;
                s.TimeSinceGrounded = 0f; // 绳上视同可起跳
                return ev;
            }
        }

        // ── Body.Jump() ──
        if (input.Jump)
        {
            // Body.Jump 2655：冷却未到直接 return；地面/土狼起跳与蹬墙互斥（if/else）
            if (s.JumpCooldown > 0f) ev |= StepEvent.JumpRejected;
            else if (s.Grounded || s.TimeSinceGrounded <= CoyoteTime || s.Liquid != 0) // 2380：wasWater 时随时可跳（游泳）
            {
                s.JumpCooldown = JumpCooldown;
                s.Vel.y = p.JumpSpeed * p.JumpMult;
                s.Grounded = false;
                s.TimeSinceGrounded = CoyoteTime + Dt; // 起跳后不再享受土狼时间
                ev |= StepEvent.Jumped;
            }
            else
            {
                // ── 蹬墙 Body.Jump() 2713-2766 ──
                bool canL = s.SinceSlidLeft < WallJumpWindow;
                bool canR = s.SinceSlidRight < WallJumpWindow;
                bool lastRight = s.LastJumpedOnRightWall;
                if (!canL && !canR) ev |= StepEvent.JumpRejected;
                else if (!s.FirstWallJump && (!canL || !lastRight) && (!canR || lastRight))
                    ev |= StepEvent.JumpRejected; // 同墙连蹬需要爪子
                else
                {
                    float dir = canL ? 1f : -1f;
                    s.LastJumpedOnRightWall = canR; // Body 2725
                    s.FirstWallJump = p.HasClimbingClaws;
                    s.JumpCooldown = JumpCooldown;
                    s.Vel = new Vector2(dir * p.JumpSpeed, p.JumpSpeed * p.JumpMult);
                    s.SlidingLeft = s.SlidingRight = false;
                    s.SinceSlidLeft = s.SinceSlidRight = 1f;
                    ev |= StepEvent.WallJumped;
                }
            }
        }

        // ── 蹲姿（Body 3670-3684 + NpcNativeSuppressor.HandlePhysics_Patch）──
        // halfH < 0 = 跟随输入与地形：请求蹲姿（input.Crouch）或头顶被挡（ForcedCrouch）→ 蹲；
        // 两者都不成立且站姿盒放得下 → 立刻站起。脚底位置不随蹲姿变化。
        if (halfH < 0f)
        {
            if (input.Crouch || ForcedCrouch(s.Center))
            {
                // 原生 HandlePhysics 每帧 lerp 一次（dt*6），抑制器 Postfix 为补偿 1 帧延迟再 lerp 一次：
                // 请求蹲姿时每帧推进两次（约 0.2s 蹲满；单次 lerp 要 0.7s，NPC 运行时是前者）
                float na = Mathf.Lerp(s.Crouch, 1f, Dt * CrouchLerpRate);
                na = Mathf.Lerp(na, 1f, Dt * CrouchLerpRate);
                if (na < 0.999f && s.Crouch >= 0.999f) na = 1f; // 已蹲满就不因 lerp 抖动回退
                s.Crouch = na;
            }
            else if (s.Crouch > 0f
                     && !Overlaps(s.Center, 0f, new Vector2(BodyHalfWidth + EdgeRadius, StandHalfHeight + EdgeRadius)))
            {
                // 抑制器：未请求蹲姿且头顶有空 → crouchAmount 直接归零（落地压蹲等瞬态同样被抹掉）
                s.Crouch = 0f;
            }
            halfH = HalfHeightForCrouch(s.Crouch);
        }
        else s.Crouch = Mathf.Clamp01(2f * (1f - halfH / StandHalfHeight));

        // ── FixedUpdate 速度修正 ── 蹲下时 actualMaxSpeed = Lerp(max, max*0.5, crouchAmount）（Body 589）
        float maxV = p.MaxSpeed * (1f - 0.5f * s.Crouch);
        float accel = p.MoveForce / p.Mass * Dt;
        if (s.Vel.x < maxV && mx > 0f) s.Vel.x += accel;
        if (s.Vel.x > -maxV && mx < 0f) s.Vel.x -= accel;
        if (s.Grounded) s.Vel.x = Mathf.Clamp(s.Vel.x, -maxV, maxV);
        if (mx == 0f || (mx > 0f && s.Vel.x < 0f) || (mx < 0f && s.Vel.x > 0f))
            s.Vel.x *= s.Grounded
                ? 1f - p.SlowdownAmount * p.LegSpeedMult
                : 1f - p.SlowdownAmount * 0.5f * p.LegSpeedMult;
        if ((s.SlidingLeft || s.SlidingRight) && s.Vel.y < 0f)
            s.Vel.y *= 1f - p.WallSlideSlowdown / (1f + s.TimeSlidFor * 0.35f);

        // ── LiquidAffect.FixedUpdate：身体中心所在格有液体时 v *= drag，v.y += buoyancy（每步，不乘 dt）──
        s.Liquid = LiquidAt(s.Center);
        if (s.Liquid != 0)
        {
            var (buoy, drag) = LiquidCoeffs(s.Liquid);
            s.Vel *= drag;
            s.Vel.y += buoy;
            ev |= StepEvent.InLiquid;
        }

        s.Vel.y += p.GravityY * p.GravityScale * Dt;
        if (p.LinearDrag > 0f) s.Vel *= 1f / (1f + Dt * p.LinearDrag);

        // ── 积分（轴分离）──
        // Body 3684-3686：col.size.y = 5·(1-0.5a)，col.offset.y = -1.25a → 中心偏移 = halfH - 2.5（任意蹲姿比例 a 都成立）
        float yOff = halfH - StandHalfHeight;
        float e = EdgeRadius;
        // 接触盒 = 核心盒 + edgeRadius（Box2D 多边形半径；实测站立中心 = 地面 + 2.59，核心半高 2.5 + 0.1）
        var half = new Vector2(BodyHalfWidth + e, halfH + e);

        // TryStepUp（Body 2573），在 FixedUpdate 内、物理步进之前执行。
        bool wasGroundedForStep = s.Grounded;
        if (mx != 0f && (StepUp == StepUpMode.NativeRay || (StepUp == StepUpMode.GroundedRay && wasGroundedForStep)))
            TryStepUpNative(ref s, mx > 0f ? 1 : -1, yOff, halfH, half, ref ev);

        // X
        float dx = s.Vel.x * Dt;
        if (dx != 0f)
        {
            var next = s.Center + new Vector2(dx, 0f);
            if (Overlaps(next, yOff, half))
            {
                if (!(StepUp == StepUpMode.BlockedLegacy && mx != 0f && Mathf.Sign(mx) == Mathf.Sign(dx)
                      && TryStepUpLegacy(ref s, next, yOff, half, ref ev)))
                {
                    s.Center.x = SnapAxis(s.Center.x, WorldGrid.WorldToGridF(s.Center).x, dx, half.x);
                    s.Vel.x = 0f;
                }
            }
            else s.Center = next;
        }

        // Y
        float dy = s.Vel.y * Dt;
        if (dy != 0f)
        {
            var next = s.Center + new Vector2(0f, dy);
            if (Overlaps(next, yOff, half))
            {
                float gy = WorldGrid.WorldToGridF(s.Center).y + yOff;
                s.Center.y = SnapAxis(s.Center.y + yOff, gy, dy, half.y) - yOff;
                if (dy > 0f) ev |= StepEvent.HitCeiling;
                s.Vel.y = 0f;
            }
            else s.Center = next;
        }

        // ── 接地判定（HandleGroundedState 3147）──
        // 整个碰撞盒向下 BoxCast edgeRadius+0.2，**与速度无关**：上升途中脚下擦到台沿也算 grounded
        // （此时地面钳速与地面阻尼生效）。"落地"事件另外要求 vy ≤ 0.5，避免把起跳擦边当成落地。
        // BoxCast 用核心尺寸（不含 edgeRadius）、距离 edge+0.2：相对接触面 = 核心宽度、向下 0.2。
        const float groundReach = 0.2f;
        var footCenter = s.Center + new Vector2(0f, yOff - half.y - groundReach * 0.5f);
        s.Grounded = WorldGrid.BoxOverlapsSolid(footCenter, new Vector2(BodyHalfWidth, groundReach * 0.5f));
        bool settled = s.Grounded && s.Vel.y <= 0.5f;
        if (settled && !wasSettled) ev |= StepEvent.Landed;

        // ── 贴墙判定（HandleGroundedState 3148-3152）：核心盒左右 BoxCast edge+0.1 → 接触面外 0.1，sliding = 朝墙输入 && 命中 ──
        const float wallReach = 0.1f;
        var wallHalf = new Vector2(wallReach * 0.5f, halfH);
        bool wallL = WorldGrid.BoxOverlapsSolid(s.Center + new Vector2(-half.x - wallReach * 0.5f, yOff), wallHalf);
        bool wallR = WorldGrid.BoxOverlapsSolid(s.Center + new Vector2(half.x + wallReach * 0.5f, yOff), wallHalf);
        s.SlidingLeft = mx < 0f && wallL;
        s.SlidingRight = mx > 0f && wallR;

        // ── 计时器（HandlePhysics 3632 / 3953）──
        s.SinceSlidLeft += Dt;
        s.SinceSlidRight += Dt;
        if (s.SlidingLeft) s.SinceSlidLeft = 0f;
        if (s.SlidingRight) s.SinceSlidRight = 0f;
        s.JumpCooldown -= Dt;
        s.RopeBanTimer -= Dt;
        if (s.Grounded)
        {
            s.TimeSlidFor = 0f;
            s.FirstWallJump = true;
            s.TimeSinceGrounded = 0f;
        }
        else
        {
            s.TimeSinceGrounded += Dt;
            if (s.SlidingLeft || s.SlidingRight) s.TimeSlidFor += Dt;
        }
        return ev;
    }

    /// <summary>碰撞盒圆角半径（BoxCollider2D.edgeRadius），由 Params.FromBody 从实际碰撞体刷新。</summary>
    public static float EdgeRadius { get; private set; } = 0.02f;

    /// <summary>
    /// Body.TryStepUp 2573 的网格版：
    ///   脚底中心沿 moveDir 水平射线，长 size.x/2 + 5·edgeRadius；命中墙面后
    ///   从 (命中点 + 0.5·dir, 脚底+1) 向上 size.y 必须无遮挡，向下 1 格找到台面，
    ///   位移 = (命中距离 - size.x/2, 台面 - 脚底 + 0.1)，保留水平速度、不改竖直速度。
    /// </summary>
    /// <summary>
    /// 上台阶模型（simcheck 同时回放三种，按实测误差选定后固定）：
    /// NativeRay = 按源码每个 FixedUpdate 都做脚底射线（不要求着地）；
    /// GroundedRay = 同一射线但只在着地时；BlockedLegacy = 旧模型（水平被挡且有输入时抬 ≤1 格）。
    /// </summary>
    public enum StepUpMode : byte { NativeRay, GroundedRay, BlockedLegacy }
    /// <summary>simcheck 第三轮 A/B：NativeRay 在 walkoff/jump/蹬墙三组的落点误差 p90 都最低（1.50 / 6.10 / 11.16）。</summary>
    public static StepUpMode StepUp = StepUpMode.NativeRay;

    /// <summary>蹲姿比例 a ∈ [0,1] 对应的核心半高（Body 3684）。</summary>
    public static float HalfHeightForCrouch(float a) => StandHalfHeight * (1f - 0.5f * Mathf.Clamp01(a));

    /// <summary>
    /// Body 3670：站姿核心盒上半部（中心 +1.25、尺寸 1.6×2.5）与地形重叠 → 强制 crouching。
    /// NPC 没有玩家输入复位，NpcNativeSuppressor 只在头顶有空时才把 crouching 置回 false，所以这就是蹲/站的判据。
    /// </summary>
    public static bool ForcedCrouch(Vector2 center)
        => WorldGrid.Ready && WorldGrid.BoxOverlapsSolid(center + new Vector2(0f, StandHalfHeight * 0.5f),
            new Vector2(BodyHalfWidth, StandHalfHeight * 0.5f));

    private const float CrouchLerpRate = 6f; // crouchAmount = Lerp(.., target, dt*6)

    /// <summary>
    /// Body.TryStepUp 2573 的网格版（坐标以接触盒为准；原生射线起点是核心盒底 = 接触面 + edge）：
    ///   沿 moveDir 水平射线，长 size.x/2 + 5·edge（从中心起）；命中墙面后
    ///   从 (命中点 + 0.5·dir, 核心底+1) 向上 size.y 必须无遮挡，向下 1 格找到台面；
    ///   位移 = (贴到墙面, 台面 + 0.1 - 核心底)，保留水平速度、不改竖直速度。
    /// </summary>
    private static void TryStepUpNative(ref State s, int dir, float yOff, float halfH, Vector2 half, ref StepEvent ev)
    {
        float e = EdgeRadius;
        var g = WorldGrid.WorldToGridF(s.Center);
        float coreFoot = g.y + yOff - halfH;                 // 原生射线高度
        int row = Mathf.FloorToInt(coreFoot + 1e-3f);
        float reach = BodyHalfWidth + 5f * e;
        int c0 = Mathf.FloorToInt(g.x);
        if (WorldGrid.IsSolid(c0, row)) return; // 射线起点在实心里（已嵌入）：不处理
        int hitCol;
        float dist;
        for (int c = c0 + dir; ; c += dir)
        {
            float face = dir > 0 ? c : c + 1;
            dist = (face - g.x) * dir;
            if (dist > reach) return;
            if (WorldGrid.IsSolid(c, row)) { hitCol = c; break; }
        }
        int top0 = Mathf.FloorToInt(coreFoot + 1f), top1 = Mathf.FloorToInt(coreFoot + 1f + 2f * halfH);
        for (int y = top0; y <= top1; y++)
            if (WorldGrid.IsSolid(hitCol, y)) return;
        // 台面 = row+1；新的核心底 = 台面 + 0.1 → 接触面底 = 台面 + 0.1 - e
        float lift = 0.1f + (row + 1) - coreFoot;
        if (lift > 1.1f + 1e-3f) return;
        var moved = s.Center + new Vector2(dir * Mathf.Max(0f, dist - half.x - 1e-3f), lift);
        if (Overlaps(moved, yOff, half)) return; // 原生不检查；网格离散下防止穿入
        s.Center = moved;
        ev |= StepEvent.StepUp;
    }

    /// <summary>旧模型：水平方向被挡时抬升到上一格台面（≤1.1），需要抬升后无重叠。</summary>
    private static bool TryStepUpLegacy(ref State s, Vector2 next, float yOff, Vector2 half, ref StepEvent ev)
    {
        float footG = WorldGrid.WorldToGridF(s.Center).y + yOff - half.y;
        float lift = Mathf.Floor(footG + 1e-3f) + 1f - footG + 0.01f;
        if (lift > 1.1f) return false;
        var up = next + new Vector2(0f, lift);
        if (Overlaps(up, yOff, half) || Overlaps(s.Center + new Vector2(0f, lift), yOff, half)) return false;
        s.Center = up;
        if (s.Vel.y < 0f) s.Vel.y = 0f;
        ev |= StepEvent.StepUp;
        return true;
    }

    private static bool Overlaps(Vector2 center, float yOff, Vector2 half)
        => WorldGrid.BoxOverlapsSolid(center + new Vector2(0f, yOff), half);

    /// <summary>沿单轴把盒体边缘吸附到即将穿入的格边界（返回新的世界坐标）。</summary>
    private static float SnapAxis(float worldPos, float gridPos, float delta, float halfExtent)
    {
        const float skin = 1e-3f;
        float target = delta > 0f
            ? Mathf.Floor(gridPos + halfExtent + delta) - halfExtent - skin
            : Mathf.Floor(gridPos - halfExtent + delta) + 1f + halfExtent + skin;
        // 若吸附目标反而越过当前位置（已贴边），保持不动
        float moved = target - gridPos;
        if (delta > 0f ? moved < 0f : moved > 0f) moved = 0f;
        return worldPos + moved;
    }

    // ───────────────────────── 脚本回放 ─────────────────────────

    public struct RunResult
    {
        public StepEvent Events;     // 全程事件并集
        public int Frames;           // 实际推进帧数
        public int LandedFrame;      // 首次落地帧（-1=未落地）
        public float MaxRise;        // 相对起点最大上升
        public float LandingVy;      // 落地前一帧 vy（摔伤判定）
        public bool Rejected => (Events & StepEvent.JumpRejected) != 0;
    }

    /// <summary>
    /// 逐帧回放脚本；脚本耗尽后以 <paramref name="tail"/> 继续最多 <paramref name="extraFrames"/> 帧。
    /// stopOnLand：起跳/离地后首次落地即停止。
    /// </summary>
    public static RunResult Run(ref State s, InputFrame[] script, in Params p, List<Vector2>? traj = null,
        int extraFrames = MaxSteps, InputFrame tail = default, bool stopOnLand = true,
        float halfH = -1f)
    {
        var r = new RunResult { LandedFrame = -1 };
        float startY = s.Center.y;
        bool leftGround = !s.Grounded;
        int total = Mathf.Min(script.Length + extraFrames, MaxSteps);
        traj?.Add(s.Center);
        for (int i = 0; i < total; i++)
        {
            var input = i < script.Length ? script[i] : tail;
            float vyBefore = s.Vel.y;
            var ev = Step(ref s, input, in p, halfH);
            r.Events |= ev;
            r.Frames = i + 1;
            traj?.Add(s.Center);
            r.MaxRise = Mathf.Max(r.MaxRise, s.Center.y - startY);
            if (!s.Grounded) leftGround = true;
            if ((ev & StepEvent.Landed) != 0 && leftGround && r.LandedFrame < 0)
            {
                r.LandedFrame = i;
                r.LandingVy = vyBefore;
                if (stopOnLand && i >= script.Length - 1) break;
            }
        }
        return r;
    }

    /// <summary>
    /// 落地冲击比 = |vy| / body.jumpSpeed（基础值，不含 legSpeedMult）。
    /// 注意 Body 落地处的 0.35/0.5/1.2/1.8 阈值只决定尘土与音效，不造成伤害；
    /// 真正的伤害在 Limb.ImpactDamage：force ≤ jumpSpeed 无伤；&gt;1.55 起概率伤皮；&gt;2 头/要害 66% 受伤；
    /// &gt;2.6 出血；&gt;3.5 脱臼。
    /// </summary>
    public static float FallImpactRatio(float landingVy, float baseJumpSpeed)
        => Mathf.Max(0f, -landingVy) / Mathf.Max(1f, baseJumpSpeed);

    /// <summary>边生成的冲击比上限（健康腿部的脱臼起点 3.5 再留余量）。实际可走上限由 <see cref="FallRisk"/> 按伤情决定。</summary>
    public const float GenMaxImpact = 3.6f;

    /// <summary>
    /// 落地风险模型（Limb.ImpactDamage 506，force ≈ 落地 |vy|，比值 r = force / body.jumpSpeed）：
    ///   r ≤ 1            无伤
    ///   r &gt; 1            肌肉 -force*0.33/armor，疼痛 +force*0.4/armor（必然发生）
    ///   r &gt; U(1.55,4.4)   皮肤 -force*0.33/armor（肌肉 &lt;50 时阈值 ×0.632）；r &gt; 2.6 时附带出血
    ///   r &gt; U(3.5,5)·k    脱臼；r &gt; U(4,7)·k 骨折；k = clamp01(muscle*0.01+0.5)
    /// 代价是期望伤害的秒当量：NPC 会像玩家一样接受受伤的落差，但更痛的落差需要绕路收益更大才会被选。
    /// 硬上限 = 脱臼概率起点（腿已受伤时 k 变小，上限随之降低）。
    /// 搜索时按 NPC 当前伤情计算，不进入能力档边缓存。
    /// </summary>
    public readonly struct FallRisk
    {
        public readonly float K, SkinScale, Armor, Weight, MaxImpact;

        public FallRisk(float minLegMuscle, float minLegSkin, float armor, float tolerance = 1f)
        {
            K = Mathf.Clamp01(minLegMuscle * 0.01f + 0.5f);
            SkinScale = minLegMuscle < 50f ? 0.632f : 1f;
            Armor = Mathf.Max(1f, armor);
            // 皮肤已经伤得很重时更怕再受伤
            Weight = (minLegSkin < 40f ? 2f : minLegSkin < 70f ? 1.4f : 1f) / Mathf.Max(0.25f, tolerance);
            MaxImpact = Mathf.Min(GenMaxImpact, 3.5f * K - 0.05f);
        }

        public static readonly FallRisk Healthy = new(100f, 100f, 1f);

        public static FallRisk FromBody(Body? body, float tolerance = 1f)
        {
            if (body == null) return Healthy;
            float muscle = 100f, skin = 100f, armor = 1f;
            try
            {
                var legs = body.legLimbs;
                if (legs != null && legs.Length > 0)
                {
                    armor = float.MaxValue;
                    foreach (var l in legs)
                    {
                        if (l == null) continue;
                        muscle = Mathf.Min(muscle, l.muscleHealth);
                        skin = Mathf.Min(skin, l.skinHealth);
                        armor = Mathf.Min(armor, l.GetArmorReduction());
                    }
                    if (armor == float.MaxValue) armor = 1f;
                }
            }
            catch { muscle = skin = 100f; armor = 1f; }
            return new FallRisk(muscle, skin, armor, tolerance);
        }

        public bool Allowed(float r) => r <= MaxImpact;

        /// <summary>期望伤害代价（秒当量）。</summary>
        public float Cost(float r)
        {
            if (r <= 1f) return 0f;
            float c = 2f * (r - 1f) / Armor;                                     // 肌肉 + 疼痛
            float pSkin = Mathf.Clamp01((r / SkinScale - 1.55f) / (4.4f - 1.55f));
            c += pSkin * (10f + (r > 2.6f ? 12f : 0f)) / Armor;                   // 伤皮 / 出血
            c += Mathf.Clamp01((r / K - 3.5f) / 1.5f) * 40f;                     // 脱臼
            c += Mathf.Clamp01((r / K - 4f) / 3f) * 80f;                         // 骨折
            return c * Weight;
        }
    }

    // ───────────────────────── 兼容旧接口 ─────────────────────────

    public struct Result
    {
        public bool Grounded;
        public Vector2 EndCenter;
        public float MaxRise;
        public bool HitCeiling;
        public bool TimedOut;
    }

    /// <summary>
    /// 旧接口：已起跳状态（vy0）下按 dirX 前压；越过 targetX 后松方向刹车。
    /// 下落阶段首次落地即返回。
    /// </summary>
    public static Result Simulate(Vector2 startCenter, float dirX, float vy0, in Params p,
        bool crouched = false, float initialVx = 0f, float? targetX = null)
    {
        float halfH = crouched ? CrouchHalfHeight : StandHalfHeight;
        var s = State.Standing(startCenter, initialVx);
        s.Vel.y = vy0;
        s.Grounded = false;
        s.TimeSinceGrounded = CoyoteTime + Dt;
        s.JumpCooldown = JumpCooldown;

        var res = new Result { EndCenter = startCenter };
        sbyte dir = (sbyte)(dirX > 0f ? 1 : dirX < 0f ? -1 : 0);
        for (int i = 0; i < MaxSteps; i++)
        {
            sbyte x = dir;
            if (targetX.HasValue && dir != 0 && (s.Center.x - targetX.Value) * dir >= 0f) x = 0;
            var ev = Step(ref s, new InputFrame(x), in p, halfH);
            if ((ev & StepEvent.HitCeiling) != 0) res.HitCeiling = true;
            res.MaxRise = Mathf.Max(res.MaxRise, s.Center.y - startCenter.y);
            if (s.Grounded && i > 0)
            {
                res.Grounded = true;
                res.EndCenter = s.Center;
                return res;
            }
        }
        res.TimedOut = true;
        res.EndCenter = s.Center;
        return res;
    }
}
