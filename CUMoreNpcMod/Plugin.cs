using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.DebugTools;
using CUMoreNpcMod.Util;
using UnityEngine;

namespace CUMoreNpcMod;

[BepInPlugin(ModGuid, ModName, ModVersion)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string ModGuid = "com.cu.morenpcmod";
    public const string ModName = "Casualties: Unknown - More NPCs Mod";
    public const string ModVersion = "0.2.0.0";

    internal static ManualLogSource Log = null!;

    private NpcFramework _framework = null!;
    private NpcDebugHotkeys _debugHotkeys = null!;
    private UpdateNotifier _updateNotifier = null!;
    private int _tickCounter;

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
    }

    private void Update()
    {
        _updateNotifier?.Tick();
        _debugHotkeys?.Tick();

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
