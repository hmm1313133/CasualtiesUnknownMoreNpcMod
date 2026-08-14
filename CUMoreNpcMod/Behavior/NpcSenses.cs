using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// NPC感知系统：玩家检测、视线判定、记忆系统 + 实体目标泛化（NPC_REDESIGN §3.1）。
/// 参考游戏原生 SpiderHandler 的检测模式（OverlapCircle + Linecast）。
///
/// 泛化内容：
/// - 动物扫描：0.25s 节流 OverlapCircleAll（Descriptor/Body/Limb 层，与 TurretScript.Shoot:129
///   可命中动物的层一致，排除 Ground 避免命中 tilemap 复合碰撞体），
///   过滤 BuildingEntity.animal 且 health>=0.5f（存活阈值与 BuildingEntity.Update:83 一致）。
/// - 敌对 NPC 扫描：NpcController.Instances 中 Hostile 个体（Friendly 护卫用）。
/// - 阵营威胁裁决：Hostile=玩家主目标+动物近身反击；Friendly=威胁玩家/自身的动物与敌对NPC。
/// </summary>
public sealed class NpcSenses
{
    private readonly Body _npcBody;
    private readonly float _detectionRange;
    private readonly float _loseSightTime;
    private readonly NpcFaction _faction;

    /// <summary>是否当前能看到玩家</summary>
    public bool CanSeePlayer { get; private set; }

    /// <summary>玩家上次被看到的位置</summary>
    public Vector2 LastKnownPlayerPos { get; private set; }

    /// <summary>距离上次看到玩家的时间</summary>
    public float TimeSinceLastSeen { get; private set; }

    /// <summary>是否记得玩家位置（仍在搜索中）</summary>
    public bool HasMemory => TimeSinceLastSeen < _loseSightTime;

    /// <summary>到玩家的距离</summary>
    public float DistanceToPlayer { get; private set; } = float.MaxValue;

    // ─── 实体目标泛化 ───

    /// <summary>视野内存活动物（0.25s 节流刷新，均通过 LOS 校验）</summary>
    public IReadOnlyList<BuildingEntity> VisibleAnimals => _visibleAnimals;

    /// <summary>
    /// 当前动物威胁。Hostile：近身（≤3格）动物=被攻击反击目标；
    /// Friendly：距玩家或自身 ≤8格 的动物=正在攻击的威胁（蜘蛛对任何 Body 均敌对，
    /// 见 SpiderHandler.cs:151 的无差别 Body/Limb 索敌）。
    /// </summary>
    public BuildingEntity? CurrentAnimalThreat { get; private set; }

    /// <summary>当前可视敌对 NPC（仅 Friendly 阵营解析，用于护卫玩家反击 Raider）</summary>
    public NpcController? CurrentHostileNpc { get; private set; }

    /// <summary>动物威胁记忆位置（威胁丢失视线后供追击/调查）</summary>
    public Vector2 LastKnownThreatPos { get; private set; }

    /// <summary>距上次看到威胁目标的时间</summary>
    public float TimeSinceThreatSeen { get; private set; }

    /// <summary>是否记得威胁位置</summary>
    public bool HasThreatMemory => TimeSinceThreatSeen < _loseSightTime;

    // 动物扫描层：与 TurretScript.Shoot 的 RaycastAll 层一致（Ground/Body/Limb/Descriptor）
    // 排除 Ground——动物宿主碰撞体必在其余三层之一（否则原生枪械也打不到动物）。
    private static int _animalMask = -1;
    private static int AnimalMask => _animalMask != -1 ? _animalMask
        : (_animalMask = LayerMask.GetMask("Descriptor", "Body", "Limb"));

    /// <summary>动物/威胁扫描层掩码（供 CompanionBehavior 守夜扫描复用，§6.1）。</summary>
    internal static int AnimalThreatMask => AnimalMask;

    private const float AnimalScanInterval = 0.25f;   // §7 性能：不可每帧
    private const float FriendlyThreatRadius = 8f;    // 动物距玩家/自身 ≤8格 = 威胁
    private const float HostileRetaliateRange = 3f;   // 动物近身 ≤3格 = 被攻击，反击

    private readonly List<BuildingEntity> _visibleAnimals = new();
    private float _animalScanTimer;

    // CurrentTarget 缓存（避免每帧分配包装对象）
    private PlayerTarget? _playerTarget;
    private AnimalTarget? _animalThreatTarget;
    private NpcTarget? _hostileNpcTarget;

    /// <summary>
    /// 阵营裁决后的当前交战目标：
    /// Hostile——玩家可见则玩家（主目标），否则近身动物（反击）；
    /// Friendly——动物威胁优先，其次可视敌对 NPC。
    /// </summary>
    public ITarget? CurrentTarget
    {
        get
        {
            if (_faction == NpcFaction.Friendly)
                return (ITarget?)_animalThreatTarget ?? _hostileNpcTarget;
            if (CanSeePlayer && _playerTarget != null) return _playerTarget;
            return _animalThreatTarget;
        }
    }

    private Body? _playerBody;
    private readonly List<Body> _alivePlayers = new();

    /// <summary>本次感知更新选中的联机玩家目标；不可见时为 null。</summary>
    public Body? CurrentPlayerBody => _playerBody;

    private static Body? GetPlayerBody() => PlayerCamera.main != null ? PlayerCamera.main.body : null;

    public NpcSenses(Body npcBody, float detectionRange, NpcFaction faction = NpcFaction.Hostile, float loseSightTime = 8f)
    {
        _npcBody = npcBody;
        _detectionRange = detectionRange;
        _faction = faction;
        _loseSightTime = loseSightTime;
    }

    /// <summary>
    /// 每帧更新感知。返回当前玩家Body（如果可见）。
    /// </summary>
    public Body? Tick(float dt)
    {
        var npcPos = (Vector2)_npcBody.transform.position;

        // ── 实体扫描（0.25s 节流） ──
        _animalScanTimer += dt;
        TimeSinceThreatSeen += dt;
        if (_animalScanTimer >= AnimalScanInterval)
        {
            _animalScanTimer = 0f;
            ScanEntities(npcPos);
        }

        // ── 玩家检测：联机时从全部存活玩家中选择最近可见目标 ──
        TimeSinceLastSeen += dt;
        NpcKrokMpCompat.CaptureAlivePlayerBodies(_alivePlayers);
        Body? selected = null;
        var selectedDistance = float.MaxValue;
        for (var i = 0; i < _alivePlayers.Count; i++)
        {
            var candidate = _alivePlayers[i];
            if (candidate == null || !candidate.alive || candidate == _npcBody) continue;
            var candidatePos = (Vector2)candidate.transform.position;
            var distance = Vector2.Distance(npcPos, candidatePos);
            if (distance > _detectionRange || distance >= selectedDistance) continue;
            if (!NpcPathfinder.HasLineOfSight(npcPos, candidatePos)) continue;
            selected = candidate;
            selectedDistance = distance;
        }

        if (selected == null)
        {
            _playerBody = null;
            CanSeePlayer = false;
            DistanceToPlayer = float.MaxValue;
            return null;
        }

        if (_playerBody != selected)
            _playerTarget = new PlayerTarget(selected);
        _playerBody = selected;
        DistanceToPlayer = selectedDistance;
        CanSeePlayer = true;
        LastKnownPlayerPos = selected.transform.position;
        TimeSinceLastSeen = 0f;
        return selected;
    }

    /// <summary>
    /// 节流扫描动物与敌对 NPC，并按阵营规则裁决威胁目标。
    /// </summary>
    private void ScanEntities(Vector2 npcPos)
    {
        // ── 动物扫描 ──
        _visibleAnimals.Clear();
        var hits = Physics2D.OverlapCircleAll(npcPos, _detectionRange, AnimalMask);
        foreach (var hit in hits)
        {
            if (hit.GetComponentInParent<TraderScript>() != null) continue;
            if (!hit.TryGetComponent<BuildingEntity>(out var b)) continue;
            if (!b.animal || b.health < 0.5f) continue; // 死亡阈值 BuildingEntity.Update:83
            if (!NpcPathfinder.HasLineOfSight(npcPos, (Vector2)b.transform.position)) continue;
            _visibleAnimals.Add(b);
        }

        // ── 威胁裁决 ──
        BuildingEntity? threat = NpcAnimalAwareness.GetRecentAttacker(_npcBody);
        var threatDist = threat != null
            ? Vector2.Distance(npcPos, (Vector2)threat.transform.position)
            : float.MaxValue;
        var player = GetPlayerBody();

        if (_faction == NpcFaction.Friendly)
        {
            // Friendly：动物距玩家或自身 ≤8格 = 正在攻击的威胁
            var playerPos = player != null && player.alive ? (Vector2)player.transform.position : (Vector2?)null;
            foreach (var a in _visibleAnimals)
            {
                var aPos = (Vector2)a.transform.position;
                var dSelf = Vector2.Distance(npcPos, aPos);
                var dPlayer = playerPos.HasValue ? Vector2.Distance(playerPos.Value, aPos) : float.MaxValue;
                var proactive = NpcAnimalAwareness.IsProactivelyHostile(a);
                if (!proactive && dSelf > FriendlyThreatRadius && dPlayer > FriendlyThreatRadius) continue;
                var d = Mathf.Min(dSelf, dPlayer);
                if (d < threatDist || NpcAnimalAwareness.Classify(a) == NpcAnimalKind.ElderThornback)
                {
                    threatDist = d;
                    threat = a;
                }
            }

            // Friendly：可视敌对 NPC（护卫反击 Raider）
            CurrentHostileNpc = null;
            var hostileDist = float.MaxValue;
            foreach (var ctrl in NpcController.Instances)
            {
                if (!ctrl.IsAlive || ctrl.Body == _npcBody) continue;
                if (ctrl.Definition.Faction != NpcFaction.Hostile) continue;
                var d = Vector2.Distance(npcPos, (Vector2)ctrl.Body.transform.position);
                if (d > _detectionRange) continue;
                if (!NpcPathfinder.HasLineOfSight(npcPos, (Vector2)ctrl.Body.transform.position)) continue;
                if (d < hostileDist) { hostileDist = d; CurrentHostileNpc = ctrl; }
            }
        }
        else
        {
            // 非友好阵营：主动应对明确敌对生物；其他动物仅在近身或实际攻击后反击。
            foreach (var a in _visibleAnimals)
            {
                var d = Vector2.Distance(npcPos, (Vector2)a.transform.position);
                if (!NpcAnimalAwareness.IsProactivelyHostile(a) && d > HostileRetaliateRange) continue;
                if (d < threatDist || NpcAnimalAwareness.Classify(a) == NpcAnimalKind.ElderThornback)
                {
                    threatDist = d;
                    threat = a;
                }
            }
        }

        // 更新威胁记忆与缓存包装
        if (threat != null)
        {
            LastKnownThreatPos = threat.transform.position;
            TimeSinceThreatSeen = 0f;
            if (_animalThreatTarget == null || _animalThreatTarget.Animal != threat)
                _animalThreatTarget = new AnimalTarget(threat);
        }
        else
        {
            _animalThreatTarget = null;
        }
        CurrentAnimalThreat = threat;

        _hostileNpcTarget = CurrentHostileNpc != null
            ? (_hostileNpcTarget != null && _hostileNpcTarget.Controller == CurrentHostileNpc
                ? _hostileNpcTarget : new NpcTarget(CurrentHostileNpc))
            : null;
    }

    /// <summary>
    /// 强制设置已知玩家位置（例如被攻击时）。
    /// </summary>
    public void AlertTo(Vector2 pos)
    {
        LastKnownPlayerPos = pos;
        TimeSinceLastSeen = 0f;
    }

    /// <summary>
    /// 强制设置威胁目标位置（被动物/NPC攻击时）。
    /// </summary>
    public void AlertThreat(Vector2 pos)
    {
        LastKnownThreatPos = pos;
        TimeSinceThreatSeen = 0f;
    }
}

/// <summary>
/// NPC战斗处理器：使用游戏原生 Body.Attack() + AttackInfo 进行近战攻击。
/// 原生Attack()自动处理：攻击动画(ArmsSwing)、音效、朝向切换(SwitchDir)、射线命中检测、伤害计算。
/// </summary>
public sealed class NpcCombatHandler
{
    private readonly Body _npcBody;
    private readonly float _attackRange;
    private readonly float _attackDamage;
    private readonly float _attackCooldown;
    private float _cooldownTimer;

    // ─── 远程射击状态（NPC_REDESIGN §3.2） ───
    private static readonly System.Random _shootRng = new();
    private float _shootCooldown;          // 单发间隔
    private int _burstLeft;                // 当前点射剩余发数
    private float _burstPauseTimer;        // 点射间停火
    private int _reserveMags;              // 备用弹匣（总携弹 2-3 个）
    private bool _reloading;
    private float _reloadTimer;
    private float _recoil;                 // 连续射击后坐递增
    private bool _outOfAmmo;               // 弹尽 -> 永久近战

    public const float ShootRange = 18f;
    private const float ShootInterval = 0.3f;     // 单发间隔
    private const float ReloadTime = 2.5f;        // 换弹窗口（留给玩家的反制时机）
    private const float SelfMuzzleOffset = 1.2f;  // 枪口前移到自身碰撞体外（半宽0.9）

    /// <summary>射击伤害系数（打玩家，深层精锐 0.6-0.8，见 §7 风险2）。由行为层按层深设置。</summary>
    public float GunDamageMultiplier { get; set; } = 0.7f;

    /// <summary>本次换弹窗口开始事件（供行为层播台词，读后清零）</summary>
    public bool ReloadStarted { get; private set; }

    /// <summary>是否处于换弹窗口（停止开火，行为层可读做边退边走）</summary>
    public bool IsReloading => _reloading;

    /// <summary>弹尽（永久转近战）</summary>
    public bool OutOfAmmo => _outOfAmmo;

    /// <summary>存档捕获：备用弹匣数 + 弹尽标记（NpcSaveService 用）。</summary>
    internal (int ReserveMags, bool OutOfAmmo) CaptureAmmoState() => (_reserveMags, _outOfAmmo);

    /// <summary>存档恢复：回写备用弹匣数与弹尽标记（NpcSaveService 用）。</summary>
    internal void RestoreAmmoState(int reserveMags, bool outOfAmmo)
    {
        _reserveMags = Mathf.Max(0, reserveMags);
        _outOfAmmo = outOfAmmo;
    }

    public bool CanAttack => _cooldownTimer <= 0f && _npcBody.attackCooldown <= 0f;

    /// <summary>攻击范围（供行为层射程判定）</summary>
    public float AttackRange => _attackRange;

    public NpcCombatHandler(Body npcBody, float attackRange, float attackDamage, float attackCooldown = 1f)
    {
        _npcBody = npcBody;
        _attackRange = attackRange;
        _attackDamage = attackDamage;
        _attackCooldown = attackCooldown;
        // 携弹 2-3 个备用弹匣（§3.2 弹药模型）
        _reserveMags = 2 + _shootRng.Next(2);
        _burstLeft = 3 + _shootRng.Next(3); // 首个点射 3-5 发
    }

    /// <summary>
    /// 每帧更新冷却。
    /// </summary>
    public void Tick(float dt)
    {
        if (_cooldownTimer > 0f)
            _cooldownTimer -= dt;
        if (_shootCooldown > 0f)
            _shootCooldown -= dt;
        if (_burstPauseTimer > 0f)
            _burstPauseTimer -= dt;
        if (_recoil > 0f)
            _recoil = Mathf.Max(0f, _recoil - dt * 3f);

        // 换弹窗口结束：装满弹匣（弹药从备用弹匣来，弹匣物品本身不实例化）
        if (_reloading)
        {
            _reloadTimer -= dt;
            if (_reloadTimer <= 0f)
            {
                _reloading = false;
                var gun = GetHeldGun();
                if (gun != null)
                {
                    gun.roundsInMag = gun.magCapacity;
                    gun.hasMag = true;
                }
            }
        }
    }

    /// <summary>当前手持枪械（slot 0），无枪返回 null。</summary>
    public GunScript? GetHeldGun()
    {
        if (!_npcBody.HoldingItem(0)) return null;
        var item = _npcBody.GetItem(0);
        return item != null ? item.GetComponent<GunScript>() : null;
    }

    /// <summary>是否可远程作战（有枪且未弹尽）。</summary>
    public bool HasUsableGun() => !_outOfAmmo && GetHeldGun() != null;

    /// <summary>
    /// 尝试射击目标点（NPC_REDESIGN §3.2）。
    /// 复用 TurretScript.Shoot（public static，TurretScript.cs:127）：
    /// - ignoreBody=false 才能伤害玩家 Body（原生 GunScript.Fire 传 true 是因为单机只有玩家自己）；
    /// - 枪口取胸口+方向×1.2 前移出自身碰撞体（Shoot 的 ignoreTrans 只跳过精确 transform，
    ///   挡不住自身 limb，见 TurretScript.cs:147）；
    /// - doTinnitus=false（与原生 GunScript.Fire:284 一致）。
    /// 返回 true=本帧执行了射击或处于射击流程（换弹/点射停火中），false=无法射击。
    /// </summary>
    public bool TryShoot(Vector2 targetPos, float targetSpeed = 0f)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return false;
        if (_outOfAmmo) return false;
        var gun = GetHeldGun();
        if (gun == null) return false;
        if (_reloading) return true;          // 换弹窗口：停止开火
        if (_burstPauseTimer > 0f) return true; // 点射间停火
        if (_shootCooldown > 0f) return true;

        // 弹药检查：打空进入换弹/弹尽
        if (gun.roundsInMag <= 0)
        {
            if (_reserveMags > 0)
            {
                _reserveMags--;
                _reloading = true;
                _reloadTimer = ReloadTime;
                ReloadStarted = true; // 行为层读后清零并播台词
            }
            else
            {
                _outOfAmmo = true; // 永久转近战
                return false;
            }
            return true;
        }

        // ── 精度模型（§3.2）：散布随 距离↑/目标移速↑/自身移动↑/连射后坐↑ 增大 ──
        if (_npcBody.limbs == null || _npcBody.limbs.Length == 0) return false;
        var muzzleLimb = _npcBody.limbs.Length > 1 ? _npcBody.limbs[1] : _npcBody.limbs[0];
        if (muzzleLimb == null) return false;
        var muzzle = (Vector2)muzzleLimb.transform.position; // 优先胸口，异常体型回退首个肢体
        var toTarget = targetPos - muzzle;
        var dist = toTarget.magnitude;
        if (dist < 0.1f) return false;
        var dirNorm = toTarget / dist;

        var selfMoving = _npcBody.rb != null && _npcBody.rb.velocity.sqrMagnitude > 1f;
        var spreadDeg = 2f + dist * 0.15f + targetSpeed * 0.8f + (selfMoving ? 2f : 0f) + _recoil * 1.5f;
        var angle = ((float)_shootRng.NextDouble() * 2f - 1f) * spreadDeg;
        var dir = (Vector2)(Quaternion.Euler(0f, 0f, angle) * dirNorm);

        // 枪口前移出自身碰撞体（碰撞体半宽0.9）
        var firePos = muzzle + dirNorm * SelfMuzzleOffset;

        // 友好 NPC 使用实际散布方向做开火前检查。玩家或其他友好 NPC 位于弹道上时
        // 暂停本次射击且不消耗弹药；敌对 NPC/动物先被命中时则可安全开火。
        if (!HasSafeFriendlyLineOfFire(firePos, dir))
            return true;

        // ── 发射 ──
        gun.roundsInMag--;
        var item = _npcBody.GetItem(0);
        if (item != null)
            item.condition -= gun.conditionLossPerShot * 0.01f; // 与原生 Fire:263 一致

        var targetBody = FindShotTarget(firePos, dir);
        var damageBefore = NpcDamageBridge.CaptureNativeDamage(targetBody);
        Patches.NpcNativeSuppressor.BeginNpcAttack();
        try
        {
            TurretScript.Shoot(new FireInfo
            {
                pos = firePos,
                dir = dir,
                ignoreTrans = _npcBody.transform,
                ignoreBody = false,
                doTinnitus = false,
                structureDamage = gun.structureDamage,
                animalDamage = gun.animalDamage,
                forceHead = false, // §7 风险2：爆头由射线自然命中决定
                playerDamageMultiplier = GunDamageMultiplier,
            });
        }
        finally
        {
            Patches.NpcNativeSuppressor.EndNpcAttack();
        }

        if (targetBody != null)
            NpcDamageBridge.CompleteNativeDamage(_npcBody, targetBody, damageBefore, "gunshot");

        if (gun.fireSound != null)
            Sound.Play(gun.fireSound, firePos, twoDimensional: false, pitchShift: false);

        // ── 点射节奏：3-5 发停 0.8-1.5s；后坐递增 ──
        _recoil += 1f;
        _shootCooldown = ShootInterval;
        _burstLeft--;
        if (_burstLeft <= 0)
        {
            _burstLeft = 3 + _shootRng.Next(3);
            _burstPauseTimer = 0.8f + (float)_shootRng.NextDouble() * 0.7f;
        }

        return true;
    }

    private bool HasSafeFriendlyLineOfFire(Vector2 origin, Vector2 direction)
    {
        var shooter = _npcBody.GetComponent<NpcController>();
        if (shooter == null || shooter.Definition.Faction != NpcFaction.Friendly)
            return true;

        foreach (var hit in Physics2D.RaycastAll(origin, direction, 200f,
                     LayerMask.GetMask("Ground", "Body", "Limb", "Descriptor")))
        {
            if (hit.transform == _npcBody.transform) continue;
            if (hit.collider != null && hit.collider.gameObject.layer == 6)
                return true;

            if (Utils.GetBody(hit.transform.gameObject, out var body) && body != _npcBody)
            {
                var targetNpc = body.GetComponent<NpcController>();
                return targetNpc != null && targetNpc.Definition.Faction == NpcFaction.Hostile;
            }

            // 动物或其他可命中的实体位于友军之前，子弹不会继续伤到后方玩家。
            if (hit.transform.GetComponentInParent<BuildingEntity>() is { animal: true })
                return true;
        }
        return true;
    }

    private Body? FindShotTarget(Vector2 origin, Vector2 direction)
    {
        foreach (var hit in Physics2D.RaycastAll(origin, direction, 200f,
                     LayerMask.GetMask("Ground", "Body", "Limb", "Descriptor")))
        {
            if (hit.transform == _npcBody.transform) continue;
            if (hit.collider != null && hit.collider.gameObject.layer == 6) break;
            if (Utils.GetBody(hit.transform.gameObject, out var body) && body != _npcBody)
                return body;
        }
        return null;
    }

    /// <summary>清零换弹开始事件（行为层播完台词后调用）。</summary>
    public void ClearReloadStarted() => ReloadStarted = false;

    private static Body? _recordingBody;
    private static AttackInfo? _recordedAttack;

    public static void RecordNativeAttack(Body body, AttackInfo attack)
    {
        if (body == _recordingBody)
            _recordedAttack = attack;
    }

    /// <summary>
    /// 使用游戏原生手持物品入口发起攻击。近战武器的 AttackInfo 由 ItemInfo.useAction
    /// 在 Body.UseItemInHand 中生成；徒手时才使用 NPC 目录基础伤害。
    /// </summary>
    public bool TryAttack(Body target)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return false;
        if (!CanAttack || target == null || !target.alive || !NpcHealthState.Capture(_npcBody).CanFight) return false;

        var dist = Vector2.Distance(_npcBody.transform.position, target.transform.position);
        if (dist > _attackRange) return false;

        var npcPos = (Vector2)_npcBody.transform.position;
        var clampedY = Mathf.Clamp(target.transform.position.y, npcPos.y - 1.5f, npcPos.y + 1.5f);
        _npcBody.targetLookPos = new Vector3(target.transform.position.x, clampedY, 0f);

        var damageBefore = NpcDamageBridge.CaptureNativeDamage(target);
        var atk = TryUseHeldMeleeWeapon() ?? CreateUnarmedAttack();
        if (atk.unarmed)
            RunNativeAttack(atk);

        _cooldownTimer = atk.unarmed ? _attackCooldown : 0f;

        try
        {
            if (!NpcDamageBridge.CompleteNativeDamage(_npcBody, target, damageBefore, "melee"))
                NpcDamageBridge.TryApplyMeleeHit(_npcBody, target, atk);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcCombat] melee damage failed: {ex.Message}");
        }

        return true;
    }

    private AttackInfo? TryUseHeldMeleeWeapon()
    {
        if (!_npcBody.HoldingItem(0)) return null;
        var item = _npcBody.GetItem(0);
        if (item == null || item.GetComponent<GunScript>() != null || item.Stats == null
            || !item.Stats.usable || !item.Stats.usableWithLMB)
            return null;

        _npcBody.handSlot = 0;
        _recordingBody = _npcBody;
        _recordedAttack = null;
        try
        {
            _npcBody.UseItemInHand();
            return _recordedAttack;
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcCombat] Native held-item attack failed: {ex.Message}");
            return null;
        }
        finally
        {
            _recordingBody = null;
        }
    }

    private void RunNativeAttack(AttackInfo attack)
    {
        if (NpcKrokMpCompat.IsDedicatedServer) return;
        try
        {
            _npcBody.Attack(attack, 0);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcCombat] Attack anim failed: {ex.Message}");
        }
    }

    private AttackInfo CreateUnarmedAttack() => new()
    {
        damage = _attackDamage,
        structuralDamage = _attackDamage * 0.6f,
        distance = _attackRange + 1f,
        knockBack = 200f,
        cooldown = 0.3f,
        attackAnim = Resources.Load<GameObject>("ClawAnim"),
        staminaUse = 1f,
        piercing = false,
        swingSounds = new[] { "BSSwing1", "BSSwing2", "BSSwing3", "BSSwing4" },
        volume = 0.3f,
        rotateAmount = 11.5f,
        unarmed = true,
    };

    /// <summary>
    /// 尝试近战攻击动物目标。Body.Attack 原生支持 BuildingEntity.animal；
    /// 仅在专服或原生射线未结算时使用等价桥接。
    /// </summary>
    public bool TryAttackAnimal(BuildingEntity animal)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return false;
        if (!CanAttack || !NpcTargeting.IsAnimalAlive(animal)) return false;

        var dist = Vector2.Distance(_npcBody.transform.position, animal.transform.position);
        if (dist > _attackRange) return false;

        var npcPos = (Vector2)_npcBody.transform.position;
        var clampedY = Mathf.Clamp(animal.transform.position.y, npcPos.y - 1.5f, npcPos.y + 1.5f);
        _npcBody.targetLookPos = new Vector3(animal.transform.position.x, clampedY, 0f);

        var healthBefore = animal.health;
        var atk = TryUseHeldMeleeWeapon() ?? CreateUnarmedAttack();
        if (atk.unarmed)
            RunNativeAttack(atk);
        _cooldownTimer = atk.unarmed ? _attackCooldown : 0f;

        if (NpcKrokMpCompat.IsDedicatedServer || Mathf.Approximately(healthBefore, animal.health))
        {
            Patches.NpcNativeSuppressor.BeginNpcAttack();
            try
            {
                NpcTargeting.DamageAnimal(animal, atk.damage * CalculateAttackPower(atk),
                    (Vector2)animal.transform.position);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning($"[NpcCombat] DamageAnimal failed: {ex.Message}");
            }
            finally
            {
                Patches.NpcNativeSuppressor.EndNpcAttack();
            }
        }

        return true;
    }

    private float CalculateAttackPower(AttackInfo attack)
    {
        var power = 1f;
        if (attack.physicalSwing && _npcBody.slots != null && _npcBody.slots.Length > 0)
            power = _npcBody.slots[0].armPowerMult * (1f + _npcBody.skills.STRFrom10 * 0.0334f);
        if (attack.unarmed)
            power *= _npcBody.clawDamageCurve.Evaluate(_npcBody.clawHealth);
        return Mathf.Max(0f, power);
    }


}

/// <summary>
/// NPC对话处理器：利用游戏原生 Talker 组件显示对话气泡。
/// 基于事件触发（生成、发现敌人、攻击、受伤、死亡等）。
/// </summary>
public sealed class NpcDialogueHandler
{
    private readonly Body _npcBody;
    private readonly string _npcKey;
    private Talker? _talker;
    private float _idleTalkTimer;
    private float _nextIdleTalkTime;
    private readonly HashSet<string> _spokenEvents = new();

    public NpcDialogueHandler(Body npcBody, string npcKey)
    {
        _npcBody = npcBody;
        _npcKey = npcKey;
        _nextIdleTalkTime = UnityEngine.Random.Range(15f, 35f);
    }

    /// <summary>
    /// 获取或初始化原生Talker组件。NPC克隆自玩家Body，应已自带Talker。
    /// </summary>
    private Talker? GetTalker()
    {
        if (_talker != null) return _talker;
        _talker = _npcBody.GetComponent<Talker>();
        if (_talker == null)
        {
            Plugin.Log.LogWarning($"[NpcDialogue] No Talker component on {_npcKey}, dialogue disabled.");
        }
        return _talker;
    }

    /// <summary>
    /// 每帧更新，处理空闲对话。
    /// P3：昏迷/睡眠中不说话；mindwipe 麻木后通过 IdleEventOverride 切换 "mindwiped_idle" 台词池。
    /// </summary>
    public void Tick(float dt)
    {
        var talker = GetTalker();
        if (talker == null) return;
        if (!_npcBody.conscious || _npcBody.sleeping) return;

        _idleTalkTimer += dt;
        if (_idleTalkTimer >= _nextIdleTalkTime)
        {
            _idleTalkTimer = 0f;
            _nextIdleTalkTime = UnityEngine.Random.Range(20f, 45f);
            Say(IdleEventOverride ?? "idle");
        }
    }

    /// <summary>空闲台词事件覆盖（P3：mindwipe 后伙伴切换为 "mindwiped_idle" 麻木台词池），null = 默认 "idle"。</summary>
    public string? IdleEventOverride { get; set; }

    /// <summary>
    /// 触发事件对话。同一事件不会重复触发。
    /// </summary>
    public void OnEvent(string eventType)
    {
        var talker = GetTalker();
        if (talker == null) return;

        // 某些事件可以重复触发（攻击、受伤、警觉、换弹、急救/追赶/情感相关），其他事件只触发一次
        var repeatable = eventType is "attack" or "hit" or "alert" or "reload" or "firstaid" or "needbandage" or "catchup" or "pant" or "help" or "thanks"
            or "comfort" or "hug" or "hugdirty" or "cantcarry" or "stock_bandage" or "stock_drug"
            or "trap_feet" or "trap_left" or "trap_right" or "trap_soundcannon" or "trap_turret" or "trap_gunmine"
            // P2 情感事件（§7 白名单扩展）
            or "hugcomfort" or "dontdie" or "dontdie2" or "breakdown" or "danger" or "morning" or "comforted"
            // P3：mindwipe 麻木空闲池可重复（lastwords_* 保持 once-only）
            or "mindwiped_idle"
            // P4 外围台词（§7）：grieve 边沿节流可重复；firstkill/farewell/hearttalk_1..4 保持 once-only
            or "grieve" or "lonely_together" or "safe" or "comfort_request";
        if (!repeatable && _spokenEvents.Contains(eventType)) return;
        _spokenEvents.Add(eventType);

        Say(eventType);
    }

    /// <summary>
    /// 带格式化参数的事件对话（如库存反馈"绷带我还剩 {0} 根"）。
    /// 每次均可触发（由调用方自行控制频率），不受一次性语义限制。
    /// </summary>
    public void SayFormatted(string eventType, params object[] args)
    {
        var talker = GetTalker();
        if (talker == null) return;

        var key = $"npc.{_npcKey}.talk.{eventType}";
        var text = CUMoreNpcMod.Util.I18n.TrFmt(key, args);
        if (text == key) return; // 无翻译，跳过

        try
        {
            talker.Talk(text);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcDialogue] Talk failed for {_npcKey}.{eventType}: {ex.Message}");
        }
    }

    /// <summary>
    /// 说话：通过I18n查找翻译文本，调用原生Talker.Talk()。
    /// </summary>
    private void Say(string eventType)
    {
        var talker = GetTalker();
        if (talker == null) return;

        var key = $"npc.{_npcKey}.talk.{eventType}";
        var text = CUMoreNpcMod.Util.I18n.Tr(key);
        if (text == key) return; // 无翻译，跳过

        try
        {
            talker.Talk(text);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcDialogue] Talk failed for {_npcKey}.{eventType}: {ex.Message}");
        }
    }
}
