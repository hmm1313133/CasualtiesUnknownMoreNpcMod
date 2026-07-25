using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

/// <summary>伙伴跨层携带：保留原实体，使物品、装备、伤势与持续 Buff 原样延续。</summary>
public sealed class CompanionTransitionService
{
    private readonly List<NpcController> _companions = new();
    private readonly CompanionRoster _roster;
    private readonly SpawnBudgetService _budget;
    private bool _worldReady;
    private int _restoreFailures;

    public CompanionTransitionService(CompanionRoster roster, SpawnBudgetService budget)
    {
        _roster = roster;
        _budget = budget;
    }

    public int PendingCount => _companions.Count;

    public bool IsCarried(NpcController? npc) => npc != null && _companions.Contains(npc);

    public void BeginTransition()
    {
        Plugin.Log.LogInfo($"[CompanionTransition] Begin: existingPending={_companions.Count}, rosterPending={_roster.PendingCount}.");
        if (!NpcKrokMpCompat.IsSpawnAuthority())
        {
            Plugin.Log.LogInfo("[CompanionTransition] Skipped capture: local peer is not spawn authority.");
            return;
        }

        _companions.Clear();
        _worldReady = false;
        _restoreFailures = 0;

        for (var i = 0; i < NpcController.Instances.Count; i++)
        {
            var npc = NpcController.Instances[i];
            if (npc == null || !npc.IsAlive || npc.Metadata.Ledger != PopulationLedgerKind.Companion)
                continue;

            if (!CompanionOwnerResolver.TryAssignNearestOwner(npc) || !npc.Metadata.CompanionId.HasValue)
                continue;

            npc.enabled = false;
            if (npc.Body != null)
            {
                npc.Body.moveDir = Vector2.zero;
                if (npc.Body.rb != null)
                {
                    npc.Body.rb.velocity = Vector2.zero;
                    npc.Body.rb.angularVelocity = 0f;
                    npc.Body.rb.simulated = false;
                }
                Object.DontDestroyOnLoad(npc.Body.transform.root.gameObject);
            }
            _companions.Add(npc);
            Plugin.Log.LogInfo($"[CompanionTransition] Captured entity companion={npc.Metadata.CompanionId}, owner={npc.Metadata.OwnerPlayerId}, items={npc.Body?.GetAllItemsThorough().Count ?? 0}.");
        }

        Plugin.Log.LogInfo($"[CompanionTransition] Capture complete: carried={_companions.Count}, rosterPending={_roster.PendingCount}.");
    }

    public void MarkWorldReady()
    {
        _worldReady = true;
        Plugin.Log.LogInfo($"[CompanionTransition] World ready signaled; carried={_companions.Count}.");
    }

    public void TickRestore(int worldGenerationId, int layerId, int hardCap)
    {
        if (!_worldReady || _companions.Count == 0) return;
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;

        var available = Mathf.Max(0, hardCap - NpcController.LiveCount + _companions.Count);
        var restoreCount = Mathf.Min(_companions.Count, available);
        if (restoreCount <= 0) return;

        for (var i = restoreCount - 1; i >= 0; i--)
        {
            var npc = _companions[i];
            if (npc == null || npc.Body == null)
            {
                _companions.RemoveAt(i);
                continue;
            }

            if (!NpcKrokMpCompat.TryGetReadyPlayerBody(npc.Metadata.OwnerPlayerId!, out var owner))
                continue;

            var placement = SpawnPlacementService.FindNearPlayer(
                new SpawnPlacementRequest(
                    SpawnReason.CompanionEncounter,
                    minDistance: 3f,
                    maxDistance: 9f,
                    requireHidden: false,
                    requireRegion: true,
                    candidateCount: 40,
                    standableSearchRadius: 8),
                owner!);
            if (!placement.Success)
            {
                _restoreFailures++;
                if (_restoreFailures <= 3 || _restoreFailures % 10 == 0)
                    Plugin.Log.LogWarning($"[CompanionTransition] Placement failed: companion={npc.Metadata.CompanionId}, owner={npc.Metadata.OwnerPlayerId}, reason={placement.Failure}, failures={_restoreFailures}.");
                continue;
            }

            var companionId = npc.Metadata.CompanionId!.Value;
            npc.UpdateMetadataForTransition(NpcSpawnMetadata.CreateCompanion(
                npc.Definition.Key,
                SpawnReason.CompanionEncounter,
                worldGenerationId,
                layerId,
                Time.realtimeSinceStartup,
                companionId,
                npc.Metadata.OwnerPlayerId!));

            npc.Body.transform.position = placement.Position;
            if (npc.Body.rb != null)
            {
                npc.Body.rb.position = placement.Position;
                npc.Body.rb.velocity = Vector2.zero;
                npc.Body.rb.angularVelocity = 0f;
                npc.Body.rb.simulated = true;
            }
            npc.enabled = true;
            npc.Behavior?.SetAnchor(placement.Position, npc.Definition.DetectionRange);

            _roster.MarkRestored(companionId, npc);
            _companions.RemoveAt(i);
            _restoreFailures = 0;
            Plugin.Log.LogInfo($"[CompanionTransition] Restored entity companion={companionId}, owner={npc.Metadata.OwnerPlayerId}, layer={layerId}, pos={placement.Position}, items={npc.Body.GetAllItemsThorough().Count}.");
        }
    }

    public void Clear()
    {
        for (var i = _companions.Count - 1; i >= 0; i--)
        {
            var npc = _companions[i];
            if (npc != null) npc.DestroyNpc(NpcRemovalReason.WorldReset);
        }
        _companions.Clear();
        _worldReady = false;
        _restoreFailures = 0;
    }
}
