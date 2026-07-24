using System;
using System.Collections.Generic;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

public enum PlacementFailure
{
    None,
    WorldUnavailable,
    NoPlayers,
    NoStandablePoint,
    Distance,
    Observed,
    Liquid,
    GroundHazard,
    EntityHazard,
    TerrainOverlap,
    EntityOverlap,
    RegionUnreachable,
    CandidatesExhausted
}

public readonly struct SpawnPlacementRequest
{
    public SpawnPlacementRequest(
        SpawnReason reason,
        float minDistance,
        float maxDistance,
        bool requireHidden = true,
        bool requireRegion = true,
        int candidateCount = 20,
        int standableSearchRadius = 4,
        bool preferBelowPlayer = false)
    {
        Reason = reason;
        MinDistance = Mathf.Max(0f, minDistance);
        MaxDistance = Mathf.Max(MinDistance, maxDistance);
        RequireHidden = requireHidden;
        RequireRegion = requireRegion;
        CandidateCount = Mathf.Clamp(candidateCount, 1, 100);
        StandableSearchRadius = Mathf.Clamp(standableSearchRadius, 1, 12);
        PreferBelowPlayer = preferBelowPlayer;
    }

    public SpawnReason Reason { get; }
    public float MinDistance { get; }
    public float MaxDistance { get; }
    public bool RequireHidden { get; }
    public bool RequireRegion { get; }
    public int CandidateCount { get; }
    public int StandableSearchRadius { get; }
    public bool PreferBelowPlayer { get; }

    public static SpawnPlacementRequest Default(SpawnReason reason) =>
        new(reason, 15f, 40f);
}

public readonly struct SpawnPlacementResult
{
    private SpawnPlacementResult(bool success, Vector2 position, PlacementFailure failure, int attempts)
    {
        Success = success;
        Position = position;
        Failure = failure;
        Attempts = attempts;
    }

    public bool Success { get; }
    public Vector2 Position { get; }
    public PlacementFailure Failure { get; }
    public int Attempts { get; }

    public static SpawnPlacementResult Found(Vector2 position, int attempts) =>
        new(true, position, PlacementFailure.None, attempts);

    public static SpawnPlacementResult Failed(PlacementFailure failure, int attempts) =>
        new(false, default, failure, attempts);
}

/// <summary>为 NPC 生成返回经过完整基础验证的 Body 中心坐标。</summary>
public static class SpawnPlacementService
{
    private static readonly Vector2 BodyBoxSize = new(1.44f, 4.5f);
    private static readonly Collider2D[] OverlapBuffer = new Collider2D[32];
    private static readonly List<Body> Players = new();
    private static int _entityMask = int.MinValue;

    public static SpawnPlacementResult FindAutomatic(SpawnReason reason) =>
        FindAutomatic(SpawnPlacementRequest.Default(reason));

    public static SpawnPlacementResult FindAutomatic(SpawnPlacementRequest request)
    {
        if (WorldGeneration.world == null)
            return SpawnPlacementResult.Failed(PlacementFailure.WorldUnavailable, 0);

        if (NpcKrokMpCompat.CaptureAlivePlayerBodies(Players) == 0)
            return SpawnPlacementResult.Failed(PlacementFailure.NoPlayers, 0);

        var anchor = Players[UnityEngine.Random.Range(0, Players.Count)];
        return FindAroundAnchor(request, anchor, Players);
    }

    public static SpawnPlacementResult FindNearPlayer(SpawnPlacementRequest request, Body owner)
    {
        if (WorldGeneration.world == null)
            return SpawnPlacementResult.Failed(PlacementFailure.WorldUnavailable, 0);
        if (owner == null || !owner.alive)
            return SpawnPlacementResult.Failed(PlacementFailure.NoPlayers, 0);
        if (NpcKrokMpCompat.CaptureAlivePlayerBodies(Players) == 0)
            return SpawnPlacementResult.Failed(PlacementFailure.NoPlayers, 0);
        return FindAroundAnchor(request, owner, Players);
    }

    private static SpawnPlacementResult FindAroundAnchor(
        SpawnPlacementRequest request,
        Body anchor,
        IReadOnlyList<Body> players)
    {
        var lastFailure = PlacementFailure.CandidatesExhausted;
        for (var attempt = 1; attempt <= request.CandidateCount; attempt++)
        {
            var side = UnityEngine.Random.value < 0.5f ? -1f : 1f;
            var horizontal = UnityEngine.Random.Range(request.MinDistance, request.MaxDistance);
            var verticalRange = Mathf.Min(20f, request.MaxDistance * 0.4f);
            var vertical = request.PreferBelowPlayer
                ? -UnityEngine.Random.Range(verticalRange * 0.35f, verticalRange)
                : UnityEngine.Random.Range(-verticalRange, verticalRange);
            var candidate = (Vector2)anchor.transform.position + new Vector2(
                side * horizontal,
                vertical);

            if (!NpcPathfinder.TryFindStandableNear(candidate, request.StandableSearchRadius, out var standable))
            {
                lastFailure = PlacementFailure.NoStandablePoint;
                continue;
            }

            if (TryValidate(standable, players, request, out lastFailure))
                return SpawnPlacementResult.Found(standable, attempt);
        }

        return SpawnPlacementResult.Failed(lastFailure, request.CandidateCount);
    }

    public static SpawnPlacementResult ValidateExplicit(Vector2 requested, int searchRadius = 6)
    {
        if (WorldGeneration.world == null)
            return SpawnPlacementResult.Failed(PlacementFailure.WorldUnavailable, 0);

        if (!NpcPathfinder.TryFindStandableNear(requested, searchRadius, out var standable))
            return SpawnPlacementResult.Failed(PlacementFailure.NoStandablePoint, 1);

        NpcKrokMpCompat.CaptureAlivePlayerBodies(Players);
        var request = new SpawnPlacementRequest(SpawnReason.Debug, 0f, float.MaxValue, false, false, 1, searchRadius);
        return TryValidate(standable, Players, request, out var failure)
            ? SpawnPlacementResult.Found(standable, 1)
            : SpawnPlacementResult.Failed(failure, 1);
    }

    private static bool TryValidate(
        Vector2 position,
        IReadOnlyList<Body> players,
        SpawnPlacementRequest request,
        out PlacementFailure failure)
    {
        failure = PlacementFailure.None;
        var block = NpcPathfinder.BodyCenterToStandableBlock(position);
        if (!NpcPathfinder.IsStandable(block))
        {
            failure = PlacementFailure.NoStandablePoint;
            return false;
        }

        var enforceDistance = request.MaxDistance < float.MaxValue;
        if (enforceDistance)
        {
            var nearAnyPlayer = false;
            for (var i = 0; i < players.Count; i++)
            {
                var distance = Vector2.Distance(position, players[i].transform.position);
                if (distance < request.MinDistance)
                {
                    failure = PlacementFailure.Distance;
                    return false;
                }
                if (distance <= request.MaxDistance + 8f) nearAnyPlayer = true;
            }

            if (players.Count > 0 && !nearAnyPlayer)
            {
                failure = PlacementFailure.Distance;
                return false;
            }
        }

        if (request.RequireHidden && !ObservationService.IsHiddenFromAll(position, players, out _))
        {
            failure = PlacementFailure.Observed;
            return false;
        }

        if (NpcPathfinder.GetLiquid(block.x, block.y) != 0)
        {
            failure = PlacementFailure.Liquid;
            return false;
        }

        if (NpcPathfinder.GetGroundHazard(block.x, block.y - 1) != 0)
        {
            failure = PlacementFailure.GroundHazard;
            return false;
        }

        if (Physics2D.OverlapBox(position, BodyBoxSize, 0f, NpcPathfinder.GroundMask) != null)
        {
            failure = PlacementFailure.TerrainOverlap;
            return false;
        }

        if (HasEntityOverlap(position))
        {
            failure = PlacementFailure.EntityOverlap;
            return false;
        }

        if (HasHazardEntity(position))
        {
            failure = PlacementFailure.EntityHazard;
            return false;
        }

        if (request.RequireRegion)
        {
            var reachable = false;
            for (var i = 0; i < players.Count; i++)
            {
                var playerBlock = NpcPathfinder.BodyCenterToStandableBlock(players[i].transform.position);
                if (NpcPathfinder.IsRegionReachable(block, playerBlock))
                {
                    reachable = true;
                    break;
                }
            }

            if (!reachable)
            {
                failure = PlacementFailure.RegionUnreachable;
                return false;
            }
        }

        return true;
    }

    private static bool HasEntityOverlap(Vector2 position)
    {
        if (_entityMask == int.MinValue)
            _entityMask = LayerMask.GetMask("Body", "Limb");
        if (_entityMask == 0) return false;
        return Physics2D.OverlapBox(position, BodyBoxSize, 0f, _entityMask) != null;
    }

    private static bool HasHazardEntity(Vector2 position)
    {
        var count = Physics2D.OverlapBoxNonAlloc(position, BodyBoxSize, 0f, OverlapBuffer);
        for (var i = 0; i < count; i++)
        {
            var collider = OverlapBuffer[i];
            if (collider == null) continue;
            if (collider.TryGetComponent<MineScript>(out _) ||
                collider.TryGetComponent<SpikeStabberScript>(out _) ||
                collider.TryGetComponent<BearTrap>(out _) ||
                collider.TryGetComponent<BarbedFence>(out _) ||
                collider.TryGetComponent<GunmineScript>(out _))
                return true;
        }
        return false;
    }
}
