using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Ecology;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC生成管理器：管理世界中NPC的生成、补充和清理。
/// </summary>
public static class NpcSpawnManager
{
    private static ManualLogSource? _log;
    private static readonly List<Body> PlayerBuffer = new();
    private static float _checkTimer;
    private static bool _worldReady;

    public static int ActiveCount => NpcController.LiveCount;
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

        if (NpcKrokMpCompat.CaptureAlivePlayerBodies(PlayerBuffer) == 0)
        {
            _log?.LogInfo("[NpcSpawnManager] World ready but no living players are online; spawning remains suspended.");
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

        var raider = FindDefinition("raider");
        if (raider == null)
        {
            _log?.LogWarning("[NpcSpawnManager] ForceSpawn failed: raider definition not found.");
            return;
        }

        var spawned = SpawnOfType(raider, Mathf.Clamp(count, 1, 20));
        _log?.LogInfo($"[NpcSpawnManager] ForceSpawn requested={count}, spawned={spawned}.");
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

        var config = NpcFrameworkApi.GetConfigInternal();
        var hardCap = config != null ? Math.Max(0, config.MaxConcurrentNpcs.Value) : int.MaxValue;
        var reason = useWorldPlan ? SpawnReason.WorldSeed : SpawnReason.Maintenance;
        foreach (var req in plan)
        {
            if (NpcController.LiveCount >= hardCap) break;
            SpawnNpcs(req, hardCap, reason);
        }
    }

    public static bool TrySpawnEcologyNpc(
        string npcKey,
        PopulationLedgerKind ledger,
        SpawnReason reason,
        int worldGenerationId,
        int layerId,
        SpawnPlacementRequest placementRequest,
        out PlacementFailure placementFailure)
    {
        placementFailure = PlacementFailure.None;
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return false;
        var def = FindDefinition(npcKey);
        if (def == null)
        {
            _log?.LogWarning($"[Ecology] NPC definition not found: {npcKey}");
            return false;
        }

        var placement = SpawnPlacementService.FindAutomatic(placementRequest);
        if (!placement.Success)
        {
            placementFailure = placement.Failure;
            _log?.LogWarning($"[Ecology] Placement failed: key={npcKey}, reason={reason}, failure={placement.Failure}, attempts={placement.Attempts}");
            return false;
        }

        var metadata = NpcSpawnMetadata.Create(
            npcKey, ledger, reason, worldGenerationId, layerId, Time.realtimeSinceStartup);
        var controller = NpcController.Create(def, placement.Position, metadata);
        if (controller == null)
        {
            _log?.LogWarning($"[Ecology] Creation failed: key={npcKey}, reason={reason}");
            return false;
        }

        _log?.LogInfo($"[Ecology] Spawned {npcKey}: reason={reason}, layer={layerId}, pos={placement.Position}");
        return true;
    }

    /// <summary>
    /// 按类型生成NPC（控制台命令 npcspawn 用）。不受目录 Enabled 开关限制（管理命令），
    /// 但仍受生成权威门控（联机客户端拒绝，与 NpcController.Create 一致）。
    /// explicitPos 为 null 时在玩家附近宽松寻找安全落点，不受生态预算、隐藏和区域连通限制；
    /// 指定位置直接使用，不做落点校验。返回实际生成数量。
    /// </summary>
    public static int SpawnOfType(NpcDefinition def, int count, Vector2? explicitPos = null)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority())
        {
            _log?.LogWarning("[NpcSpawnManager] SpawnOfType rejected: not spawn authority (network client).");
            return 0;
        }

        var spawned = 0;
        var manualPlacement = new SpawnPlacementRequest(
            SpawnReason.Debug,
            0f,
            40f,
            requireHidden: false,
            requireRegion: false,
            candidateCount: 40,
            standableSearchRadius: 8);
        for (var i = 0; i < count; i++)
        {
            var placement = explicitPos.HasValue
                ? SpawnPlacementResult.Found(explicitPos.Value, 0)
                : SpawnPlacementService.FindAutomatic(manualPlacement);
            if (!placement.Success)
            {
                _log?.LogWarning($"[NpcSpawnManager] SpawnOfType placement failed: key={def.Key}, reason={placement.Failure}, attempts={placement.Attempts}");
                continue;
            }

            var ctrl = NpcController.Create(def, placement.Position,
                CreateManualMetadata(def));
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
        var catalog = NpcFrameworkApi.Catalog;
        if (catalog.Count == 0)
        {
            _log?.LogError("[NpcSpawnManager] Catalog is empty, cannot spawn!");
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var def = catalog[UnityEngine.Random.Range(0, catalog.Count)];
            var placement = SpawnPlacementService.FindAutomatic(SpawnReason.Debug);
            if (!placement.Success)
            {
                _log?.LogWarning($"[NpcSpawnManager] Direct spawn placement failed: key={def.Key}, reason={placement.Failure}");
                continue;
            }
            _log?.LogInfo($"[NpcSpawnManager] Direct spawning {def.Key} at {placement.Position}...");
            var ctrl = NpcController.Create(def, placement.Position, CreateMetadata(def, SpawnReason.Debug));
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
    public static void TickSpawnCheck() => TickSpawnCheckElapsed(Time.deltaTime);

    public static void TickSpawnCheckElapsed(float deltaTime)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;
        if (!_worldReady)
        {
            if (WorldGeneration.world != null && NpcKrokMpCompat.CaptureAlivePlayerBodies(PlayerBuffer) > 0)
                OnWorldReady();
            return;
        }
        if (NpcKrokMpCompat.CaptureAlivePlayerBodies(PlayerBuffer) == 0) return;

        var config = NpcFrameworkApi.GetConfigInternal();
        if (config == null) return;

        _checkTimer += Mathf.Max(0f, deltaTime);
        if (_checkTimer < config.SpawnCheckIntervalSeconds.Value) return;
        _checkTimer = 0f;

        var max = Math.Max(0, config.MaxConcurrentNpcs.Value);
        if (NpcController.LiveCount >= max) return;

        var plan = NpcFrameworkApi.BuildEventSpawns();
        foreach (var req in plan)
        {
            if (NpcController.LiveCount >= max) break;
            SpawnNpcs(req, max, SpawnReason.Maintenance);
        }
    }

    private static void SpawnNpcs(NpcSpawnRequest req, int hardCap, SpawnReason reason)
    {
        var def = FindDefinition(req.NpcKey);
        if (def == null) { _log?.LogWarning($"[NpcSpawnManager] SpawnNpcs: Definition not found: {req.NpcKey}"); return; }

        _log?.LogInfo($"[NpcSpawnManager] SpawnNpcs: key={req.NpcKey}, count={req.Count}, def={def.Key}, reason={reason}");
        for (var i = 0; i < req.Count && NpcController.LiveCount < hardCap; i++)
        {
            var placement = SpawnPlacementService.FindAutomatic(reason);
            if (!placement.Success)
            {
                _log?.LogWarning($"[NpcSpawnManager] SpawnNpcs placement failed: key={def.Key}, reason={placement.Failure}, attempts={placement.Attempts}");
                continue;
            }

            _log?.LogInfo($"[NpcSpawnManager] SpawnNpcs: creating #{i} at {placement.Position}");
            var ctrl = NpcController.Create(def, placement.Position, CreateMetadata(def, reason));
            if (ctrl != null)
                _log?.LogInfo($"[NpcSpawnManager] SpawnNpcs: OK {def.Key} at {placement.Position}");
            else
                _log?.LogWarning($"[NpcSpawnManager] SpawnNpcs: FAILED {def.Key} at {placement.Position}");
        }
    }

    private static NpcDefinition? FindDefinition(string key)
    {
        foreach (var d in NpcFrameworkApi.Catalog)
            if (d.Key == key) return d;
        return null;
    }

    private static NpcSpawnMetadata CreateManualMetadata(NpcDefinition def)
    {
        var metadata = CreateMetadata(def, SpawnReason.Debug);
        if (def.Faction != NpcFaction.Friendly && def.Behavior != NpcBehaviorType.Follower)
            return metadata;

        var localPlayer = PlayerCamera.main?.body;
        if (localPlayer != null && NpcKrokMpCompat.TryGetPlayerPersistentId(localPlayer, out var ownerId))
        {
            metadata.OwnerPlayerId = ownerId;
            metadata.CompanionId = Guid.NewGuid();
            _log?.LogInfo($"[CompanionOwner] Manual companion bound to host player '{ownerId}'.");
        }
        else
        {
            _log?.LogWarning("[CompanionOwner] Manual companion host identity unavailable; nearest-player fallback will be used.");
        }

        return metadata;
    }

    private static NpcSpawnMetadata CreateMetadata(
        NpcDefinition def,
        SpawnReason reason,
        PopulationLedgerKind? ledger = null)
    {
        var layer = 0;
        try { layer = WorldGeneration.world != null ? WorldGeneration.world.biomeDepth + 1 : 0; } catch { }
        return ledger.HasValue
            ? NpcSpawnMetadata.Create(def.Key, ledger.Value, reason, 0, layer, Time.realtimeSinceStartup)
            : NpcSpawnMetadata.Create(def.Key, reason, 0, layer, Time.realtimeSinceStartup);
    }

}
