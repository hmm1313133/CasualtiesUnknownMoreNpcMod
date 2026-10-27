using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 伙伴的主人视图（行为层重构方案 §4.1 Owner）：缓存 CompanionOwnerResolver 结果 0.5s，
/// 每帧给出距离/视线/濒死/出血/心情/睡眠等只读量，任务不再各自 Resolve。
///
/// - 缓存的 Body 被销毁（跨层/断线）时立即重新解析；
/// - 视线 0.25s 节流（每次是一次 Linecast）；
/// - <see cref="UnavailableFor"/> 只用于诊断与"不可用"判定，确认死亡仍按 V3 规则（最后解析到的 Body 存在且 alive=false），
///   不做计时降级——无法解析的主人不触发任何情绪事件。
/// </summary>
public sealed class CompanionOwnerView
{
    private const float ResolveInterval = 0.5f;
    private const float LosInterval = 0.25f;
    private const float BleedThreshold = 0.02f;

    private readonly Body _self;
    private Body? _body;
    private float _nextResolve;
    private float _nextLos;
    private bool _los;
    private float _unavailableSince = float.NaN;

    public CompanionOwnerView(Body self)
    {
        _self = self;
    }

    /// <summary>本帧主人 Body（不可解析为 null；可能已死亡，见 <see cref="IsAlive"/>）。</summary>
    public Body? Body { get; private set; }

    public bool IsAlive { get; private set; }

    /// <summary>主人位置（不可解析时为 null）。</summary>
    public Vector2? Position { get; private set; }

    /// <summary>到主人的距离（不可解析时为 float.MaxValue）。</summary>
    public float Distance { get; private set; } = float.MaxValue;

    /// <summary>伙伴与主人之间有视线（0.25s 节流）。</summary>
    public bool HasLineOfSight => Body != null && _los;

    public bool IsCriticallyDying => IsAlive && Body!.isCriticallyDying;

    /// <summary>主人正在出血（totalBleedSpeed &gt; 0.02，与急救/救援阈值一致）。</summary>
    public bool IsBleeding => IsAlive && Body!.totalBleedSpeed > BleedThreshold;

    /// <summary>主人综合心情（totalHappiness；不可用时 0）。</summary>
    public float Mood => IsAlive ? Body!.totalHappiness : 0f;

    public bool IsSleeping => IsAlive && Body!.sleeping;

    /// <summary>主人连续不可解析的秒数（可解析时为 0）。</summary>
    public float UnavailableFor => float.IsNaN(_unavailableSince) ? 0f : Time.time - _unavailableSince;

    /// <summary>每帧刷新（伙伴 TickExtra 最前调用）。</summary>
    public void Refresh()
    {
        var now = Time.time;
        // 缓存的 Body 被销毁（Unity == null）时立即重新解析
        if (now >= _nextResolve || (_body is not null && _body == null))
        {
            _nextResolve = now + ResolveInterval;
            var resolved = Ecology.CompanionOwnerResolver.Resolve(_self);
            if (resolved != _body) _nextLos = 0f;
            _body = resolved;
        }

        Body = _body != null ? _body : null;
        if (Body == null)
        {
            IsAlive = false;
            Position = null;
            Distance = float.MaxValue;
            _los = false;
            if (float.IsNaN(_unavailableSince)) _unavailableSince = now;
            return;
        }

        _unavailableSince = float.NaN;
        IsAlive = Body.alive;
        var pos = (Vector2)Body.transform.position;
        var selfPos = (Vector2)_self.transform.position;
        Position = pos;
        Distance = Vector2.Distance(selfPos, pos);
        if (now >= _nextLos)
        {
            _nextLos = now + LosInterval;
            _los = NpcPathfinder.HasLineOfSight(selfPos, pos);
        }
    }

    /// <summary>强制下一次 Refresh 重新解析（跨层恢复、命令改写主人后）。</summary>
    public void Invalidate()
    {
        _nextResolve = 0f;
        _nextLos = 0f;
    }

    public string Describe() => Body == null
        ? $"owner=unavailable({UnavailableFor:F0}s)"
        : $"owner=d{Distance:F0}{(IsAlive ? "" : " dead")}{(HasLineOfSight ? " los" : "")}" +
          $"{(IsCriticallyDying ? " critical" : "")}{(IsBleeding ? " bleeding" : "")}{(IsSleeping ? " asleep" : "")} mood={Mood:F0}";
}
