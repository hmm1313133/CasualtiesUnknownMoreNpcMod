using System;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.DebugTools;
using CUMoreNpcMod.Ecology;
using CUMoreNpcMod.Patches;
using CUMoreNpcMod.Util;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CUMoreNpcMod;

[BepInPlugin(ModGuid, ModName, ModVersion)]
// Together（联机）为软依赖：保证其先于本 Mod 加载，启动时即可检测并按其补丁顺序排在后面。
[BepInDependency("CasualtiesMP", BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string ModGuid = "com.cu.morenpcmod";
    public const string ModName = "Casualties: Unknown - More NPCs Mod";
    public const string ModVersion = "0.11.1.0";

    internal static ManualLogSource Log = null!;

    /// <summary>诊断日志开关配置项（设置菜单行内切换用，Awake 时绑定）。</summary>
    internal static BepInEx.Configuration.ConfigEntry<bool>? VerboseLogsEntry;

    /// <summary>NPC 与玩家角色碰撞开关（设置菜单行内切换用，Awake 时绑定）。</summary>
    internal static BepInEx.Configuration.ConfigEntry<bool>? NpcPlayerCollisionEntry;

    /// <summary>玩家对友好同伴伤害开关（设置菜单行内切换用，Awake 时绑定）。</summary>
    internal static BepInEx.Configuration.ConfigEntry<bool>? PlayerCompanionDamageEntry;

    /// <summary>行为层任务仲裁器开关（阶段 2；关闭回到旧优先级链/FSM，控制台 npcai arbiter on/off 可临时切换）。</summary>
    internal static BepInEx.Configuration.ConfigEntry<bool>? TaskArbiterEntry;

    /// <summary>控制台临时覆盖（npcai arbiter on/off，不写回配置文件；null = 使用配置）。</summary>
    internal static bool? TaskArbiterOverride;

    /// <summary>Raider/Companion 是否使用任务仲裁器（配置未绑定时默认开启）。</summary>
    internal static bool UseTaskArbiter => TaskArbiterOverride ?? TaskArbiterEntry?.Value ?? true;

    private NpcFramework _framework = null!;
    private NpcDebugHotkeys _debugHotkeys = null!;
    private UpdateNotifier _updateNotifier = null!;
    private EcologyRuntime _ecology = null!;
    private Harmony _harmony = null!;
    private bool _pendingWorldReady;
    private float _sceneLoadTimer;
    private int _primarySceneHandle = -1;
    private bool _requireGenerationCycle;
    private bool _sawWorldGenerating;
    private int _worldStableFrames;
    private float _nextNetworkErrorLog;

    private void Awake()
    {
        Log = Logger;
        _instance = this;

        _framework = new NpcFramework(Config, Logger);
        _framework.Initialize();
        _ecology = new EcologyRuntime(Logger, new EcologyConfig(Config));

        // 初始化KrokMP兼容层（反射收口，KrokMP缺失时单机行为不变）
        NpcKrokMpCompat.Initialize();

        // 扫描 NPC 皮肤包（自有 skinpacks/ + ChangeSkinMP/resources/ 生态兼容）
        NpcSkinCatalog.Initialize();

        _debugHotkeys = new NpcDebugHotkeys(Logger);

        // 详细诊断日志会产生大量同步 I/O，仅在排查问题时手动开启（F10 可切换）
        VerboseLogsEntry = Config.Bind("Debug", "VerboseNpcLogs", false,
            "是否输出NPC详细诊断日志（寻路/蹬墙/传送决策细节）。排查问题时开启。");
        NpcDbg.Enabled = VerboseLogsEntry.Value;

        // 输入序列规划（地面段图 + 仿真生成的机动边 + 脚本回放执行）。关闭后路径模式回到旧的 PathFollower/NpcMotor 管线，便于对比
        CUMoreNpcMod.Behavior.SurfaceNavigator.Enabled = Config.Bind("Pathfinding", "InputSequencePlanner", true,
            "路径跟随使用输入序列规划器（规划逐帧操作脚本，执行层回放）。关闭则使用旧的反应式管线。控制台 npcnav on/off 可临时切换。").Value;

        // 起跳窗口求解：关闭=线性扫描（每侧最多 10 次回放，窗口保证连续）；开启=指数探测 + 二分（省回放，但窗口内部可能出现未校验的失败点）
        CUMoreNpcMod.Behavior.ManeuverGen.BinaryWindow = Config.Bind("Pathfinding", "WindowBinarySearch", false,
            "起跳窗口用指数探测+二分求解（省建边回放次数）。关闭则用线性扫描。开启后请用 npcnav stats 对比边落点成功率、npcnav bench 看 window 阶段耗时。").Value;

        // 行为层任务仲裁器（档位 + 护盾 + 抢占退出 + 超时）。关闭后 Raider/Companion 回到旧的优先级链/FSM，便于对比
        TaskArbiterEntry = Config.Bind("Behavior", "TaskArbiter", true,
            "Raider/伙伴使用任务仲裁器决策。关闭则使用旧的优先级链与状态机。控制台 npcai arbiter on/off 可临时切换。");

        // 威胁表（行为层重构方案 §4.2）：Raider 是否把伙伴列为攻击目标及其相对玩家的权重（仅任务仲裁器模式生效）
        CUMoreNpcMod.Behavior.ThreatBook.HostileTargetsCompanions = Config.Bind("Behavior", "RaiderTargetCompanions", true,
            "Raider 会把伙伴当作攻击目标（受击还击、主动交战）。关闭后 Raider 只攻击玩家，伙伴在对 Raider 作战中不会被还击。仅任务仲裁器模式生效。").Value;
        CUMoreNpcMod.Behavior.ThreatBook.CompanionWeight = Config.Bind("Behavior", "RaiderCompanionTargetWeight", 0.8f,
            new BepInEx.Configuration.ConfigDescription("Raider 选择伙伴作为目标时相对玩家的权重（1 = 与玩家相同）。",
                new BepInEx.Configuration.AcceptableValueRange<float>(0f, 2f))).Value;

        // 悬停 NPC 按 R 查看其健康菜单（可对 NPC 用药）
        NpcWoundViewPatch.EnabledEntry = Config.Bind("General", "NpcHealthView", true,
            "悬停 NPC 按 R 查看其健康菜单，可对 NPC 使用药品。");
        NpcWoundViewPatch.UnconsciousOnlyEntry = Config.Bind("General", "NpcHealthViewUnconsciousOnly", false,
            "仅昏迷的 NPC 可被查看健康菜单。");
        NpcWoundViewPatch.InventoryEnabledEntry = Config.Bind("General", "NpcInventoryView", true,
            "悬停 NPC 按 Tab 打开其背包（联机时经 Together 的背包查看同步）。");
        NpcWoundViewPatch.MaxDistanceEntry = Config.Bind("General", "NpcHealthViewMaxDistance", 7f,
            "查看 NPC 健康菜单的最大距离。");
        NpcPlayerCollisionEntry = Config.Bind("General", "NpcPlayerCollision", true,
            "NPC 是否与玩家发生角色碰撞。关闭后玩家和 NPC 可以互相穿过。");
        PlayerCompanionDamageEntry = Config.Bind("General", "PlayerCompanionDamage", true,
            "玩家是否能伤害友好同伴。关闭后仍可正常伤害敌对 NPC。");

        // 设置设置菜单（默认 F3，菜单内可改键）
        NpcSettingMenu.Init(Config.Bind("General", "SettingMenuKey", KeyCode.F3,
            "打开 NPC 设置设置菜单的热键（游戏内菜单里也可以改）。"));

        _harmony = new Harmony(ModGuid);
        NpcSpawnManager.SetLog(Logger);
        PatchTypesIndividually(_harmony);

        // 联机（Together）专属补丁：仅 Together 已加载时手动打
        NpcKrokMpCompat.ApplyPatches(_harmony);

        try
        {
            // 控制台命令兜底注册：正常走 ConsoleScript.RegisterAllCommands 的 Postfix；
            // 仅当原生命令已注册（Commands 非空，如热重载场景）才在此直接注册。
            if (ConsoleScript.Commands.Count > 0)
                NpcConsoleCommands.Register();
        }
        catch (Exception ex)
        {
            Log.LogError($"Console command registration failed: {ex}");
        }

        Log.LogInfo($"{ModName} v{ModVersion} loaded. Enabled={_framework.EffectiveMode != NpcFeatureMode.Disabled}, KrokMP={_framework.KrokMpDetected}");
        Log.LogInfo($"NPC catalog count: {_framework.Catalog.Count}");
        Log.LogInfo(_framework.DescribeCompatibility());

        _updateNotifier = new UpdateNotifier();

        SceneManager.sceneLoaded += OnSceneLoaded;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
    }

    private static void PatchTypesIndividually(Harmony harmony)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var patched = 0;
        var failed = 0;

        // 本程序集编译期引用了 Together（软依赖）。未安装 Together 时个别类型可能无法加载，
        // 取能加载的部分继续打补丁（Together 专属补丁本就由 NpcKrokMpCompat 手动应用）。
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
            Log.LogInfo($"Some types skipped (optional dependency missing): {ex.LoaderExceptions?.Length ?? 0}");
        }

        foreach (var type in types)
        {
            if (type == null) continue;
            if (type.GetCustomAttributes(typeof(HarmonyPatch), inherit: false).Length == 0)
                continue;

            try
            {
                harmony.CreateClassProcessor(type).Patch();
                patched++;
            }
            catch (Exception ex)
            {
                failed++;
                Log.LogError($"Harmony patch type failed: {type.FullName}: {ex}");
            }
        }

        Log.LogInfo($"Harmony patch types installed: {patched}, failed: {failed}");
    }

    /// <summary>RegenerateWorld 协程开始时冻结生态，并要求观察完整生成周期后再就绪。</summary>
    internal static void NotifyWorldRegenerationStarted()
    {
        if (_instance == null) return;
        _instance._ecology.OnWorldRegenerationStarted();
        _instance._pendingWorldReady = true;
        _instance._sceneLoadTimer = 0f;
        _instance._requireGenerationCycle = true;
        _instance._sawWorldGenerating = false;
        _instance._worldStableFrames = 0;
    }

    [Obsolete("Use NotifyWorldRegenerationStarted")]
    internal static void RearmWorldReady() => NotifyWorldRegenerationStarted();

    private static Plugin? _instance;

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (mode == LoadSceneMode.Additive)
        {
            Log.LogInfo($"[Plugin] Additive scene loaded: {scene.name}; ecology state preserved.");
            return;
        }

        _primarySceneHandle = scene.handle;
        NpcFeedbackScope.Reset();
        NpcSpawnManager.OnWorldUnloaded();
        _ecology.OnWorldReset();
        NpcPathfinder.ClearAllCaches();
        _pendingWorldReady = true;
        _sceneLoadTimer = 0f;
        _requireGenerationCycle = false;
        _sawWorldGenerating = false;
        _worldStableFrames = 0;
        Log.LogInfo($"[Plugin] Scene loaded: {scene.name} (mode={mode}), pending world ready check.");
    }

    private void OnSceneUnloaded(Scene scene)
    {
        if (scene.handle != _primarySceneHandle)
        {
            Log.LogInfo($"[Plugin] Additive scene unloaded: {scene.name}; ecology state preserved.");
            return;
        }

        _primarySceneHandle = -1;
        NpcSpawnManager.OnWorldUnloaded();
        _ecology.OnWorldReset();
        NpcPathfinder.ClearAllCaches();
        _pendingWorldReady = false;
        Log.LogInfo($"[Plugin] Primary scene unloaded: {scene.name}, NPCs cleaned up.");
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
        if (_ecology != null)
            _ecology.Shutdown();
    }

    private void Update()
    {
        _updateNotifier?.Tick();
        _debugHotkeys?.Tick();
        NavBench.Tick();
        NpcAutoTest.Tick();
        if (!NavBench.Running) CUMoreNpcMod.Behavior.SurfacePrewarm.Tick();
        NpcCommandMenu.Tick();
        NpcSettingMenu.Tick();
        NpcWoundViewPatch.Tick();
        // 联机协议异常不能打断本帧其余逻辑（生态 Tick、世界就绪检测）。
        try { NpcNetworkProtocol.Tick(); }
        catch (Exception ex)
        {
            if (Time.unscaledTime >= _nextNetworkErrorLog)
            {
                _nextNetworkErrorLog = Time.unscaledTime + 30f;
                Log.LogError($"[NpcNetworkProtocol] Tick failed: {ex}");
            }
        }
        if (NpcKrokMpCompat.Available)
            NpcKrokMpCompat.ApplyPatches(_harmony);

        if (_pendingWorldReady)
        {
            _sceneLoadTimer += Time.deltaTime;
            var worldGenerating = false;
            var worldExists = false;
            try
            {
                var world = WorldGeneration.world;
                worldGenerating = world != null && world.generatingWorld;
                worldExists = world != null && world.worldExists;
            }
            catch { }

            if (worldGenerating)
            {
                _sawWorldGenerating = true;
                _worldStableFrames = 0;
            }
            else if (worldExists && (!_requireGenerationCycle || _sawWorldGenerating))
            {
                _worldStableFrames++;
            }
            else
            {
                _worldStableFrames = 0;
            }

            if (_sceneLoadTimer >= 1f && _worldStableFrames >= 2)
            {
                Body? playerBody = null;
                try { playerBody = PlayerCamera.main?.body; }
                catch { }
                var dedicatedWorldReady = playerBody == null
                    && NpcKrokMpCompat.IsDedicatedServer
                    && NpcKrokMpCompat.IsWorldGenerated();

                if (playerBody != null || dedicatedWorldReady)
                {
                    _pendingWorldReady = false;
                    _requireGenerationCycle = false;
                    Log.LogInfo(playerBody != null
                        ? "[Plugin] Stable generated world and player body detected."
                        : "[Plugin] Dedicated server stable world detected.");
                    _ecology.OnWorldReady();
                }
                else if (_sceneLoadTimer > 30f && !NpcKrokMpCompat.IsDedicatedServer)
                {
                    _pendingWorldReady = false;
                    Log.LogInfo("[Plugin] No player body detected after 30s, likely main menu. Skipping world ready.");
                }
            }
        }

        _ecology.Tick(Time.deltaTime);
    }

    private void OnGUI()
    {
        _updateNotifier?.OnGUI();
    }
}
