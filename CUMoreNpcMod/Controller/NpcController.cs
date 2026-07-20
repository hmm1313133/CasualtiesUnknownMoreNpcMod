using System;
using System.Collections.Generic;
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
    private static readonly System.Random _appearanceRng = new();

    public static IReadOnlyList<NpcController> Instances => _instances;
    public static int Count => _instances.Count;

    /// <summary>
    /// 创建NPC实例。联机（KrokMP网络运行中）走服务器权威的 NetBody.CreateNewNPC，
    /// 单机走 NpcEntityFactory 干净预制体。仅权威端（单机/服务器）允许调用：
    /// 客户端自行创建会产生 netId 冲突的重复 NPC，直接拒绝。
    /// 无论哪种路径，创建后都会通过CleanBody确保Body状态干净。
    /// </summary>
    public static NpcController? Create(NpcDefinition def, Vector2 pos)
    {
        // 生成权威门控：联机客户端不得生成 NPC
        if (!NpcKrokMpCompat.IsSpawnAuthority())
        {
            Plugin.Log.LogWarning($"[NpcController] Create({def.Key}) rejected: not spawn authority (network client).");
            return null;
        }

        Plugin.Log.LogInfo($"[NpcController] Create({def.Key}) at {pos}");

        // 在实体创建前选定皮肤：KrokMP 路径需要把 skinName 编码进名字通道同步给客户端
        var skinName = NpcSkinCatalog.PickSkin(def, _appearanceRng);

        Body? body = null;
        object? krokNetBody = null;
        var fromKrokMp = false;

        // 联机会话中走 KrokMP 服务器权威创建（host/专用服务器）。
        // 名字编码 NPC 元数据（CU|key|skinName|显示名）：KrokMP CharSync 会把 bodyname
        // 同步给各客户端（迟加入自动补发），客户端补丁解码后本地重放同一皮肤。
        if (NpcKrokMpCompat.Available && NpcKrokMpCompat.IsNetworkRunning)
        {
            var encodedName = NpcNetNaming.Encode(def.Key, skinName, def.DisplayName);
            Plugin.Log.LogInfo($"[NpcController] KrokMP network active, calling NetBody.CreateNewNPC (name='{encodedName}')...");
            krokNetBody = NpcKrokMpCompat.CreateNetNpc(pos, encodedName);
            body = NpcKrokMpCompat.GetBodyFromNetBody(krokNetBody);
            Plugin.Log.LogInfo($"[NpcController] KrokMP body: {body != null}");
            fromKrokMp = body != null;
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
        ctrl.SkinName = skinName;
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

    /// <summary>
    /// 本 NPC 应用的皮肤名（NpcSkinCatalog），null = 默认外观。
    /// 联机下由权威端选定并编码进名字通道，客户端按名本地重放。
    /// </summary>
    public string? SkinName { get; private set; }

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

        // 应用皮肤（皮肤包缺失/无匹配渲染器时回落默认干净外观）+ 随机对话音色
        if (SkinName != null && !NpcAppearance.Apply(Body, SkinName))
            SkinName = null;
        NpcAppearance.RandomizeVoice(Body, _appearanceRng);

        // 技能随机化（围绕玩家基线 ±2 + Hostile 层深精锐化；直接写字段不触发玩家UI）
        NpcSkills.Randomize(Body, def, _appearanceRng);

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
        if (NpcKrokMpCompat.DestroyNetNpc(_krokNetBody))
            return;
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
