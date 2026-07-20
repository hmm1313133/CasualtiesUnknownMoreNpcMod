using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CUMoreNpcMod.Behavior;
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

        // 生成权威门控：联机客户端不生成（NPC由服务器统一生成并同步）
        if (!NpcKrokMpCompat.IsSpawnAuthority())
        {
            _log?.LogInfo("[NpcSpawnManager] Not spawn authority (network client), skipping world spawns.");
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
        if (!NpcKrokMpCompat.IsSpawnAuthority())
        {
            _log?.LogWarning("[NpcSpawnManager] ForceSpawn rejected: not spawn authority (network client).");
            return;
        }

        _log?.LogInfo($"[NpcSpawnManager] === ForceSpawn START: count={count}, FrameworkInit={NpcFrameworkApi.IsInitialized}, WorldReady={_worldReady}, CurrentNPCs={NpcController.Count} ===");
        _worldReady = true;

        if (!NpcFrameworkApi.IsInitialized)
        {
            _log?.LogWarning("[NpcSpawnManager] Framework not initialized! Attempting direct spawn...");
            DirectSpawn(count);
            _log?.LogInfo($"[NpcSpawnManager] === ForceSpawn END (direct fallback). NPCs={NpcController.Count} ===");
            return;
        }

        // 尝试世界生成计划 + 事件生成计划
        _log?.LogInfo("[NpcSpawnManager] Step 1: DoSpawn(useWorldPlan=true)...");
        DoSpawn(useWorldPlan: true);
        _log?.LogInfo($"[NpcSpawnManager] After world plan: NPCs={NpcController.Count}");

        // 如果生成数量不够，补充事件生成
        if (NpcController.Count < count)
        {
            _log?.LogInfo($"[NpcSpawnManager] Step 2: DoSpawn(useWorldPlan=false), need more (have {NpcController.Count}, want {count})...");
            DoSpawn(useWorldPlan: false);
            _log?.LogInfo($"[NpcSpawnManager] After event plan: NPCs={NpcController.Count}");
        }

        // 如果还是0个，直接用默认定义强制生成
        if (NpcController.Count == 0)
        {
            _log?.LogWarning("[NpcSpawnManager] Framework plans yielded 0 NPCs. Doing direct fallback spawn...");
            DirectSpawn(count);
        }

        _log?.LogInfo($"[NpcSpawnManager] === ForceSpawn END. Active NPCs: {NpcController.Count} ===");
    }

    private static void DoSpawn(bool useWorldPlan)
    {
        if (!NpcFrameworkApi.IsInitialized)
        {
            _log?.LogWarning("[NpcSpawnManager] DoSpawn: Framework not initialized.");
            return;
        }

        var plan = useWorldPlan ? NpcFrameworkApi.BuildWorldSpawns() : NpcFrameworkApi.BuildEventSpawns();
        _log?.LogInfo($"[NpcSpawnManager] DoSpawn({(useWorldPlan ? "World" : "Event")}): plan={plan.Count} entries, Mode={NpcFrameworkApi.EffectiveMode}");

        if (plan.Count == 0)
        {
            _log?.LogInfo("[NpcSpawnManager] DoSpawn: plan is empty.");
            return;
        }

        var player = GetPlayerBody();
        _log?.LogInfo($"[NpcSpawnManager] DoSpawn: player={(player != null ? player.transform.position.ToString() : "null")}");

        foreach (var req in plan)
            SpawnNpcs(req, player);
    }

    /// <summary>
    /// 按类型生成NPC（控制台命令 npcspawn 用）。不受目录 Enabled 开关限制（管理命令），
    /// 但仍受生成权威门控（联机客户端拒绝，与 NpcController.Create 一致）。
    /// explicitPos 为 null 时沿用"玩家附近 15-40 格找地面"逻辑；指定位置经 6 格半径可站立修正。
    /// 返回实际生成数量。
    /// </summary>
    public static int SpawnOfType(NpcDefinition def, int count, Vector2? explicitPos = null)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority())
        {
            _log?.LogWarning("[NpcSpawnManager] SpawnOfType rejected: not spawn authority (network client).");
            return 0;
        }

        var player = GetPlayerBody();
        var spawned = 0;
        for (var i = 0; i < count; i++)
        {
            Vector2 pos;
            if (explicitPos.HasValue)
            {
                pos = NpcPathfinder.TryFindStandableNear(explicitPos.Value, 6, out var standable)
                    ? standable
                    : explicitPos.Value;
            }
            else
            {
                pos = GetSpawnPosition(player);
            }

            var ctrl = NpcController.Create(def, pos);
            if (ctrl != null) spawned++;
        }
        _log?.LogInfo($"[NpcSpawnManager] SpawnOfType({def.Key} x{count}) -> spawned {spawned}.");
        return spawned;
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
        NpcEntityFactory.ClearPrefab();
        NpcPathfinder.ClearCache();
        _worldReady = false;
        _checkTimer = 0f;
    }

    /// <summary>
    /// 定期检查并补充NPC（由Plugin.Update驱动）。
    /// </summary>
    public static void TickSpawnCheck()
    {
        if (!_worldReady) return;
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;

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
        if (def == null) { _log?.LogWarning($"[NpcSpawnManager] SpawnNpcs: Definition not found: {req.NpcKey}"); return; }

        _log?.LogInfo($"[NpcSpawnManager] SpawnNpcs: key={req.NpcKey}, count={req.Count}, def={def.Key}");
        for (var i = 0; i < req.Count; i++)
        {
            var pos = GetSpawnPosition(player);
            _log?.LogInfo($"[NpcSpawnManager] SpawnNpcs: creating #{i} at {pos}");
            var ctrl = NpcController.Create(def, pos);
            if (ctrl != null)
                _log?.LogInfo($"[NpcSpawnManager] SpawnNpcs: OK {def.Key} at {pos}");
            else
                _log?.LogWarning($"[NpcSpawnManager] SpawnNpcs: FAILED {def.Key} at {pos}");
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
        // 锚点：本地玩家优先；专用服务器（无本地玩家）取随机在线玩家
        Vector2 anchor;
        if (player != null)
        {
            anchor = player.transform.position;
        }
        else if (NpcKrokMpCompat.TryGetAnchorPlayerPos(out var onlineAnchor))
        {
            anchor = onlineAnchor;
        }
        else
        {
            _log?.LogWarning("[NpcSpawnManager] No anchor player available, spawning at origin area.");
            return UnityEngine.Random.insideUnitCircle * 20f;
        }

        // 尝试多次找到一个有地面的生成位置
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var angle = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
            var dist = UnityEngine.Random.Range(15f, 40f);
            var candidate = anchor + new Vector2(Mathf.Cos(angle) * dist, Mathf.Sin(angle) * dist);

            var groundPos = FindGroundPosition(candidate);
            if (groundPos.HasValue)
                return groundPos.Value;
        }

        // 所有尝试失败，返回最后一次随机位置
        _log?.LogWarning("[NpcSpawnManager] Failed to find ground position after 8 attempts, using raw position.");
        var angle2 = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
        var dist2 = UnityEngine.Random.Range(15f, 40f);
        return anchor + new Vector2(Mathf.Cos(angle2) * dist2, Mathf.Sin(angle2) * dist2);
    }

    /// <summary>
    /// 从候选位置向下射线检测，找到地面表面位置。
    /// 如果候选位置在地下（墙内），向上搜索直到找到空气。
    /// </summary>
    private static Vector2? FindGroundPosition(Vector2 candidate)
    {
        var groundMask = LayerMask.GetMask("Ground");

        // 如果候选位置在墙内，向上搜索空气
        var startCheck = candidate;
        for (var i = 0; i < 10; i++)
        {
            var col = Physics2D.OverlapPoint(startCheck, groundMask);
            if (col == null) break;
            startCheck += Vector2.up * 2f;
        }

        // 从空气位置向下射线找地面
        var hit = Physics2D.Raycast(startCheck, Vector2.down, 30f, groundMask);
        if (hit.collider != null)
        {
            return hit.point + Vector2.up * 1.5f; // 在地面上方1.5单位生成
        }

        return null;
    }

    private static Body? GetPlayerBody()
    {
        try { return PlayerCamera.main?.body; }
        catch (Exception ex) { _log?.LogWarning($"[NpcSpawnManager] GetPlayerBody exception: {ex.Message}"); return null; }
    }
}
