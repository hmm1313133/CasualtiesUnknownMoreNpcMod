using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// NPC感知系统：玩家检测、视线判定、记忆系统。
/// 参考游戏原生 SpiderHandler 的检测模式（OverlapCircle + Linecast）。
/// </summary>
public sealed class NpcSenses
{
    private readonly Body _npcBody;
    private readonly float _detectionRange;
    private readonly float _loseSightTime;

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

    private Body? _playerBody;

    private static Body? GetPlayerBody() => PlayerCamera.main != null ? PlayerCamera.main.body : null;

    public NpcSenses(Body npcBody, float detectionRange, float loseSightTime = 8f)
    {
        _npcBody = npcBody;
        _detectionRange = detectionRange;
        _loseSightTime = loseSightTime;
    }

    /// <summary>
    /// 每帧更新感知。返回当前玩家Body（如果可见）。
    /// </summary>
    public Body? Tick(float dt)
    {
        _playerBody = GetPlayerBody();
        TimeSinceLastSeen += dt;

        if (_playerBody == null || !_playerBody.alive)
        {
            CanSeePlayer = false;
            return null;
        }

        var npcPos = (Vector2)_npcBody.transform.position;
        var playerPos = (Vector2)_playerBody.transform.position;
        DistanceToPlayer = Vector2.Distance(npcPos, playerPos);

        // 距离检测
        if (DistanceToPlayer > _detectionRange)
        {
            CanSeePlayer = false;
            return null;
        }

        // 视线检测：Ground层无遮挡
        var hasLOS = NpcPathfinder.HasLineOfSight(npcPos, playerPos);

        if (hasLOS)
        {
            CanSeePlayer = true;
            LastKnownPlayerPos = playerPos;
            TimeSinceLastSeen = 0f;
            return _playerBody;
        }

        CanSeePlayer = false;
        return null;
    }

    /// <summary>
    /// 强制设置已知玩家位置（例如被攻击时）。
    /// </summary>
    public void AlertTo(Vector2 pos)
    {
        LastKnownPlayerPos = pos;
        TimeSinceLastSeen = 0f;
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

    public bool CanAttack => _cooldownTimer <= 0f;

    public NpcCombatHandler(Body npcBody, float attackRange, float attackDamage, float attackCooldown = 1f)
    {
        _npcBody = npcBody;
        _attackRange = attackRange;
        _attackDamage = attackDamage;
        _attackCooldown = attackCooldown;
    }

    /// <summary>
    /// 每帧更新冷却。
    /// </summary>
    public void Tick(float dt)
    {
        if (_cooldownTimer > 0f)
            _cooldownTimer -= dt;
    }

    /// <summary>
    /// 尝试攻击目标Body。如果目标在攻击范围内且冷却完成，调用原生Attack()。
    /// 
    /// 原生Attack()只检测BlockGround和BuildingEntity碰撞，不检测Body limb。
    /// 因此NPC攻击玩家时，原生Attack负责动画/音效/朝向，伤害由本方法直接施加到玩家limb。
    /// </summary>
    public bool TryAttack(Body target)
    {
        if (!CanAttack || target == null || !target.alive) return false;

        var dist = Vector2.Distance(_npcBody.transform.position, target.transform.position);
        if (dist > _attackRange) return false;

        var npcPos = (Vector2)_npcBody.transform.position;
        var clampedY = Mathf.Clamp(target.transform.position.y, npcPos.y - 1.5f, npcPos.y + 1.5f);
        _npcBody.targetLookPos = new Vector3(target.transform.position.x, clampedY, 0f);

        _cooldownTimer = _attackCooldown;

        // 使用原生Attack() - 播放动画/音效/朝向/击中方块
        var atk = new AttackInfo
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

        try
        {
            _npcBody.Attack(atk, 0);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcCombat] Attack anim failed: {ex.Message}");
        }

        // 直接对目标limb造成伤害（原生Attack不检测Body limb碰撞）
        try
        {
            DamageTargetLimbs(target, atk);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcCombat] DamageTargetLimbs failed: {ex.Message}");
        }

        return true;
    }

    /// <summary>
    /// 通过射线检测命中目标的limb并造成伤害。
    /// 逻辑与NpcEntityPatches.Body_Attack_Patch一致（玩家攻击NPC的镜像实现）。
    /// </summary>
    private void DamageTargetLimbs(Body target, AttackInfo atk)
    {
        var origin = (Vector2)_npcBody.limbs[1].transform.position;
        var dir = ((Vector2)_npcBody.targetLookPos - origin).normalized;
        if (dir == Vector2.zero) return;

        var hits = Physics2D.RaycastAll(origin, dir, atk.distance);
        foreach (var hit in hits)
        {
            if (hit.transform == _npcBody.transform) continue;
            if (!Utils.GetBody(hit.transform.gameObject, out var hitBody)) continue;
            if (hitBody != target) continue;
            if (!hitBody.alive) continue;

            var limb = Body.LimbFromObject(hit.transform.gameObject, hit.point);
            if (limb == null) continue;

            var armor = limb.GetArmorReduction();
            limb.DamageWearables(0.4f);
            limb.skinHealth -= atk.damage * 0.6f / armor;
            limb.muscleHealth -= atk.damage * 0.6f / armor;
            limb.pain += atk.damage * 0.4f / armor;
            limb.bleedAmount += atk.damage * 0.15f / armor;
            hitBody.adrenaline += 50f;
            target.Ragdoll();

            Sound.Play("gore3", target.transform.position);
            break;
        }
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
    /// </summary>
    public void Tick(float dt)
    {
        var talker = GetTalker();
        if (talker == null) return;

        _idleTalkTimer += dt;
        if (_idleTalkTimer >= _nextIdleTalkTime)
        {
            _idleTalkTimer = 0f;
            _nextIdleTalkTime = UnityEngine.Random.Range(20f, 45f);
            Say("idle");
        }
    }

    /// <summary>
    /// 触发事件对话。同一事件不会重复触发。
    /// </summary>
    public void OnEvent(string eventType)
    {
        var talker = GetTalker();
        if (talker == null) return;

        // 某些事件可以重复触发（攻击、受伤），其他事件只触发一次
        var repeatable = eventType is "attack" or "hit" or "alert";
        if (!repeatable && _spokenEvents.Contains(eventType)) return;
        _spokenEvents.Add(eventType);

        Say(eventType);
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
