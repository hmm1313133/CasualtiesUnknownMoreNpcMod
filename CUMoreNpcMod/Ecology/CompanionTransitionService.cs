using System;
using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

public sealed class CompanionTransitionService
{
    private readonly CompanionRoster _roster;
    private readonly SpawnBudgetService _budget;
    private readonly List<NpcController> _companions = new();
    private readonly List<CompanionSnapshot> _pending = new();
    private readonly Dictionary<Guid, float> _retryAt = new();
    private readonly Dictionary<Guid, int> _retryCounts = new();
    private readonly HashSet<Guid> _committedTokens = new();
    private Guid _transitionToken;
    private bool _worldReadyForRestore;

    public CompanionTransitionService(CompanionRoster roster, SpawnBudgetService budget)
    {
        _roster = roster;
        _budget = budget;
    }

    public int PendingCount => _roster.PendingCount;

    public void BeginTransition()
    {
        _transitionToken = Guid.NewGuid();
        _worldReadyForRestore = false;
        _retryAt.Clear();
        _retryCounts.Clear();
        var carriedPending = _roster.RetokenPending(_transitionToken);
        _companions.Clear();
        Plugin.Log.LogInfo($"[CompanionTransition] Begin token={_transitionToken}, carriedPending={carriedPending}.");
        for (var i = 0; i < NpcController.Instances.Count; i++)
        {
            var npc = NpcController.Instances[i];
            if (npc != null && npc.IsAlive && npc.Metadata.Ledger == PopulationLedgerKind.Companion)
                _companions.Add(npc);
        }

        for (var i = 0; i < _companions.Count; i++)
        {
            var companion = _companions[i];
            var snapshot = CompanionSnapshot.Capture(companion, _transitionToken);
            if (snapshot == null)
            {
                Plugin.Log.LogError($"[CompanionTransition] Snapshot failed for spawn={companion.Metadata.SpawnId}, key={companion.Definition.Key}; preserving entity until world cleanup, roster persistence is blocked.");
                continue;
            }
            _roster.RegisterSnapshot(snapshot);
            companion.DestroyNpc(NpcRemovalReason.LayerTransition);
            Plugin.Log.LogInfo($"[CompanionTransition] Captured {snapshot.CompanionId} owner={snapshot.OwnerPlayerId} token={_transitionToken}.");
        }
    }

    public void MarkWorldReady()
    {
        if (_transitionToken == Guid.Empty || _committedTokens.Contains(_transitionToken))
        {
            Plugin.Log.LogWarning($"[CompanionTransition] Ignored duplicate/stale world-ready token={_transitionToken}.");
            return;
        }
        _retryAt.Clear();
        if (_roster.PendingCount == 0)
        {
            _committedTokens.Add(_transitionToken);
            _worldReadyForRestore = false;
            Plugin.Log.LogInfo($"[CompanionTransition] Token committed token={_transitionToken}; no companions pending.");
            return;
        }
        _worldReadyForRestore = true;
        Plugin.Log.LogInfo($"[CompanionTransition] World ready token={_transitionToken}, pending={_roster.PendingCount}.");
    }

    /// <summary>后台恢复，每帧最多尝试一个当前可恢复的队友；不会阻塞 Raider 生态。</summary>
    public void TickRestore(int worldGenerationId, int layerId, int hardCap)
    {
        if (_roster.PendingCount == 0 || !_worldReadyForRestore || _committedTokens.Contains(_transitionToken)) return;
        _roster.CopyPending(_pending);
        var now = Time.realtimeSinceStartup;

        for (var i = 0; i < _pending.Count; i++)
        {
            var snapshot = _pending[i];
            if (snapshot.TransitionToken != _transitionToken)
            {
                Plugin.Log.LogError($"[CompanionTransition] Rejected stale snapshot companion={snapshot.CompanionId}, snapshotToken={snapshot.TransitionToken}, activeToken={_transitionToken}.");
                continue;
            }
            if (_retryAt.TryGetValue(snapshot.CompanionId, out var retryAt) && now < retryAt) continue;
            if (!NpcKrokMpCompat.TryGetReadyPlayerBody(snapshot.OwnerPlayerId, out var owner) || owner == null)
            {
                var waits = IncrementRetry(snapshot.CompanionId);
                _retryAt[snapshot.CompanionId] = now + Mathf.Min(10f, 1f + waits);
                if (waits == 1 || waits % 10 == 0)
                    Plugin.Log.LogInfo($"[CompanionTransition] Waiting for owner-ready companion={snapshot.CompanionId}, owner={snapshot.OwnerPlayerId}, attempt={waits}, token={_transitionToken}.");
                continue;
            }

            TryRestoreOne(snapshot, owner, worldGenerationId, layerId, hardCap, now);
            return;
        }
    }

    private void TryRestoreOne(
        CompanionSnapshot snapshot,
        Body owner,
        int worldGenerationId,
        int layerId,
        int hardCap,
        float now)
    {
        using var reservation = _budget.Reserve(1, hardCap, protectedSlotsToIgnore: 1);
        if (reservation.Granted == 0)
        {
            var retries = IncrementRetry(snapshot.CompanionId);
            _retryAt[snapshot.CompanionId] = now + 2f;
            if (retries == 1 || retries % 10 == 0)
                Plugin.Log.LogWarning($"[CompanionTransition] Hard-cap reservation blocked companion={snapshot.CompanionId}, live={NpcController.LiveCount}, pending={_roster.PendingCount}, hardCap={hardCap}, attempt={retries}.");
            return;
        }

        var hiddenRequest = new SpawnPlacementRequest(
            SpawnReason.Legacy, 8f, 18f, true, true, 20, 4);
        var placement = SpawnPlacementService.FindNearPlayer(hiddenRequest, owner);
        var visibleFallback = false;
        if (!placement.Success)
        {
            var fallbackRequest = new SpawnPlacementRequest(
                SpawnReason.Legacy, 12f, 18f, false, true, 12, 4);
            placement = SpawnPlacementService.FindNearPlayer(fallbackRequest, owner);
            visibleFallback = placement.Success;
        }
        if (!placement.Success)
        {
            reservation.ReleaseOne();
            var retries = IncrementRetry(snapshot.CompanionId);
            _retryAt[snapshot.CompanionId] = now + Mathf.Min(10f, 1f + retries);
            Plugin.Log.LogWarning($"[CompanionTransition] Placement failed for {snapshot.CompanionId}: {placement.Failure}, retry={retries}.");
            return;
        }
        if (visibleFallback)
            Plugin.Log.LogWarning($"[CompanionTransition] Hidden placement unavailable for {snapshot.CompanionId}; using safe visible teammate recovery at {placement.Position}.");

        var definition = FindDefinition(snapshot.NpcKey);
        if (definition == null)
        {
            reservation.ReleaseOne();
            _retryAt[snapshot.CompanionId] = now + 30f;
            Plugin.Log.LogError($"[CompanionTransition] Definition missing: {snapshot.NpcKey}; snapshot retained.");
            return;
        }

        var metadata = NpcSpawnMetadata.CreateCompanion(
            snapshot.NpcKey, SpawnReason.Legacy, worldGenerationId, layerId,
            Time.realtimeSinceStartup, snapshot.CompanionId, snapshot.OwnerPlayerId);
        var options = new NpcCreateOptions
        {
            SkinName = snapshot.SkinName,
            VoiceType = snapshot.VoiceType,
            Strength = snapshot.Strength,
            Resistance = snapshot.Resistance,
            Intelligence = snapshot.Intelligence,
            // 第一阶段尚未序列化装备；禁止重掷以避免资源复制。
            SkipRandomEquipment = true
        };
        var restored = NpcController.Create(definition, placement.Position, metadata, options);
        if (restored == null || !snapshot.ApplyTo(restored))
        {
            reservation.ReleaseOne();
            if (restored != null) restored.DestroyNpc(NpcRemovalReason.LayerTransition);
            _roster.MarkRestoreFailed(snapshot);
            _retryAt[snapshot.CompanionId] = now + 5f;
            Plugin.Log.LogError($"[CompanionTransition] Restore failed for {snapshot.CompanionId}; snapshot retained.");
            return;
        }

        if (!_roster.TryCommitRestore(snapshot, restored))
        {
            reservation.ReleaseOne();
            restored.DestroyNpc(NpcRemovalReason.LayerTransition);
            Plugin.Log.LogError($"[CompanionTransition] Commit rejected companion={snapshot.CompanionId}, snapshotToken={snapshot.TransitionToken}, activeToken={_transitionToken}; restored entity removed.");
            return;
        }

        reservation.CommitOne();
        _retryAt.Remove(snapshot.CompanionId);
        _retryCounts.Remove(snapshot.CompanionId);
        if (_roster.PendingCount == 0)
        {
            _committedTokens.Add(_transitionToken);
            _worldReadyForRestore = false;
            Plugin.Log.LogInfo($"[CompanionTransition] Token committed token={_transitionToken}; all companions restored.");
        }
        Plugin.Log.LogInfo($"[CompanionTransition] Restored {snapshot.CompanionId} owner={snapshot.OwnerPlayerId} token={snapshot.TransitionToken} at {placement.Position}. Equipment persistence is pending; no reroll performed.");
    }

    private int IncrementRetry(Guid companionId)
    {
        _retryCounts.TryGetValue(companionId, out var count);
        count++;
        _retryCounts[companionId] = count;
        return count;
    }

    private static NpcDefinition? FindDefinition(string key)
    {
        var catalog = NpcFrameworkApi.Catalog;
        for (var i = 0; i < catalog.Count; i++)
            if (string.Equals(catalog[i].Key, key, StringComparison.OrdinalIgnoreCase)) return catalog[i];
        return null;
    }
}
