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
///
/// 架构变更（v0.3）：
/// - Body创建：通过NpcEntityFactory从干净预制体克隆，不再直接复制玩家实时状态
/// - 原生抑制：通过NpcNativeSuppressor(Harmony补丁)在源头跳过原生HandleBody/HandlePeriodicChecks等
/// - 装备系统：通过NpcEquipment随机分配装备，不再硬编码climbingclaws
/// - 生命模型：NPC使用简化生命值模型，不依赖原生血液循环/饥饿/口渴系统
/// </summary>
public sealed class NpcController : MonoBehaviour
{
    // ─── 静态 ───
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

    /// <summary>
    /// 创建NPC实例。优先使用KrokMP（联机），否则通过NpcEntityFactory创建。
    /// 无论哪种路径，创建后都会通过CleanBody确保Body状态干净。
    /// </summary>
    public static NpcController? Create(NpcDefinition def, Vector2 pos)
    {
        Plugin.Log.LogInfo($"[NpcController] Create({def.Key}) at {pos}");

        Body? body = null;
        object? krokNetBody = null;
        var fromKrokMp = false;

        // 尝试 KrokMP
        if (_krokCreateNpc != null)
        {
            Plugin.Log.LogInfo("[NpcController] KrokMP detected, calling NetBody.CreateNewNPC...");
            try
            {
                krokNetBody = _krokCreateNpc.Invoke(null, new object[] { pos, def.Key });
                if (krokNetBody != null && _krokBodyProp != null)
                    body = _krokBodyProp.GetValue(krokNetBody) as Body;
                Plugin.Log.LogInfo($"[NpcController] KrokMP body: {body != null}");
                fromKrokMp = body != null;
            }
            catch (Exception ex) { Plugin.Log.LogWarning($"[NpcController] KrokMP CreateNewNPC failed: {ex.Message}"); }
        }

        // 通过NpcEntityFactory创建（干净预制体克隆）
        if (body == null)
        {
            Plugin.Log.LogInfo("[NpcController] Creating via NpcEntityFactory...");
            body = NpcEntityFactory.CreateBody(pos);
        }

        if (body == null)
        {
            Plugin.Log.LogError("[NpcController] Failed to create Body.");
            return null;
        }

        // ★ KrokMP路径需要额外清理：
        // KrokMP的CHARACTER_PREFAB是"Experiment"的直接克隆（ClientMain._InitializePlayerCharacter中
        // 仅保存铰链状态，无任何状态剥离），保留了玩家全部状态（物品/穿戴/流血/生命体征）。
        // 且_Internal_CreateNetBody在创建后立即SetActive(true)，导致Body.Start()以原始代码运行
        // （NpcMarker尚未添加，Harmony补丁未生效），启动了不需要的协程（LastHappinessUpdater/排便协程）。
        if (fromKrokMp)
        {
            Plugin.Log.LogInfo("[NpcController] KrokMP body needs cleanup: stopping coroutines, adding marker, cleaning state...");
            // 停止Start()启动的协程
            body.StopAllCoroutines();
            // 添加NpcMarker使后续NpcNativeSuppressor补丁生效
            if (body.GetComponent<NpcEntityFactory.NpcMarker>() == null)
                body.gameObject.AddComponent<NpcEntityFactory.NpcMarker>();
            // 清理克隆的玩家状态（物品/穿戴/流血/生命体征）
            NpcEntityFactory.CleanBody(body);
            // KrokMP的CHARACTER_PREFAB同样可能继承克隆时玩家面向左的localScale.x=-1，
            // 与Awake重置的isRight=true矛盾 → 归一化朝向（否则NPC永久镜像朝向、背对玩家攻击）
            NpcEntityFactory.NormalizeFacing(body);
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

    public static bool IsNpcBody(Body body) => body != null && (
        body.GetComponent<NpcController>() != null ||
        body.GetComponent<NpcEntityFactory.NpcMarker>() != null);

    private static Body? GetPlayerBody() => PlayerCamera.main != null ? PlayerCamera.main.body : null;

    // ─── 实例 ───
    public NpcDefinition Definition { get; private set; } = null!;
    public Body Body { get; private set; } = null!;
    public NpcBehaviorBase? Behavior { get; private set; }
    public bool IsAlive => Body != null && Body.alive;

    // 简化生命模型
    private object? _krokNetBody;
    private bool _deadHandled;
    private float _cleanupTimer;
    private const float CorpseCleanupDelay = 30f;

    // 站立维护
    private float _standRetryTimer;

    internal void InitInternal(NpcDefinition def, Body body, object? krokNetBody)
    {
        Definition = def;
        Body = body;
        _krokNetBody = krokNetBody;

        // 从玩家复制基础移动参数
        CopyMoveParams();

        // 强制站立
        ForceStand();

        // 随机装备（包含攀爬爪等）
        NpcEquipment.EquipRandom(Body, def);

        // 创建行为系统
        Behavior = NpcBehaviorFactory.Create(def, body, null);
        var spawn = (Vector2)body.transform.position;
        if (def.Behavior == NpcBehaviorType.Patrol)
            Behavior.SetPathPoints(GeneratePatrolPath(spawn, 5));
        else
            Behavior.SetAnchor(spawn, def.DetectionRange);
        Behavior.OnSpawn();
        _instances.Add(this);
    }

    /// <summary>
    /// 从玩家Body复制移动参数（maxSpeed/jumpSpeed/moveForce）。
    /// NpcEntityFactory创建的干净模板没有这些值。
    /// </summary>
    private void CopyMoveParams()
    {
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
    }

    private void ForceStand()
    {
        try { Body.Stand(force: true); }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcController] ForceStand failed: {ex.Message}"); }
    }

    // ─── 简化生命模型 ───

    /// <summary>
    /// NPC被攻击时调用。简化伤害模型：直接扣血。
    /// 原生Limb伤害由NpcEntityPatches处理，这里同步简化生命值。
    /// </summary>
    public void OnHit()
    {
        Behavior?.OnHit();
        CheckDeath();
    }

    /// <summary>
    /// 检查NPC是否应该死亡（基于limb状态）。
    /// </summary>
    private void CheckDeath()
    {
        if (_deadHandled) return;

        // 头部或下躯干被截肢 -> 立即死亡
        if (Body.limbs[0] != null && Body.limbs[0].dismembered)
            Body.brainHealth = 0f;
        if (Body.limbs[2] != null && Body.limbs[2].dismembered)
            Body.brainHealth = 0f;

        // brainHealth <= 0 -> alive变为false（alive是只读属性: brainHealth > 0f）
        // 失血/缺氧导致的brainHealth下降由HandleBody Postfix处理
        if (Body.brainHealth <= 0f && Body.alive)
        {
            Body.Ragdoll();
        }
    }

    // ─── 主循环 ───

    private void Update()
    {
        if (Body == null) { _instances.Remove(this); return; }
        if (!Body.alive && !_deadHandled) { OnNpcDeath(); _deadHandled = true; }

        // 活体NPC维护
        if (Body.alive)
        {
            // 维持站立状态（原生HandleBody现在运行，受伤时shock>10会Ragdoll）
            if (Body.conscious && !Body.standing && Body.shock <= 10f)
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

            // 检查死亡条件
            CheckDeath();

            // 行为Tick
            if (Body.conscious && Body.standing)
                Behavior?.Tick(Time.deltaTime);
        }

        // 尸体清理
        if (_deadHandled)
        {
            _cleanupTimer += Time.deltaTime;
            if (_cleanupTimer > CorpseCleanupDelay) DestroyNpc();
        }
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

    /// <summary>
    /// v2架构: B4修复——巡逻点生成后验证可站立性（原圆周随机点可能直接落在实心岩层里，
    /// FindNearestStandable修正半径只有5格 → 寻路失败巡逻NPC卡死）。
    /// 不可站立点经6格半径修正，修正失败丢弃；全部失败退回锚点单点巡逻。
    /// </summary>
    private static List<Vector2> GeneratePatrolPath(Vector2 center, int count)
    {
        var pts = new List<Vector2>(count);
        for (var i = 0; i < count; i++)
        {
            var a = (float)i / count * Mathf.PI * 2f;
            var r = UnityEngine.Random.Range(8f, 15f);
            var candidate = center + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);
            if (CUMoreNpcMod.Behavior.NpcPathfinder.TryFindStandableNear(candidate, 6, out var standable))
                pts.Add(standable);
        }
        if (pts.Count == 0) pts.Add(center);
        return pts;
    }
}
