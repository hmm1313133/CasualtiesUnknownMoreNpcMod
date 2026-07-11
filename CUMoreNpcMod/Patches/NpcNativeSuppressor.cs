using System.Collections.Generic;
using System.Reflection;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 原生逻辑抑制器：通过Harmony Prefix补丁，对NPC Body跳过游戏原生的
/// 健康/温度/辐射/周期检查/视觉/音效等系统，避免原生逻辑干扰NPC行为。
///
/// 原生Body.Update()每帧调用以下方法：
///   HandleVariableUpdates  - 保留（计时器更新，attackCooldown/jumpCooldown等）
///   HandleBody             - 保留（血液循环/疼痛/意识/失血/Ragdoll），Postfix补充简化循环
///   HandleBodyTemperature   - 跳过（温度模拟）
///   HandleDogWaterShaking   - 跳过（视觉效果）
///   HandleRadiationSickness - 跳过（辐射病）
///   HandlePeriodicChecks    - 跳过但设置关键移动参数（否则legSpeedMult=0）
///   HandleGroundedState     - 保留（地面检测，NPC移动依赖）
///   HandlePhysics           - 保留（物理/crouch检测，NPC移动依赖）
///   HandleVisuals           - 跳过（镜头特效/动画，引用PlayerCamera）
///   HandleSounds            - 跳过（玩家音效）
///   HandleCirculation       - 跳过（避免心跳2D音效），由HandleBody Postfix替代
///
/// 关键修复：
/// - Stand() Postfix: standLerpTime=1f（Stand设置0导致actualMaxSpeed=0，NPC无法水平移动）
/// - Start() Prefix: 创建bodyAffect（否则Jump/HandlePhysics中NRE）
///
/// NPC的生命值/死亡由NpcController自行管理（简化模型）。
/// </summary>
public static class NpcNativeSuppressor
{
    private static PropertyInfo? _currentTempMoveMultProp;
    private static PropertyInfo? _currentWeightMoveMultProp;
    private static PropertyInfo? _bleedingSpeedMultProp;

    // 调试日志节流
    private static float _lastDebugLogTime;

    // ─── 蹲下请求（由NpcPathFollower设置） ───
    // 路径跟随器在执行Crouch动作时将Body加入此集合，
    // HandlePhysics Postfix据此允许crouching=true，让原生系统处理碰撞体缩小。
    private static readonly HashSet<int> _crouchRequested = new();

    /// <summary>
    /// 设置NPC是否请求蹲下。由NpcPathFollower.ExecuteAction调用。
    /// </summary>
    public static void SetCrouchRequested(Body body, bool requested)
    {
        var id = body.GetInstanceID();
        if (requested) _crouchRequested.Add(id);
        else _crouchRequested.Remove(id);
    }

    /// <summary>
    /// 判断Body是否为NPC，用于补丁前缀判断。
    /// 检查NpcController（正式NPC）或NpcMarker（刚创建尚未挂载NpcController的Body）。
    /// </summary>
    private static bool IsNpc(Body body) => body != null && (
        body.GetComponent<NpcController>() != null ||
        body.GetComponent<NpcEntityFactory.NpcMarker>() != null);

    /// <summary>
    /// 通过反射设置currentTemperatureMovementMult（private setter，无法直接赋值）。
    /// 该值默认0f，如果不设置会导致legSpeedMult=0，NPC完全无法移动。
    /// </summary>
    private static void EnsureMoveMults(Body body)
    {
        if (_currentTempMoveMultProp == null)
            _currentTempMoveMultProp = typeof(Body).GetProperty("currentTemperatureMovementMult");
        if (_currentWeightMoveMultProp == null)
            _currentWeightMoveMultProp = typeof(Body).GetProperty("currentWeightMovementMult");

        _currentTempMoveMultProp?.SetValue(body, 1f);
        _currentWeightMoveMultProp?.SetValue(body, 1f);
        body.overEncumberance = 0f;

        // bleedingSpeedMultiplier 默认0f(private set)，不设置则bleedSpeedMult=0，
        // totalBleedSpeed永远为0，isCriticallyDying判断失效。
        if (_bleedingSpeedMultProp == null)
            _bleedingSpeedMultProp = typeof(Body).GetProperty("bleedingSpeedMultiplier");
        _bleedingSpeedMultProp?.SetValue(body, 1f);
    }

    // ─── Stand Postfix: 修复actualMaxSpeed=0 ───

    /// <summary>
    /// Stand()在检测到脚下有地面时设置bodyLerpFromRagdoll=true; standLerpTime=0f。
    /// actualMaxSpeed = legSpeedMult * maxSpeed * (bodyLerpFromRagdoll ? standLerpTime : 1f)²
    /// 当standLerpTime=0时，actualMaxSpeed=0，FixedUpdate中rb.velocity.x < 0永远为false，
    /// NPC从静止状态无法获得水平推力。
    ///
    /// 原生Start()在Stand()后设置standLerpTime=1f，HandleVisuals逐帧lerp到1。
    /// 我们跳过了Start和HandleVisuals，所以必须在Postfix中直接设置。
    /// NpcController.Update也会定期调用ForceStand()，所以每次Stand都需要修复。
    /// </summary>
    [HarmonyPatch(typeof(Body), nameof(Body.Stand))]
    public static class Body_Stand_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Body __instance)
        {
            if (!IsNpc(__instance)) return;
            // standLerpTime是public float，可直接赋值
            __instance.standLerpTime = 1f;
        }
    }

    // ─── 完全跳过的原生方法 ───

    [HarmonyPatch(typeof(Body), nameof(Body.HandleCirculation))]
    public static class HandleCirculation_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    [HarmonyPatch(typeof(Body), "HandleBodyTemperature")]
    public static class HandleBodyTemperature_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    [HarmonyPatch(typeof(Body), "HandleRadiationSickness")]
    public static class HandleRadiationSickness_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    /// <summary>
    /// HandlePeriodicChecks管理饥饿/口渴/超重/脑损伤掉物等。
    /// 对NPC完全跳过，但必须先设置关键移动参数：
    /// - currentTemperatureMovementMult（默认0f -> legSpeedMult=0 -> 无法移动）
    /// - currentWeightMovementMult
    /// - overEncumberance
    /// </summary>
    [HarmonyPatch(typeof(Body), "HandlePeriodicChecks")]
    public static class HandlePeriodicChecks_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance)
        {
            if (!IsNpc(__instance)) return true;
            EnsureMoveMults(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(Body), "HandleSounds")]
    public static class HandleSounds_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    [HarmonyPatch(typeof(Body), "HandleDogWaterShaking")]
    public static class HandleDogWaterShaking_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    // ─── HandleBody: 放行原生逻辑，Postfix补充简化血液循环+清理 ───

    /// <summary>
    /// 放行原生HandleBody（Painkillers参数），让NPC享受原生的：
    /// - 失血: bloodVolume -= IntBleedingClamped() * dt * 0.0057
    /// - 疼痛->休克: averagePain > 99 -> shock=100 -> Ragdoll
    /// - 意识计算: 基于bloodOxygen/bloodPressure/brainHealth/pain等
    /// - shock衰减: shock -= dt * 10 (conscious时)
    /// - brainHealth缓慢自愈: +0.003/s (可被失血覆盖)
    /// - Ragdoll触发: standing && (!conscious || shock>10) -> Ragdoll
    ///
    /// HandleCirculation被跳过（避免心跳声2D音效），因此Postfix手动补充：
    /// - bloodOxygen 随 bloodVolume 下降
    /// - brainHealth 随 bloodOxygen 下降（失血->缺氧->脑损伤->死亡）
    /// - bloodPressure 随 bloodVolume 下降（影响意识计算+isCriticallyDying）
    /// - 外出血失血: limb.bleedAmount -> bloodVolume下降（原生只从internalBleeding扣血）
    /// </summary>
    [HarmonyPatch(typeof(Body), "HandleBody")]
    public static class HandleBody_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Body __instance)
        {
            if (!IsNpc(__instance)) return;
            // 死亡后不再处理血液循环
            if (!__instance.alive) return;

            try
            {

            // ── 简化血液循环（替代被跳过的HandleCirculation） ──

            // bloodOxygen 快速跟随 bloodVolume
            var targetOxygen = Mathf.Clamp01(__instance.bloodVolume / 100f) * 100f;
            __instance.bloodOxygen = Mathf.MoveTowards(
                __instance.bloodOxygen, targetOxygen, Time.deltaTime * 5f);
            __instance.bloodOxygen = Mathf.Clamp(__instance.bloodOxygen, 0f, 100f);

            // brainHealth 随 bloodOxygen 下降（缺氧性脑损伤）
            if (__instance.bloodOxygen < 80f && !__instance.brainDying)
                __instance.brainHealth -= Time.deltaTime * (80f - __instance.bloodOxygen) / 100f;
            if (__instance.brainDying)
                __instance.brainHealth -= Time.deltaTime * 1.5f;
            __instance.brainHealth = Mathf.Clamp(__instance.brainHealth, 0f, 100f);

            // bloodPressure 随 bloodVolume 下降
            __instance.bloodPressure = 120f * Mathf.Clamp01(__instance.bloodVolume / 100f);

            // ── 外出血失血 + 凝血 ──
            // bleedAmount 每帧衰减（凝血），否则只增不减会无限累积
            float externalBleed = 0f;
            foreach (var limb in __instance.limbs)
            {
                if (limb == null || limb.dismembered) continue;
                externalBleed += limb.bleedAmount;
                // 凝血：bleedAmount 以 0.5/s 速率衰减
                limb.bleedAmount = Mathf.Max(0f, limb.bleedAmount - Time.deltaTime * 0.5f);
            }
            __instance.bloodVolume -= externalBleed * Time.deltaTime * 0.01f;

            // ── 血液再生（HandleCirculation被跳过，原生的bloodVolume MoveTowards不会执行） ──
            __instance.bloodVolume = Mathf.MoveTowards(
                __instance.bloodVolume, 100f, Time.deltaTime * 0.035f);

            // ── Clamp bloodVolume ──
            __instance.bloodVolume = Mathf.Clamp(__instance.bloodVolume, 0f, 200f);

            // ── internalBleeding 衰减（HandleBody原生只有缓慢衰减0.045/s，太慢） ──
            __instance.internalBleeding = Mathf.Max(0f,
                __instance.internalBleeding - Time.deltaTime * 1f);

            // ── 防止饥饿/脱水/疲劳（HandleBody会衰减这些值） ──
            __instance.hunger = 100f;
            __instance.thirst = 100f;
            __instance.energy = 100f;
            __instance.stamina = Mathf.Max(__instance.stamina, 70f);
            __instance.weightOffset = 0f;

            // ── 阻止"回光返照"（TryLastStand会恢复brainHealth到75-90） ──
            __instance.triedRollingLastStand = true;

            // ── 调试日志（每0.5秒一次，仅brainHealth<100时） ──
            if (Time.time - _lastDebugLogTime > 0.5f && __instance.brainHealth < 100f)
            {
                _lastDebugLogTime = Time.time;
                Plugin.Log.LogInfo($"[HandleBody Postfix] brainHealth={__instance.brainHealth:F1}, bloodVolume={__instance.bloodVolume:F1}, bloodOxygen={__instance.bloodOxygen:F1}, bloodPressure={__instance.bloodPressure:F1}, shock={__instance.shock:F1}, consciousness={__instance.consciousness:F1}, standing={__instance.standing}, internalBleeding={__instance.internalBleeding:F1}, externalBleed={externalBleed:F1}");
            }

            }
            catch (System.Exception ex)
            {
                if (Time.time - _lastDebugLogTime > 1f)
                {
                    _lastDebugLogTime = Time.time;
                    Plugin.Log.LogError($"[HandleBody Postfix] Exception: {ex.Message}\n{ex.StackTrace}");
                }
            }
        }
    }

    // ─── HandlePhysics: 保留运行，按需允许crouching ───

    /// <summary>
    /// 原生HandlePhysics中的蹲下逻辑：
    /// 1. OverlapBox检测头顶是否有地面 -> crouching=true（但不会设false）
    /// 2. crouching=true时crouchAmount逐帧lerp到1，碰撞体高度减半（col.size.y * 0.5）
    /// 3. crouching=false时crouchAmount逐帧lerp到0，碰撞体恢复
    /// 
    /// 原生游戏中crouching由PlayerCamera每帧根据玩家输入设置（true/false）。
    /// NPC没有PlayerCamera，所以由本Postfix根据_crouchRequested集合控制。
    /// 
    /// 不再清除crouchAmount — 让原生lerp自然处理蹲下/起身过渡。
    /// energy=100(ResetVitals设置)和harmer.timeWasStill=0(初始)使原生Max()不影响crouchAmount。
    /// </summary>
    [HarmonyPatch(typeof(Body), "HandlePhysics")]
    public static class HandlePhysics_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Body __instance)
        {
            if (!IsNpc(__instance)) return;

            if (_crouchRequested.Contains(__instance.GetInstanceID()))
                __instance.crouching = true;
            else
                __instance.crouching = false;

            __instance.forceWalk = false;
            __instance.sleeping = false;
            __instance.idleTime = 0f;
        }
    }

    // ─── OnCollisionEnter2D: 抑制PlayerCamera引用 ───

    [HarmonyPatch(typeof(Body), nameof(Body.OnCollisionEnter2D))]
    public static class OnCollisionEnter2D_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    // ─── Start: 抑制玩家专用协程，创建必要组件 ───

    /// <summary>
    /// Body.Start启动LastHappinessUpdater和排便协程（对NPC无意义）。
    /// 但Start中还有两个关键操作必须在NPC上执行：
    /// 1. Stand(force:true) - 站立（Stand Postfix会设置standLerpTime=1f）
    /// 2. bodyAffect = AddComponent&lt;LiquidAffect&gt;() - 创建液体效果组件
    ///    bodyAffect为null时，Jump()和HandlePhysics在非grounded状态访问bodyAffect.wasWater会NRE
    /// </summary>
    [HarmonyPatch(typeof(Body), "Start")]
    public static class Body_Start_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance)
        {
            if (IsNpc(__instance))
            {
                __instance.Stand(force: true);
                EnsureMoveMults(__instance);

                // 创建bodyAffect（Start中原本创建，Jump/HandlePhysics依赖它）
                if (__instance.bodyAffect == null)
                    __instance.bodyAffect = __instance.gameObject.AddComponent<LiquidAffect>();

                return false;
            }
            return true;
        }
    }
}
