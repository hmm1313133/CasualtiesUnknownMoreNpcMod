using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace CUMoreNpcMod.Behavior.Arbiter;

/// <summary>
/// 任务仲裁器（行为层重构方案 §3.2）。
/// - 评估：档位降序；高档有适用任务即胜出（同档取得分最高者，平分按注册顺序）。
/// - 护盾：存在当前任务时，档位 &lt; 当前任务 ShieldBand 的任务不被评估；低于当前档位的任务永不抢占。
/// - 同档竞争：挑战者得分 &gt; 当前任务 RunningScore × 1.25 且当前任务已运行 ≥ 0.5s 才切换（滞后防抖）。
/// - 切换：先 Exit 旧任务、再 Enter 新任务（旧任务的清理不会覆盖新任务的本帧输出）。
/// - 当前任务本帧自行结束时，同帧重新选择一次，避免出现无任务帧。
/// - 超时：连续运行超过 Timeout 即 Exit(Timeout)，并在 RetryDelay 内不再评估。
/// - 冷却：退出时按原因写入任务声明的冷却；冷却未就绪的任务不评估。
/// - 每次进入/退出写入环形日志（npcai log）。
/// </summary>
public sealed class NpcTaskArbiter
{
    private const int LogCapacity = 24;
    private const float SameBandHysteresis = 1.25f;
    private const float SameBandMinDwell = 0.5f;

    private readonly List<NpcTask> _tasks = new();
    private readonly string _ownerLabel;
    private readonly (float Time, string Text)[] _log = new (float, string)[LogCapacity];
    private int _logCount;
    private int _logHead;
    private float _clock;
    private float _currentElapsed;

    public NpcTaskArbiter(string ownerLabel)
    {
        _ownerLabel = ownerLabel;
    }

    /// <summary>当前赢得仲裁的任务（无任务时为 null）。</summary>
    public NpcTask? Current { get; private set; }

    /// <summary>当前任务已连续运行的秒数。</summary>
    public float CurrentElapsed => _currentElapsed;

    public IReadOnlyList<NpcTask> Tasks => _tasks;

    public void Add(NpcTask task)
    {
        task.Order = _tasks.Count;
        _tasks.Add(task);
        // 稳定排序：档位降序，同档保持注册顺序
        _tasks.Sort((a, b) => a.Band != b.Band ? b.Band.CompareTo(a.Band) : a.Order.CompareTo(b.Order));
    }

    /// <summary>旧链路下推进时钟（超时屏蔽与日志时间基准）。</summary>
    public void AdvanceClock(float dt) => _clock += dt;

    public void Tick(float dt)
    {
        _clock += dt;
        var current = Current;
        if (current != null)
        {
            _currentElapsed += dt;
            if (current.Timeout > 0f && _currentElapsed > current.Timeout)
            {
                current.BlockedUntil = _clock + current.RetryDelay;
                Finish(current, TaskExitReason.Timeout);
                current = null;
            }
        }

        var challenger = Select(current, null, out var score);
        if (challenger != null)
        {
            if (current != null) Finish(current, TaskExitReason.Preempted);
            Start(challenger, score);
            current = challenger;
        }
        if (current == null) return;

        var status = current.Tick(dt);
        if (Current != current || status == TaskStatus.Running) return; // 运行中，或在自身 Tick 内被外部取消

        Finish(current, status == TaskStatus.Succeeded ? TaskExitReason.Succeeded : TaskExitReason.Failed);

        // 同帧重新选择一次（排除刚结束的任务）
        var next = Select(null, current, out var nextScore);
        if (next == null) return;
        Start(next, nextScore);
        var nextStatus = next.Tick(dt);
        if (Current == next && nextStatus != TaskStatus.Running)
            Finish(next, nextStatus == TaskStatus.Succeeded ? TaskExitReason.Succeeded : TaskExitReason.Failed);
    }

    private NpcTask? Select(NpcTask? current, NpcTask? exclude, out float bestScore)
    {
        bestScore = 0f;
        var i = 0;
        var n = _tasks.Count;
        while (i < n)
        {
            var band = _tasks[i].Band;
            if (current != null && band < current.Band) break; // 低档永不抢占

            NpcTask? groupBest = null;
            var groupScore = 0f;
            var j = i;
            for (; j < n && _tasks[j].Band == band; j++)
            {
                var t = _tasks[j];
                if (t == current || t == exclude) continue;
                if (t.BlockedUntil > _clock) continue;
                if (t.Cooldown != null && !t.Cooldown.Ready) continue;
                if (current != null && t.Band < current.ShieldBand) continue;

                var s = t.Score();
                t.LastScore = s;
                t.LastEvaluated = _clock;
                if (s > groupScore)
                {
                    groupScore = s;
                    groupBest = t;
                }
            }

            if (groupBest != null)
            {
                if (current != null && band == current.Band)
                {
                    // 同档：滞后 + 最短驻留
                    if (_currentElapsed >= SameBandMinDwell && groupScore > current.RunningScore * SameBandHysteresis)
                    {
                        bestScore = groupScore;
                        return groupBest;
                    }
                    return null;
                }
                bestScore = groupScore;
                return groupBest;
            }
            i = j;
        }
        return null;
    }

    private void Start(NpcTask task, float score)
    {
        task.IsActive = true;
        task.EnterScore = score;
        Current = task;
        _currentElapsed = 0f;
        Log($"+{task.Name} score={score:F2}");
        task.Enter();
    }

    private void Finish(NpcTask task, TaskExitReason reason)
    {
        if (!task.IsActive) return;
        var cooldown = task.GetCooldownFor(reason); // 必须在 Exit 清理运行态之前读取
        task.IsActive = false;
        if (Current == task)
        {
            Current = null;
            _currentElapsed = 0f;
        }
        Log($"-{task.Name} ({reason})");
        task.Exit(reason);
        if (cooldown > 0f) task.Cooldown?.Extend(cooldown);
    }

    /// <summary>外部取消：运行中则 Exit(Aborted)；无论是否运行都清除挂起请求。</summary>
    public void Abort(NpcTask task)
    {
        Finish(task, TaskExitReason.Aborted);
        task.Cancel();
    }

    /// <summary>重置当前任务（Exit(Reset)）。</summary>
    public void Reset()
    {
        if (Current != null) Finish(Current, TaskExitReason.Reset);
    }

    /// <summary>重置全部运行态任务（旧链路下可能有多个被"冻结"的运行态任务）。</summary>
    public void ResetAll()
    {
        foreach (var t in _tasks)
            if (t.IsActive) Finish(t, TaskExitReason.Reset);
    }

    /// <summary>
    /// 旧链路（固定顺序早退链）驱动单个任务：未运行则评估并进入，运行中则 Tick；
    /// 返回 true = 本帧由该任务接管。没被执行到的运行态任务保持"冻结"（旧链路语义）。
    /// </summary>
    public bool RunStandalone(NpcTask task, float dt)
    {
        if (!task.IsActive)
        {
            if (task.BlockedUntil > _clock) return false;
            if (task.Cooldown != null && !task.Cooldown.Ready) return false;
            var score = task.Score();
            task.LastScore = score;
            task.LastEvaluated = _clock;
            if (score <= 0f) return false;
            task.IsActive = true;
            task.EnterScore = score;
            Log($"+{task.Name} score={score:F2} (legacy)");
            task.Enter();
        }

        var status = task.Tick(dt);
        if (status != TaskStatus.Running)
            Finish(task, status == TaskStatus.Succeeded ? TaskExitReason.Succeeded : TaskExitReason.Failed);
        return true;
    }

    private void Log(string text)
    {
        _log[_logHead] = (_clock, text);
        _logHead = (_logHead + 1) % LogCapacity;
        if (_logCount < LogCapacity) _logCount++;
        DebugTools.NpcDbg.Log($"[Arbiter] {_ownerLabel} {text}");
    }

    /// <summary>调试描述（npcai status）：当前任务、本帧候选前 3、屏蔽与冷却。</summary>
    public string Describe(CooldownTable? cooldowns = null)
    {
        var sb = new StringBuilder();
        sb.Append("current=").Append(Current?.Name ?? "-")
          .Append(" elapsed=").Append(_currentElapsed.ToString("F1")).Append('s');
        if (Current != null)
            sb.Append(" band=").Append(Current.Band).Append(" shield=").Append(Current.ShieldBand)
              .Append(" score=").Append(Current.RunningScore.ToString("F2"));

        var candidates = _tasks
            .Where(t => t != Current && t.LastEvaluated >= _clock - 0.05f && t.LastScore > 0f)
            .OrderByDescending(t => t.Band).ThenByDescending(t => t.LastScore)
            .Take(3)
            .Select(t => $"{t.Name}[{t.Band}]={t.LastScore:F2}")
            .ToList();
        sb.Append("\ncandidates=").Append(candidates.Count > 0 ? string.Join(", ", candidates) : "-");

        var blocked = new List<string>();
        foreach (var t in _tasks)
            if (t.BlockedUntil > _clock)
                blocked.Add($"{t.Name}({t.BlockedUntil - _clock:F0}s)");
        sb.Append("\nblocked=").Append(blocked.Count > 0 ? string.Join(",", blocked) : "-");
        if (cooldowns != null) sb.Append(" cooldowns=").Append(cooldowns.Describe());
        return sb.ToString();
    }

    /// <summary>最近 n 条进入/退出记录（新 → 旧）。</summary>
    public IEnumerable<string> RecentSwitches(int n)
    {
        n = Math.Min(n, _logCount);
        for (var i = 0; i < n; i++)
        {
            var idx = (_logHead - 1 - i + LogCapacity) % LogCapacity;
            var e = _log[idx];
            yield return $"t-{_clock - e.Time:F1}s {e.Text}";
        }
    }
}
