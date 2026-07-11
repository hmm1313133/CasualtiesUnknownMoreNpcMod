using System;
using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC实体工厂：负责从"Experiment"创建干净的预制体、实例化NPC Body、装备随机化。
/// 与当前NpcController的克隆方式不同，工厂在创建预制体时一次性剥离玩家状态，
/// 后续每个NPC从干净模板克隆，不再继承玩家当前血量/装备/负面状态。
/// </summary>
public static class NpcEntityFactory
{
    private static GameObject? _cleanPrefab;
    private static bool _prefabInitAttempted;
    private static bool _prefabWasCreated;

    /// <summary>
    /// 干净预制体是否已就绪。
    /// </summary>
    public static bool IsPrefabReady => _cleanPrefab != null;

    // ─── 预制体创建 ───

    /// <summary>
    /// 从场景中的"Experiment"对象创建干净预制体。
    /// 一次性剥离玩家物品、装备、负面状态，后续所有NPC从此模板克隆。
    /// </summary>
    public static void EnsurePrefab()
    {
        // 预制体仍存在，直接返回
        if (_cleanPrefab != null) return;

        // 预制体为null：
        // - 首次调用（_prefabInitAttempted=false, _prefabWasCreated=false）→ 尝试创建
        // - 之前创建过但被场景卸载销毁（_prefabWasCreated=true）→ 重置标志，重新创建
        // - 之前尝试过但找不到源对象（_prefabInitAttempted=true, _prefabWasCreated=false）→ 不重试
        if (_prefabInitAttempted && !_prefabWasCreated) return;

        _prefabInitAttempted = true;

        var source = FindCharacterSource();
        if (source == null)
        {
            Plugin.Log.LogError("[NpcEntityFactory] Cannot find character source! World may not be loaded.");
            return;
        }

        _cleanPrefab = UnityEngine.Object.Instantiate(source);
        _cleanPrefab.name = "CUNPC_CleanPrefab";
        _cleanPrefab.SetActive(false);

        StripPlayerState(_cleanPrefab);

        var body = _cleanPrefab.GetComponentInChildren<Body>();
        _prefabWasCreated = true;
        Plugin.Log.LogInfo(
            $"[NpcEntityFactory] Clean prefab created. Body={(body != null ? "OK" : "MISSING")}, " +
            $"Limbs={(body != null ? body.limbs.Length : 0)}");
    }

    /// <summary>
    /// 查找角色源对象（三级fallback，与旧EnsurePrefab逻辑一致）。
    /// </summary>
    private static GameObject? FindCharacterSource()
    {
        // 方法1: GameObject.Find("Experiment")
        var exp = GameObject.Find("Experiment");
        if (exp != null)
        {
            Plugin.Log.LogInfo("[NpcEntityFactory] Found character via GameObject.Find(\"Experiment\")");
            return exp;
        }

        // 方法2: PlayerCamera.main.body -> parent
        try
        {
            var pc = PlayerCamera.main;
            if (pc != null && pc.body != null)
            {
                exp = pc.body.transform.parent?.gameObject ?? pc.body.gameObject;
                Plugin.Log.LogInfo($"[NpcEntityFactory] Found character via PlayerCamera.main.body => {exp.name}");
                return exp;
            }
        }
        catch (Exception e) { Plugin.Log.LogWarning($"[NpcEntityFactory] PlayerCamera lookup failed: {e.Message}"); }

        // 方法3: FindObjectsOfType<Body>
        var bodies = UnityEngine.Object.FindObjectsOfType<Body>();
        Plugin.Log.LogInfo($"[NpcEntityFactory] FindObjectsOfType<Body> => {bodies.Length} found");
        if (bodies.Length > 0)
        {
            exp = bodies[0].transform.parent?.gameObject ?? bodies[0].gameObject;
            Plugin.Log.LogInfo($"[NpcEntityFactory] Using first Body found: {exp.name}");
            return exp;
        }

        return null;
    }

    // ─── 状态剥离 ───

    /// <summary>
    /// 从克隆体上剥离所有玩家特定状态，使其成为干净模板。
    /// </summary>
    private static void StripPlayerState(GameObject obj)
    {
        var body = obj.GetComponentInChildren<Body>();
        if (body == null)
        {
            Plugin.Log.LogWarning("[NpcEntityFactory] StripPlayerState: no Body found!");
            return;
        }

        // 记录碰撞体尺寸（用于验证蹲下通道高度计算）
        Plugin.Log.LogInfo($"[NpcEntityFactory] Body col.size={body.col.size}, col.offset={body.col.offset}, col.edgeRadius={body.col.edgeRadius}");

        // 1. 丢弃所有手持物品
        StripInventory(body);

        // 2. 丢弃所有穿戴装备（后续由NpcEquipment随机分配）
        StripWearables(body);

        // 3. 重置所有limb到健康状态
        HealAllLimbs(body);

        // 4. 重置核心生命体征
        ResetVitals(body);

        // 5. 清除移动/状态标志
        body.moveDir = Vector2.zero;
        body.crouching = false;
        body.crouchAmount = 0f;
        body.sleeping = false;
        body.forceWalk = false;
        body.idleTime = 0f;

        Plugin.Log.LogInfo("[NpcEntityFactory] Player state stripped: inventory, wearables, vitals reset.");
    }

    private static void StripInventory(Body body)
    {
        // 丢弃所有slot中的物品
        for (var i = 0; i < 3; i++)
        {
            try
            {
                if (body.HoldingItem(i))
                    body.DropItem(i);
            }
            catch { /* 忽略 */ }
        }
    }

    private static void StripWearables(Body body)
    {
        try
        {
            var wearables = body.GetAllWearables();
            for (var i = wearables.Count - 1; i >= 0; i--)
                body.DropWearable(wearables[i]);
        }
        catch { /* 忽略 */ }
    }

    private static void HealAllLimbs(Body body)
    {
        if (body.limbs == null) return;
        foreach (var limb in body.limbs)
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

    private static void ResetVitals(Body body)
    {
        // ── 核心生命体征（字段默认值 + Start()设置） ──
        body.brainHealth = 100f;
        body.bloodVolume = 100f;
        body.bloodOxygen = 100f;
        body.bloodPressure = 120f;
        body.heartRate = 70f;
        body.respiratoryRate = 100f;
        body.stamina = 100f;
        body.consciousness = 100f;
        body.shock = 0f;
        body.adrenaline = 0f;
        body.energy = 100f;
        body.hunger = 100f;
        body.thirst = 100f;
        body.temperature = 37f;
        body.happiness = 50f;
        body.sicknessAmount = 0f;
        body.radiationSickness = 0f;

        // ── 血液循环系统（Start() + 字段默认值） ──
        body.bloodVesselSize = 1f;       // 字段默认1f
        body.bloodViscosity = 0f;        // 字段默认0f
        body.fibrillationProgress = 0f;  // 字段默认0f
        body.fibrillationForced = false;
        body.heartRatePressureOffset = 0f;
        body.strokeAmount = 0f;
        body.hemothorax = 0f;
        body.septicShock = 0f;
        body.painShock = 0f;
        body.traumaAmount = 0f;
        body.internalBleeding = 0f;
        body.venomTotal = 0f;
        body.venomCurrent = 0f;
        body.lastStandTime = -10000f;    // Start()设置

        // ── 状态标志 ──
        body.liquidRagdollBar = 1f;      // Awake()设置
        body.wetness = 0f;
        body.dirtyness = 0f;
        body.hearingLoss = 0f;
        body.caffeinated = 0f;
        body.brainGrowSickness = 0f;
        body.weightOffset = 0f;
    }

    // ─── NPC实例化 ───

    /// <summary>
    /// 标记组件：在Body激活前添加，使NpcNativeSuppressor的IsNpc检查
    /// 能在Body.Start()阶段就正确识别NPC（此时NpcController尚未添加）。
    /// </summary>
    public sealed class NpcMarker : MonoBehaviour { }

    /// <summary>
    /// 从干净预制体创建一个NPC Body实例。
    /// 调用方负责后续挂载NpcController。
    /// </summary>
    public static Body? CreateBody(Vector2 pos)
    {
        EnsurePrefab();
        if (_cleanPrefab == null)
        {
            Plugin.Log.LogError("[NpcEntityFactory] Prefab is null, cannot create body.");
            return null;
        }

        var obj = UnityEngine.Object.Instantiate(_cleanPrefab, Vector3.zero, Quaternion.identity);
        obj.name = $"CUNPC_{Guid.NewGuid():N}".Substring(0, 30);

        var body = obj.GetComponentInChildren<Body>();
        if (body == null)
        {
            Plugin.Log.LogError("[NpcEntityFactory] Failed to get Body from clone.");
            UnityEngine.Object.Destroy(obj);
            return null;
        }

        // 在激活前添加NpcMarker，使Body.Start()的Harmony补丁能识别此Body为NPC
        body.gameObject.AddComponent<NpcMarker>();

        obj.SetActive(true);

        body.transform.position = pos;

        // 重置实例状态（Instantiate可能触发Awake/Start修改值）
        ResetVitals(body);
        HealAllLimbs(body);
        body.moveDir = Vector2.zero;
        body.crouching = false;
        body.crouchAmount = 0f;
        body.sleeping = false;
        body.forceWalk = false;
        body.idleTime = 0f;
        body.targetLookPos = (Vector2)body.transform.position + Vector2.right * 5f;

        return body;
    }

    /// <summary>
    /// 世界卸载时清理预制体缓存。
    /// </summary>
    public static void ClearPrefab()
    {
        if (_cleanPrefab != null)
        {
            UnityEngine.Object.Destroy(_cleanPrefab);
            _cleanPrefab = null;
        }
        _prefabInitAttempted = false;
        _prefabWasCreated = false;
    }
}
