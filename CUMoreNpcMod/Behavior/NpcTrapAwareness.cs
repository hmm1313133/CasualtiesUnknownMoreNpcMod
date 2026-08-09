using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

internal enum NpcTrapKind
{
    Contact,
    Mine,
    GunMine,
    Turret,
    SoundCannon,
}

internal readonly struct NpcTrapThreat
{
    public readonly Component Source;
    public readonly Collider2D? Collider;
    public readonly NpcTrapKind Kind;
    public readonly Vector2 Position;
    public readonly float Radius;

    public NpcTrapThreat(Component source, Collider2D? collider, NpcTrapKind kind, Vector2 position, float radius)
    {
        Source = source;
        Collider = collider;
        Kind = kind;
        Position = position;
        Radius = radius;
    }
}

/// <summary>统一识别原生陷阱，并提供视野提醒及路径风险查询。</summary>
internal sealed class NpcTrapAwareness
{
    private const float ScanInterval = 0.45f;
    private const float WarningCooldown = 8f;
    private const float ContactMargin = 1.8f;
    private const float DefaultRangedDistance = 18f;
    private const int GroundMask = 1 << 3;

    private static readonly Collider2D[] ScanBuffer = new Collider2D[128];
    private static readonly HashSet<int> Seen = new();

    private readonly Body _body;
    private readonly float _viewRange;
    private float _scanTimer;
    private float _lastWarningTime = -100f;
    private int _lastWarnedTrap;

    public NpcTrapAwareness(Body body, float viewRange)
    {
        _body = body;
        _viewRange = Mathf.Max(8f, viewRange);
    }

    public void Tick(float dt, bool warnPlayer, NpcDialogueHandler dialogue)
    {
        _scanTimer -= dt;
        if (_scanTimer > 0f) return;
        _scanTimer = ScanInterval + Random.Range(0f, 0.15f);

        var origin = (Vector2)_body.transform.position;
        NpcTrapThreat? nearest = null;
        var nearestDistance = float.MaxValue;
        var count = Physics2D.OverlapCircleNonAlloc(origin, _viewRange, ScanBuffer);
        Seen.Clear();

        for (var i = 0; i < count; i++)
        {
            var col = ScanBuffer[i];
            if (!TryIdentify(col, out var threat) || !Seen.Add(threat.Source.GetInstanceID())) continue;
            if (!HasClearSight(origin, threat.Position)) continue;

            var distance = Vector2.Distance(origin, threat.Position);
            if (distance < nearestDistance)
            {
                nearest = threat;
                nearestDistance = distance;
            }
        }

        if (!warnPlayer || nearest == null || Time.time - _lastWarningTime < WarningCooldown) return;
        var found = nearest.Value;
        if (_lastWarnedTrap == found.Source.GetInstanceID() && Time.time - _lastWarningTime < WarningCooldown * 2f) return;

        _lastWarnedTrap = found.Source.GetInstanceID();
        _lastWarningTime = Time.time;
        dialogue.OnEvent(GetWarningEvent(found, origin));
    }

    public static bool SegmentIsSafe(Vector2 from, Vector2 to)
    {
        var midpoint = (from + to) * 0.5f;
        var scanRadius = Vector2.Distance(from, to) * 0.5f + 24f;
        var count = Physics2D.OverlapCircleNonAlloc(midpoint, scanRadius, ScanBuffer);
        Seen.Clear();

        for (var i = 0; i < count; i++)
        {
            if (!TryIdentify(ScanBuffer[i], out var threat) || !Seen.Add(threat.Source.GetInstanceID())) continue;
            if (IsPointThreatened(threat, from) || IsPointThreatened(threat, to)) return false;

            var closest = ClosestPointOnSegment(from, to, threat.Position);
            if (IsPointThreatened(threat, closest)) return false;
        }
        return true;
    }

    public static bool TryIdentify(Collider2D? col, out NpcTrapThreat threat)
    {
        threat = default;
        if (col == null) return false;

        var source = FindTrapComponent(col);
        if (source == null || !source.gameObject.activeInHierarchy) return false;

        var kind = GetKind(source);
        if (!IsActive(source, kind)) return false;
        var sourceCollider = source.GetComponent<Collider2D>() ?? col;
        var position = sourceCollider.bounds.center;
        var radius = GetThreatRadius(source, sourceCollider, kind);
        threat = new NpcTrapThreat(source, sourceCollider, kind, position, radius);
        return true;
    }

    private static Component? FindTrapComponent(Component start)
    {
        Transform? current = start.transform;
        while (current != null)
        {
            var go = current.gameObject;
            Component? found = go.GetComponent<SoundCannon>();
            found ??= go.GetComponent<TurretScript>();
            found ??= go.GetComponent<GunmineScript>();
            found ??= go.GetComponent<MineScript>();
            found ??= go.GetComponent<BearTrap>();
            found ??= go.GetComponent<SpikeStabberScript>();
            found ??= go.GetComponent<BarbedFence>();
            found ??= go.GetComponent<SawbladeScript>();
            found ??= go.GetComponent<CoilScript>();
            if (found != null) return found;
            current = current.parent;
        }
        return null;
    }

    private static NpcTrapKind GetKind(Component source)
    {
        if (source is SoundCannon) return NpcTrapKind.SoundCannon;
        if (source is TurretScript) return NpcTrapKind.Turret;
        if (source is GunmineScript) return NpcTrapKind.GunMine;
        if (source is MineScript) return NpcTrapKind.Mine;
        return NpcTrapKind.Contact;
    }

    private static bool IsActive(Component source, NpcTrapKind kind)
    {
        if (kind == NpcTrapKind.SoundCannon)
        {
            var cannon = (SoundCannon)source;
            return !cannon.spent;
        }
        if (kind == NpcTrapKind.Mine)
        {
            var mine = (MineScript)source;
            return !mine.exploded;
        }
        if (source is BearTrap bearTrap) return !bearTrap.activated;
        return true;
    }

    private static float GetThreatRadius(Component source, Collider2D collider, NpcTrapKind kind)
    {
        var extent = Mathf.Max(collider.bounds.extents.x, collider.bounds.extents.y);
        switch (kind)
        {
            case NpcTrapKind.SoundCannon:
                return Mathf.Max(6f, ((SoundCannon)source).maxDistance);
            case NpcTrapKind.Turret:
            case NpcTrapKind.GunMine:
                return DefaultRangedDistance;
            case NpcTrapKind.Mine:
                return Mathf.Max(3f, extent + 2f);
            default:
                return Mathf.Max(2.2f, extent + ContactMargin);
        }
    }

    public static bool IsPointThreatened(in NpcTrapThreat threat, Vector2 point)
    {
        if (Vector2.Distance(point, threat.Position) > threat.Radius) return false;
        if (threat.Kind is NpcTrapKind.SoundCannon or NpcTrapKind.Turret or NpcTrapKind.GunMine)
            return HasClearSight(threat.Position, point);
        return true;
    }

    private static bool HasClearSight(Vector2 from, Vector2 to)
    {
        var direction = to - from;
        var distance = direction.magnitude;
        if (distance < 0.05f) return true;
        var hit = Physics2D.Raycast(from, direction / distance, distance, GroundMask);
        return !hit;
    }

    private static Vector2 ClosestPointOnSegment(Vector2 a, Vector2 b, Vector2 point)
    {
        var segment = b - a;
        var lengthSq = segment.sqrMagnitude;
        if (lengthSq < 0.001f) return a;
        var t = Mathf.Clamp01(Vector2.Dot(point - a, segment) / lengthSq);
        return a + segment * t;
    }

    private static string GetWarningEvent(in NpcTrapThreat threat, Vector2 observer)
    {
        if (threat.Kind == NpcTrapKind.SoundCannon) return "trap_soundcannon";
        if (threat.Kind == NpcTrapKind.Turret) return "trap_turret";
        if (threat.Kind == NpcTrapKind.GunMine) return "trap_gunmine";

        var dx = threat.Position.x - observer.x;
        if (Mathf.Abs(dx) < 1.5f) return "trap_feet";
        return dx < 0f ? "trap_left" : "trap_right";
    }
}
