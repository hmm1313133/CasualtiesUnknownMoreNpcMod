using System.Collections.Generic;
using CUMoreNpcMod.Behavior;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

public enum ObservationFailure
{
    None,
    NoPlayers,
    VisibleToLocalPlayer,
    VisibleToRemotePlayer
}

/// <summary>自动生成和追赶传送共用的观察判定基础。</summary>
public static class ObservationService
{
    private const float ViewportMargin = 0.1f;
    private const float ThickWallMin = 2f;
    private const float RemotePlayerSafeDistance = 40f;

    public static bool IsHiddenFromAll(Vector2 position, IReadOnlyList<Body> players, out ObservationFailure failure)
    {
        failure = ObservationFailure.None;
        if (players.Count == 0)
        {
            failure = ObservationFailure.NoPlayers;
            return false;
        }

        Body? localBody = null;
        Camera? localCamera = null;
        try
        {
            localBody = PlayerCamera.main != null ? PlayerCamera.main.body : null;
            localCamera = Camera.main;
        }
        catch { }

        for (var i = 0; i < players.Count; i++)
        {
            var player = players[i];
            if (player == null) continue;

            var isLocal = localBody != null && player == localBody;
            if (isLocal && localCamera != null)
            {
                if (!IsOffScreen(position, localCamera))
                {
                    failure = ObservationFailure.VisibleToLocalPlayer;
                    return false;
                }
                continue;
            }

            // KrokMP 不同步远端 viewport 尺寸。40格外按游戏常用生成安全环保守视为离屏；
            // 近处必须有至少2格厚墙，避免隔一格薄墙在玩家身边刷新。
            if (Vector2.Distance(player.transform.position, position) < RemotePlayerSafeDistance &&
                !IsThickWallHidden(player.transform.position, position))
            {
                failure = ObservationFailure.VisibleToRemotePlayer;
                return false;
            }
        }

        return true;
    }

    public static bool IsOffScreen(Vector2 position, Camera camera)
    {
        var viewport = camera.WorldToViewportPoint(position);
        return !(viewport.z > 0f &&
                 viewport.x >= -ViewportMargin && viewport.x <= 1f + ViewportMargin &&
                 viewport.y >= -ViewportMargin && viewport.y <= 1f + ViewportMargin);
    }

    public static bool IsThickWallHidden(Vector2 from, Vector2 to)
    {
        var delta = to - from;
        var distance = delta.magnitude;
        if (distance < 0.5f) return false;

        var direction = delta / distance;
        var forward = Physics2D.Raycast(from, direction, distance, NpcPathfinder.GroundMask);
        if (forward.collider == null) return false;

        var backward = Physics2D.Raycast(to, -direction, distance, NpcPathfinder.GroundMask);
        var thickness = distance - forward.distance - (backward.collider != null ? backward.distance : 0f);
        return thickness >= ThickWallMin;
    }
}
