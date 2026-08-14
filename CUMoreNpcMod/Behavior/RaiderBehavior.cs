using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 掠袭者行为（Raider，由 HunterBehavior 更名改造，NPC_REDESIGN §4）。
/// 主动搜刮追猎玩家；按层装备近战/持枪（§4.2，装备阶梯由 NpcEquipment 按 biomeDepth 分配）：
/// - 近战型：沿用基类 Chase/Attack 近战逻辑；
/// - 持枪型：不进入近战 Attack 状态，Chase 中保持 8-18 格射程带（过近后撤/过远逼近/带内停射），
///   LOS 断则逼近最后目击点；换弹窗口边退边走+台词可读（§3.2）；弹尽永久转近战。
/// 接敌吼叫 + 25 格同类警报扩散（§4.1）；低血按层概率撤离/弹尽劣势撤离（§4.1）；
/// 被动物近身攻击时反击（§4.3，蜘蛛对任何 Body 均敌对）。
/// </summary>
public sealed class RaiderBehavior : NpcBehaviorBase
{
    // ─── 射程带（§4.1 理想射程 8-18 格） ───
    private const float ShootMinDist = 8f;
    private const float ShootMaxDist = 18f;
    private const float ReloadKeepAwayDist = 10f;

    private static readonly System.Random _rng = new();
    private readonly int _depth;
    private bool _fleeDecided;
    private bool _fleeChosen;

    // ─── 投降（P3） ───
    private bool _surrendered;
    private bool _surrenderRolled;

    // ─── 近战迂回走位（P3） ───
    private float _strafeTimer;
    private float _strafeDir = 1f;

    /// <summary>是否已投降（搜身菜单与 hover 提示用）</summary>
    public bool IsSurrendered => _surrendered;

    public RaiderBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = true;
        FleeHealthPercent = 0.25f;
        InvestigateLastPos = true;

        try { _depth = WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : 0; }
        catch { _depth = 0; }

        // 射击伤害系数：深层精锐 0.6-0.8（§7 风险2 平衡，避免一枪爆头秒杀的挫败感）
        Combat.GunDamageMultiplier = _depth >= 3
            ? 0.6f + (float)_rng.NextDouble() * 0.2f
            : 0.75f;
    }

    // 掠袭者调查更执着：最大调查10s（默认8s）
    protected override float InvestigateMaxTime => 10f;

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.Wander);
    }

    /// <summary>
    /// 接敌吼叫 + 警报扩散（§4.1）：进入 Chase 时广播 25 格内同类同步警觉。
    /// 吼叫台词由基类 ChangeState 的 "chase" 事件承担。
    /// </summary>
    protected override void ChangeState(NpcState newState)
    {
        var wasChase = State == NpcState.Chase;
        base.ChangeState(newState);
        if (newState == NpcState.Chase && !wasChase)
        {
            var ctrl = NpcTargeting.FindController(NpcBody);
            if (ctrl != null)
                NpcTargeting.BroadcastAlert(ctrl, Senses.LastKnownPlayerPos, 25f);
        }
    }

    /// <summary>
    /// 分层撤离（§4.1）：血量&lt;25% 按层概率逃跑（深层老兵概率降低）；
    /// 弹尽且近战劣势（玩家血量明显高于自己）也撤离。
    /// </summary>
    protected override bool ShouldFlee()
    {
        var fitness = NpcHealthState.GetCombatFitness(NpcBody);
        if (!_fleeDecided && fitness < FleeHealthPercent)
        {
            _fleeDecided = true;
            _fleeChosen = _rng.NextDouble() < (_depth >= 3 ? 0.35 : 0.7);
        }
        if (_fleeChosen && fitness < FleeHealthPercent)
            return true;

        if (Combat.OutOfAmmo)
        {
            var player = Senses.CurrentPlayerBody;
            if (player != null && player.alive &&
                NpcHealthState.GetCombatFitness(player) > fitness * 1.3f)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 持枪型不进入近战 Attack 状态（避免贴脸站桩），射程带管理全在 Chase 中；
    /// 近战型/弹尽后走基类默认转换。投降判定优先于一切战斗转换（P3）。
    /// </summary>
    protected override void UpdateStateTransitions(float dt)
    {
        if (HandleSurrender()) return;
        base.UpdateStateTransitions(dt);
        if (State == NpcState.Attack && Combat.HasUsableGun())
            ChangeState(NpcState.Chase);
    }

    /// <summary>
    /// 投降（P3 §4.1）：血量&lt;20% 概率投降丢武器（深层老兵不投降）；
    /// 投降期间原地不动不反抗；玩家走远 &gt;15 格重新敌对（追砍背刺目标）。
    /// 返回 true=投降状态生效中（跳过战斗转换）。
    /// </summary>
    private bool HandleSurrender()
    {
        if (_surrendered)
        {
            var player = Senses.CurrentPlayerBody;
            if (player == null || !player.alive ||
                Vector2.Distance(NpcBody.transform.position, player.transform.position) > 15f)
            {
                _surrendered = false; // 玩家离开：重新敌对
                return false;
            }
            return true;
        }

        if (_surrenderRolled) return false;
        if (!NpcHealthState.Capture(NpcBody).ShouldSurrender) return false;


        _surrenderRolled = true;
        if (_depth >= 3 || _rng.NextDouble() >= 0.15) return false; // 深层老兵不投降

        _surrendered = true;
        if (NpcBody.HoldingItem(0)) NpcBody.DropItem(0); // 丢下武器
        ChangeState(NpcState.Idle);
        Dialogue.OnEvent("surrender");
        return true;
    }

    /// <summary>搜刮游荡：保留原 Hunter 逻辑（50% 概率朝玩家方向游荡 8-15 格）。投降时原地不动。</summary>
    protected override void TickDefaultState(float dt)
    {
        if (_surrendered)
        {
            HasMoveTarget = false;
            NpcBody.moveDir = Vector2.zero;
            var player = Senses.CurrentPlayerBody;
            if (player != null) FaceTarget(player.transform.position);
            return;
        }

        if (TryFightAnimalThreat()) return;

        if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
        {
            var player = Senses.CurrentPlayerBody;
            if (player != null && UnityEngine.Random.value < 0.5f)
            {
                var dir = ((Vector2)player.transform.position - (Vector2)NpcBody.transform.position).normalized;
                SetMoveTarget((Vector2)NpcBody.transform.position + dir * UnityEngine.Random.Range(8f, 15f));
            }
            else
            {
                SetMoveTarget(RandomPointAroundAnchor());
            }
        }
    }

    /// <summary>
    /// 持枪型射程带保持（§4.1）：过近后撤、过远逼近、带内停步点射；
    /// LOS 断则逼近最后目击点；换弹窗口边退边走（§3.2 反制时机可读）。
    /// 移动统一走 SetMoveTarget → FollowPath → NpcMotor（v2 不变量），不旁路写 moveDir。
    /// </summary>
    protected override void TickChaseShared(float dt)
    {
        if (TryFightAnimalThreat()) return;

        var player = Senses.CurrentPlayerBody;
        if (player == null || !player.alive || !Combat.HasUsableGun())
        {
            TickMeleeChase(dt, player);
            return;
        }

        // 换弹窗口台词（玩家可读的反制时机）
        if (Combat.ReloadStarted)
        {
            Combat.ClearReloadStarted();
            Dialogue.OnEvent("reload");
        }

        var npcPos = (Vector2)NpcBody.transform.position;
        var playerPos = (Vector2)player.transform.position;
        var dist = Vector2.Distance(npcPos, playerPos);

        // LOS 断：逼近最后目击点（§4.1）
        if (!Senses.CanSeePlayer)
        {
            SetMoveTarget(Senses.LastKnownPlayerPos);
            return;
        }

        FaceTarget(playerPos);

        // 换弹窗口：边退边走
        if (Combat.IsReloading)
        {
            if (dist < ReloadKeepAwayDist)
            {
                var awayDir = (npcPos - playerPos).normalized;
                if (awayDir == Vector2.zero) awayDir = Vector2.right;
                SetMoveTarget(npcPos + awayDir * 6f);
            }
            else
            {
                HasMoveTarget = false;
            }
            return;
        }

        if (dist < ShootMinDist)
        {
            // 过近后撤
            var awayDir = (npcPos - playerPos).normalized;
            if (awayDir == Vector2.zero) awayDir = Vector2.right;
            SetMoveTarget(npcPos + awayDir * (ShootMinDist - dist + 3f));
        }
        else if (dist > ShootMaxDist)
        {
            // 过远逼近
            SetMoveTarget(playerPos);
        }
        else
        {
            // 带内停步点射（TryShoot 内部管理点射节奏/弹药/换弹）
            HasMoveTarget = false;
            var targetSpeed = player.rb != null ? player.rb.velocity.magnitude : 0f;
            Combat.TryShoot(playerPos, targetSpeed);
        }
    }

    /// <summary>
    /// 近战追击 + 迂回走位（P3）：接近过程中横向偏移包抄（2-4s 换向），
    /// 避免"直线冲脸变靶子"；贴脸/无视线回退基类逻辑。
    /// </summary>
    private void TickMeleeChase(float dt, Body? player)
    {
        if (player == null || !player.alive || !Senses.CanSeePlayer)
        {
            base.TickChaseShared(dt);
            return;
        }

        var npcPos = (Vector2)NpcBody.transform.position;
        var playerPos = (Vector2)player.transform.position;
        var dist = Vector2.Distance(npcPos, playerPos);

        // 贴脸直接打（基类 Chase 攻击块处理）
        if (dist <= Definition.AttackRange + 1f)
        {
            base.TickChaseShared(dt);
            return;
        }

        _strafeTimer -= dt;
        if (_strafeTimer <= 0f)
        {
            _strafeTimer = 2f + (float)_rng.NextDouble() * 2f;
            _strafeDir = -_strafeDir;
        }

        var dir = (playerPos - npcPos).normalized;
        var perp = new Vector2(-dir.y, dir.x) * (_strafeDir * 2.5f);
        SetMoveTarget(playerPos + perp);
        FaceTarget(playerPos);
    }

    /// <summary>
    /// 动物反击（§4.3）：玩家不可见时，近身动物为当前目标。
    /// 近战范围内 TryAttackAnimal；持枪型在射程带内直接射击（TurretScript.Shoot 的
    /// animalDamage 分支，TurretScript.cs:153-158）。
    /// </summary>
    private bool TryFightAnimalThreat()
    {
        if (Senses.CanSeePlayer) return false; // 玩家主目标优先
        var threat = Senses.CurrentAnimalThreat;
        if (threat == null) return false;

        var npcPos = (Vector2)NpcBody.transform.position;
        var threatPos = (Vector2)threat.transform.position;
        var dist = Vector2.Distance(npcPos, threatPos);
        FaceTarget(threatPos);

        if (dist <= Definition.AttackRange)
        {
            HasMoveTarget = false;
            Combat.TryAttackAnimal(threat);
        }
        else if (Combat.HasUsableGun() && dist <= ShootMaxDist)
        {
            HasMoveTarget = false;
            Combat.TryShoot(threatPos);
        }
        else
        {
            SetMoveTarget(threatPos);
        }
        return true;
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.3f,
        NpcState.Flee => 1.6f,
        NpcState.Wander => 0.7f,
        _ => 1f,
    };
}
