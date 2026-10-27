using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.Arbiter;

/// <summary>单个倒计时（冷却或限时状态）。由所属 <see cref="CooldownTable"/> 每帧递减。</summary>
public sealed class Cooldown
{
    internal Cooldown(string name) { Name = name; }

    public string Name { get; }

    public float Remaining { get; private set; }

    public bool Ready => Remaining <= 0f;

    /// <summary>覆盖为指定秒数。</summary>
    public void Set(float seconds) => Remaining = Mathf.Max(0f, seconds);

    /// <summary>取较大值（不会缩短已有冷却）。</summary>
    public void Extend(float seconds)
    {
        if (seconds > Remaining) Remaining = seconds;
    }

    public void Clear() => Remaining = 0f;

    internal void Tick(float dt)
    {
        if (Remaining > 0f) Remaining = Mathf.Max(0f, Remaining - dt);
    }
}

/// <summary>
/// 集中冷却表（行为层重构方案 §3.2）：每帧无条件递减，替代散落在各任务分支内、
/// 只在分支被执行到时才递减的计时器（B13 根因）。
/// </summary>
public sealed class CooldownTable
{
    private readonly List<Cooldown> _entries = new();

    public Cooldown Create(string name)
    {
        var cd = new Cooldown(name);
        _entries.Add(cd);
        return cd;
    }

    public void Tick(float dt)
    {
        for (var i = 0; i < _entries.Count; i++)
            _entries[i].Tick(dt);
    }

    /// <summary>调试描述：仅列出未就绪项。</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        foreach (var cd in _entries)
        {
            if (cd.Ready) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(cd.Name).Append('(').Append(cd.Remaining.ToString("F0")).Append("s)");
        }
        return sb.Length > 0 ? sb.ToString() : "-";
    }
}
