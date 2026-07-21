using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.DebugTools;
using CUMoreNpcMod.Util;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CUMoreNpcMod;

[BepInPlugin(ModGuid, ModName, ModVersion)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string ModGuid = "com.cu.morenpcmod";
    public const string ModName = "Casualties: Unknown - More NPCs Mod";
    public const string ModVersion = "0.4.0.0";

    internal static ManualLogSource Log = null!;

    /// <summary>诊断日志开关配置项（沙盒菜单行内切换用，Awake 时绑定）。</summary>
    internal static BepInEx.Configuration.ConfigEntry<bool>? VerboseLogsEntry;

    private NpcFramework _framework = null!;
    private NpcDebugHotkeys _debugHotkeys = null!;
    private UpdateNotifier _updateNotifier = null!;
    private int _tickCounter;
    private bool _pendingWorldReady;
    private float _sceneLoadTimer;

    private void Awake()
    {
        Log = Logger;
        _instance = this;

        _framework = new NpcFramework(Config, Logger);
        _framework.Initialize();

        // 初始化KrokMP兼容层（反射收口，KrokMP缺失时单机行为不变）
        NpcKrokMpCompat.Initialize();

        // 扫描 NPC 皮肤包（自有 skinpacks/ + ChangeSkinMP/resources/ 生态兼容）
        NpcSkinCatalog.Initialize();

        _debugHotkeys = new NpcDebugHotkeys(Logger);

        // 开发期详细诊断日志（F10 运行时可切换；release 前改默认 false）
        VerboseLogsEntry = Config.Bind("Debug", "VerboseNpcLogs", true,
            "是否输出NPC详细诊断日志（寻路/蹬墙/传送决策细节）。排查问题时开启。");
        NpcDbg.Enabled = VerboseLogsEntry.Value;

        // 沙盒设置菜单（默认 F2，菜单内可改键；与 ExpieNPCMod 的 F2 冲突时改绑即可）
        NpcSandboxMenu.Init(Config.Bind("General", "SandboxMenuKey", KeyCode.F2,
            "打开 NPC 沙盒设置菜单的热键（游戏内菜单里也可以改）。"));

        try
        {
            var harmony = new Harmony(ModGuid);
            NpcSpawnManager.SetLog(Logger);
            harmony.PatchAll();

            // KrokMP 客户端补丁（仅KrokMP可用时手动打，接收编码名字同步的皮肤元数据）
            Patches.NpcKrokMpClientPatches.Apply(harmony);

            // 控制台命令兜底注册：正常走 ConsoleScript.RegisterAllCommands 的 Postfix；
            // 仅当原生命令已注册（Commands 非空，如热重载场景）才在此直接注册，
            // 绝不抢先写入——否则 ConsoleScript.Start:148 会跳过全部原生命令注册。
            if (ConsoleScript.Commands.Count > 0)
                NpcConsoleCommands.Register();
        }
        catch (Exception ex)
        {
            Log.LogError($"PatchAll() threw: {ex}");
        }

        Log.LogInfo($"{ModName} v{ModVersion} loaded. Enabled={_framework.EffectiveMode != NpcFeatureMode.Disabled}, KrokMP={_framework.KrokMpDetected}");
        Log.LogInfo($"NPC catalog count: {_framework.Catalog.Count}");
        Log.LogInfo(_framework.DescribeCompatibility());

        _updateNotifier = new UpdateNotifier();

        SceneManager.sceneLoaded += OnSceneLoaded;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
    }

    /// <summary>
    /// 世界重建（RegenerateWorld 同场景不换场景）后重新武装 world-ready 检测。
    /// 由 WorldRegenPatch 调用；Update 会等 generatingWorld=false 再触发 OnWorldReady。
    /// </summary>
    internal static void RearmWorldReady()
    {
        if (_instance != null)
        {
            _instance._pendingWorldReady = true;
            _instance._sceneLoadTimer = 0f;
        }
    }

    private static Plugin? _instance;

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        // 新场景加载时先清理旧世界状态（NPC、预制体、缓存）
        NpcSpawnManager.OnWorldUnloaded();
        NpcPathfinder.ClearAllCaches();
        // 延迟检测是否为游戏场景（有玩家Body时触发OnWorldReady）
        _pendingWorldReady = true;
        _sceneLoadTimer = 0f;
        Log.LogInfo($"[Plugin] Scene loaded: {scene.name} (mode={mode}), pending world ready check.");
    }

    private void OnSceneUnloaded(Scene scene)
    {
        // 场景卸载时清理所有NPC和缓存
        NpcSpawnManager.OnWorldUnloaded();
        NpcPathfinder.ClearAllCaches();
        _pendingWorldReady = false;
        Log.LogInfo($"[Plugin] Scene unloaded: {scene.name}, NPCs cleaned up.");
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
    }

    private void Update()
    {
        _updateNotifier?.Tick();
        _debugHotkeys?.Tick();
        NpcCommandMenu.Tick();
        NpcSandboxMenu.Tick();

        // 场景加载后检测玩家Body是否存在，存在则标记世界就绪
        if (_pendingWorldReady)
        {
            _sceneLoadTimer += Time.deltaTime;
            // 世界重建中（RegenerateWorld协程进行期）等待生成完成
            var worldGenerating = false;
            try { worldGenerating = WorldGeneration.world != null && WorldGeneration.world.generatingWorld; }
            catch { }
            if (_sceneLoadTimer >= 1f && !worldGenerating)
            {
                Body? playerBody = null;
                try { playerBody = PlayerCamera.main?.body; }
                catch { /* PlayerCamera may not be ready yet */ }

                // 专用服务器无本地玩家Body：回落到KrokMP世界生成判定
                var dedicatedWorldReady = playerBody == null
                    && NpcKrokMpCompat.IsDedicatedServer
                    && NpcKrokMpCompat.IsWorldGenerated();

                if (playerBody != null || dedicatedWorldReady)
                {
                    _pendingWorldReady = false;
                    Log.LogInfo(playerBody != null
                        ? "[Plugin] Player body detected, world ready."
                        : "[Plugin] Dedicated server: world generated, world ready.");
                    NpcSpawnManager.OnWorldReady();
                }
                else if (_sceneLoadTimer > 30f && !NpcKrokMpCompat.IsDedicatedServer)
                {
                    _pendingWorldReady = false;
                    Log.LogInfo("[Plugin] No player body detected after 30s, likely main menu. Skipping world ready.");
                }
            }
        }

        _tickCounter++;
        if (_tickCounter < 300) return;
        _tickCounter = 0;

        NpcSpawnManager.TickSpawnCheck();
    }

    private void OnGUI()
    {
        _updateNotifier?.OnGUI();
    }
}
