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
    public const string ModVersion = "0.3.0.0";

    internal static ManualLogSource Log = null!;

    private NpcFramework _framework = null!;
    private NpcDebugHotkeys _debugHotkeys = null!;
    private UpdateNotifier _updateNotifier = null!;
    private int _tickCounter;
    private bool _pendingWorldReady;
    private float _sceneLoadTimer;

    private void Awake()
    {
        Log = Logger;

        _framework = new NpcFramework(Config, Logger);
        _framework.Initialize();

        // 初始化KrokMP兼容层
        NpcController.InitializeKrokMpCompat();

        _debugHotkeys = new NpcDebugHotkeys(Logger);

        try
        {
            var harmony = new Harmony(ModGuid);
            NpcSpawnManager.SetLog(Logger);
            harmony.PatchAll();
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

        // 场景加载后检测玩家Body是否存在，存在则标记世界就绪
        if (_pendingWorldReady)
        {
            _sceneLoadTimer += Time.deltaTime;
            if (_sceneLoadTimer >= 1f)
            {
                Body? playerBody = null;
                try { playerBody = PlayerCamera.main?.body; }
                catch { /* PlayerCamera may not be ready yet */ }

                if (playerBody != null)
                {
                    _pendingWorldReady = false;
                    Log.LogInfo("[Plugin] Player body detected, world ready.");
                    NpcSpawnManager.OnWorldReady();
                }
                else if (_sceneLoadTimer > 30f)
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
