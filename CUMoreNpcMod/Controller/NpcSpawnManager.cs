using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC生成管理器：管理世界中NPC的生成、补充和清理。
/// </summary>
public static class NpcSpawnManager
{
    private static ManualLogSource? _log;
    private static float _checkTimer;
    private static bool _worldReady;

    public static int ActiveCount => NpcController.Count;
    public static bool WorldReady => _worldReady;

    internal static void SetLog(ManualLogSource log) => _log = log;

    /// <summary>
    /// 世界就绪，执行初始NPC生成。
    /// </summary>
    public static void OnWorldReady()
    {
        if (_worldReady)
        {
            _log?.LogInfo("[NpcSpawnManager] OnWorldReady already called. Use ForceSpawn for manual spawn.");
            return;
        }
        _worldReady = true;
        _log?.LogInfo("[NpcSpawnManager] World ready, performing initial NPC spawn...");

        DoSpawn(useWorldPlan: true);
    }

    /// <summary>
    /// 强制生成NPC（调试用，不受_worldReady限制）。
    /// </summary>
    public static void ForceSpawn(int count = 3)
    {
        _log?.LogInfo($"[NpcSpawnManager] ForceSpawn {count} NPCs requested.");
        _worldReady = true;

        if (!NpcFrameworkApi.IsInitialized)
        {
            _log?.LogWarning("[NpcSpawnManager] Framework not initialized! Attempting direct spawn...");
            DirectSpawn(count);
            return;
        }

        // 尝试世界生成计划 + 事件生成计划
        DoSpawn(useWorldPlan: true);

        // 如果生成数量不够，补充事件生成
        if (NpcController.Count < count)
            DoSpawn(useWorldPlan: false);

        // 如果还是0个，直接用默认定义强制生成
        if (NpcController.Count == 0)
        {
            _log?.LogWarning("[NpcSpawnManager] Framework plans yielded 0 NPCs. Doing direct fallback spawn...");
            DirectSpawn(count);
        }

        _log?.LogInfo($"[NpcSpawnManager] ForceSpawn done. Active NPCs: {NpcController.Count}");
    }

    private static void DoSpawn(bool useWorldPlan)
    {
        if (!NpcFrameworkApi.IsInitialized)
        {
            _log?.LogWarning("[NpcSpawnManager] Framework not initialized.");
            return;
        }

        var plan = useWorldPlan ? NpcFrameworkApi.BuildWorldSpawns() : NpcFrameworkApi.BuildEventSpawns();
        _log?.LogInfo($"[NpcSpawnManager] {(useWorldPlan ? "World" : "Event")} spawn plan: {plan.Count} entries, EffectiveMode={NpcFrameworkApi.EffectiveMode}");

        if (plan.Count == 0)
        {
            _log?.LogInfo("[NpcSpawnManager] Spawn plan is empty.");
            return;
        }

        var player = GetPlayerBody();
        _log?.LogInfo($"[NpcSpawnManager] Player body: {(player != null ? player.transform.position.ToString() : "null")}");

        foreach (var req in plan)
            SpawnNpcs(req, player);
    }

    /// <summary>
    /// 绕过框架直接生成NPC（最后手段）。
    /// </summary>
    private static void DirectSpawn(int count)
    {
        var player = GetPlayerBody();
        var catalog = NpcFrameworkApi.Catalog;
        if (catalog.Count == 0)
        {
            _log?.LogError("[NpcSpawnManager] Catalog is empty, cannot spawn!");
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var def = catalog[UnityEngine.Random.Range(0, catalog.Count)];
            var pos = GetSpawnPosition(player);
            _log?.LogInfo($"[NpcSpawnManager] Direct spawning {def.Key} at {pos}...");
            var ctrl = NpcController.Create(def, pos);
            if (ctrl != null)
                _log?.LogInfo($"[NpcSpawnManager] Direct spawn OK: {def.Key}");
            else
                _log?.LogError($"[NpcSpawnManager] Direct spawn FAILED: {def.Key}");
        }
    }

    /// <summary>
    /// 世界卸载，清理所有NPC。
    /// </summary>
    public static void OnWorldUnloaded()
    {
        _log?.LogInfo($"[NpcSpawnManager] World unloading, cleaning up {NpcController.Count} NPCs...");
        NpcController.DestroyAll();
        _worldReady = false;
    }

    /// <summary>
    /// 定期检查并补充NPC（由Plugin.Update驱动）。
    /// </summary>
    public static void TickSpawnCheck()
    {
        if (!_worldReady) return;

        var config = NpcFrameworkApi.GetConfigInternal();
        if (config == null) return;

        _checkTimer += Time.deltaTime;
        if (_checkTimer < config.SpawnCheckIntervalSeconds.Value) return;
        _checkTimer = 0f;

        var max = config.MaxConcurrentNpcs.Value;
        if (NpcController.Count >= max) return;

        var plan = NpcFrameworkApi.BuildEventSpawns();
        var player = GetPlayerBody();
        foreach (var req in plan)
        {
            if (NpcController.Count >= max) break;
            SpawnNpcs(req, player);
        }
    }

    private static void SpawnNpcs(NpcSpawnRequest req, Body? player)
    {
        var def = FindDefinition(req.NpcKey);
        if (def == null) { _log?.LogWarning($"[NpcSpawnManager] Definition not found: {req.NpcKey}"); return; }

        for (var i = 0; i < req.Count; i++)
        {
            var pos = GetSpawnPosition(player);
            var ctrl = NpcController.Create(def, pos);
            if (ctrl != null)
                _log?.LogInfo($"[NpcSpawnManager] Spawned {def.Key} at {pos}");
            else
                _log?.LogWarning($"[NpcSpawnManager] Failed to spawn {def.Key}");
        }
    }

    private static NpcDefinition? FindDefinition(string key)
    {
        foreach (var d in NpcFrameworkApi.Catalog)
            if (d.Key == key) return d;
        return null;
    }

    private static Vector2 GetSpawnPosition(Body? player)
    {
        if (player != null)
        {
            var angle = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
            var dist = UnityEngine.Random.Range(15f, 40f);
            return (Vector2)player.transform.position + new Vector2(Mathf.Cos(angle) * dist, Mathf.Sin(angle) * dist);
        }
        _log?.LogWarning("[NpcSpawnManager] Player body is null, spawning at origin area.");
        return UnityEngine.Random.insideUnitCircle * 20f;
    }

    private static Body? GetPlayerBody()
    {
        try { return PlayerCamera.main?.body; }
        catch (Exception ex) { _log?.LogWarning($"[NpcSpawnManager] GetPlayerBody exception: {ex.Message}"); return null; }
    }
}
