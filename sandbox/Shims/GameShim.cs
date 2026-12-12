// 游戏对象桩（Assembly-CSharp 全局命名空间）：WorldGeneration / FluidManager / Climbable / Body 等。
// Body 内部用 NpcTraversalSim.State 承载物理，由沙盒调用 FixedUpdate() 推进，
// 因此 PlanExecutor 读到的 grounded / jumpCooldown / sliding* 等字段与仿真器完全一致。
using System;
using System.Collections.Generic;
using CUMoreNpcMod.Behavior;
using UnityEngine;

public sealed class BlockInfo
{
    public float toxicity;
    public bool slippery;
}

public sealed class WorldGeneration
{
    public static WorldGeneration? world;

    public ushort[,]? worldBlocks;
    public float halfWidth;
    public float halfHeight;
    public int amountOfLayers = 12;
    public int biomeDepth;

    private readonly Dictionary<ushort, BlockInfo> _info = new();

    public BlockInfo? GetBlockInfo(ushort id) => _info.TryGetValue(id, out var i) ? i : null;

    public void SetBlockInfo(ushort id, float toxicity, bool slippery)
        => _info[id] = new BlockInfo { toxicity = toxicity, slippery = slippery };
}

public sealed class FluidManager
{
    public static FluidManager? main;

    private byte[,]? _liquid;

    public void SetLiquids(byte[,] liquid) => _liquid = liquid;

    public byte GetLiquid(int x, int y)
        => _liquid != null && x >= 0 && y >= 0 && x < _liquid.GetLength(0) && y < _liquid.GetLength(1)
            ? _liquid[x, y]
            : (byte)0;
}

public sealed class Climbable : Component
{
    public static List<Climbable> allClimbables = new();
    public List<Vector2> points = new();
    public float downwardsVelocity;

    /// <summary>真实地图导出时带回的原始实例 id：沙盒没有 Unity 实例，固定用它让绳索表稳定可复现。</summary>
    public int FixedId;

    public override int GetInstanceID() => FixedId != 0 ? FixedId : base.GetInstanceID();
}

public sealed class BuildingEntity : Component { }

public sealed class Limb
{
    public float muscleHealth = 100f;
    public float skinHealth = 100f;
    public float GetArmorReduction() => 1f;
}

public sealed class ItemStats
{
    public float jumpHeightMultChange;
}

public sealed class Item
{
    public ItemStats Stats = new();
}

public sealed class BodyAffect
{
    public bool wasWater;
}

/// <summary>
/// 游戏 Body 的沙盒替身。物理完全由 <see cref="NpcTraversalSim.Step"/> 推进：
/// Jump() 只做原生门控判定（冷却/地面/土狼/液体/蹬墙窗口），真正的速度与冷却由下一步 Step 施加，
/// 与"Update 里 Jump()、FixedUpdate 里物理"的原生时序一致。
/// </summary>
public sealed class Body
{
    // ── 物理与碰撞体（实测：col.size=(1.60,5.00) edgeRadius=0.1；bench 参数 max=25.4 jump=25.4 force/m=81 drag=0 dt=0.02） ──
    public Rigidbody2D rb = new() { mass = 10f, gravityScale = 1f, drag = 0f };
    public BoxCollider2D col = new() { size = new Vector2(1.6f, 5f), edgeRadius = 0.1f, offset = Vector2.zero };
    public Transform transform = new();
    public string name = "SandboxBody";

    // ── 原生属性（Params.FromBody / FallRisk.FromBody 读取） ──
    public float jumpSpeed = 25.4f;
    public float maxSpeed = 25.4f;
    public float moveForce = 810f;      // force/m = 81
    public float legSpeedMult = 1f;
    public float slowdownAmount = 0.2f; // FromBody 的兜底默认值；游戏预制体值未实测，可用 --slowdown 覆盖
    public float wallSlideSlowdown = 0.1f;
    public float stimulantMultiplier;
    public bool forceWalk;

    public float actualStaminaStrength => 1f;
    public float actualJumpSpeed => jumpSpeed;
    public float actualMoveForce => moveForce;
    public float actualMaxSpeed
        => Mathf.Max(1f, Mathf.Min(legSpeedMult * maxSpeed * (forceWalk ? 0.5f : 1f), maxSpeed * (1f + stimulantMultiplier)));

    public Limb[] legLimbs = { new Limb(), new Limb() };
    public object[] slots = Array.Empty<object>();
    public object? GetWearable(string name) => null;
    public Item? GetItem(int slot) => null;

    // ── 运行时状态（每步从仿真状态镜像） ──
    public Vector2 moveDir;
    public Vector3 targetLookPos;
    public bool endedJump;
    public bool grounded;
    public float timeSinceGrounded;
    public float jumpCooldown;
    public float timeSinceSlidLeft = 1f, timeSinceSlidRight = 1f, timeSlidfor;
    public bool slidingLeft, slidingRight, firstWallJump = true, lastJumpedOnRightWall;
    public float crouchAmount;
    public bool inWater;
    public BodyAffect? bodyAffect = new();
    public Climbable? currentClimbable;
    public float climbableProgress, climbVelocity;

    /// <summary>NpcNativeSuppressor.SetCrouchRequested 的落点（沙盒只记录，不改碰撞盒）。</summary>
    public bool CrouchRequested;

    // ── 沙盒驱动 ──
    internal NpcTraversalSim.State Sim;
    private bool _jumpApply;
    internal NpcTraversalSim.StepEvent LastEvents { get; private set; }

    /// <summary>绳索 id → Climbable（镜像 currentClimbable 用）。</summary>
    public static readonly Dictionary<int, Climbable> RopeById = new();

    public void ResetTo(Vector2 center, float vx = 0f)
    {
        Sim = NpcTraversalSim.State.Standing(center, vx);
        _jumpApply = false;
        moveDir = Vector2.zero;
        endedJump = false;
        Mirror();
    }

    /// <summary>原生 Body.Jump() 的门控（Body 2655 / 2713-2766）；通过则标记由下一步 Step 施加。</summary>
    public void Jump()
    {
        var s = Sim;
        if (s.JumpCooldown > 0f) return;

        const float coyote = 0.11f, wallWindow = 0.21f;
        bool ground = s.Grounded || s.TimeSinceGrounded <= coyote || s.Liquid != 0;
        bool canL = s.SinceSlidLeft < wallWindow, canR = s.SinceSlidRight < wallWindow;

        bool accept;
        if (ground) accept = true;
        else if (!canL && !canR) accept = false;
        else
        {
            bool lastRight = s.LastJumpedOnRightWall;
            accept = s.FirstWallJump || !((!canL || !lastRight) && (!canR || lastRight));
        }
        if (!accept) return;

        _jumpApply = true;
        Sim = s;
        Sim.JumpCooldown = 0f;   // 交给 Step 自己判定并置冷却
        jumpCooldown = 0.25f;    // 执行层在 Jump() 之后立刻读到的"已接受"
    }

    /// <summary>推进一个物理帧。</summary>
    public void FixedUpdate()
    {
        var p = NpcTraversalSim.Params.FromBody(this);
        sbyte x = moveDir.x > 0.5f ? (sbyte)1 : moveDir.x < -0.5f ? (sbyte)-1 : (sbyte)0;
        byte flags = 0;
        if (moveDir.y > 0.5f) flags |= InputFrame.FlagUp;
        else if (moveDir.y < -0.5f) flags |= InputFrame.FlagDown;
        if (_jumpApply) flags |= InputFrame.FlagJump;
        // 原生里 SetCrouchRequested 只是"请求"：抑制器让 crouching=true，碰撞盒按 crouchAmount 逐帧缩小。
        // 仿真器现在直接吃这个输入位（Step 内部按 lerp 推进），所以这里传标志而不是固定半高。
        if (CrouchRequested) flags |= InputFrame.FlagCrouch;
        LastEvents = NpcTraversalSim.Step(ref Sim, new InputFrame(x, flags), in p);
        _jumpApply = false;
        Mirror();
    }

    private void Mirror()
    {
        rb.position = Sim.Center;
        rb.velocity = Sim.Vel;
        transform.position = new Vector3(Sim.Center.x, Sim.Center.y, 0f);
        grounded = Sim.Grounded;
        timeSinceGrounded = Sim.TimeSinceGrounded;
        jumpCooldown = Sim.JumpCooldown;
        timeSinceSlidLeft = Sim.SinceSlidLeft;
        timeSinceSlidRight = Sim.SinceSlidRight;
        timeSlidfor = Sim.TimeSlidFor;
        slidingLeft = Sim.SlidingLeft;
        slidingRight = Sim.SlidingRight;
        firstWallJump = Sim.FirstWallJump;
        lastJumpedOnRightWall = Sim.LastJumpedOnRightWall;
        crouchAmount = Sim.Crouch;
        inWater = Sim.Liquid != 0;
        if (bodyAffect != null) bodyAffect.wasWater = Sim.Liquid != 0;

        var ropes = NpcTraversalSim.Ropes;
        if (Sim.Rope >= 0 && Sim.Rope < ropes.Length && RopeById.TryGetValue(ropes[Sim.Rope].Id, out var c))
            currentClimbable = c;
        else currentClimbable = null;
        climbableProgress = Sim.RopeProgress;
        climbVelocity = Sim.ClimbVel;
    }
}
