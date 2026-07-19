using CUMoreNpcMod.Patches;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>运动层输出状态。</summary>
public enum MotorStatus
{
    /// <summary>正常移动中</summary>
    Moving,
    /// <summary>受阻停止（崖边/跳跃抑制/等待），上层可据此做降级决策</summary>
    Blocked,
}

/// <summary>
/// NPC运动层（L0）：反应式移动能力，无规划。
/// 统一收敛原4处分散且相互矛盾的实现：
/// MoveDirectly卡墙跳 / ProbeRayMicroJump / ExecuteWallClimb / TryWallJump。
///
/// 核心设计理念：玩家在本游戏中不做"路径规划"，玩家的每种移动技巧都是反应式的。
/// 因此蹬墙跳、翻越、跨隙跳不再是A*的边类型，而是本层对所有移动统一生效的基础能力：
///   - 障碍跳：前缘双高度探测≥2格墙且有headroom即跳（含≤1格台阶信任原生TryStepUp）
///   - 跨隙跳：走到崖边（前缘下探无地面）且对岸同高/上方才起跳
///   - 反应式蹬墙：空中+贴墙+目标在上方 → 贴墙0.1s建立sliding → 0.28s节奏蹬墙
///   - 翻越前压：空中保持朝目标moveDir，由原生空中加速度+TryStepUp收尾上高台
///   - 反应式抓绳：目标在上方>6格且附近有Climbable → 抓绳爬升
///   - 坠落保护：前缘外3.5格深探无地面且目标不在下方 → 停在崖边
///   - 封顶截断：上升段头余量不足置endedJump（复用原生gravityScale=2.5短跳）
///
/// 无进展抑制：普通跳连续3次净位移&lt;0.8格→抑制3s；蹬墙连续3次净上升&lt;0.5格→封顶抑制3s，
/// 抑制结论通过Status=Blocked上报，不再静默站立。
/// </summary>
public sealed class NpcMotor
{
    private readonly Body _body;
    private Vector2 _destination;
    private bool _hasDestination;

    // 碰撞体偏移缓存（墙壁检测射线原点用，bounds.center - position）
    private readonly Vector2 _colOffset;

    // ─── 方向死区（目标近正上方时保持上次方向，防Sign±1抖动左右横跳） ───
    private float _lastDir = 1f;

    // ─── 土狼时间跟踪（Body.timeSinceGrounded为private，自行跟踪；与原生Jump内部0.11s窗口一致） ───
    private float _timeSinceGrounded;
    private const float CoyoteWindow = 0.11f;

    // ─── 跳跃无进展抑制（落地净位移<0.8连续3次 → 抑制3s） ───
    private Vector2 _lastJumpPos;
    private bool _jumpAirborne;
    private int _jumpFailCount;
    private float _jumpSuppressTimer;

    // ─── 蹬墙状态（连续蹬墙循环：贴墙建立sliding + 节奏起跳 + 弹离回贴） ───
    private float _wallContactTimer;          // 当前连续贴墙时长
    private float _timeSinceLastWallJump = WallJumpInterval;  // 距上次蹬墙起跳（初始允许立即起跳）
    private float _lastWallSide = 1f;         // 上次贴墙侧（弹离空中回贴方向）
    private const float WallContactDelay = 0.1f;   // 贴墙多久后允许起跳（≥1帧HandleGroundedState）
    private const float WallJumpInterval = 0.28f;  // 蹬墙节奏（略保守于原生jumpCooldown=0.25s）
    private const float WallPushOff = 2.5f;        // 蹬墙弹离水平速度（格/s），配合moveDir回贴形成锯齿爬升

    // ─── 蹬墙封顶检测（连续3次净上升<0.5 → 封顶抑制3s，覆盖封顶竖井不再无限尬跳） ───
    private Vector2 _lastWallJumpPos;
    private bool _wallJumpAirborne;
    private int _wallCapCount;
    private float _wallCapTimer;

    // ─── 墙壁检测缓存（0.2s内复用，减少Raycast调用） ───
    private float _wallCheckTimer;
    private bool _cachedRightWall, _cachedLeftWall, _wallCacheValid;
    private const float WallCheckCacheTime = 0.2f;

    // ─── 探测常量 ───
    private const float WallProbeOffset = 0.95f;   // 贴墙探测起点：碰撞体半宽0.9+0.05余量
    private const float WallProbeDist = 0.5f;
    private const float FrontProbeOffset = 1.05f;  // 障碍探测起点：半宽0.9+0.15余量
    private const float FrontProbeHeight = -1.0f;  // 脚下1.5格处（高于1格台阶顶、低于2格墙顶）
    private const float HeadProbeHeight = 0.5f;    // 头部探测点（覆盖凹陷上沿/悬空凸出）
    private const float FrontProbeDist = 0.5f;
    private const float CliffProbeDist = 3.5f;     // 坠落保护下探深度（<10格安全落差内的浅崖可通行）
    private const float MaxGapJumpDx = 8f;         // 跨隙跳最大水平距离（与A* JUMP边一致）
    private const float RopeGrabMinDy = 6f;        // 反应式抓绳：目标至少高于此值才考虑抓绳
    private const float RopeGrabRange = 8f;        // 反应式抓绳搜索半径

    public NpcMotor(Body body)
    {
        _body = body;
        var col = body.GetComponent<Collider2D>();
        _colOffset = col != null ? (Vector2)col.bounds.center - (Vector2)body.transform.position : Vector2.zero;
    }

    /// <summary>
    /// 自动蹲下开关。DriveDirect直扑时为true（无人管理蹲下，Motor自理三段式检测）；
    /// PathFollower路径跟随时为false（蹲下由Crouch路点语义+预蹲逻辑管理，避免冲突）。
    /// </summary>
    public bool AutoCrouch { get; set; } = true;

    /// <summary>设置本帧移动目的地（世界坐标）。</summary>
    public void SetDestination(Vector2 worldPos)
    {
        _destination = worldPos;
        _hasDestination = true;
    }

    /// <summary>停止移动并清空目的地。</summary>
    public void Stop()
    {
        _hasDestination = false;
        _body.moveDir = Vector2.zero;
    }

    /// <summary>重置反应状态（新路径/新目标/跳过路点时调用）。</summary>
    public void Reset()
    {
        _wallContactTimer = 0f;
        _timeSinceLastWallJump = WallJumpInterval;
        _wallCapCount = 0;
        _wallJumpAirborne = false;
        _jumpFailCount = 0;
        _jumpAirborne = false;
        _wallCacheValid = false;
    }

    /// <summary>
    /// 每帧驱动。输出Body.moveDir / Jump / endedJump，返回移动状态。
    /// </summary>
    public MotorStatus Tick(float dt)
    {
        if (!_hasDestination)
        {
            _body.moveDir = Vector2.zero;
            return MotorStatus.Blocked;
        }

        var pos = (Vector2)_body.transform.position;
        var dir = _destination - pos;

        // 土狼时间与抑制计时
        if (_body.grounded) _timeSinceGrounded = 0f;
        else _timeSinceGrounded += dt;
        _timeSinceLastWallJump += dt;
        if (_jumpSuppressTimer > 0f) _jumpSuppressTimer -= dt;
        if (_wallCapTimer > 0f) _wallCapTimer -= dt;

        // 方向死区：|dir.x|<0.3保持上次方向
        var horizontalDir = Mathf.Abs(dir.x) < 0.3f ? _lastDir : Mathf.Sign(dir.x);
        if (horizontalDir == 0f) horizontalDir = 1f;
        _lastDir = horizontalDir;

        var targetAbove = dir.y > 1.0f;
        var targetBelow = dir.y < -1.5f;
        // 蹲下中禁跳（低矮通道内跳跃撞天花板）；跳跃抑制期内也禁跳
        var canJump = _body.crouchAmount <= 0.3f && _jumpSuppressTimer <= 0f;
        var groundedOrCoyote = _body.grounded || _timeSinceGrounded <= CoyoteWindow;

        // ── 已抓绳：目标仍在上方则继续爬，否则放绳 ──
        if (_body.currentClimbable != null)
        {
            if (targetAbove)
            {
                _body.moveDir = new Vector2(0f, 1f);
                return MotorStatus.Moving;
            }
            try { _body.StopClimbing(); } catch { }
        }

        if (groundedOrCoyote)
        {
            // 落地评估：统计上次跳跃/蹬墙的无进展次数
            EvalAirborneOutcome(pos);

            // 自动蹲下（仅直扑模式；路径跟随的蹲下由Crouch路点语义管理）：
            // 当前/前方天花板低且蹲下可通过 → 请求蹲下（吸收原MoveDirectly三段式检测）
            if (AutoCrouch) ManageAutoCrouch(pos, horizontalDir);

            // 反应式抓绳：目标在上方高处且附近有Climbable（绳比蹬墙可靠，优先）
            if (targetAbove && dir.y > RopeGrabMinDy && TryGrabRope(pos))
                return MotorStatus.Moving;

            // 坠落保护：前缘外下探3.5格无地面且目标不在下方
            if (!targetBelow && !ProbeGroundBelow(pos, horizontalDir))
            {
                // 跨隙跳：已到平台边缘，对岸同高/上方且水平距可达且有headroom → 起跳
                if (canJump && dir.y > -1f && Mathf.Abs(dir.x) <= MaxGapJumpDx && HasHeadroom(pos))
                {
                    DoJump(pos);
                    _body.moveDir = new Vector2(horizontalDir, 0f);
                    _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
                    return MotorStatus.Moving;
                }
                // 崖边停止（含冰面防滑出：探测点在前缘外，普通地面同样适用）
                _body.moveDir = Vector2.zero;
                _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
                return MotorStatus.Blocked;
            }

            // 障碍跳：前缘双高度探测到≥2格墙 → 跳（≤1格台阶由原生TryStepUp免费处理）
            if (canJump && ObstacleAhead(pos, horizontalDir) && HasHeadroom(pos))
            {
                DoJump(pos);
            }
            // 目标正上方：接近目标正下方时上跳
            else if (canJump && targetAbove && Mathf.Abs(dir.x) <= Mathf.Max(2.5f, dir.y) && HasHeadroom(pos))
            {
                DoJump(pos);
            }

            _body.moveDir = new Vector2(horizontalDir, 0f);
            _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
            return _jumpSuppressTimer > 0f ? MotorStatus.Blocked : MotorStatus.Moving;
        }

        // ── 空中 ──
        var (rightWall, leftWall) = GetWallChecks(pos, dt);
        if ((rightWall || leftWall) && targetAbove && _wallCapTimer <= 0f)
        {
            // 反应式蹬墙：双侧墙（凹槽）时朝目标方向侧建立sliding，单侧墙朝墙侧
            float wallDir;
            if (rightWall && leftWall)
                wallDir = Mathf.Abs(dir.x) > 0.1f ? horizontalDir : _lastWallSide;
            else
                wallDir = rightWall ? 1f : -1f;
            _lastWallSide = wallDir;
            _body.moveDir = new Vector2(wallDir, 0f);

            _wallContactTimer += dt;
            if (_wallContactTimer >= WallContactDelay && _timeSinceLastWallJump >= WallJumpInterval && _body.standing)
            {
                // 手动合成蹬墙速度，不依赖原生蹬墙分支（其0.21s窗口/cooldown/firstWallJump
                // 任一不满足都silent return）。vy=jumpSpeed保证净上升，vx弹离配合回贴锯齿爬升。
                try { _body.Jump(); } catch { }
                if (_body.rb != null)
                    _body.rb.velocity = new Vector2(-wallDir * WallPushOff, _body.jumpSpeed);
                _timeSinceLastWallJump = 0f;
                _wallContactTimer = 0f;
                _wallJumpAirborne = true;
                _lastWallJumpPos = pos;
            }
            _body.targetLookPos = new Vector3(pos.x + _lastWallSide * 3f, pos.y + 3f, 0f);
        }
        else
        {
            // 空中前压（翻越辅助）：保持朝目标水平控制，由原生空中加速度拉回，
            // 高台边缘由原生TryStepUp收尾；凹槽内弹离后自然回贴对壁形成左右交替
            _wallContactTimer = 0f;
            _body.moveDir = new Vector2(horizontalDir, 0f);
            _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
        }

        // 封顶截断：上升段头余量不足时提前结束上升避免撞天花板
        CutJumpIfLowCeiling(pos);
        return MotorStatus.Moving;
    }

    // ─── 内部：跳跃与评估 ───

    private void DoJump(Vector2 pos)
    {
        try { _body.Jump(); } catch { }
        _jumpAirborne = true;
        _lastJumpPos = pos;
    }

    /// <summary>落地时评估上次跳跃/蹬墙是否有进展，连续无进展触发抑制。</summary>
    private void EvalAirborneOutcome(Vector2 pos)
    {
        if (_jumpAirborne)
        {
            _jumpAirborne = false;
            if (Vector2.Distance(pos, _lastJumpPos) < 0.8f) _jumpFailCount++;
            else _jumpFailCount = 0;
            if (_jumpFailCount >= 3)
            {
                _jumpFailCount = 0;
                _jumpSuppressTimer = 3f;
            }
        }
        if (_wallJumpAirborne)
        {
            _wallJumpAirborne = false;
            if (pos.y - _lastWallJumpPos.y < 0.5f) _wallCapCount++;
            else _wallCapCount = 0;
            if (_wallCapCount >= 3)
            {
                _wallCapCount = 0;
                _wallCapTimer = 3f;
            }
        }
    }

    // ─── 内部：探测 ───

    /// <summary>障碍跳探测：前缘外双高度（脚下1.5格/头部3格）任一命中≥2格墙。</summary>
    private bool ObstacleAhead(Vector2 pos, float dirX)
    {
        var mask = NpcPathfinder.GroundMask;
        var dir = new Vector2(dirX, 0f);
        var origin = pos + new Vector2(dirX * FrontProbeOffset, FrontProbeHeight);
        if (Physics2D.Raycast(origin, dir, FrontProbeDist, mask)) return true;
        var headOrigin = pos + new Vector2(dirX * FrontProbeOffset, HeadProbeHeight);
        return Physics2D.Raycast(headOrigin, dir, FrontProbeDist, mask);
    }

    /// <summary>坠落保护探测：前缘外1.0格处向下3.5格是否有地面（覆盖脚下2~5.5格深度）。</summary>
    private bool ProbeGroundBelow(Vector2 pos, float dirX)
    {
        var origin = new Vector2(pos.x + dirX * 1.0f, pos.y - 2f);
        return Physics2D.Raycast(origin, Vector2.down, CliffProbeDist, NpcPathfinder.GroundMask);
    }

    private bool HasHeadroom(Vector2 pos)
        => !Physics2D.Raycast(pos, Vector2.up, 2.7f, NpcPathfinder.GroundMask);

    /// <summary>
    /// 三段式蹲下检测（吸收自原MoveDirectly）：当前位置或前方2格站立净空不足(2.7格)时，
    /// 验证蹲下净空(1.5格)可行则请求蹲下；蹲下也过不去则不强制（交给跳跃/寻路处理）。
    /// crouchAmount lerp速率6/s，NPC约6格/s行走，2格≈0.33s预蹲足够。
    /// </summary>
    private void ManageAutoCrouch(Vector2 pos, float horizontalDir)
    {
        var mask = NpcPathfinder.GroundMask;
        const float StandHeadroom = 2.7f;
        const float CrouchHeadroom = 1.5f;

        var hasHeadroom = !Physics2D.Raycast(pos, Vector2.up, StandHeadroom, mask);
        var frontPos = pos + Vector2.right * horizontalDir * 2f;
        var frontHeadroom = !Physics2D.Raycast(frontPos, Vector2.up, StandHeadroom, mask);

        var ceilingLow = !hasHeadroom || !frontHeadroom;
        if (ceilingLow)
        {
            var canCrouchHere = !Physics2D.Raycast(pos, Vector2.up, CrouchHeadroom, mask);
            var canCrouchFront = !Physics2D.Raycast(frontPos, Vector2.up, CrouchHeadroom, mask);
            if (!canCrouchHere && !canCrouchFront)
                ceilingLow = false;
        }
        NpcNativeSuppressor.SetCrouchRequested(_body, ceilingLow);
    }

    /// <summary>缓存的贴墙检测：前缘外0.95起探0.5格，中心/腰下1.2格双高度任一命中即算贴墙。</summary>
    private (bool right, bool left) GetWallChecks(Vector2 pos, float dt)
    {
        _wallCheckTimer += dt;
        if (_wallCacheValid && _wallCheckTimer < WallCheckCacheTime)
            return (_cachedRightWall, _cachedLeftWall);

        var mask = NpcPathfinder.GroundMask;
        var center = pos + _colOffset;
        _cachedRightWall = WallProbeAt(center, 1f, mask);
        _cachedLeftWall = WallProbeAt(center, -1f, mask);
        _wallCacheValid = true;
        _wallCheckTimer = 0f;
        return (_cachedRightWall, _cachedLeftWall);
    }

    private static bool WallProbeAt(Vector2 center, float dirX, int mask)
    {
        var dir = new Vector2(dirX, 0f);
        var origin = center + new Vector2(dirX * WallProbeOffset, 0f);
        return Physics2D.Raycast(origin, dir, WallProbeDist, mask)
            || Physics2D.Raycast(origin + new Vector2(0f, -1.2f), dir, WallProbeDist, mask);
    }

    /// <summary>反应式抓绳：附近有Climbable时朝绳移动并向上，触发原生StartClimbing。</summary>
    private bool TryGrabRope(Vector2 pos)
    {
        var climbable = Climbable.GetClosestClimbable(pos);
        if (climbable == null) return false;
        var closest = climbable.bounds.ClosestPoint(pos);
        if (Vector2.Distance(pos, closest) > RopeGrabRange) return false;
        var dirX = Mathf.Sign(closest.x - pos.x);
        _body.moveDir = new Vector2(dirX, 1f);
        _body.targetLookPos = new Vector3(closest.x, pos.y + 3f, 0f);
        return true;
    }

    /// <summary>短跳控制：上升段头顶余量不足时置endedJump（原生gravityScale=2.5）提前结束上升。</summary>
    private void CutJumpIfLowCeiling(Vector2 pos)
    {
        var rb = _body.rb;
        if (_body.grounded || rb == null || rb.velocity.y <= 0.5f) return;
        var remainingRise = rb.velocity.y * rb.velocity.y / (2f * 9.81f);
        if (Physics2D.Raycast(pos, Vector2.up, 2.5f + remainingRise + 0.6f, NpcPathfinder.GroundMask))
            _body.endedJump = true;
    }
}
