using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC操作控制器：挂载在每个NPC的Body上，负责AI驱动、生命周期管理。
/// 参考 KrokMP 的 NetBody 机制，但完全独立实现。
/// KrokMP 存在时通过反射调用 NetBody.CreateNewNPC 实现联机兼容。
/// </summary>
public sealed class NpcController : MonoBehaviour
{
    // ─── 静态 ───
    private static GameObject? _characterPrefab;
    private static readonly List<NpcController> _instances = new();
    private static bool _krokMpChecked;
    private static MethodInfo? _krokCreateNpc;
    private static MethodInfo? _krokDestroyNpc;
    private static PropertyInfo? _krokBodyProp;

    public static IReadOnlyList<NpcController> Instances => _instances;
    public static int Count => _instances.Count;

    public static void InitializeKrokMpCompat()
    {
        if (_krokMpChecked) return;
        _krokMpChecked = true;
        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                (a.GetName().Name ?? "").IndexOf("KrokoshaCasualtiesMP", StringComparison.OrdinalIgnoreCase) >= 0);
            if (asm == null) return;
            var t = asm.GetType("KrokoshaCasualtiesMP.NetBody");
            if (t == null) return;
            _krokCreateNpc = t.GetMethod("CreateNewNPC", BindingFlags.Public | BindingFlags.Static);
            _krokDestroyNpc = t.GetMethod("DestroyNPC", BindingFlags.Public | BindingFlags.Static, null,
                new[] { t }, null);
            _krokBodyProp = t.GetProperty("body");
            Plugin.Log.LogInfo($"KrokMP NPC API: Create={_krokCreateNpc != null}, Destroy={_krokDestroyNpc != null}");
        }
        catch (Exception ex) { Plugin.Log.LogWarning($"KrokMP NPC API init failed: {ex.Message}"); }
    }

    private static void EnsurePrefab()
    {
        if (_characterPrefab != null) return;

        // 方法1: GameObject.Find("Experiment")
        var exp = GameObject.Find("Experiment");
        Plugin.Log.LogInfo($"[NpcController] GameObject.Find(\"Experiment\") => {(exp != null ? "found" : "null")}");

        // 方法2: 通过 PlayerCamera.main.body 找到玩家
        if (exp == null)
        {
            try
            {
                var pc = PlayerCamera.main;
                if (pc != null && pc.body != null)
                {
                    exp = pc.body.transform.parent?.gameObject ?? pc.body.gameObject;
                    Plugin.Log.LogInfo($"[NpcController] Found player via PlayerCamera.main.body => {exp.name}");
                }
            }
            catch (Exception ex) { Plugin.Log.LogWarning($"[NpcController] PlayerCamera lookup failed: {ex.Message}"); }
        }

        // 方法3: 搜索所有Body组件
        if (exp == null)
        {
            var bodies = UnityEngine.Object.FindObjectsOfType<Body>();
            Plugin.Log.LogInfo($"[NpcController] FindObjectsOfType<Body> => {bodies.Length} found");
            if (bodies.Length > 0)
            {
                exp = bodies[0].transform.parent?.gameObject ?? bodies[0].gameObject;
                Plugin.Log.LogInfo($"[NpcController] Using first Body found: {exp.name}");
            }
        }

        if (exp == null)
        {
            Plugin.Log.LogError("[NpcController] Cannot find Experiment/Player object! World may not be loaded.");
            return;
        }

        _characterPrefab = Instantiate(exp);
        _characterPrefab.name = "CUMoreNpc_Prefab";
        _characterPrefab.SetActive(false);

        var prefabBody = _characterPrefab.GetComponentInChildren<Body>();
        Plugin.Log.LogInfo($"[NpcController] Prefab cached. Body component: {(prefabBody != null ? "OK" : "MISSING")}, Limbs: {(prefabBody != null ? prefabBody.limbs.Length : 0)}");
    }

    public static NpcController? Create(NpcDefinition def, Vector2 pos)
    {
        Plugin.Log.LogInfo($"[NpcController] Create({def.Key}) at {pos}");
        EnsurePrefab();
        if (_characterPrefab == null)
        {
            Plugin.Log.LogError("[NpcController] Prefab is null, cannot create NPC.");
            return null;
        }

        Body? body = null;
        object? krokNetBody = null;

        // 尝试 KrokMP
        if (_krokCreateNpc != null)
        {
            Plugin.Log.LogInfo("[NpcController] KrokMP detected, calling NetBody.CreateNewNPC...");
            try
            {
                krokNetBody = _krokCreateNpc.Invoke(null, new object[] { pos, def.Key });
                Plugin.Log.LogInfo($"[NpcController] KrokMP CreateNewNPC returned: {krokNetBody != null}");
                if (krokNetBody != null && _krokBodyProp != null)
                    body = _krokBodyProp.GetValue(krokNetBody) as Body;
                Plugin.Log.LogInfo($"[NpcController] KrokMP body: {body != null}");
            }
            catch (Exception ex) { Plugin.Log.LogWarning($"[NpcController] KrokMP CreateNewNPC failed: {ex.Message}"); }
        }

        // 直接克隆
        if (body == null)
        {
            Plugin.Log.LogInfo("[NpcController] Cloning prefab directly...");
            var obj = Instantiate(_characterPrefab, Vector3.zero, Quaternion.identity);
            obj.name = $"CUNPC_{def.Key}_{Guid.NewGuid():N}".Substring(0, 36);
            obj.SetActive(true);
            body = obj.GetComponentInChildren<Body>();
            Plugin.Log.LogInfo($"[NpcController] Clone body: {body != null}");
            if (body != null) body.transform.position = pos;
        }

        if (body == null)
        {
            Plugin.Log.LogError("[NpcController] Failed to get Body from NPC clone.");
            return null;
        }

        Plugin.Log.LogInfo($"[NpcController] Adding NpcController to Body '{body.name}', limbs={body.limbs.Length}");
        var ctrl = body.gameObject.AddComponent<NpcController>();
        ctrl.InitInternal(def, body, krokNetBody);
        Plugin.Log.LogInfo($"[NpcController] NPC created successfully. Total instances: {_instances.Count}");
        return ctrl;
    }

    public static void DestroyAll()
    {
        for (var i = _instances.Count - 1; i >= 0; i--)
            _instances[i].DestroyNpc();
        _instances.Clear();
    }

    public static bool IsNpcBody(Body body) => body != null && body.GetComponent<NpcController>() != null;

    private static Body? GetPlayerBody() => PlayerCamera.main != null ? PlayerCamera.main.body : null;

    // ─── 实例 ───
    public NpcDefinition Definition { get; private set; } = null!;
    public Body Body { get; private set; } = null!;
    public NpcBehaviorBase? Behavior { get; private set; }
    public bool IsAlive => Body != null && Body.alive;

    /// <summary>
    /// NPC被攻击时调用，通知行为系统。
    /// </summary>
    public void OnHit() => Behavior?.OnHit();
    private object? _krokNetBody;
    private bool _deadHandled;
    private float _cleanupTimer;
    private const float CorpseCleanupDelay = 30f;

    internal void InitInternal(NpcDefinition def, Body body, object? krokNetBody)
    {
        Definition = def;
        Body = body;
        _krokNetBody = krokNetBody;
        ResetBodyState();
        ForceStand();
        EquipClimbingClaws();
        Behavior = NpcBehaviorFactory.Create(def, body, null);
        var spawn = (Vector2)body.transform.position;
        if (def.Behavior == NpcBehaviorType.Patrol)
            Behavior.SetPathPoints(GeneratePatrolPath(spawn, 5));
        else
            Behavior.SetAnchor(spawn, def.DetectionRange);
        // 生成时说话
        Behavior.OnSpawn();
        _instances.Add(this);
    }

    /// <summary>
    /// 给NPC装备climbingclaws（攀爬爪），使NPC可以连续蹬墙跳（爬墙）。
    /// 游戏原生Jump()中，有climbingclaws时firstWallJump保持true，允许连续wall jump。
    /// </summary>
    private void EquipClimbingClaws()
    {
        try
        {
            // 检查是否已装备
            if (Body.HasWearable("climbingclaws")) return;

            var prefab = Resources.Load("climbingclaws");
            if (prefab == null)
            {
                Plugin.Log.LogWarning("[NpcController] climbingclaws prefab not found in Resources");
                return;
            }

            var item = UnityEngine.Object.Instantiate(prefab, Body.transform.position, Quaternion.identity) as GameObject;
            if (item == null) return;
            var itemComp = item.GetComponent<Item>();
            if (itemComp == null) return;
            itemComp.condition = 100f;

            Body.WearWearable(itemComp);
            Plugin.Log.LogInfo($"[NpcController] Equipped climbingclaws on {Definition.Key}");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcController] EquipClimbingClaws failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 强制NPC站立。游戏原生Body.FixedUpdate()仅在standing==true时处理水平移动。
    /// 克隆的玩家Body可能因Instantiate位置偏移导致ragdoll，需要强制站起。
    /// </summary>
    private void ForceStand()
    {
        try
        {
            Body.Stand(force: true);
            Plugin.Log.LogInfo($"[NpcController] ForceStand OK. standing={Body.standing}");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcController] ForceStand failed: {ex.Message}");
        }
    }

    private void ResetBodyState()
    {
        Body.moveDir = Vector2.zero;
        Body.crouching = false;
        Body.crouchAmount = 0f;
        Body.sleeping = false;
        Body.forceWalk = false;

        // 从玩家Body复制移动参数，确保NPC速度与玩家一致
        var player = GetPlayerBody();
        if (player != null)
        {
            Body.maxSpeed = player.maxSpeed;
            Body.jumpSpeed = player.jumpSpeed;
            Body.moveForce = player.moveForce;
        }
        else
        {
            Body.maxSpeed = Definition.MoveSpeed;
        }

        Body.brainHealth = 100f;
        Body.bloodVolume = 100f;
        Body.bloodOxygen = 100f;
        Body.heartRate = 70f;
        Body.stamina = 100f;
        Body.hunger = 100f;
        Body.thirst = 100f;
        Body.energy = 100f;
        Body.temperature = 37f;
        Body.happiness = 50f; // 正happiness提升actualMoveForce
        Body.adrenaline = 0f;
        Body.sicknessAmount = 0f;
        Body.consciousness = 100f;
        Body.shock = 0f;
        Body.idleTime = 0f;
        Body.targetLookPos = (Vector2)Body.transform.position + Vector2.right * 5f;

        // 治愈所有limb：确保legSpeedMult=1（totalForce依赖muscleHealth/pain/broken等）
        // 克隆体可能继承了玩家损坏的腿部，导致legSpeedMult<=0触发持续Ragdoll
        foreach (var limb in Body.limbs)
        {
            if (limb == null) continue;
            limb.muscleHealth = 100f;
            limb.skinHealth = 100f;
            limb.pain = 0f;
            limb.bleedAmount = 0f;
            limb.broken = false;
            limb.dislocated = false;
            limb.splinted = false;
            limb.dismembered = false;
            limb.strokeAffected = false;
            limb.infectionAmount = 0f;
            limb.boneHealTimer = 0f;
            limb.dislocationTimer = 0f;
        }
    }

    private float _standRetryTimer;
    private float _limbHealTimer;
    private float _wallJumpTimer;

    private void Update()
    {
        if (Body == null) { _instances.Remove(this); return; }
        if (!Body.alive && !_deadHandled) { OnNpcDeath(); _deadHandled = true; }

        // 每帧强制清除影响移动的状态：
        // crouching: 游戏HandlePhysics每帧检测头顶地面自动设true，导致速度减半
        // sleeping: 压低consciousness到10f（低于30f的conscious阈值），行为树不执行
        // forceWalk: 速度减半+禁止跳跃
        Body.crouching = false;
        Body.crouchAmount = 0f;
        Body.sleeping = false;
        Body.forceWalk = false;
        Body.idleTime = 0f; // 防止12秒后播放Sit动画

        // 反射强制firstWallJump=true（climbingclaws效果），每0.2秒设一次
        _wallJumpTimer += Time.deltaTime;
        if (_wallJumpTimer >= 0.2f)
        {
            _wallJumpTimer = 0f;
            ForceWallJumpEnabled();
        }

        // 定期治愈limb：对抗游戏的饥饿/疾病等持续扣血机制
        _limbHealTimer += Time.deltaTime;
        if (_limbHealTimer >= 5f)
        {
            _limbHealTimer = 0f;
            HealLimbs();
        }

        // 站立状态维护：NPC被击倒或卡住后自动尝试站起
        if (Body.alive && Body.conscious && !Body.standing)
        {
            _standRetryTimer += Time.deltaTime;
            if (_standRetryTimer >= 1f)
            {
                _standRetryTimer = 0f;
                ForceStand();
            }
        }
        else
        {
            _standRetryTimer = 0f;
        }

        if (Behavior != null && Body.alive && Body.conscious && Body.standing)
            Behavior.Tick(Time.deltaTime);
        if (_deadHandled)
        {
            _cleanupTimer += Time.deltaTime;
            if (_cleanupTimer > CorpseCleanupDelay) DestroyNpc();
        }
    }

    /// <summary>
    /// 治愈所有limb并维持无限体力/水分/饥饿。
    /// 游戏中stamina耗尽会减速，thirst/hunger过低会降低consciousness和legSpeedMult。
    /// NPC需要持续维持高值以保持正常移动速度。
    /// </summary>
    private void HealLimbs()
    {
        if (Body?.limbs == null) return;
        foreach (var limb in Body.limbs)
        {
            if (limb == null) continue;
            if (limb.muscleHealth < 100f) limb.muscleHealth = 100f;
            if (limb.skinHealth < 100f) limb.skinHealth = 100f;
            if (limb.pain > 0f) limb.pain = 0f;
            if (limb.bleedAmount > 0f) limb.bleedAmount = 0f;
            if (limb.broken) limb.broken = false;
            if (limb.dislocated) limb.dislocated = false;
            if (limb.infectionAmount > 0f) limb.infectionAmount = 0f;
        }
        // 维持高consciousness
        if (Body.consciousness < 80f) Body.consciousness = 100f;
        if (Body.shock > 0f) Body.shock = 0f;
        // 无限体力：stamina影响actualStaminaStrength，耗尽会大幅减速
        if (Body.stamina < 80f) Body.stamina = 100f;
        // 无限水分：thirst过低降低legSpeedMult(0.9x)并最终降低consciousness
        if (Body.thirst < 80f) Body.thirst = 100f;
        // 无限饥饿：hunger过低降低legSpeedMult(foodMovementCurve)并降低consciousness
        if (Body.hunger < 80f) Body.hunger = 100f;
        // 维持energy：energy过低降低consciousness
        if (Body.energy < 80f) Body.energy = 100f;
        // 维持bloodOxygen：影响legSpeedMult和consciousness
        if (Body.bloodOxygen < 90f) Body.bloodOxygen = 100f;
    }

    /// <summary>
    /// 反射强制Body.firstWallJump=true，等效于装备climbingclaws的效果。
    /// 没有climbingclaws时wall jump后firstWallJump=false，无法连续蹬墙跳。
    /// </summary>
    private static FieldInfo? _firstWallJumpField;
    private void ForceWallJumpEnabled()
    {
        if (Body == null) return;
        try
        {
            if (_firstWallJumpField == null)
                _firstWallJumpField = typeof(Body).GetField("firstWallJump",
                    BindingFlags.NonPublic | BindingFlags.Instance);
            if (_firstWallJumpField != null)
                _firstWallJumpField.SetValue(Body, true);
        }
        catch { /* 忽略反射失败 */ }
    }

    private void OnNpcDeath()
    {
        Plugin.Log.LogInfo($"NPC {Definition.Key} died at {Body.transform.position}");
        var p = GetPlayerBody();
        if (p != null && Vector2.Distance(Body.transform.position, p.transform.position) < 32f)
            p.skills.AddExp(1, Definition.MaxHealth / 100f);
    }

    public void DestroyNpc()
    {
        _instances.Remove(this);
        if (_krokNetBody != null && _krokDestroyNpc != null)
        {
            try { _krokDestroyNpc.Invoke(null, new[] { _krokNetBody }); return; }
            catch { }
        }
        var parent = transform.parent;
        if (parent != null) Destroy(parent.gameObject);
        else Destroy(gameObject);
    }

    private void OnDestroy() { _instances.Remove(this); }

    private static List<Vector2> GeneratePatrolPath(Vector2 center, int count)
    {
        var pts = new List<Vector2>(count);
        for (var i = 0; i < count; i++)
        {
            var a = (float)i / count * Mathf.PI * 2f;
            var r = UnityEngine.Random.Range(8f, 15f);
            pts.Add(center + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r));
        }
        return pts;
    }
}
