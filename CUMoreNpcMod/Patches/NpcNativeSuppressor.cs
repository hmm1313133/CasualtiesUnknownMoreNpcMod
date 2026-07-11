using System.Collections.Generic;
using System.Reflection;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using HarmonyLib;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 原生逻辑抑制器：通过Harmony Prefix补丁，对NPC Body跳过游戏原生的
/// 健康/温度/辐射/周期检查/视觉/音效等系统，避免原生逻辑干扰NPC行为。
///
/// 原生Body.Update()每帧调用以下方法：
///   HandleVariableUpdates  - 保留（计时器更新，attackCooldown/jumpCooldown等）
///   HandleBody             - 跳过（血液循环/疼痛/意识/饥饿/睡眠/幸福度模拟）
///   HandleBodyTemperature   - 跳过（温度模拟）
///   HandleDogWaterShaking   - 跳过（视觉效果）
///   HandleRadiationSickness - 跳过（辐射病）
///   HandlePeriodicChecks    - 跳过但设置关键移动参数（否则legSpeedMult=0）
///   HandleGroundedState     - 保留（地面检测，NPC移动依赖）
///   HandlePhysics           - 保留（物理/crouch检测，NPC移动依赖）
///   HandleVisuals           - 跳过（镜头特效/动画，引用PlayerCamera）
///   HandleSounds            - 跳过（玩家音效）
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

    // ─── HandleBody: 完全跳过，由NpcController管理 ───

    [HarmonyPatch(typeof(Body), "HandleBody")]
    public static class HandleBody_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance, Painkillers pnk) => !IsNpc(__instance);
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
