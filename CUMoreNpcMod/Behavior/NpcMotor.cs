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
    private float _stableGroundTimer;
    private bool _normalJumpAvailable = true;
    private const float CoyoteWindow = 0.11f;
    private const float StableLandingTime = 0.08f;
    private const float LandingProbeDistance = 0.35f;

    // ─── 跳跃无进展抑制（落地净位移<0.8连续3次 → 抑制3s） ───
    private Vector2 _lastJumpPos;
    private bool _jumpAirborne;
    private int _jumpFailCount;
    private float _jumpSuppressTimer;
    private bool _standForJump;
    private float _jumpPrepTimer;
    private float _jumpPrepDir;
    private bool _jumpSequenceActive;
    private float _airControlTimer;
    private float _airControlDir;
    private const float JumpBackstepTime = 0.14f;
    private const float JumpChargeTime = 0.42f;
    private const float AirControlCommitTime = 0.65f;

    // ─── v3.1: 跳离绳索后的重新抓绳冷却。防止"跳离绳端->目标仍在上方->
    // 空中TryGrabRope又抓回同一根绳"的死循环（原生lastStartedClimbing门控
    // 只有1.25s且不够精确）。1.5s后目标仍未解决可重新抓绳。
    private float _ropeReattachCooldown;

    // ─── 蹬墙状态（连续蹬墙循环：贴墙建立sliding + 节奏起跳 + 弹离回贴） ───
    private float _wallContactTimer;          // 当前连续贴墙时长
    private float _timeSinceLastWallJump = 999f;  // 距上次蹬墙起跳（大初始值=允许立即首蹬，且不误触发弹离回贴窗口）
    private float _lastWallSide = 1f;         // 上次起跳墙侧
    private float _reattachWallSide = 1f;     // 弹离后要贴向的墙侧；双墙竖井中与起跳侧相反
    private float _wallClingTimer;            // 蹬墙锁存：短时保持连续操作，但不能自行永久续期
    private float _wallSequenceTimer;
    private bool _wallSequenceActive;
    private const float WallClingTime = 1.0f;
    private const float MaxWallSequenceTime = 6f;
    private const float WallContactDelay = 0.1f;   // 贴墙多久后允许起跳（≥1帧HandleGroundedState）
    private const float WallJumpInterval = 0.28f;  // 蹬墙节奏（略保守于原生jumpCooldown=0.25s）
    private const float WallPushOff = 2.5f;        // 蹬墙弹离水平速度（格/s），配合moveDir回贴形成锯齿爬升

    // ─── 蹬墙封顶检测（连续3次净上升<0.5 → 封顶抑制3s，覆盖封顶竖井不再无限尬跳） ───
    private Vector2 _lastWallJumpPos;
    private bool _wallJumpAirborne;
    private int _wallCapCount;
    private float _wallCapTimer;

    // ─── 墙壁检测缓存（0.05s内复用，减少Raycast调用；蹬墙起跳后立即失效重探） ───
    private float _wallCheckTimer;
    private float _rightWallLostTimer, _leftWallLostTimer;
    private bool _hadRightWall, _hadLeftWall;
    private bool _cachedRightWall, _cachedLeftWall, _wallCacheValid;
    private const float WallLostGraceTime = 0.16f;
    // 缓存必须远短于蹬墙节奏0.28s：旧值0.2s会让起跳后的弹离/回贴决策建立在
    // 过期贴墙状态上（弹离后0.2s内仍判定贴墙→contactTimer虚积累+moveDir压墙对抗弹离速度）
    private const float WallCheckCacheTime = 0.05f;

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
    private const float WallApproachRange = 7f;    // 目标近正上方时主动搜索墙面的最大水平距离

    public NpcMotor(Body body)
    {
        _body = body;
        // 枢轴约定：transform.position = 碰撞体中心（Body.cs:1959 从position向下2.5=半高
        // 找地面站起无位移可证；col.offset站立时≈0，Body.cs:3319）。
        // 不可用 col.bounds 捕获：克隆预制体激活前 bounds 是陈旧值（运行时日志实测
        // 全部NPC的bounds.center=(0,-85)模板存放点），贴墙探测会被偏移到百里之外。
        _colOffset = Vector2.zero;
    }

    /// <summary>
    /// 自动蹲下开关。DriveDirect直扑时为true（无人管理蹲下，Motor自理三段式检测）；
    /// PathFollower路径跟随时为false（蹲下由Crouch路点语义+预蹲逻辑管理，避免冲突）。
    /// </summary>
    public bool AutoCrouch { get; set; } = true;

    /// <summary>
    /// v3: 当前路点动作标签。路径跟随模式由NpcPathFollower每帧注入；
    /// 直扑/无路径语义时为null（Auto模式）。Motor的CliffGuard/起跳/蹲跳/蹬墙
    /// 决策必须以本字段为最高优先级输入，否则规划层选的动作会被反应层推翻。
    /// </summary>
    public PathAction? PlannedAction { get; private set; }

    /// <summary>v3: 设置本帧计划动作；null=Auto（直扑兜底）。</summary>
    public void SetPlannedAction(PathAction? action) => PlannedAction = action;

    /// <summary>v3.1: 路径跟随器自行跳离绳索后通知Motor，启动重新抓绳冷却。</summary>
    public void NotifyJumpedOffRope() => _ropeReattachCooldown = 1.5f;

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
        _timeSinceLastWallJump = 999f;
        _reattachWallSide = _lastWallSide;
        _wallClingTimer = 0f;
        _wallCapCount = 0;
        _standForJump = false;
        _jumpPrepTimer = 0f;
        _jumpSequenceActive = false;
        _airControlTimer = 0f;
        _rightWallLostTimer = _leftWallLostTimer = 0f;
        _hadRightWall = _hadLeftWall = false;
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

        // 仅在物理探针确认脚下地面、没有向上运动且持续稳定后重新装填普通跳跃。
        var verticalSpeed = _body.rb != null ? _body.rb.velocity.y : 0f;
        var physicallyLanded = _body.grounded && verticalSpeed <= 0.5f && HasGroundUnderFeet(pos);
        if (physicallyLanded)
        {
            _timeSinceGrounded = 0f;
            _stableGroundTimer += dt;
            _wallClingTimer = 0f;
            if (_stableGroundTimer >= StableLandingTime)
            {
                _normalJumpAvailable = true;
                _wallSequenceActive = false;
                _wallSequenceTimer = 0f;
            }
        }
        else
        {
            _timeSinceGrounded += dt;
            _stableGroundTimer = 0f;
        }
        _timeSinceLastWallJump += dt;
        if (_ropeReattachCooldown > 0f) _ropeReattachCooldown -= dt;
        if (_jumpSuppressTimer > 0f) _jumpSuppressTimer -= dt;
        if (_wallCapTimer > 0f) _wallCapTimer -= dt;
        if (_wallClingTimer > 0f) _wallClingTimer -= dt;
        if (_airControlTimer > 0f) _airControlTimer -= dt;
        if (_wallSequenceActive) _wallSequenceTimer += dt;

        var targetAbove = dir.y > 1.0f;
        var targetBelow = dir.y < -1.5f;

        // v3: 计划动作约束。动作标签来自A*路径，Motor不得自由推翻：
        // - WallClimb / JumpWallClimb：优先贴墙建立sliding再蹬
        // - Drop：CliffGuard放行
        // - CrouchJump：下方AutoCrouch块保持蹲姿起跳
        var plannedWallClimb = PlannedAction is PathAction.WallClimb or PathAction.JumpWallClimb;
        var plannedDrop = PlannedAction == PathAction.Drop;

        // v2.2: 方向死区滞回站定。仅目标近正上方时死区内停走（等待UpJump/靠墙/重规划），
        // 旧版保持_lastDir走出过冲再折返=「左右来回晃」根因。
        // v2.3: 移除targetBelow站定--目标在正下方时站住不走出去，配合v2.1"Drop必须
        // 曾滞空过"的到达判定=永远无法完成Drop路点（日志6071次Drop TIMEOUT同坐标，
        // NPC在Drop点正上方dir.x≈0死区内冻结）。目标在下方时应走出去让下落/坠落保护接管。
        float horizontalDir;
        if (Mathf.Abs(dir.x) >= 0.3f)
            horizontalDir = Mathf.Sign(dir.x);
        else if (_body.grounded && targetAbove)
            horizontalDir = 0f;
        else
            horizontalDir = _lastDir == 0f ? 1f : _lastDir;
        if (horizontalDir != 0f) _lastDir = horizontalDir;

        var groundedOrCoyote = physicallyLanded || (_normalJumpAvailable && _timeSinceGrounded <= CoyoteWindow);

        // ── 已抓绳：目标仍在上方则继续爬，否则放绳 ──
        // v3.1: 原生HandleClimbing在progress>=totalLength时只是把progress钳住
        // （Body.cs:2664-2667），不会自动脱绳。直扑模式若目标仍在上方，旧代码
        // 永远moveDir=(0,1)->NPC挂在绳端不跳。绳端检测到后必须主动跳离绳索。
        if (_body.currentClimbable != null)
        {
            var rope = _body.currentClimbable;
            var atRopeTop = _body.climbableProgress >= rope.totalLength - 0.25f;
            if (targetAbove && !atRopeTop)
            {
                _body.moveDir = new Vector2(0f, 1f);
                return MotorStatus.Moving;
            }
            if (atRopeTop && targetAbove)
            {
                DebugTools.NpcDbg.Log($"[Motor] rope-top exit pos={pos} dest={_destination}");
                JumpOffRope(pos, horizontalDir);
                return MotorStatus.Moving;
            }
            // v3.1: 直扑模式下的绳中段侧向出口——目标与当前高度接近但横向离开绳列，
            // 此时继续爬绳无意义，直接朝目标跳离。
            if (Mathf.Abs(dir.x) > 1.2f && Mathf.Abs(dir.y) <= 1.5f)
            {
                DebugTools.NpcDbg.Log($"[Motor] rope-side exit pos={pos} dest={_destination} dir={dir}");
                JumpOffRope(pos, horizontalDir);
                return MotorStatus.Moving;
            }
            try { _body.StopClimbing(); } catch { }
        }

        if (groundedOrCoyote)
        {
            // 落地评估：统计上次跳跃/蹬墙的无进展次数
            EvalAirborneOutcome(pos);

            var raisedGroundAhead = IsRaisedGroundAhead(pos, horizontalDir);
            var obstacleAhead = ObstacleAhead(pos, horizontalDir);
            var needsMobilityJump = obstacleAhead || (targetAbove && raisedGroundAhead);

            // 直扑模式遇到抬高地形时先释放蹲姿，待碰撞体恢复站立后再尝试跳跃。
            // 真实低顶通道仍由低天花板判定请求蹲下，不能在蹲姿碰撞体内强制起跳。
            // v2.3: 蹲跳支持--头顶站不起来(2.7格内受阻)但需跳跃时（低顶通道内的
            // 1格台阶，A*侧CanCrouchTraverseBetween ±1渐进已建边），蹲姿直接起跳：
            // 原生actualJumpSpeed=legSpeedMult*jumpSpeed不受crouchAmount影响，
            // 蹲高1.5格+1格台阶的净空需求充足。站得起来的场合仍优先站起再跳。
            var crouchJump = PlannedAction == PathAction.CrouchJump;
            if (AutoCrouch)
            {
                if (needsMobilityJump)
                {
                    if (PlannedAction == PathAction.CrouchJump)
                    {
                        // v3: 计划蹲跳：保持蹲姿直接起跳，禁止先站起。
                        crouchJump = true;
                        _standForJump = false;
                        NpcNativeSuppressor.SetCrouchRequested(_body, true);
                    }
                    else if (HasHeadroom(pos)) _standForJump = true;
                    else crouchJump = true;   // 低顶：不等站起，蹲跳
                }
                ManageAutoCrouch(pos, horizontalDir, targetAbove, raisedGroundAhead, _standForJump && !crouchJump);
                if (_standForJump && !crouchJump && _body.crouchAmount > 0.3f)
                {
                    _body.moveDir = Vector2.zero;
                    _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
                    DebugTools.NpcDbg.LogThrottled($"motor-stand-jump-{_body.GetInstanceID()}", 0.5f,
                        $"[Motor] stand before direct jump crouch={_body.crouchAmount:F2} raised={raisedGroundAhead} obstacle={obstacleAhead}");
                    return MotorStatus.Moving;
                }
                if (_standForJump && !needsMobilityJump) _standForJump = false;
            }
            else if (PlannedAction == PathAction.CrouchJump)
            {
                NpcNativeSuppressor.SetCrouchRequested(_body, true);
            }

            // 起身流程可能在本帧改变门控，必须在自动蹲下之后计算。
            // v2.3: 蹲跳场景放宽crouch门控（蹲着但头顶受限且需跳跃）。
            var canJump = _normalJumpAvailable && _jumpSuppressTimer <= 0f
                && (_body.crouchAmount <= 0.3f || crouchJump);

            // 反应式抓绳：目标在上方高处且附近有Climbable（绳比蹬墙可靠，优先）
            if (targetAbove && dir.y > RopeGrabMinDy && TryGrabRope(pos))
                return MotorStatus.Moving;

            // 宽坑底目标近正上方：先靠向最近且向上延伸的墙，再起跳建立贴墙状态。
            // v3: 计划WallClimb/JumpWallClimb时，即使目标横向偏差>1.5格也先执行靠墙。
            if (targetAbove && (Mathf.Abs(dir.x) < 1.5f || plannedWallClimb) && TryApproachClimbWall(pos, out var approachDir))
            {
                _lastDir = approachDir;
                _lastWallSide = approachDir;
                _reattachWallSide = approachDir;
                _body.moveDir = new Vector2(approachDir, 0f);
                _body.targetLookPos = new Vector3(pos.x + approachDir * 5f, pos.y + 3f, 0f);
                return MotorStatus.Moving;
            }

            // 坠落保护：前缘外下探3.5格无地面且目标不在下方。
            // v3: 计划Drop时CliffGuard放行——A*已验证落点安全，NPC必须走出崖边。
            if (!targetBelow && !plannedDrop && !ProbeGroundBelow(pos, horizontalDir))
            {
                // 跨隙跳：已到平台边缘，对岸同高/上方且水平距可达且有headroom → 起跳
                if (canJump && Mathf.Abs(dir.x) <= MaxGapJumpDx && HasHeadroom(pos))
                {
                    DebugTools.NpcDbg.Log($"[Motor] GapJump pos={pos} dest={_destination}");
                    BeginCommittedJump(pos, horizontalDir);
                    _body.moveDir = new Vector2(horizontalDir, 0f);
                    _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
                    return MotorStatus.Moving;
                }
                // 崖边停止（含冰面防滑出：探测点在前缘外，普通地面同样适用）
                DebugTools.NpcDbg.LogThrottled($"cliff{_body.GetInstanceID()}", 1f,
                    $"[Motor] CliffGuard Blocked pos={pos} dest={_destination} dir={dir}");
                _body.moveDir = Vector2.zero;
                _body.targetLookPos = new Vector3(pos.x + horizontalDir * 5f, pos.y, 0f);
                return MotorStatus.Blocked;
            }

            // 障碍跳：安全时先退半步拉开空间，再前冲蓄速，最后起跳并保持空中方向。
            // v2.3: 净空按姿态--蹲跳只需蹲高1.7格（低顶通道内2.7格站立净空不存在）。
            if (canJump && (obstacleAhead || _jumpSequenceActive || (crouchJump && dir.y > 0.5f))
                && (crouchJump ? HasCrouchHeadroom(pos) : HasHeadroom(pos)))
            {
                if (!_jumpSequenceActive)
                {
                    _jumpSequenceActive = true;
                    _jumpPrepTimer = 0f;
                    _jumpPrepDir = horizontalDir;
                }

                _jumpPrepTimer += dt;
                var canBackstep = ProbeGroundBelow(pos, -_jumpPrepDir) &&
                    !ObstacleAhead(pos, -_jumpPrepDir);
                if (canBackstep && _jumpPrepTimer < JumpBackstepTime)
                {
                    _body.moveDir = new Vector2(-_jumpPrepDir, 0f);
                    _body.targetLookPos = new Vector3(pos.x + _jumpPrepDir * 5f, pos.y, 0f);
                    return MotorStatus.Moving;
                }
                if (_jumpPrepTimer < JumpChargeTime)
                {
                    // 蓄速动态完成：后退阶段结束后水平速度已达0.7倍maxSpeed即提前起跳，
                    // 消除连续障碍跳每次固定0.42s蓄力的机械停顿（操作链衔接流畅性）。
                    var vxNow = _body.rb != null ? Mathf.Abs(_body.rb.velocity.x) : 0f;
                    var sprintReady = _jumpPrepTimer >= JumpBackstepTime &&
                        vxNow >= Mathf.Max(3f, _body.actualMaxSpeed * 0.7f);
                    if (!sprintReady)
                    {
                        _body.moveDir = new Vector2(_jumpPrepDir, 0f);
                        _body.targetLookPos = new Vector3(pos.x + _jumpPrepDir * 5f, pos.y, 0f);
                        return MotorStatus.Moving;
                    }
                }

                DebugTools.NpcDbg.Log($"[Motor] ObstacleJump sequence pos={pos} dest={_destination}");
                BeginCommittedJump(pos, _jumpPrepDir);
                _standForJump = false;
                _jumpPrepTimer = 0f;
                _jumpSequenceActive = false;
            }
            // 目标正上方：接近目标正下方时上跳（v2.2: 高度预检带贴墙豁免--
            // 坑底贴墙(<1.4格,approach拒绝的区间)且目标高于单跳能力时仍要起跳
            // 建立空中状态，空中wantClimb接管蹬墙链；否则墙根处只剩横走=原地卡死）
            else if (canJump && targetAbove &&
                     (plannedWallClimb || dir.y <= GetSingleJumpRise() || AdjacentWall(pos)) &&
                     Mathf.Abs(dir.x) <= Mathf.Max(2.5f, dir.y) && HasHeadroom(pos))
            {
                DebugTools.NpcDbg.Log($"[Motor] UpJump pos={pos} dest={_destination}");
                BeginCommittedJump(pos, horizontalDir);
                _standForJump = false;
                _jumpPrepTimer = 0f;
                _jumpSequenceActive = false;
            }
            else if (!obstacleAhead && !_jumpSequenceActive)
            {
                _jumpPrepTimer = 0f;
            }

            var lookDir = horizontalDir != 0f ? horizontalDir : _lastDir;
            _body.moveDir = new Vector2(horizontalDir, 0f);
            _body.targetLookPos = new Vector3(pos.x + lookDir * 5f, pos.y, 0f);
            return _jumpSuppressTimer > 0f ? MotorStatus.Blocked : MotorStatus.Moving;
        }

        // ── 空中 ──
        // v3.1: 空中抓绳。起跳/蹬墙途中若目标在高处且附近有绳，优先抓绳（绳比
        // 蹬墙可靠），形成 Jump->Rope / WallJump->Rope 的操作链。TryGrabRope
        // 设moveDir.y=1，原生HandlePhysics会调StartClimbing（Body.cs:3299）。
        if (targetAbove && dir.y > RopeGrabMinDy && TryGrabRope(pos))
            return MotorStatus.Moving;

        var (rightWall, leftWall) = GetWallChecks(pos, dt);

        // 蹬墙意愿：贴墙 + 未封顶抑制 + 目标不在下方，且满足三者之一——
        // ① targetAbove：目标在上方（爬井/上高台）
        // ② _wallClingTimer>0：蹬墙锁存（一旦开蹬，1s内持续——爬升中 waypoint 的
        //    dir.y 收缩到≤1就停蹬是"只跳一下没有二段蹬"的根因之一）
        // ③ WallExtendsAbove：墙高于头顶（目标在墙后同高处=翻墙场景，旧版
        //    targetAbove 门控导致单面墙前永远只原地跳）
        float wallDir = 0f;
        if (rightWall && leftWall)
            wallDir = _reattachWallSide;
        else if (rightWall) wallDir = 1f;
        else if (leftWall) wallDir = -1f;

        var extendsAbove = wallDir != 0f && WallExtendsAbove(pos, wallDir);
        var wantClimb = wallDir != 0f && _wallCapTimer <= 0f && !targetBelow
            && (!_wallSequenceActive || _wallSequenceTimer < MaxWallSequenceTime)
            && (targetAbove || _wallClingTimer > 0f || extendsAbove);

        if (wallDir != 0f)
        {
            DebugTools.NpcDbg.LogThrottled($"wall{_body.GetInstanceID()}", 0.5f,
                $"[Motor] air-wall pos={pos} dest={_destination} dir={dir} R={rightWall} L={leftWall} " +
                $"above={targetAbove} below={targetBelow} cling={_wallClingTimer:F2} extends={extendsAbove} " +
                $"cap={_wallCapTimer:F2} contact={_wallContactTimer:F2} sinceJump={_timeSinceLastWallJump:F2} " +
                $"standing={_body.standing} vy={(_body.rb != null ? _body.rb.velocity.y : 0f):F1} wantClimb={wantClimb}");
        }

        if (wantClimb)
        {
            // 反应式蹬墙：双侧墙（凹槽）时朝目标方向侧建立sliding，单侧墙朝墙侧
            _lastWallSide = wallDir;
            _body.moveDir = new Vector2(wallDir, 0f);

            _wallContactTimer += dt;
            // v2.3: vy门控--上升全速期(vy>2)不蹬墙。原生机制sliding仅在vy<0时建立，
            // timeSinceSlid窗口内才可蹬；旧版起跳上升途中蹭到侧墙立即WallJump弹离
            // （日志：GapJump向左飞vy=23.8蹭左墙->WallJump向右弹回起点->再GapJump
            // 的来回横跳循环）。顶点附近(vy<=2)或下滑段才允许蹬，跨隙跳弧线完整保留。
            var vyNow = _body.rb != null ? _body.rb.velocity.y : 0f;
            if (_wallContactTimer >= WallContactDelay && _timeSinceLastWallJump >= WallJumpInterval
                && _body.standing && vyNow <= 2f)
            {
                if (_wallJumpAirborne)
                {
                    if (pos.y - _lastWallJumpPos.y < 0.35f) _wallCapCount++;
                    else _wallCapCount = 0;
                    if (_wallCapCount >= 3)
                    {
                        _wallCapCount = 0;
                        _wallCapTimer = 3f;
                        _wallClingTimer = 0f;
                        DebugTools.NpcDbg.Log($"[Motor] wall jump suppressed: no vertical progress pos={pos}");
                        return MotorStatus.Blocked;
                    }
                }

                // 手动合成蹬墙速度，不依赖原生蹬墙分支；每次下一蹬前验证上一次确有爬升。
                if (!_wallSequenceActive)
                {
                    _wallSequenceActive = true;
                    _wallSequenceTimer = 0f;
                }
                try { _body.Jump(); } catch { }
                if (_body.rb != null)
                    _body.rb.velocity = new Vector2(-wallDir * WallPushOff, _body.jumpSpeed);
                DebugTools.NpcDbg.Log($"[Motor] WallJump side={wallDir} pos={pos} vy={_body.jumpSpeed:F1}");
                _timeSinceLastWallJump = 0f;
                _wallContactTimer = 0f;
                _reattachWallSide = rightWall && leftWall ? -wallDir : wallDir;
                _wallJumpAirborne = true;
                _lastWallJumpPos = pos;
                _wallClingTimer = WallClingTime; // 锁存爬墙状态
                _wallCacheValid = false; // 起跳后贴墙状态已变，下帧强制重探
            }
            _body.targetLookPos = new Vector3(pos.x + _lastWallSide * 3f, pos.y + 3f, 0f);
        }
        else
        {
            // 普通跳跃承诺期内持续保持起跳方向；接近落点后才允许按目标制动/反向修正。
            if (_airControlTimer > 0f && !targetBelow)
                horizontalDir = _airControlDir;

            // 空中前压（翻越辅助）：保持朝目标水平控制，由原生空中加速度拉回，
            // 高台边缘由原生TryStepUp收尾；凹槽内弹离后自然回贴对壁形成左右交替。
            // 蹬墙弹离后 0.5s 内（或爬墙锁存中）且目标不在正下方：强制朝 _lastWallSide
            // 回贴——目标近正上方时方向死区保持的 _lastDir 可能是弹离方向，朝目标压会把
            // NPC 拉离墙面坠落（v2 统一收敛时丢失的旧 ExecuteWallClimb 回贴行为）。
            _wallContactTimer = 0f;
            var reattach = (_timeSinceLastWallJump < 0.5f || _wallClingTimer > 0f) && !targetBelow;
            var steerDir = reattach ? _reattachWallSide : horizontalDir;
            _body.moveDir = new Vector2(steerDir, 0f);
            _body.targetLookPos = new Vector3(pos.x + steerDir * 5f, pos.y, 0f);
        }

        // 封顶截断：上升段头余量不足时提前结束上升避免撞天花板
        CutJumpIfLowCeiling(pos);
        return MotorStatus.Moving;
    }

    // ─── 内部：跳跃与评估 ───

    /// <summary>
    /// v3.1: 从绳索上跳离。先设moveDir再StopClimbing/Jump，让原生Jump的
    /// currentClimbable分支给出基础水平速度；随后覆盖更强的水平分量，但保留
    /// Jump()算出的垂直分量（含装备跳跃倍率）。jumpCooldown未好时手动补垂直速度。
    /// </summary>
    private void JumpOffRope(Vector2 pos, float direction)
    {
        if (direction == 0f) direction = _lastDir == 0f ? 1f : _lastDir;
        _body.moveDir = new Vector2(direction, 0f);
        _body.targetLookPos = new Vector3(pos.x + direction * 5f, _destination.y, 0f);
        try { _body.StopClimbing(); } catch { }
        try { _body.Jump(); } catch { }

        var rb = _body.rb;
        if (rb != null)
        {
            var v = rb.velocity;
            var horizontalSpeed = Mathf.Max(4f, _body.actualMaxSpeed * 0.75f);
            v.x = direction * horizontalSpeed;
            if (v.y < 1f) v.y = _body.actualJumpSpeed;
            rb.velocity = v;
        }

        _airControlDir = direction;
        _airControlTimer = AirControlCommitTime;
        _jumpAirborne = true;
        _lastJumpPos = pos;
        _ropeReattachCooldown = 1.5f;
        DebugTools.NpcDbg.Log($"[Motor] JumpOffRope dir={direction} pos={pos} dest={_destination}");
    }

    private void BeginCommittedJump(Vector2 pos, float direction)
    {
        _airControlDir = direction == 0f ? _lastDir : direction;
        _airControlTimer = AirControlCommitTime;
        DoJump(pos);
    }

    private void DoJump(Vector2 pos)
    {
        if (!_normalJumpAvailable) return;
        _normalJumpAvailable = false;
        _stableGroundTimer = 0f;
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
                DebugTools.NpcDbg.Log($"[Motor] jump suppress 3s (no progress x3) pos={pos}");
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
                DebugTools.NpcDbg.Log($"[Motor] wallcap suppress 3s (no rise x3) pos={pos}");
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

    /// <summary>确认身体脚底紧邻真实地形，排除贴墙、擦边和空中 grounded 误报。</summary>
    private static bool HasGroundUnderFeet(Vector2 pos)
    {
        var mask = NpcPathfinder.GroundMask;
        var footY = pos.y - 2.5f;
        return Physics2D.Raycast(new Vector2(pos.x - 0.55f, footY + 0.08f), Vector2.down, LandingProbeDistance, mask)
            || Physics2D.Raycast(new Vector2(pos.x, footY + 0.08f), Vector2.down, LandingProbeDistance, mask)
            || Physics2D.Raycast(new Vector2(pos.x + 0.55f, footY + 0.08f), Vector2.down, LandingProbeDistance, mask);
    }

    /// <summary>坠落保护探测：前缘外1.0格处向下3.5格是否有地面（覆盖脚下2~5.5格深度）。</summary>
    private bool ProbeGroundBelow(Vector2 pos, float dirX)
    {
        var origin = new Vector2(pos.x + dirX * 1.0f, pos.y - 2f);
        return Physics2D.Raycast(origin, Vector2.down, CliffProbeDist, NpcPathfinder.GroundMask);
    }

    private bool HasHeadroom(Vector2 pos)
        => !Physics2D.Raycast(pos, Vector2.up, 2.7f, NpcPathfinder.GroundMask);

    /// <summary>v2.3: 蹲姿净空（蹲高1.5格+起跳缓冲）：蹲跳在低顶通道内可用的头顶空间检测。</summary>
    private bool HasCrouchHeadroom(Vector2 pos)
        => !Physics2D.Raycast(pos, Vector2.up, 1.7f, NpcPathfinder.GroundMask);

    /// <summary>
    /// 当前状态单跳可达上升高度（格）：actualJumpSpeed^2 / (2*9.81*gravityScale) - 余量。
    /// 原生gravityScale=2.5、jumpSpeed=16.5时约5.0格。UpJump前预检，
    /// 防止对超出跳跃能力的目标原地反复起跳（鬼畜源头之一）。
    /// </summary>
    private float GetSingleJumpRise()
    {
        var rb = _body.rb;
        var gravityScale = rb != null ? Mathf.Max(0.1f, rb.gravityScale) : 2.5f;
        var vy = _body.actualJumpSpeed;
        return vy * vy / (2f * 9.81f * gravityScale) - 0.6f;
    }

    /// <summary>
    /// v2.2: 近距贴墙检测（1.45格内任一侧，覆盖approach拒绝的&lt;1.4区间）。
    /// 目标高于单跳能力时贴墙起跳进空中蹬墙链，避免墙根横走卡死。
    /// </summary>
    private bool AdjacentWall(Vector2 pos)
        => Physics2D.Raycast(pos, Vector2.right, 1.45f, NpcPathfinder.GroundMask).collider != null
        || Physics2D.Raycast(pos, Vector2.left, 1.45f, NpcPathfinder.GroundMask).collider != null;

    // 蹲下判定与原生强制蹲下完全同式（Body.cs:3304：position+(0,origColSize.y*0.25)
    // 盒 (1.6,2.5) 查上半身被挡→crouching=true）。旧版射线从中心上探2.7格严于原生，
    // 5格净空洞窟（合法站立高度）里NPC被误判成必须蹲→蹲着爬行/蹲原地。
    private static readonly Vector2 UpperBoxCenter = new(0f, 1.25f); // 站立时新增占用的上半身
    private static readonly Vector2 UpperBoxSize = new(1.6f, 2.5f);
    // 蹲姿实际占用下半身；略微内缩，避免与脚下地面接触边界被OverlapBox误判。
    private static readonly Vector2 CrouchBoxCenter = new(0f, -1.15f);
    private static readonly Vector2 CrouchBoxSize = new(1.5f, 2.3f);

    /// <summary>
    /// 预蹲检测（吸收自原MoveDirectly）：当前位置或前方2格上半身盒被挡（与原生强制蹲下
    /// 同阈值）时请求蹲下；crouchAmount lerp速率6/s，NPC约6格/s行走，2格≈0.33s预蹲足够。
    /// </summary>
    private void ManageAutoCrouch(Vector2 pos, float horizontalDir, bool targetAbove,
        bool raisedGroundAhead, bool forceStand)
    {
        if (forceStand || (targetAbove && raisedGroundAhead))
        {
            NpcNativeSuppressor.SetCrouchRequested(_body, false);
            return;
        }

        var mask = NpcPathfinder.GroundMask;
        var ceilingLow = IsLowCeilingPassageAt(pos, pos, mask);
        if (!ceilingLow)
        {
            var frontPos = pos + Vector2.right * horizontalDir * 2f;
            ceilingLow = IsLowCeilingPassageAt(frontPos, pos, mask);
        }
        NpcNativeSuppressor.SetCrouchRequested(_body, ceilingLow);
    }

    private static bool IsLowCeilingPassageAt(Vector2 samplePos, Vector2 bodyPos, int mask)
    {
        // 必须同时满足“站立上半身被挡”和“蹲姿下半身可容纳”。再排除脚前地面
        // 从下方向上抬高的情况，避免两格坡被当成从上方压下的低顶通道。
        if (Physics2D.OverlapBox(samplePos + UpperBoxCenter, UpperBoxSize, 0f, mask) == null)
            return false;
        if (Physics2D.OverlapBox(samplePos + CrouchBoxCenter, CrouchBoxSize, 0f, mask) != null)
            return false;

        var footY = bodyPos.y - 2.5f;
        var groundHit = Physics2D.Raycast(
            new Vector2(samplePos.x, footY + 2.1f), Vector2.down, 2.2f, mask);
        var rise = groundHit.collider != null ? groundHit.point.y - footY : 0f;
        return rise < 0.6f;
    }

    /// <summary>脚前方是否存在约1至2格抬高地面，供直扑模式优先起身越障。</summary>
    private static bool IsRaisedGroundAhead(Vector2 pos, float dirX)
    {
        var mask = NpcPathfinder.GroundMask;
        var x = pos.x + dirX * 1.15f;
        var footY = pos.y - 2.5f;
        var hit = Physics2D.Raycast(new Vector2(x, footY + 2.2f), Vector2.down, 2.3f, mask);
        if (hit.collider == null) return false;
        var rise = hit.point.y - footY;
        if (rise < 0.6f || rise > 2.4f) return false;

        // 抬高面上方必须至少具备站立净空，否则它仍是高墙/真低顶，不应强制起身跳。
        var centerOnRaisedGround = new Vector2(x, hit.point.y + 2.5f);
        return Physics2D.OverlapBox(centerOnRaisedGround, new Vector2(1.5f, 4.8f), 0f, mask) == null;
    }

    /// <summary>缓存的贴墙检测：前缘外0.95起探0.5格，中心/腰下1.2格双高度任一命中即算贴墙。</summary>
    private (bool right, bool left) GetWallChecks(Vector2 pos, float dt)
    {
        _wallCheckTimer += dt;
        if (_wallCacheValid && _wallCheckTimer < WallCheckCacheTime)
            return (_cachedRightWall, _cachedLeftWall);

        var mask = NpcPathfinder.GroundMask;
        var center = pos + _colOffset;
        var rightDetected = WallProbeAt(center, 1f, mask);
        var leftDetected = WallProbeAt(center, -1f, mask);
        _rightWallLostTimer = rightDetected ? 0f : _rightWallLostTimer + _wallCheckTimer;
        _leftWallLostTimer = leftDetected ? 0f : _leftWallLostTimer + _wallCheckTimer;
        _cachedRightWall = rightDetected || (_hadRightWall && _rightWallLostTimer <= WallLostGraceTime);
        _cachedLeftWall = leftDetected || (_hadLeftWall && _leftWallLostTimer <= WallLostGraceTime);
        _hadRightWall = _cachedRightWall;
        _hadLeftWall = _cachedLeftWall;
        _wallCacheValid = true;
        _wallCheckTimer = 0f;
        return (_cachedRightWall, _cachedLeftWall);
    }

    private static bool WallProbeAt(Vector2 center, float dirX, int mask)
    {
        var dir = new Vector2(dirX, 0f);
        var origin = center + new Vector2(dirX * WallProbeOffset, 0f);
        return Physics2D.Raycast(origin + new Vector2(0f, -1.8f), dir, WallProbeDist, mask)
            || Physics2D.Raycast(origin + new Vector2(0f, -0.8f), dir, WallProbeDist, mask)
            || Physics2D.Raycast(origin + new Vector2(0f, 0.2f), dir, WallProbeDist, mask)
            || Physics2D.Raycast(origin + new Vector2(0f, 1.2f), dir, WallProbeDist, mask);
    }

    /// <summary>
    /// 墙是否延伸到头顶上方（中心上方1.5/2.5格处朝墙探测）：用于"目标在墙后同高处"的
    /// 翻墙场景——旧版蹬墙仅 targetAbove 门控，单面挡路墙前永远只原地跳跃不开蹬。
    /// </summary>
    private bool WallExtendsAbove(Vector2 pos, float wallDir)
    {
        var mask = NpcPathfinder.GroundMask;
        var dir = new Vector2(wallDir, 0f);
        var center = pos + _colOffset;
        return Physics2D.Raycast(center + new Vector2(wallDir * WallProbeOffset, 1.5f), dir, WallProbeDist, mask)
            || Physics2D.Raycast(center + new Vector2(wallDir * WallProbeOffset, 2.5f), dir, WallProbeDist, mask);
    }

    /// <summary>宽坑内搜索左右最近且连续向上延伸的墙面，先靠墙再启动蹬墙循环。</summary>
    private static bool TryApproachClimbWall(Vector2 pos, out float direction)
    {
        direction = 0f;
        var mask = NpcPathfinder.GroundMask;
        var bestDistance = float.MaxValue;
        foreach (var side in new[] { -1f, 1f })
        {
            var hit = Physics2D.Raycast(pos, Vector2.right * side, WallApproachRange, mask);
            if (hit.collider == null || hit.distance < 1.4f || hit.distance >= bestDistance) continue;

            var wallX = hit.point.x - side * 0.1f;
            var upperOrigin = new Vector2(wallX - side * 0.25f, pos.y + 3f);
            var upperHit = Physics2D.Raycast(upperOrigin, Vector2.right * side, 0.6f, mask);
            if (upperHit.collider == null) continue;

            bestDistance = hit.distance;
            direction = side;
        }
        return direction != 0f;
    }

    /// <summary>反应式抓绳：附近有Climbable时朝绳移动并向上，触发原生StartClimbing。</summary>
    private bool TryGrabRope(Vector2 pos)
    {
        if (_ropeReattachCooldown > 0f) return false;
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
        // v3: 蹲跳使用蹲姿碰撞盒（高2.7格），站立高度的低顶截断会把合法蹲跳提前砍掉。
        if (PlannedAction == PathAction.CrouchJump) return;
        var rb = _body.rb;
        if (_body.grounded || rb == null || rb.velocity.y <= 0.5f) return;
        var remainingRise = rb.velocity.y * rb.velocity.y / (2f * 9.81f);
        if (Physics2D.Raycast(pos, Vector2.up, 2.5f + remainingRise + 0.6f, NpcPathfinder.GroundMask))
            _body.endedJump = true;
    }
}
