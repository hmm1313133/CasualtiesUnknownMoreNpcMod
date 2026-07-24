using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

public static class CompanionOwnerResolver
{
    private static readonly List<Body> Players = new();

    public static Body? Resolve(Body companionBody)
    {
        var controller = companionBody != null ? companionBody.GetComponent<NpcController>() : null;
        if (controller == null) return null;

        if (string.IsNullOrWhiteSpace(controller.Metadata.OwnerPlayerId) &&
            !TryAssignNearestOwner(controller))
            return null;

        return NpcKrokMpCompat.TryGetReadyPlayerBody(controller.Metadata.OwnerPlayerId!, out var owner)
            ? owner
            : null;
    }

    public static bool TryAssignNearestOwner(NpcController companion)
    {
        if (companion.Metadata.OwnerPlayerId != null) return true;
        if (NpcKrokMpCompat.CaptureAlivePlayerBodies(Players) == 0) return false;

        Body? nearest = null;
        var nearestDistance = float.MaxValue;
        for (var i = 0; i < Players.Count; i++)
        {
            var player = Players[i];
            var distance = Vector2.Distance(companion.transform.position, player.transform.position);
            if (distance >= nearestDistance) continue;
            nearest = player;
            nearestDistance = distance;
        }

        if (nearest == null || !NpcKrokMpCompat.TryGetPlayerPersistentId(nearest, out var ownerId)) return false;
        companion.Metadata.OwnerPlayerId = ownerId;
        companion.Metadata.CompanionId ??= System.Guid.NewGuid();
        Plugin.Log.LogInfo($"[CompanionOwner] Assigned companion {companion.Body.GetInstanceID()} to owner '{ownerId}'.");
        return true;
    }
}
