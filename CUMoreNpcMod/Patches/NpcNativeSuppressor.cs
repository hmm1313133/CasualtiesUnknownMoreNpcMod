using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 原生逻辑抑制器：健康和生理循环保持原生执行；仅通过 Harmony 补丁抑制会把
/// NPC 当作本地玩家处理的音效、视觉和输入副作用。
///
/// 原生Body.Update()每帧调用以下方法：
///   HandleVariableUpdates   - 保留（计时器更新，attackCooldown/jumpCooldown等）
///   HandleBody              - 保留（失血/疼痛/休克/意识/Ragdoll）
///   HandleBodyTemperature   - 保留（温度、湿度与热伤害）
///   HandleDogWaterShaking   - 跳过（视觉效果）
///   HandleRadiationSickness - 保留（辐射病）
///   HandlePeriodicChecks    - 保留；仅屏蔽脑损伤的玩家 UI、输入、掉物和协程分支
///   HandleGroundedState     - 保留（地面检测，NPC移动依赖）
///   HandlePhysics           - 保留（物理/crouch检测，NPC移动依赖）
///   HandleVisuals           - 保留（动画驱动/朝向翻转，对NPC原生运行，无对应补丁）
///   HandleSounds            - 跳过（玩家音效）
///   HandleCirculation       - 保留（bloodOxygen/bloodPressure/brainHealth原生管理），Postfix抑制心跳声
///
/// 关键修复：
/// - Stand() Postfix: standLerpTime=1f（Stand设置0导致actualMaxSpeed=0，NPC无法水平移动）
/// - Start() Prefix: 创建bodyAffect（否则Jump/HandlePhysics中NRE）
///
/// NPC生命与死亡由原生 Body/Limb 维护；NpcController仅观察并处理AI和死亡后业务。
/// </summary>
public static class NpcNativeSuppressor
{
    private static PropertyInfo? _currentTempMoveMultProp;
    private static PropertyInfo? _currentWeightMoveMultProp;
    private static PropertyInfo? _bleedingSpeedMultProp;
    private static PropertyInfo? _bleedClottingSpeedProp;
    private static PropertyInfo? _thirstBloodPressureProp;
    [System.ThreadStatic] private static int _npcLimbFeedbackDepth;
    [System.ThreadStatic] private static int _npcAttackDepth;
    private static readonly ConditionalWeakTable<Skills, object> NpcSkills = new();
    private static readonly object NpcSkillsMarker = new();

    /// <summary>登记克隆 NPC 独立持有的技能对象，阻止其经验变更。</summary>
    public static void RegisterNpcSkills(Skills skills)
    {
        if (skills == null) return;
        NpcSkills.Remove(skills);
        NpcSkills.Add(skills, NpcSkillsMarker);
    }

    /// <summary>标记缺少攻击者参数的原生攻击调用属于 NPC。</summary>
    public static void BeginNpcAttack() => _npcAttackDepth++;

    public static void EndNpcAttack()
    {
        if (_npcAttackDepth > 0) _npcAttackDepth--;
    }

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

    // ─── 睡眠豁免（伙伴 mindwipe 昏睡演出，P3） ───
    // HandlePhysics Postfix 默认每帧强制 NPC sleeping=false；
    // 昏睡阶段加入此集合以允许 sleeping=true，苏醒时移除。
    private static readonly HashSet<int> _sleepAllowed = new();

    public static void SetSleepAllowed(Body body, bool allowed)
    {
        if (body == null) return;
        var id = body.GetInstanceID();
        if (allowed) _sleepAllowed.Add(id);
        else _sleepAllowed.Remove(id);
    }

    /// <summary>
    /// 判断Body是否为NPC，用于补丁前缀判断。
    /// 检查NpcController（正式NPC）或NpcMarker（刚创建尚未挂载NpcController的Body）。
    /// </summary>
    private static bool IsNpc(Body body) => body != null && (
        body.GetComponent<NpcController>() != null ||
        body.GetComponent<NpcEntityFactory.NpcMarker>() != null);

    private static bool IsRemoteNetworkNpc(Body body) => IsNpc(body) && NpcKrokMpCompat.IsNetworkClient;

    // Body.Attack 同时负责动画、射线和原版玩家成长/社交副作用。
    // 保留攻击本体，在调用域内仅抑制没有攻击者参数的全局副作用。
    [HarmonyPatch(typeof(Body), nameof(Body.Attack))]
    public static class Body_Attack_Context_Patch
    {
        [HarmonyPrefix]
        public static void Prefix(Body __instance, out bool __state)
        {
            __state = IsNpc(__instance);
            if (__state) BeginNpcAttack();
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) EndNpcAttack();
        }
    }

    [HarmonyPatch(typeof(Skills), nameof(Skills.AddExp))]
    public static class Skills_AddExp_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Skills __instance) =>
            _npcAttackDepth == 0 && !NpcSkills.TryGetValue(__instance, out _);
    }

    [HarmonyPatch(typeof(TraderScript), nameof(TraderScript.AnimalHit))]
    public static class TraderScript_AnimalHit_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix() => _npcAttackDepth == 0;
    }

    private static void NormalizeNpcTemperature(Body body)
    {
        body.temperature = 37f;
        body.tempDiffFromNormal = 0f;
        body.clothingTemperature = 0f;

        if (_currentTempMoveMultProp == null)
            _currentTempMoveMultProp = typeof(Body).GetProperty("currentTemperatureMovementMult");
        _currentTempMoveMultProp?.SetValue(body, 1f);
    }

    /// <summary>
    /// 在 NPC Start 时写入原生周期检查的首个派生值（均为 private set）。
    /// 首次原生 HandlePeriodicChecks 执行后，这些字段完全由原生逻辑接管。
    /// 不初始化会导致首秒内出现严重系统故障：
    /// - currentTemperatureMovementMult=0 -> legSpeedMult=0 -> 无法移动
    /// - currentWeightMovementMult=0 -> legSpeedMult=0 -> 无法移动
    /// - bleedingSpeedMultiplier=0 -> bleedSpeedMult=0 -> 外出血不扣血
    /// - bleedClottingSpeed=0 -> bleedAmount永不凝血 -> 无限失血
    /// - thirstBloodPressure=0 -> bloodPressure计算为0 -> 触发纤颤 -> 全部NPC死亡
    /// </summary>
    private static void EnsureMoveMults(Body body)
    {
        if (_currentTempMoveMultProp == null)
            _currentTempMoveMultProp = typeof(Body).GetProperty("currentTemperatureMovementMult");
        if (_currentWeightMoveMultProp == null)
            _currentWeightMoveMultProp = typeof(Body).GetProperty("currentWeightMovementMult");
        if (_bleedingSpeedMultProp == null)
            _bleedingSpeedMultProp = typeof(Body).GetProperty("bleedingSpeedMultiplier");
        if (_bleedClottingSpeedProp == null)
            _bleedClottingSpeedProp = typeof(Body).GetProperty("bleedClottingSpeed");
        if (_thirstBloodPressureProp == null)
            _thirstBloodPressureProp = typeof(Body).GetProperty("thirstBloodPressure");

        float temperatureMovement = body.temperatureMovementCurve != null
            ? body.temperatureMovementCurve.Evaluate(body.temperature)
            : 1f;
        float weightMovement = body.weightMovementCurve != null
            ? body.weightMovementCurve.Evaluate(body.weightOffset)
            : 1f;
        _currentTempMoveMultProp?.SetValue(body, temperatureMovement);
        _currentWeightMoveMultProp?.SetValue(body, weightMovement);

        // 原生周期检查会在一秒内重算这些派生值；这里仅保证 NPC 激活后的首秒状态可用。
        float viscosityFactor = Mathf.InverseLerp(-100f, 0f, body.bloodViscosity);
        float clottingSpeed = 0.025f * viscosityFactor * Mathf.Clamp01(1f - body.venomCurrent / 20f);
        float bleedingSpeed = (0.01f + (1f - viscosityFactor) * 0.01f)
            * WorldGeneration.GetRunSettingFloat("bleedrate");
        _bleedingSpeedMultProp?.SetValue(body, bleedingSpeed);
        _bleedClottingSpeedProp?.SetValue(body, clottingSpeed);
        _thirstBloodPressureProp?.SetValue(body, 1f);
        body.overEncumberance = 0f;
    }

    // ─── Limb.ImpactDamage: 抑制PlayerCamera引用，让NPC使用原生伤害系统 ───

    /// <summary>
    /// 原生Limb.ImpactDamage在第390行调用PlayerCamera.main.shaker.Shake(force)，
    /// 对NPC会导致NRE。通过Prefix设置fallShakeCooldown>=0使该分支被跳过。
    ///
    /// 这样NPC就能完整使用原生伤害系统：
    /// - muscleHealth -= force * 0.33 / armor
    /// - skinHealth -= force * 0.33 / armor (概率触发)
    /// - bleedAmount = Max(bleedAmount, random(bleedAmount, (100-skinHealth)*0.4)) (force > jumpSpeed*2.6时)
    /// - internalBleeding += force * 0.22 / armor (vital/head, 概率触发)
    /// - brainHealth -= force * 0.04 / armor (head, force > jumpSpeed*1.8时)
    /// - Dislocate / BreakBone (概率触发)
    /// - pain += force * 0.4 / armor
    /// </summary>
    [HarmonyPatch(typeof(Limb), nameof(Limb.ImpactDamage))]
    public static class Limb_ImpactDamage_Patch
    {
        [HarmonyPrefix]
        public static void Prefix(Limb __instance)
        {
            if (__instance.body == null) return;
            if (!IsNpc(__instance.body)) return;
            // 使 if (body.fallShakeCooldown < 0f) 为false，跳过PlayerCamera.shaker.Shake
            __instance.body.fallShakeCooldown = 1f;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var play = AccessTools.Method(typeof(Sound), nameof(Sound.Play), new[]
            {
                typeof(string), typeof(Vector2), typeof(bool), typeof(bool), typeof(Transform),
                typeof(float), typeof(float), typeof(bool), typeof(bool)
            });
            var playIfPlayerFeedback = AccessTools.Method(
                typeof(Limb_ImpactDamage_Patch), nameof(PlayIfPlayerFeedback));

            foreach (var instruction in instructions)
            {
                if (instruction.Calls(play))
                {
                    // ImpactDamage中的headhit是二维玩家反馈，其余碰撞声为空间音效。
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = playIfPlayerFeedback;
                }

                yield return instruction;
            }
        }

        public static AudioSource? PlayIfPlayerFeedback(
            string clip, Vector2 pos, bool twoDimensional, bool pitchShift, Transform follow,
            float volume, float pitch, bool noReverb, bool ignoreMixer, Limb limb)
        {
            if (twoDimensional && limb.body != null && IsNpc(limb.body))
                return null;

            return Sound.Play(
                clip, pos, twoDimensional, pitchShift, follow, volume, pitch, noReverb, ignoreMixer);
        }
    }

    /// <summary>
    /// 原生 Dislocate/BreakBone 无条件震动 PlayerCamera.main，NPC 受伤时因此会让玩家
    /// 产生“自己也受伤”的反馈。保留 NPC 的全部伤情、疼痛和声音，只屏蔽该调用域内的震屏。
    /// </summary>
    [HarmonyPatch]
    public static class Limb_LocalPlayerFeedback_Patch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Limb), nameof(Limb.Dislocate));
            yield return AccessTools.Method(typeof(Limb), nameof(Limb.BreakBone));
        }

        [HarmonyPrefix]
        public static void Prefix(Limb __instance, out bool __state)
        {
            __state = __instance.body != null && IsNpc(__instance.body);
            if (__state)
                _npcLimbFeedbackDepth++;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                _npcLimbFeedbackDepth--;
        }
    }

    [HarmonyPatch(typeof(Shaker), nameof(Shaker.Shake))]
    public static class Shaker_Shake_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix() => _npcLimbFeedbackDepth == 0;
    }

    // ─── Stand Postfix: 修复actualMaxSpeed=0 ───

    /// <summary>
    /// Stand()在检测到脚下有地面时设置bodyLerpFromRagdoll=true; standLerpTime=0f。
    /// actualMaxSpeed = legSpeedMult * maxSpeed * (bodyLerpFromRagdoll ? standLerpTime : 1f)²
    /// 当standLerpTime=0时，actualMaxSpeed=0，FixedUpdate中rb.velocity.x < 0永远为false，
    /// NPC从静止状态无法获得水平推力。
    ///
    /// 原生Start()在Stand()后设置standLerpTime=1f。
    /// 我们跳过了Start，所以必须在Postfix中直接设置。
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

    [HarmonyPatch(typeof(Limb), "Update")]
    public static class Limb_Update_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Limb __instance) => __instance.body == null || !IsRemoteNetworkNpc(__instance.body);
    }

    [HarmonyPatch(typeof(Body), "HandleBodyTemperature")]
    public static class HandleBodyTemperature_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance)
        {
            if (!IsNpc(__instance)) return true;
            NormalizeNpcTemperature(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(Body), "HandleRadiationSickness")]
    public static class HandleRadiationSickness_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsRemoteNetworkNpc(__instance);
    }

    [HarmonyPatch(typeof(Body), nameof(Body.HandleCirculation))]
    public static class HandleCirculation_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsRemoteNetworkNpc(__instance);

        // 放行原生HandleCirculation，让NPC享受完整的血液循环：
        // bloodOxygen/bloodPressure/heartRate/brainHealth 全部由原生系统管理。

    }

    /// <summary>
    /// 原生周期检查负责血压、凝血、免疫、感染、栓塞、卒中、负重和装备派生值。
    /// NPC 完整放行这些机制，但脑健康低于 95 时原版会直接操作 PlayerCamera.main、
    /// 反转玩家输入、丢弃装备并启动 FlashBrain。将 braindamagefx 的读取替换为按当前
    /// Body 判断，确保该分支只可能为本地玩家执行。
    /// </summary>
    [HarmonyPatch(typeof(Body), "HandlePeriodicChecks")]
    public static class HandlePeriodicChecks_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsRemoteNetworkNpc(__instance);

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var getRunSettingBool = AccessTools.Method(
                typeof(WorldGeneration), nameof(WorldGeneration.GetRunSettingBool));
            var getBrainDamageFx = AccessTools.Method(
                typeof(HandlePeriodicChecks_Patch), nameof(GetBrainDamageFx));

            foreach (var instruction in instructions)
            {
                if (instruction.Calls(getRunSettingBool))
                {
                    // 设置键 string 已在栈上；追加当前 Body 后用辅助方法整体替换原调用，
                    // 辅助方法签名 (string, Body) 与原调用 (string) 的栈布局保持兼容。
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = getBrainDamageFx;
                }

                yield return instruction;
            }
        }

        public static bool GetBrainDamageFx(string key, Body body)
        {
            var enabled = WorldGeneration.GetRunSettingBool(key);
            return enabled && (key != "braindamagefx" || !IsNpc(body));
        }
    }

    /// <summary>
    /// HandleVisuals的水滴效果没有使用当前Body，而是直接写入PlayerCamera。
    /// 仅允许本地玩家Body触发，NPC仍保留液体状态和物理效果。
    /// </summary>
    [HarmonyPatch(typeof(Body), "HandleVisuals")]
    public static class HandleVisuals_Patch
    {
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var setDroplets = AccessTools.Method(typeof(PlayerCamera), nameof(PlayerCamera.SetDroplets));
            var setDropletsIfPlayer = AccessTools.Method(
                typeof(HandleVisuals_Patch), nameof(SetDropletsIfPlayer));

            foreach (var instruction in instructions)
            {
                if (instruction.Calls(setDroplets))
                {
                    // 原调用栈为 (PlayerCamera, Color)，补入当前Body作为归属判断。
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = setDropletsIfPlayer;
                }

                yield return instruction;
            }
        }

        public static void SetDropletsIfPlayer(PlayerCamera camera, Color color, Body body)
        {
            if (body != null && PlayerCamera.main != null && PlayerCamera.main.body == body)
                camera.SetDroplets(color);
        }
    }

    [HarmonyPatch(typeof(Body), "HandleSounds")]
    public static class HandleSounds_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    [HarmonyPatch]
    public static class Vomiter_PlayerFeedback_Patch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            // 只补丁普通入口方法。协程 MoveNext 的 arg0 是状态机实例，追加后会破坏原调用栈，
            // 导致 Harmony 生成无效 IL，并使整个 PatchAll 提前中断。
            yield return AccessTools.Method(typeof(Vomiter), nameof(Vomiter.Vomit));
            yield return AccessTools.Method(typeof(Vomiter), nameof(Vomiter.VomitBlood));
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var isEntryMethod = __originalMethod.DeclaringType == typeof(Vomiter);
            var setTimeScale = AccessTools.Method(typeof(PlayerCamera), nameof(PlayerCamera.SetTimeScale));
            var play = AccessTools.Method(typeof(Sound), nameof(Sound.Play), new[]
            {
                typeof(string), typeof(Vector2), typeof(bool), typeof(bool), typeof(Transform),
                typeof(float), typeof(float), typeof(bool), typeof(bool)
            });
            var setTimeScaleIfPlayer = AccessTools.Method(
                typeof(Vomiter_PlayerFeedback_Patch), nameof(SetTimeScaleIfPlayer));
            var playIfPlayer = AccessTools.Method(
                typeof(Vomiter_PlayerFeedback_Patch), nameof(PlayIfPlayer));

            foreach (var instruction in instructions)
            {
                if (instruction.Calls(setTimeScale))
                {
                    // 原调用栈为 (PlayerCamera, SpeedType, bool)，追加当前Vomiter。
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = setTimeScaleIfPlayer;
                }
                else if (isEntryMethod && instruction.Calls(play))
                {
                    // Vomit/VomitBlood入口中的唯一Sound.Play是玩家专属的二维预警音；
                    // 协程末尾的空间呕吐声仍应保留。
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = playIfPlayer;
                }

                yield return instruction;
            }
        }

        private static Body? GetVomiterBody(object owner)
        {
            var vomiter = owner as Vomiter;
            if (vomiter != null)
                return vomiter.GetComponent<Body>();

            var hostField = owner.GetType().GetField(
                "<>4__this", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return (hostField?.GetValue(owner) as Vomiter)?.GetComponent<Body>();
        }

        public static void SetTimeScaleIfPlayer(
            PlayerCamera camera, PlayerCamera.SpeedType speed, bool switchSound, object owner)
        {
            var body = GetVomiterBody(owner);
            if (body == null || !IsNpc(body))
                camera.SetTimeScale(speed, switchSound);
        }

        public static AudioSource? PlayIfPlayer(
            string clip, Vector2 pos, bool twoDimensional, bool pitchShift, Transform follow,
            float volume, float pitch, bool noReverb, bool ignoreMixer, object owner)
        {
            var body = GetVomiterBody(owner);
            return body != null && IsNpc(body)
                ? null
                : Sound.Play(clip, pos, twoDimensional, pitchShift, follow, volume, pitch, noReverb, ignoreMixer)!;
        }
    }

    [HarmonyPatch(typeof(Body), "HandleDogWaterShaking")]
    public static class HandleDogWaterShaking_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance) => !IsNpc(__instance);
    }

    // ─── HandleBody: 放行原生逻辑，Postfix只补充原生缺失的部分 ───

    /// <summary>
    /// 放行原生HandleBody，让NPC享受原生的：
    /// - 失血: bloodVolume -= IntBleedingClamped() * dt * 0.0057（内出血）
    /// - 疼痛->休克: averagePain > 99 -> shock=100 -> Ragdoll
    /// - 意识计算: 基于bloodOxygen/bloodPressure/brainHealth/pain等
    /// - shock衰减: shock -= dt * 10 (conscious时)
    /// - brainHealth自愈: +0.003/s
    /// - Ragdoll触发: standing && (!conscious || shock>10) -> Ragdoll
    ///
    /// 外出血失血和凝血由Limb.Update()原生处理（bloodVolume -= bleedAmount * bleedSpeedMult * dt），
    /// 不需要在Postfix中手动模拟。
    /// bloodOxygen/bloodPressure/brainHealth 由HandleCirculation原生管理（已放行）。
    /// Postfix只补充原生不做的：
    /// 1. 重置饥饿/口渴/疲劳（防止NPC饿死）
    /// 2. 阻止回光返照
    /// </summary>
    [HarmonyPatch(typeof(Body), "HandleBody")]
    public static class HandleBody_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance)
        {
            if (!IsNpc(__instance)) return true;
            NormalizeNpcTemperature(__instance);
            return !IsRemoteNetworkNpc(__instance);
        }

        [HarmonyPostfix]
        public static void Postfix(Body __instance)
        {
            if (!IsNpc(__instance) || IsRemoteNetworkNpc(__instance)) return;
            if (!__instance.alive) return;

            // NPC 不参与补给行为，因此只维持其无补给基线；耐力和负重必须继续由原生循环管理。
            __instance.hunger = 100f;
            __instance.thirst = 100f;
            __instance.energy = 100f;

            // NPC 不应触发玩家专属的回光返照恢复路径。
            __instance.triedRollingLastStand = true;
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
        /// <summary>
        /// v5.4: "能否站起"问的是**头顶净空**，不是"整个身体能否放下"。旧版用整个站立盒
        /// （90%）判定，而 NPC 正常站立时身体本就不嵌墙 -> 几乎恒为 true，于是低顶隧道里
        /// room=True 会走 requested=false 分支把 crouchAmount 清零，NPC 被强制站起撞头。
        /// 日志实证：原生已把 amount 推到 0.96/0.92，同帧被按 req=False room=True 清零，
        /// 且 req=True 全程出现 0 次（该蹲不蹲的机制根因）。
        /// 与 NpcPathFollower.HasStandingHeadroom 同口径，保证"能否站起"判定一致。
        /// </summary>
        private static bool HasStandingRoom(Body body)
        {
            var h = body.origColSize.y;
            var aboveHead = (Vector2)body.transform.position + new Vector2(0f, h * 0.65f);
            var size = new Vector2(body.origColSize.x * 0.8f, h * 0.3f);
            return Physics2D.OverlapBox(aboveHead, size, 0f,
                LayerMask.GetMask("Ground")) == null;
        }

        /// <summary>v5: 按当前 crouchAmount 同步碰撞盒（与原生 HandlePhysics:3318-3319 同一公式）。</summary>
        private static void ApplyCrouchCollider(Body body)
        {
            var t = Mathf.Clamp01(body.crouchAmount);
            body.col.size = Vector2.Lerp(body.origColSize, body.origColSize * new Vector2(1f, 0.5f), t);
            body.col.offset = Vector2.Lerp(Vector2.zero, new Vector2(0f, (0f - body.origColSize.y) * 0.25f), t);
        }

        /// <summary>v4.3: 蹲姿诊断（仅状态位变化时输出），用于定位"该蹲不蹲"。位：1=mod请求 2=原生判定 4=可站立。</summary>
        private static readonly Dictionary<int, int> _crouchDiag = new();

        [HarmonyPostfix]
        public static void Postfix(Body __instance)
        {
            if (!IsNpc(__instance)) return;

            var id = __instance.GetInstanceID();
            var requested = _crouchRequested.Contains(id);
            var nativeWants = __instance.crouching;   // 原生本帧OverlapBox的判定结果（未被覆盖前）
            var amountBefore = __instance.crouchAmount;
            var hasRoom = HasStandingRoom(__instance);

            if (requested)
            {
                __instance.crouching = true;
                // v5: 补偿Postfix时机造成的1帧延迟——原生本帧的lerp已用旧的crouching执行过，
                // 这里按同一公式再推进一次并同步碰撞盒，让"进入蹲姿"更及时
                // （用户反馈"会蹲下了但有点延迟"，预蹲不及时还会导致低洞入口撞头）。
                if (amountBefore < 1f && __instance.currentClimbable == null)
                {
                    __instance.crouchAmount = Mathf.Lerp(amountBefore, 1f, Time.deltaTime * 6f);
                    ApplyCrouchCollider(__instance);
                }
            }
            else if (hasRoom)
            {
                __instance.crouching = false;
                // v4: 反制原生本帧已执行的蹲下累积。原生 HandlePhysics(3304) 只有
                // OverlapBox(上半身)→crouching=true，NPC 没有玩家输入重写；Postfix 在上面
                // 只影响"下一帧 lerp 之前"，而下一帧 OverlapBox 仍会命中（贴墙/贴坡上半身
                // 被挡、落地 crouchAmount+=0.42）→ crouchAmount 被持续 lerp 到 1 且永不回落，
                // NPC 永远蹲着（速度减半、跳跃被门控吞掉、"蹲在坡前不动"）。只有真正站不起来
                // 时才保留原生蹲姿。
                // v5.4: 该分支改为"头顶确实有空才站起"。旧版无条件 crouching=false，
                // 低顶处原生判定本是对的（该蹲），却被 mod 按 req=false 推翻——
                // mod 没请求蹲 != 能站起。头顶无空时保留原生 crouching=true，让NPC蹲着通过。
                if (amountBefore > 0.001f)
                {
                    __instance.crouchAmount = 0f;
                    __instance.col.size = __instance.origColSize;
                    __instance.col.offset = Vector2.zero;
                }
            }

            // v4.3: 蹲姿诊断——只在状态位变化时输出一行，便于定位"该蹲不蹲/站不起来"。
            var state = (requested ? 1 : 0) | (nativeWants ? 2 : 0) | (hasRoom ? 4 : 0);
            if (!_crouchDiag.TryGetValue(id, out var prevState) || prevState != state)
            {
                _crouchDiag[id] = state;
                DebugTools.NpcDbg.Log(
                    $"[Suppress] crouch req={requested} native={nativeWants} room={hasRoom} " +
                    $"amount={amountBefore:F2} pos={(Vector2)__instance.transform.position}");
            }

            // v2.5: 原生趴地锁解除。HandlePhysics末尾：
            //   crouchAmount = Max(crouchAmount, 1f - energy)              // 体力耗尽趴地
            //   crouchAmount = Max(crouchAmount, (harmer.timeWasStill-25f)*0.1f)  // 静止25s趴地
            // energy以~0.07/s持续消耗且NPC无睡眠/咖啡恢复手段 -> 长时间存活的NPC
            // 体力耗尽被锁趴地：crouching=false请求无效（Max钳死1.0），
            // PathFollower"stand before"死等 -> stuck（日志实证：stand before Drop
            // crouch=1.00连续4次+stuck 2.5s，用户观察"NPC蹲着不动/连下蹲都不对劲"）。
            // 驻守/等待NPC静止超25s也会被timeWasStill逐步压趴。
            // 维持energy下限+钳制timeWasStill<20（不压crouchAmount且不触发恐慌分支），
            // 姿态控制权完全归_crouchRequested。
            if (__instance.energy < 20f) __instance.energy = 20f;
            if (__instance.harmer != null && __instance.harmer.timeWasStill > 15f)
                __instance.harmer.timeWasStill = 15f;

            __instance.forceWalk = false;
            // 睡眠豁免集合中的 NPC（mindwipe 昏睡演出）不强制清醒
            if (!_sleepAllowed.Contains(__instance.GetInstanceID()))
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
