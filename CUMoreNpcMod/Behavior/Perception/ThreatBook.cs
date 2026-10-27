using System.Collections.Generic;
using System.Text;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

public enum ThreatKind : byte
{
    Player,
    /// <summary>友好 NPC（伙伴）。</summary>
    FriendlyNpc,
    /// <summary>敌对 NPC（Raider）。</summary>
    HostileNpc,
    Animal,
}

/// <summary>威胁表条目（行为层重构方案 §4.2）。</summary>
public sealed class ThreatEntry
{
    internal ThreatEntry(Object key, ITarget target, ThreatKind kind)
    {
        Key = key;
        Target = target;
        Kind = kind;
        if (target.Animal != null)
        {
            AnimalKind = NpcAnimalAwareness.Classify(target.Animal);
            Proactive = NpcAnimalAwareness.IsProactivelyHostile(target.Animal);
        }
    }

    /// <summary>身份键：Body 或 BuildingEntity（Unity 对象，销毁后 == null）。</summary>
    public Object Key { get; }
    public ITarget Target { get; }
    public ThreatKind Kind { get; }
    internal NpcAnimalKind AnimalKind { get; }
    public bool Proactive { get; }

    public Vector2 LastSeenPos { get; internal set; }
    public float LastSeenTime { get; internal set; }

    /// <summary>本次感知可见（且按阵营规则构成威胁）。</summary>
    public bool Visible { get; internal set; }

    /// <summary>对自身造成的伤害（半衰期 10s 衰减）。</summary>
    public float DamageToMe { get; internal set; }

    /// <summary>对被保护者（伙伴的主人）造成的伤害（半衰期 10s 衰减）。</summary>
    public float DamageToProtectee { get; internal set; }

    public float DistToSelf { get; internal set; }
    public float DistToProtectee { get; internal set; }
    public float Score { get; internal set; }

    public bool IsBody => Kind != ThreatKind.Animal;
    public Body? Body => Target.TargetBody;
    public BuildingEntity? Animal => Target.Animal;
    public bool IsAlive => Key != null && Target.IsAlive;

    /// <summary>可见时取实时位置，否则取最后目击点。</summary>
    public Vector2 Position => Visible && Key != null ? Target.Position : LastSeenPos;
}

/// <summary>
/// 威胁表（行为层重构方案 §4.2）：由感知层（NpcSenses 扫描结果）与伤害事件共同维护，
/// 按阵营规则筛选并评分，任务只读 Current/CurrentBody/CurrentAnimal。
/// - Hostile：玩家 + 伙伴（配置 Behavior.Raider.TargetCompanions）+ 主动敌对/近身/刚攻击过自己的动物；
/// - Friendly：敌对 NPC + 主动敌对/距自身或主人 ≤8 格/刚攻击过的动物（守夜唤醒直接读 Senses 扫描结果，
///   不把被动动物列为威胁，避免守夜期间自卫任务去追打远处的被动动物）；
/// - 评分：kindWeight + 2×DamageToProtectee + DamageToMe + proximity(到被保护者) − 0.25×距离，当前目标 ×1.3 粘性；
/// - 不可见超过 loseSightTime 且伤害已衰减的条目移除。
/// 取代 NpcSenses 原先只认主机本地玩家（PlayerCamera.main）的阵营裁决。
/// </summary>
public sealed class ThreatBook
{
    /// <summary>Raider 是否把伙伴列为攻击目标（配置 Behavior.Raider.TargetCompanions）。</summary>
    public static bool HostileTargetsCompanions = true;

    /// <summary>Raider 对伙伴的目标权重（相对玩家，配置 Behavior.Raider.CompanionTargetWeight）。</summary>
    public static float CompanionWeight = 0.8f;

    private const float FriendlyAnimalRadius = 8f;
    private const float HostileAnimalRadius = 3f;
    private const float DamageHalfLife = 10f;
    private const float MaxDamagePerEvent = 40f;
    private const float StickyFactor = 1.3f;

    private readonly Body _self;
    private readonly NpcFaction _faction;
    private readonly float _loseSightTime;
    private readonly List<ThreatEntry> _entries = new();
    private readonly List<Vector2> _protectees = new();
    private int _lastScanVersion = -1;
    private float _lastThreatTime = float.NegativeInfinity;

    public ThreatBook(Body self, NpcFaction faction, float loseSightTime = 8f)
    {
        _self = self;
        _faction = faction;
        _loseSightTime = loseSightTime;
    }

    public IReadOnlyList<ThreatEntry> Entries => _entries;

    /// <summary>得分最高的可见威胁（任意类型）。</summary>
    public ThreatEntry? Current { get; private set; }

    /// <summary>得分最高的可见 Body 威胁（玩家/NPC）。</summary>
    public ThreatEntry? CurrentBody { get; private set; }

    /// <summary>得分最高的可见动物威胁。</summary>
    public ThreatEntry? CurrentAnimal { get; private set; }

    /// <summary>距最近一次看到/感受到任意威胁的秒数。</summary>
    public float TimeSinceThreatSeen => Time.time - _lastThreatTime;

    /// <summary>是否仍记得威胁（替代 NpcSenses.HasThreatMemory）。</summary>
    public bool HasMemory => TimeSinceThreatSeen < _loseSightTime;

    /// <summary>other 阵营是否为 mine 阵营的敌对 NPC 目标。</summary>
    public static bool IsHostileFaction(NpcFaction mine, NpcFaction other) => mine switch
    {
        NpcFaction.Friendly => other == NpcFaction.Hostile,
        NpcFaction.Hostile => other == NpcFaction.Friendly && HostileTargetsCompanions,
        _ => false,
    };

    /// <summary>设置本帧被保护者位置（自身恒在其中；伙伴额外加入主人）。</summary>
    public void SetProtectees(Vector2? extra)
    {
        _protectees.Clear();
        _protectees.Add(_self.transform.position);
        if (extra.HasValue) _protectees.Add(extra.Value);
    }

    /// <summary>每帧更新（Senses.Tick 之后）。</summary>
    public void Update(float dt, NpcSenses senses)
    {
        var now = Time.time;
        var selfPos = (Vector2)_self.transform.position;
        if (_protectees.Count == 0) _protectees.Add(selfPos);
        var decay = Mathf.Pow(0.5f, dt / DamageHalfLife);

        // ── 动物/NPC 可见性：随 Senses 的 0.25s 扫描刷新 ──
        if (senses.ScanVersion != _lastScanVersion)
        {
            _lastScanVersion = senses.ScanVersion;
            foreach (var e in _entries)
                if (e.Kind is ThreatKind.Animal or ThreatKind.FriendlyNpc or ThreatKind.HostileNpc)
                    e.Visible = false;

            var radius = _faction == NpcFaction.Friendly ? FriendlyAnimalRadius : HostileAnimalRadius;
            var recent = NpcAnimalAwareness.GetRecentAttacker(_self);
            foreach (var animal in senses.VisibleAnimals)
            {
                if (!NpcTargeting.IsAnimalAlive(animal)) continue;
                var existing = Find(animal);
                var aPos = (Vector2)animal.transform.position;
                var relevant = animal == recent || NpcAnimalAwareness.IsProactivelyHostile(animal) ||
                               MinProtecteeDistance(aPos) <= radius ||
                               (existing != null && existing.DamageToMe + existing.DamageToProtectee > 0.5f);
                if (!relevant) continue;
                MarkSeen(existing ?? Add(animal, new AnimalTarget(animal), ThreatKind.Animal), now);
            }
            // 刚攻击过自己的动物即使不在视线内也立即应对（与原 Senses 裁决一致）
            if (recent != null && NpcTargeting.IsAnimalAlive(recent))
                MarkSeen(Find(recent) ?? Add(recent, new AnimalTarget(recent), ThreatKind.Animal), now);

            foreach (var ctrl in senses.VisibleNpcs)
            {
                if (ctrl == null || !ctrl.IsAlive || !IsHostileFaction(_faction, ctrl.Definition.Faction)) continue;
                var kind = ctrl.Definition.Faction == NpcFaction.Friendly ? ThreatKind.FriendlyNpc : ThreatKind.HostileNpc;
                MarkSeen(Find(ctrl.Body) ?? Add(ctrl.Body, new NpcTarget(ctrl), kind), now);
            }
        }

        // ── 玩家：非友好阵营每帧刷新 ──
        if (_faction != NpcFaction.Friendly)
        {
            foreach (var e in _entries)
                if (e.Kind == ThreatKind.Player) e.Visible = false;
            foreach (var player in senses.VisiblePlayers)
            {
                if (player == null || !player.alive) continue;
                MarkSeen(Find(player) ?? Add(player, new PlayerTarget(player), ThreatKind.Player), now);
            }
        }

        // ── 衰减、清理、评分 ──
        ThreatEntry? best = null, bestBody = null, bestAnimal = null;
        float bestScore = 0f, bestBodyScore = 0f, bestAnimalScore = 0f;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            e.DamageToMe *= decay;
            e.DamageToProtectee *= decay;
            if (!e.IsAlive)
            {
                _entries.RemoveAt(i);
                continue;
            }
            if (e.Visible)
            {
                e.LastSeenPos = e.Target.Position;
                e.LastSeenTime = now;
            }
            else if (now - e.LastSeenTime > _loseSightTime && e.DamageToMe + e.DamageToProtectee < 0.5f)
            {
                _entries.RemoveAt(i);
                continue;
            }

            var pos = e.Position;
            e.DistToSelf = Vector2.Distance(selfPos, pos);
            e.DistToProtectee = MinProtecteeDistance(pos);
            e.Score = Evaluate(e);
            if (!e.Visible) continue;

            var s = e.Score;
            if (s * (e == Current ? StickyFactor : 1f) > bestScore * (best == Current ? StickyFactor : 1f))
            {
                best = e;
                bestScore = s;
            }
            if (e.IsBody)
            {
                if (s * (e == CurrentBody ? StickyFactor : 1f) > bestBodyScore * (bestBody == CurrentBody ? StickyFactor : 1f))
                {
                    bestBody = e;
                    bestBodyScore = s;
                }
            }
            else if (s * (e == CurrentAnimal ? StickyFactor : 1f) > bestAnimalScore * (bestAnimal == CurrentAnimal ? StickyFactor : 1f))
            {
                bestAnimal = e;
                bestAnimalScore = s;
            }
        }

        Current = best;
        CurrentBody = bestBody;
        CurrentAnimal = bestAnimal;
        if (best != null) _lastThreatTime = now;
    }

    private float Evaluate(ThreatEntry e)
    {
        float weight = e.Kind switch
        {
            ThreatKind.Player => 40f,
            ThreatKind.FriendlyNpc => 40f * CompanionWeight,
            ThreatKind.HostileNpc => 30f,
            _ => e.AnimalKind == NpcAnimalKind.ElderThornback ? 50f : e.Proactive ? 30f : 15f,
        };
        var score = weight
                    + 2f * Mathf.Min(e.DamageToProtectee, MaxDamagePerEvent)
                    + Mathf.Min(e.DamageToMe, MaxDamagePerEvent)
                    + Mathf.Max(0f, 20f - e.DistToProtectee)
                    - 0.25f * e.DistToSelf;
        return Mathf.Max(0.01f, score);
    }

    /// <summary>
    /// 记录伤害（自身受击或被保护者受击）。攻击者按阵营过滤：友好阵营忽略玩家误伤与友军；
    /// 不可见的攻击者以其当前位置作为"感受到"的最后位置，计入威胁记忆。
    /// </summary>
    public void AddDamage(in NpcDamageEvent e, bool toProtectee)
    {
        ThreatEntry? entry = null;
        if (e.AttackerBody != null)
        {
            var body = e.AttackerBody;
            if (body == _self) return;
            var ctrl = body.GetComponent<NpcController>();
            if (ctrl != null)
            {
                if (!IsHostileFaction(_faction, ctrl.Definition.Faction)) return;
                entry = Find(body) ?? Add(body, new NpcTarget(ctrl),
                    ctrl.Definition.Faction == NpcFaction.Friendly ? ThreatKind.FriendlyNpc : ThreatKind.HostileNpc);
            }
            else
            {
                if (_faction == NpcFaction.Friendly) return; // 玩家误伤伙伴不构成威胁
                entry = Find(body) ?? Add(body, new PlayerTarget(body), ThreatKind.Player);
            }
        }
        else if (e.AttackerAnimal != null && NpcTargeting.IsAnimalAlive(e.AttackerAnimal))
        {
            entry = Find(e.AttackerAnimal) ?? Add(e.AttackerAnimal, new AnimalTarget(e.AttackerAnimal), ThreatKind.Animal);
        }
        if (entry == null) return;

        var amount = Mathf.Clamp(e.Amount, 0f, MaxDamagePerEvent);
        if (toProtectee) entry.DamageToProtectee += amount;
        else entry.DamageToMe += amount;
        if (!entry.Visible)
        {
            entry.LastSeenPos = entry.Target.Position;
            entry.LastSeenTime = Time.time;
        }
        _lastThreatTime = Time.time;
    }

    /// <summary>最近一个不可见但仍在记忆内的 Body 威胁的最后位置（Raider 调查用）。</summary>
    public bool TryGetBodyMemory(out Vector2 position) => TryGetBodyMemory(out position, out _);

    /// <summary>同上，并给出该记忆距今秒数（用于与 Senses 的警报记忆比较新旧）。</summary>
    public bool TryGetBodyMemory(out Vector2 position, out float age)
    {
        position = default;
        age = float.MaxValue;
        ThreatEntry? latest = null;
        foreach (var e in _entries)
        {
            if (!e.IsBody || e.Visible || Time.time - e.LastSeenTime > _loseSightTime) continue;
            if (latest == null || e.LastSeenTime > latest.LastSeenTime) latest = e;
        }
        if (latest == null) return false;
        position = latest.LastSeenPos;
        age = Time.time - latest.LastSeenTime;
        return true;
    }

    /// <summary>条目是否仍在表中（Raider 交战目标的视线滞后用）。</summary>
    public bool Contains(ThreatEntry entry) => _entries.Contains(entry);

    /// <summary>重置（跨层/重生）。</summary>
    public void Clear()
    {
        _entries.Clear();
        Current = CurrentBody = CurrentAnimal = null;
        _lastThreatTime = float.NegativeInfinity;
    }

    /// <summary>调试描述（npcai status）：得分前 n 项。</summary>
    public string Describe(int n = 3)
    {
        if (_entries.Count == 0) return "threats=-";
        var sorted = new List<ThreatEntry>(_entries);
        sorted.Sort((a, b) => b.Score.CompareTo(a.Score));
        var sb = new StringBuilder("threats=");
        for (var i = 0; i < sorted.Count && i < n; i++)
        {
            var e = sorted[i];
            if (i > 0) sb.Append(", ");
            sb.Append(e.Kind == ThreatKind.Animal ? e.AnimalKind.ToString() : e.Kind.ToString())
              .Append(e == Current ? "*" : "")
              .Append(' ').Append(e.Score.ToString("F0"))
              .Append(e.Visible ? " vis" : $" mem{Time.time - e.LastSeenTime:F0}s")
              .Append(" d=").Append(e.DistToSelf.ToString("F0"));
            if (e.DamageToMe > 0.5f) sb.Append(" dmgMe=").Append(e.DamageToMe.ToString("F0"));
            if (e.DamageToProtectee > 0.5f) sb.Append(" dmgProt=").Append(e.DamageToProtectee.ToString("F0"));
        }
        return sb.ToString();
    }

    private float MinProtecteeDistance(Vector2 pos)
    {
        var min = float.MaxValue;
        for (var i = 0; i < _protectees.Count; i++)
        {
            var d = Vector2.Distance(_protectees[i], pos);
            if (d < min) min = d;
        }
        return min;
    }

    private ThreatEntry? Find(Object key)
    {
        for (var i = 0; i < _entries.Count; i++)
            if (ReferenceEquals(_entries[i].Key, key)) return _entries[i];
        return null;
    }

    private ThreatEntry Add(Object key, ITarget target, ThreatKind kind)
    {
        var e = new ThreatEntry(key, target, kind)
        {
            LastSeenPos = target.Position,
            LastSeenTime = Time.time,
        };
        _entries.Add(e);
        return e;
    }

    private static void MarkSeen(ThreatEntry e, float now)
    {
        e.Visible = true;
        e.LastSeenTime = now;
    }
}
