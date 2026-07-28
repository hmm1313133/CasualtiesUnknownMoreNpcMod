using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

public enum EcologyPhase
{
    Inactive,
    Seeding,
    LandingGrace,
    Exploring,
    LayerTransition,
    LayerGrace,
    Suspended
}

/// <summary>服务器权威的 M3 对局生命周期、Raider 人口维护与远距离回收运行时。</summary>
public sealed class EcologyRuntime
{
    internal static EcologyRuntime? Current { get; private set; }

    private readonly ManualLogSource _log;
    private readonly EcologyConfig _config;
    private readonly List<Body> _players = new();
    private readonly List<NpcController> _raiders = new();
    private readonly Dictionary<Guid, float> _unobservedSeconds = new();

    private EcologyConfigSnapshot? _snapshot;
    private System.Random _random = new();
    private int _worldGenerationId;
    private int _layer;
    private int _lastReadyLayer;
    private int _pendingSpawns;
    private int _pendingSpawnFailures;
    private SpawnReason _pendingReason;
    private float _phaseTimer;
    private float _maintenanceTimer;
    private float _nextMaintenanceInterval;
    private float _spawnRetryTimer;
    private float _recycleScanTimer;
    private bool _pendingLayerTransition;
    private EcologyPhase _phaseBeforeSuspend = EcologyPhase.Inactive;
    private EcologyPhase _phaseBeforeInactive = EcologyPhase.Inactive;

    public EcologyRuntime(ManualLogSource log, EcologyConfig config)
    {
        _log = log;
        _config = config;
        Current = this;
        Ledger = new PopulationLedger();
        CompanionRoster = new CompanionRoster();
        Budget = new SpawnBudgetService(Ledger, () => CompanionRoster.PendingCount);
        CompanionTransitions = new CompanionTransitionService(CompanionRoster, Budget);
    }

    internal EcologyConfig Config => _config;
    public bool Enabled => _config.Enabled.Value;
    public EcologyPhase Phase { get; private set; } = EcologyPhase.Inactive;
    public EcologyDifficulty ActiveDifficulty => _snapshot?.Difficulty ?? _config.Difficulty.Value;
    public bool HasActiveSnapshot => _snapshot != null;
    public PopulationLedger Ledger { get; }
    public SpawnBudgetService Budget { get; }
    public CompanionRoster CompanionRoster { get; }
    public CompanionTransitionService CompanionTransitions { get; }
    public int Layer => _layer;
    public int RaiderTarget => CalculateTarget();
    public int RaiderActual => Ledger.RaiderCount;
    public int PendingSpawns => _pendingSpawns;
    public int RaiderDeficit => Mathf.Max(0, RaiderTarget - RaiderActual - PendingSpawns);
    public int HardCap => _snapshot?.HardCap ?? _config.Capture().HardCap;
    public float GraceRemainingSeconds =>
        Phase == EcologyPhase.LandingGrace || Phase == EcologyPhase.LayerGrace ? Mathf.Max(0f, _phaseTimer) : 0f;
    public float MaintenanceRemainingSeconds =>
        Phase == EcologyPhase.Exploring ? Mathf.Max(0f, _nextMaintenanceInterval - _maintenanceTimer) : 0f;
    public PlacementFailure LastPlacementFailure { get; private set; } = PlacementFailure.None;

    public void OnWorldRegenerationStarted()
    {
        CompanionTransitions.BeginTransition();
        _pendingLayerTransition = true;
        Phase = EcologyPhase.LayerTransition;
        _pendingSpawns = 0;
        _pendingSpawnFailures = 0;
        _phaseTimer = 0f;
        _maintenanceTimer = 0f;
        Budget.Reset();
        _unobservedSeconds.Clear();
        _log.LogInfo($"[Ecology] World regeneration started from completed layer {_lastReadyLayer}.");
    }

    public void OnWorldReady()
    {
        Ledger.Reconcile(NpcController.Instances);
        _layer = ReadLayer();
        _worldGenerationId++;
        _snapshot = _config.Capture();
        CompanionTransitions.MarkWorldReady();
        var hasPlayers = NpcKrokMpCompat.CaptureAlivePlayerBodies(_players) > 0;
        var configuredSeed = _config.Seed.Value;
        var seed = configuredSeed != 0
            ? unchecked(configuredSeed + _worldGenerationId * 397 + _layer)
            : unchecked(Environment.TickCount ^ (_worldGenerationId * 397) ^ _layer);
        _random = new System.Random(seed);

        var transitioned = _pendingLayerTransition && _lastReadyLayer > 0 && _layer != _lastReadyLayer;
        _lastReadyLayer = _layer;
        _pendingLayerTransition = false;
        _unobservedSeconds.Clear();
        Budget.Reset();

        // 读档恢复（save/continue）：若本次开局消费了 Mod 侧 NPC 存档，先按快照重建 NPC，
        // 再进入正常生态流程（恢复的 Raider 经事件计入人口账本，生态只做差额补充）。
        NpcSaveService.TryRestorePendingSave(_worldGenerationId, _layer);

        if (!Enabled || !NpcKrokMpCompat.IsSpawnAuthority())
        {
            _pendingSpawns = 0;
            _phaseBeforeInactive = EcologyPhase.Exploring;
            Phase = EcologyPhase.Inactive;
            _log.LogInfo($"[Ecology] World bookkeeping completed while inactive: generation={_worldGenerationId}, layer={_layer}.");
            return;
        }

        _pendingSpawnFailures = 0;
        if (transitioned)
        {
            _pendingReason = SpawnReason.DeepAwakening;
            _pendingSpawns = Mathf.RoundToInt(CalculateTarget() * 0.30f);
            Phase = EcologyPhase.Seeding;
            _phaseBeforeSuspend = EcologyPhase.Seeding;
            _phaseTimer = 0f;
            _log.LogInfo($"[Ecology] Ready after layer transition: generation={_worldGenerationId}, layer={_layer}, difficulty={_snapshot.Difficulty}, target={CalculateTarget()}, awakeningCount={_pendingSpawns}.");
        }
        else
        {
            _pendingReason = SpawnReason.Maintenance;
            _pendingSpawns = 0;
            Phase = EcologyPhase.LandingGrace;
            _phaseBeforeSuspend = EcologyPhase.LandingGrace;
            _phaseTimer = _snapshot.LandingGraceSeconds;
            _log.LogInfo($"[Ecology] Ready: generation={_worldGenerationId}, layer={_layer}, difficulty={_snapshot.Difficulty}, target={CalculateTarget()}, initialRaiders=0, landingGrace={_phaseTimer:0}s.");
        }
        if (!hasPlayers) Phase = EcologyPhase.Suspended;
    }

    public void Tick(float deltaTime)
    {
        var canRun = Enabled && NpcKrokMpCompat.IsSpawnAuthority();
        if (!canRun)
        {
            if (Phase != EcologyPhase.Inactive)
                _phaseBeforeInactive = Phase;
            Phase = EcologyPhase.Inactive;
            return;
        }

        if (Phase == EcologyPhase.Inactive)
        {
            if (_snapshot != null)
            {
                Phase = _phaseBeforeInactive == EcologyPhase.Inactive
                    ? EcologyPhase.Exploring
                    : _phaseBeforeInactive;
                Ledger.Reconcile(NpcController.Instances);
                if (Phase == EcologyPhase.Exploring) ScheduleNextMaintenance();
                _log.LogInfo($"[Ecology] Runtime conditions restored; resumed at {Phase}.");
            }
            else if (IsGeneratedWorldAvailable())
            {
                OnWorldReady();
            }
        }

        var dt = Mathf.Max(0f, deltaTime);
        var playerCount = NpcKrokMpCompat.CaptureAlivePlayerBodies(_players);
        if (playerCount == 0)
        {
            if (Phase != EcologyPhase.Inactive && Phase != EcologyPhase.LayerTransition && Phase != EcologyPhase.Suspended)
            {
                _phaseBeforeSuspend = Phase;
                Phase = EcologyPhase.Suspended;
            }
            return;
        }

        CompanionTransitions.TickRestore(_worldGenerationId, _layer, HardCap);

        if (Phase == EcologyPhase.Suspended)
        {
            Ledger.Reconcile(NpcController.Instances);
            Phase = _snapshot == null ? EcologyPhase.Inactive : _phaseBeforeSuspend;
            if (Phase == EcologyPhase.Seeding && Ledger.RaiderCount == 0)
            {
                _pendingSpawns = _pendingReason == SpawnReason.DeepAwakening
                    ? Mathf.RoundToInt(CalculateTarget() * 0.30f)
                    : 0;
                _pendingSpawnFailures = 0;
            }
            if (Phase == EcologyPhase.Exploring) ScheduleNextMaintenance();
            _log.LogInfo($"[Ecology] Living player detected; ecology resumed at {Phase}.");
        }

        switch (Phase)
        {
            case EcologyPhase.Seeding:
                TickSeeding();
                break;
            case EcologyPhase.LandingGrace:
                _phaseTimer -= dt;
                if (_phaseTimer <= 0f) EnterExploring();
                break;
            case EcologyPhase.LayerGrace:
                _phaseTimer -= dt;
                if (_phaseTimer <= 0f) EnterExploring(calibrateImmediately: true);
                break;
            case EcologyPhase.Exploring:
                TickExploring(dt);
                break;
        }
    }

    public void OnWorldReset()
    {
        Phase = EcologyPhase.Inactive;
        _snapshot = null;
        _layer = 0;
        _lastReadyLayer = 0;
        _pendingLayerTransition = false;
        _pendingSpawns = 0;
        _pendingSpawnFailures = 0;
        _phaseTimer = 0f;
        _maintenanceTimer = 0f;
        Budget.Reset();
        Ledger.Clear();
        CompanionRoster.Clear();
        _unobservedSeconds.Clear();
    }

    public void Shutdown()
    {
        OnWorldReset();
        Ledger.Dispose();
        CompanionRoster.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
        _log.LogInfo("[Ecology] Runtime stopped.");
    }

    private void TickSeeding()
    {
        if (!NpcFrameworkApi.IsNpcEnabledEffective("raider"))
            _pendingSpawns = 0;

        if (_pendingSpawns <= 0 || Ledger.RaiderCount >= CalculateTarget())
        {
            if (_pendingReason == SpawnReason.WorldSeed)
            {
                Phase = EcologyPhase.LandingGrace;
                _phaseTimer = _snapshot?.LandingGraceSeconds ?? 0f;
                _log.LogInfo($"[Ecology] Initial seeding complete; landing grace {_phaseTimer:0}s.");
            }
            else
            {
                Phase = EcologyPhase.LayerGrace;
                _phaseTimer = _snapshot?.LayerGraceSeconds ?? 0f;
                _log.LogInfo($"[Ecology] Deep awakening complete; layer grace {_phaseTimer:0}s.");
            }
            return;
        }

        var minDistance = _pendingReason == SpawnReason.WorldSeed ? 40f : 25f;
        var request = new SpawnPlacementRequest(_pendingReason, minDistance, 70f, true, true, 20, 5);
        if (TrySpawnRaider(_pendingReason, request))
        {
            _pendingSpawns--;
            _pendingSpawnFailures = 0;
        }
        else if (++_pendingSpawnFailures >= 5)
        {
            _log.LogWarning($"[Ecology] Seeding slot abandoned after {_pendingSpawnFailures} failed placement attempts.");
            _pendingSpawns--;
            _pendingSpawnFailures = 0;
        }
    }

    private void TickExploring(float dt)
    {
        _maintenanceTimer += dt;
        if (_maintenanceTimer >= _nextMaintenanceInterval)
        {
            _maintenanceTimer = 0f;
            RunMaintenance();
            ScheduleNextMaintenance();
        }

        if (_spawnRetryTimer > 0f) _spawnRetryTimer -= dt;
        if (_pendingSpawns > 0 && _spawnRetryTimer <= 0f)
        {
            var request = new SpawnPlacementRequest(
                SpawnReason.Maintenance, 15f, 50f, true, true, 40, 8, preferBelowPlayer: true);
            if (TrySpawnRaider(SpawnReason.Maintenance, request))
            {
                _pendingSpawns--;
                _pendingSpawnFailures = 0;
                _spawnRetryTimer = 0f;
            }
            else
            {
                _pendingSpawnFailures++;
                _spawnRetryTimer = 2f;
                if (_pendingSpawnFailures % 5 == 0)
                    _log.LogWarning($"[Ecology] Maintenance placement still pending after {_pendingSpawnFailures} attempts: failure={LastPlacementFailure}.");
            }
        }

        _recycleScanTimer += dt;
        if (_recycleScanTimer >= 1f)
        {
            var elapsed = _recycleScanTimer;
            _recycleScanTimer = 0f;
            TickRecycle(elapsed);
        }
    }

    private void RunMaintenance()
    {
        if (_snapshot == null) return;
        var deficit = CalculateTarget() - Ledger.RaiderCount - _pendingSpawns;
        var additional = Mathf.Clamp(deficit, 0, _snapshot.MaintenanceBatchLimit - _pendingSpawns);
        _pendingSpawns += additional;
        if (additional > 0) _pendingSpawnFailures = 0;
        _pendingReason = SpawnReason.Maintenance;
        if (_pendingSpawns > 0)
            _log.LogInfo($"[Ecology] Maintenance scheduled: count={_pendingSpawns}, raiders={Ledger.RaiderCount}, target={CalculateTarget()}.");
    }

    private bool TrySpawnRaider(SpawnReason reason, SpawnPlacementRequest request)
    {
        if (_snapshot == null || !NpcFrameworkApi.IsNpcEnabledEffective("raider")) return false;
        using var reservation = Budget.Reserve(1, _snapshot.HardCap);
        if (reservation.Granted == 0) return false;

        var success = NpcSpawnManager.TrySpawnEcologyNpc(
            "raider", PopulationLedgerKind.Raider, reason, _worldGenerationId, _layer, request,
            out var placementFailure);
        LastPlacementFailure = placementFailure;
        if (success) reservation.CommitOne();
        else reservation.ReleaseOne();
        return success;
    }

    private void TickRecycle(float elapsed)
    {
        if (_snapshot == null)
        {
            _unobservedSeconds.Clear();
            return;
        }
        Ledger.CopyLiveRaiders(_raiders);
        var liveIds = new HashSet<Guid>();

        for (var i = 0; i < _raiders.Count; i++)
        {
            var npc = _raiders[i];
            if (npc == null || !npc.IsAlive) continue;
            var id = npc.Metadata.SpawnId;
            liveIds.Add(id);

            if (npc.Metadata.RecyclePolicy != RecyclePolicy.AllowWhenUnobserved ||
                !IsFarFromAllPlayers(npc.transform.position, _snapshot.RecycleDistance) ||
                !ObservationService.IsHiddenFromAll(npc.transform.position, _players, out _))
            {
                _unobservedSeconds.Remove(id);
                continue;
            }

            _unobservedSeconds.TryGetValue(id, out var hiddenFor);
            hiddenFor += elapsed;
            _unobservedSeconds[id] = hiddenFor;
            if (hiddenFor >= _snapshot.RecycleUnobservedSeconds)
            {
                _unobservedSeconds.Remove(id);
                npc.DestroyNpc(NpcRemovalReason.EcologyRecycle);
                _log.LogInfo($"[Ecology] Recycled distant Raider {id} after {hiddenFor:0}s unobserved beyond {_snapshot.RecycleDistance:0}m.");
            }
        }

        if (_unobservedSeconds.Count == 0) return;
        var stale = new List<Guid>();
        foreach (var pair in _unobservedSeconds)
            if (!liveIds.Contains(pair.Key)) stale.Add(pair.Key);
        for (var i = 0; i < stale.Count; i++) _unobservedSeconds.Remove(stale[i]);
    }

    private bool IsFarFromAllPlayers(Vector2 position, float distance)
    {
        if (_players.Count == 0) return false;
        for (var i = 0; i < _players.Count; i++)
            if (Vector2.Distance(position, _players[i].transform.position) <= distance) return false;
        return true;
    }

    private int CalculateTarget()
    {
        if (_snapshot == null) return 0;
        var playerCount = Math.Max(1, _players.Count);
        return _snapshot.CalculateRaiderTarget(Math.Max(1, _layer), playerCount, CompanionRoster.Count);
    }

    private void EnterExploring(bool calibrateImmediately = true)
    {
        Phase = EcologyPhase.Exploring;
        _pendingSpawns = 0;
        _pendingSpawnFailures = 0;
        _spawnRetryTimer = 0f;
        if (calibrateImmediately) RunMaintenance();
        ScheduleNextMaintenance();
        _log.LogInfo($"[Ecology] Exploring started: layer={_layer}, raiders={Ledger.RaiderCount}, target={CalculateTarget()}, immediate={_pendingSpawns}.");
    }

    private void ScheduleNextMaintenance()
    {
        if (_snapshot == null) return;
        var jitter = (_random.NextDouble() * 2d - 1d) * _snapshot.MaintenanceJitter;
        _nextMaintenanceInterval = Mathf.Max(1f, _snapshot.MaintenanceInterval * (1f + (float)jitter));
        _maintenanceTimer = 0f;
    }

    private static bool IsGeneratedWorldAvailable()
    {
        try
        {
            var world = WorldGeneration.world;
            return world != null && world.worldExists && !world.generatingWorld;
        }
        catch { return false; }
    }

    private static int ReadLayer()
    {
        try { return WorldGeneration.world != null ? WorldGeneration.world.biomeDepth + 1 : 1; }
        catch { return 1; }
    }
}
