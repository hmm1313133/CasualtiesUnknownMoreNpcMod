using System;
using System.Collections.Generic;
using System.Reflection;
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

        // 归一化预制体朝向：克隆时Awake已重置isRight=true，但localScale可能继承了
        // 玩家面向左的-1，必须在此修正（否则所有NPC永久镜像朝向）
        var prefabBody = _cleanPrefab.GetComponentInChildren<Body>();
        if (prefabBody != null) NormalizeFacing(prefabBody);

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
    /// 清理Body上的所有玩家状态：销毁物品/穿戴、重置limb健康、重置生命体征。
    /// 可在任何Body上调用（KrokMP克隆体或工厂克隆体）。
    /// </summary>
    public static void CleanBody(Body body)
    {
        if (body == null)
        {
            Plugin.Log.LogWarning("[NpcEntityFactory] CleanBody: body is null!");
            return;
        }

        Plugin.Log.LogInfo($"[NpcEntityFactory] CleanBody: col.size={body.col.size}, col.offset={body.col.offset}, col.edgeRadius={body.col.edgeRadius}");

        // Body 是从玩家对象克隆而来；Skills 是普通引用对象，必须显式替换，
        // 否则 NPC 的攻击、受伤和周期检查可能把经验写回玩家技能。
        body.skills = new Skills();
        Patches.NpcNativeSuppressor.RegisterNpcSkills(body.skills);

        // 这两个组件读取的是 PlayerCamera.main.body：若随玩家对象一起被克隆，
        // 每个 NPC 都会把玩家的饥渴/心情变化音、耳鸣循环再 2D 播一遍。
        foreach (var c in body.GetComponentsInChildren<MoodChangeSounds>(true)) UnityEngine.Object.Destroy(c);
        foreach (var c in body.GetComponentsInChildren<HearDamageSound>(true)) UnityEngine.Object.Destroy(c);

        // 1. 销毁所有手持物品（直接Destroy而非DropItem，避免在世界中生成掉落物）
        StripInventory(body);

        // 2. 销毁所有穿戴装备（后续由NpcEquipment随机分配）
        StripWearables(body);

        // 3. 移除limb上的医疗组件（SplintLimb/ChilledLimb/TourniquetScript），
        //    这些组件的Update()会持续重新应用受伤效果
        StripLimbMedicalComponents(body);

        // 4. 销毁limb上的视觉残留（BrokenBone子对象、OnLimbWound临时伤口精灵）
        StripLimbVisualArtifacts(body);

        // 5. 重置所有limb到健康状态（包括infected/shrapnel/blockedBleeding等）
        HealAllLimbs(body);

        // 6. 重置核心生命体征
        ResetVitals(body);

        // 7. 清除移动/状态标志
        body.moveDir = Vector2.zero;
        body.crouching = false;
        body.crouchAmount = 0f;
        body.sleeping = false;
        body.forceWalk = false;
        body.idleTime = 0f;

        // 8. 清除材质/面部视觉残留（克隆源若正在流血/毁容会被一并复制，
        //    且 FurBloodUpdate 驱动循环被 NpcNativeSuppressor 跳过，NPC 上会永久卡住）
        RefreshLimbMaterials(body);
        ResetFacialExpression(body);

        Plugin.Log.LogInfo("[NpcEntityFactory] Body cleaned: inventory destroyed, wearables destroyed, vitals reset.");
    }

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
        CleanBody(body);
    }

    private static void StripInventory(Body body)
    {
        // 销毁所有slot中的物品（直接Destroy而非DropItem，避免在世界中生成掉落物）
        for (var i = 0; i < body.slots.Length; i++)
        {
            try
            {
                if (body.HoldingItem(i))
                {
                    var item = body.GetItem(i);
                    if (item != null)
                        UnityEngine.Object.Destroy(item.gameObject);
                }
            }
            catch { /* 忽略 */ }
        }
    }

    private static void StripWearables(Body body)
    {
        try
        {
            var wearables = body.GetAllWearables();
            foreach (var w in wearables)
            {
                if (w != null)
                    UnityEngine.Object.Destroy(w.gameObject);
            }
        }
        catch { /* 忽略 */ }
    }

    /// <summary>
    /// 移除limb上的医疗组件。这些组件的Start()/Update()会持续修改limb字段：
    /// - SplintLimb: 设splinted=true，修改boneHealTimer/dislocationTimer
    /// - ChilledLimb: 修改muscleHealth/pain
    /// - TourniquetScript: 设blockedBleeding=true，修改pain/respiratoryRate/muscleHealth/infected
    /// 不移除的话，HealAllLimbs重置的字段会被这些组件的Update()覆盖回来。
    /// </summary>
    private static void StripLimbMedicalComponents(Body body)
    {
        if (body.limbs == null) return;
        foreach (var limb in body.limbs)
        {
            if (limb == null) continue;
            try
            {
                // 销毁组件（不销毁GameObject，因为这些组件挂在limb GameObject上）
                var splint = limb.GetComponent<SplintLimb>();
                if (splint != null) UnityEngine.Object.Destroy(splint);

                var chilled = limb.GetComponent<ChilledLimb>();
                if (chilled != null) UnityEngine.Object.Destroy(chilled);

                var tourniquet = limb.GetComponent<TourniquetScript>();
                if (tourniquet != null) UnityEngine.Object.Destroy(tourniquet);
            }
            catch { /* 忽略 */ }
        }
    }

    /// <summary>
    /// 销毁limb上的视觉残留子对象：
    /// - "BrokenBone"子对象：BreakBone()创建的骨折视觉精灵（private brokenBoneObj引用，无法直接访问）
    /// - OnLimbWound子对象：CreateTemporarySprite()创建的临时伤口精灵
    /// 注意：不销毁Limb.Awake()创建的粒子系统子对象（BleedParticle/UnderwaterBleedParticle/WaterDrip）
    /// </summary>
    private static void StripLimbVisualArtifacts(Body body)
    {
        if (body.limbs == null) return;
        foreach (var limb in body.limbs)
        {
            if (limb == null) continue;
            try
            {
                // 遍历所有子对象，销毁视觉残留
                for (var i = limb.transform.childCount - 1; i >= 0; i--)
                {
                    var child = limb.transform.GetChild(i);
                    if (child == null) continue;

                    // 销毁BrokenBone精灵（MakeBoneSprite创建的名为"BrokenBone"的子对象）
                    if (child.name == "BrokenBone")
                    {
                        UnityEngine.Object.Destroy(child.gameObject);
                        continue;
                    }

                    // 销毁OnLimbWound临时伤口精灵
                    if (child.GetComponent<OnLimbWound>() != null)
                    {
                        UnityEngine.Object.Destroy(child.gameObject);
                        continue;
                    }
                }
            }
            catch { /* 忽略 */ }
        }
    }

    private static void HealAllLimbs(Body body)
    {
        if (body.limbs == null) return;
        foreach (var limb in body.limbs)
        {
            if (limb == null) continue;

            // ── 伤情状态 ──
            limb.muscleHealth = 100f;
            limb.skinHealth = 100f;
            limb.pain = 0f;
            limb.bleedAmount = 0f;
            limb.broken = false;
            limb.dislocated = false;
            limb.splinted = false;
            limb.dismembered = false;
            limb.strokeAffected = false;
            limb.infected = false;              // 之前遗漏！Limb.Update()据此扩散感染
            limb.shrapnel = 0;                  // 之前遗漏！hasShrapnel阻止凝血和肌肉恢复
            limb.blockedBleeding = false;       // 之前遗漏！TourniquetScript设置，阻止totalBleedAmount
            limb.boneHealTimer = 0f;
            limb.dislocationTimer = 0f;
            limb.infectionAmount = 0f;
            limb.infectionCheckTime = 0f;       // 之前遗漏

            // ── 医疗效果残留 ──
            limb.bandageSlowAmount = 0f;        // 之前遗漏！绷带减速凝血效果
            limb.skinHealAmount = 0f;           // 之前遗漏！皮肤治疗加速
            limb.disinfectionTime = 0f;         // 之前遗漏！消毒效果
            limb.furBloodAmount = 0f;           // 之前遗漏！皮毛血迹视觉

            // ── 乘数/系数（重置为默认值） ──
            limb.brokenPainMultiplier = 0f;     // 之前遗漏！Start()中 *= fracturepain
            limb.infectionSpeedMult = 1f;       // 之前遗漏！默认1f
            limb.bandageMinigameSpeedMult = 1f; // 之前遗漏！默认1f
            limb.starvationHealthLossMult = 1f; // 之前遗漏！默认1f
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
        body.snowAmount = 0f;            // 之前遗漏

        // ── 药物/情绪效果（之前遗漏） ──
        body.curAdrenaline = 0f;         // HandleBody中从adrenaline lerp，但spawn时可能残留
        body.opiateHappiness = 0f;       // 阿片类药物效果
        body.antidepressantHappiness = 0f; // 抗抑郁药效果

        // ── 免疫/爪（之前遗漏） ──
        body.curImmunityMult = 1f;       // 生成初值；后续由已放行的 HandlePeriodicChecks 接管
        body.clawHealth = 100f;
        body.clawRegrowTime = 0f;

        // ── 运动残留（之前遗漏） ──
        body.liquidSlipTime = 0f;
        body.timeSlidfor = 0f;
    }

    // ─── 视觉残留清理 ───

    private static readonly string[] LimbMaterialFloats =
    {
        "_BloodOverlay", "_Wetness", "_SkinDamage", "_MuscleDamage",
        "_Pain", "_Dirtyness", "_InfectionPercent", "_SnowAmount"
    };

    private static FieldInfo? _limbMatField;
    private static bool _limbMatSearched;

    /// <summary>
    /// 清零各肢体材质上的 shader float 残留（血迹/湿润/皮肤肌肉损伤/疼痛/脏污/感染/积雪）。
    /// 根因：克隆时材质随 prefab 一并复制；_BloodOverlay/_Wetness 由 Limb.FurBloodUpdate
    /// 驱动（经 Body.FurBloodUpdate 调用，被 NpcNativeSuppressor 跳过）→ NPC 上永久卡住；
    /// 其余 6 个由 Limb.Update 每帧驱动，会在 limb/vitals 重置后自愈，此处一次性清零
    /// 既修复卡死项也让其余项立即干净。furBloodAmount（_BloodOverlay 数据源）在
    /// HealAllLimbs 中已归零，此处防御性再清。mat 为私有字段，反射失败仅警告一次。
    /// </summary>
    public static void RefreshLimbMaterials(Body body)
    {
        if (body?.limbs == null) return;

        if (!_limbMatSearched)
        {
            _limbMatSearched = true;
            _limbMatField = typeof(Limb).GetField("mat", BindingFlags.NonPublic | BindingFlags.Instance);
            if (_limbMatField == null)
                Plugin.Log.LogWarning("[NpcEntityFactory] Limb.mat reflection failed; material cleanup skipped (visual residue may persist)");
        }

        foreach (var limb in body.limbs)
        {
            if (limb == null) continue;

            limb.furBloodAmount = 0f;

            if (_limbMatField == null) continue;
            try
            {
                if (_limbMatField.GetValue(limb) is Material mat)
                {
                    foreach (var prop in LimbMaterialFloats)
                        mat.SetFloat(prop, 0f);
                }
            }
            catch { /* 单肢体失败不影响其余 */ }
        }
    }

    /// <summary>
    /// 重置毁容/失明状态与面部表情残留。
    /// FacialExpression.Update 每帧依据 body 标志自恢复默认头/眼 sprite 与鼻血透明度，
    /// 这里复位状态标志并立即清掉当前帧可见的残留。
    /// </summary>
    public static void ResetFacialExpression(Body body)
    {
        if (body == null) return;

        body.disfigured = false;
        body.eyeGone = false;
        body.bothEyesGone = false;

        var face = body.GetComponentInChildren<FacialExpression>(true);
        if (face == null) return;

        face.disfiguredIndex = 0;
        face.disfiguredTimeFullSkin = 0f;
        face.eyeTimeHealed = 0f;

        if (face.nosebleedSprite != null)
            face.nosebleedSprite.color = Color.clear;
        if (face.head != null && face.defaultHead != null)
            face.head.sprite = face.defaultHead;
        if (face.eyes != null && face.eyeList != null && face.eyeList.Count > 0)
            face.eyes.sprite = face.eyeList[0].front;
    }

    /// <summary>
    /// 仅视觉清理（不含 StripInventory/StripWearables）。
    /// 联机客户端后处理专用：装备实体由 KrokMP NetObjectRegistry 同步过来，绝不能销毁。
    /// </summary>
    public static void CleanBodyVisuals(Body body)
    {
        if (body == null) return;

        RefreshLimbMaterials(body);
        ResetFacialExpression(body);
        NormalizeFacing(body);
    }

    // ─── NPC实例化 ───

    /// <summary>
    /// 归一化朝向状态（修复背对玩家攻击/倒走问题）。
    /// Body.Awake()无条件重置isRight=true，但不重置localScale；
    /// 若克隆源（玩家/预制体）当时面向左（localScale.x=-1），
    /// 会得到isRight=true+localScale.x=-1的矛盾状态，且SwitchDir维护的不变量
    /// 从这个错误起点永远无法自愈（FaceTarget/原生Attack/HandleVisuals的翻转全部反向）。
    /// 统一为isRight=true + localScale.x=+1（朝右），后续由SwitchDir正常维护。
    /// </summary>
    public static void NormalizeFacing(Body body)
    {
        if (body == null) return;
        body.transform.localScale = new Vector3(Mathf.Abs(body.transform.localScale.x), 1f, 1f);
        body.isRight = true;
    }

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
        CleanBody(body);
        // SetActive(true)触发的Awake会重置isRight=true，但localScale继承预制体值，
        // 防御性归一化确保isRight与localScale一致（防御预制体来源异常的情况）
        NormalizeFacing(body);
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
