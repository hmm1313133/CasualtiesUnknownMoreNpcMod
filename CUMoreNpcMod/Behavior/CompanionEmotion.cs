using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>心情分层（情感重设计 §2.2）。</summary>
public enum CompanionMoodTier
{
    Content,    // Mood >= +20
    Calm,       // -20..+20
    Anxious,    // -50..-20（跟随距离缩短）
    Breaking,   // < -50（P2：崩溃进程入口）
}

/// <summary>崩溃进程阶段（P2 实现崩溃推进，P1 恒为 None）。</summary>
public enum CompanionCrisisStage
{
    None,
    Crisis,
    Despair,
}

/// <summary>离散情绪事件类型（情感重设计 §2.1 数值表）。</summary>
public enum EmotionEventKind
{
    OwnerHit,        // 目睹玩家受击（5s 内重复减半）
    OwnerCritical,   // 玩家濒死（冷却 120s）
    OwnerSelfHarm,   // 玩家自残/自杀未遂（P2 patch 触发）
    SelfHit,         // 自己受击
    FirstAidDone,    // 完成急救/输液
    Fed,             // 被喂食
    GivenItem,       // 被给予物品
    Hugged,          // 被拥抱
    OwnerDied,       // 玩家死亡
    KillConfirmed,   // 击杀威胁（P2：低心情玩家安抚）
    FirstKill,       // 首次击杀（每存档一次）
}

/// <summary>情绪上下文（由 CompanionBehavior 每帧填充）。</summary>
public struct EmotionContext
{
    public bool OwnerAlive;
    public bool OwnerValid;      // owner 解析成功
    public float DistToOwner;
    public float Dt;
}

/// <summary>情绪持久化数据（CompanionSnapshot 对接）。</summary>
public struct EmotionSnapshot
{
    public float Mood;
    public float Trauma;
    public bool IsMindwiped;
    public bool FirstKillDone;
    // Crisis 阶段不持久化：恢复后由 Mood 重新推导（避免跨层卡死状态）
}

/// <summary>
/// 伙伴情绪模型（情感重设计 §2）：纯 C# 状态类，由 CompanionBehavior 持有并驱动。
/// 只做状态与数值，不碰移动/台词/世界查询——行为决策全在 CompanionBehavior。
///
/// 两轴：Mood（-100~+100，初始 +20"见到你真好"）、Trauma（0~100，自然消退 1/60/s，
/// 比玩家慢——伙伴没有玩家那么多排解手段）。
/// mindwipe 后（P3）锁定 Mood=0/Trauma=0，情感行为永久关闭。
/// </summary>
public sealed class CompanionEmotion
{
    // ─── 连续量参数（§2.1） ───
    private const float CompanionAuraRange = 8f;       // 陪伴光环范围
    private const float CompanionAuraRate = 0.15f;     // 光环 Mood 增速
    private const float CompanionAuraCap = 40f;        // 光环 Mood 上限（防无限刷）
    private const float LonelyRange = 45f;             // 孤独判定距离
    private const float LonelyRate = 0.1f;             // 孤独 Mood 降速
    private const float TraumaDecayRate = 1f / 60f;    // 创伤自然消退

    // ─── 离散事件去抖 ───
    private const float OwnerHitRepeatWindow = 5f;     // 重复目睹受击减半窗口
    private const float OwnerCriticalCooldown = 120f;  // 玩家濒死事件冷却

    // ─── 崩溃进程（§5.1）：Breaking 持续 60s→Crisis；Crisis 无人理会 300s→Despair ───
    private const float BreakingToCrisisTime = 60f;
    private const float CrisisNeglectToDespairTime = 300f;

    public float Mood { get; private set; } = 20f;
    public float Trauma { get; private set; }
    public bool IsMindwiped { get; private set; }

    /// <summary>崩溃阶段。Crisis/Despair 不持久化——跨层恢复后由 Mood 重新推导（EmotionSnapshot 注释）。</summary>
    public CompanionCrisisStage Crisis { get; private set; } = CompanionCrisisStage.None;

    /// <summary>Despair 已持续时长（P3 mindwipe 30s 倒计时使用）。</summary>
    public float DespairElapsed => _despairTimer;

    /// <summary>首次击杀事件已结算（P4-1：每存档一次，快照持久化）。</summary>
    public bool FirstKillDone => _firstKillDone;

    public CompanionMoodTier Tier =>
        IsMindwiped ? CompanionMoodTier.Calm :
        Mood >= 20f ? CompanionMoodTier.Content :
        Mood >= -20f ? CompanionMoodTier.Calm :
        Mood >= -50f ? CompanionMoodTier.Anxious : CompanionMoodTier.Breaking;

    private float _ownerHitRepeatTimer;
    private float _ownerCriticalCooldown;
    private bool _firstKillDone;

    // 崩溃进程计时
    private float _breakingTimer;        // Breaking 持续时长
    private float _crisisNeglectTimer;   // Crisis 中未被玩家理会的时长
    private float _despairTimer;         // Despair 持续时长

    /// <summary>每帧推进连续量：陪伴光环/孤独/创伤消退/去抖计时/崩溃进程。</summary>
    public void Tick(in EmotionContext ctx)
    {
        if (IsMindwiped) return;

        if (_ownerHitRepeatTimer > 0f) _ownerHitRepeatTimer -= ctx.Dt;
        if (_ownerCriticalCooldown > 0f) _ownerCriticalCooldown -= ctx.Dt;

        Trauma = Mathf.Max(0f, Trauma - TraumaDecayRate * ctx.Dt);

        if (ctx.OwnerValid && ctx.OwnerAlive)
        {
            if (ctx.DistToOwner <= CompanionAuraRange)
                Mood = Mathf.Min(CompanionAuraCap, Mood + CompanionAuraRate * ctx.Dt);
            else if (ctx.DistToOwner > LonelyRange)
                Mood -= LonelyRate * ctx.Dt;
        }
        Mood = Mathf.Clamp(Mood, -100f, 100f);

        TickCrisisProgression(ctx.Dt);
    }

    /// <summary>
    /// 崩溃进程推进（§5.1）：
    /// Breaking（Mood&lt;-50）持续 60s → Crisis；Crisis 无人理会 300s → Despair；
    /// Mood 回升出 Breaking（玩家安慰/拥抱奏效）→ 退出整个崩溃进程。
    /// </summary>
    private void TickCrisisProgression(float dt)
    {
        if (Tier == CompanionMoodTier.Breaking)
        {
            _breakingTimer += dt;
            if (Crisis == CompanionCrisisStage.None && _breakingTimer >= BreakingToCrisisTime)
            {
                Crisis = CompanionCrisisStage.Crisis;
                _crisisNeglectTimer = 0f;
            }
        }
        else
        {
            _breakingTimer = 0f;
            if (Crisis != CompanionCrisisStage.None)
            {
                Crisis = CompanionCrisisStage.None;
                _crisisNeglectTimer = 0f;
                _despairTimer = 0f;
            }
        }

        if (Crisis == CompanionCrisisStage.Crisis)
        {
            _crisisNeglectTimer += dt;
            if (_crisisNeglectTimer >= CrisisNeglectToDespairTime)
            {
                Crisis = CompanionCrisisStage.Despair;
                _despairTimer = 0f;
            }
        }
        else if (Crisis == CompanionCrisisStage.Despair)
        {
            _despairTimer += dt;
        }
    }

    /// <summary>注入离散事件（§2.1 数值表）。</summary>
    public void Notify(EmotionEventKind kind, float magnitude = 1f)
    {
        if (IsMindwiped || magnitude <= 0f) return;

        switch (kind)
        {
            case EmotionEventKind.OwnerHit:
            {
                // 5s 内重复目睹减半（看着同伴挨打会麻木一点，但不会无感）
                var mag = _ownerHitRepeatTimer > 0f ? magnitude * 0.5f : magnitude;
                _ownerHitRepeatTimer = OwnerHitRepeatWindow;
                Mood -= 2f * mag;
                Trauma += 1f * mag;
                break;
            }
            case EmotionEventKind.OwnerCritical:
                if (_ownerCriticalCooldown > 0f) return;
                _ownerCriticalCooldown = OwnerCriticalCooldown;
                Mood -= 15f * magnitude;
                Trauma += 20f * magnitude;
                break;
            case EmotionEventKind.OwnerSelfHarm:
                // ★ 伙伴最恐惧的事
                Mood -= 25f * magnitude;
                Trauma += 30f * magnitude;
                break;
            case EmotionEventKind.SelfHit:
                Mood -= 1f * magnitude;
                Trauma += 0.5f * magnitude;
                break;
            case EmotionEventKind.FirstAidDone:
                Mood += 3f * magnitude;   // "我帮到他了"
                break;
            case EmotionEventKind.Fed:
                Mood += 5f * magnitude;
                break;
            case EmotionEventKind.GivenItem:
                Mood += 2f * magnitude;
                break;
            case EmotionEventKind.Hugged:
                Mood += 8f * magnitude;
                Trauma -= 5f * magnitude;
                ResetNeglect(); // 被玩家理会，崩溃进程暂停恶化
                break;
            case EmotionEventKind.OwnerDied:
                Mood = -80f;
                Trauma += 50f * magnitude;
                break;
            case EmotionEventKind.KillConfirmed:
                break; // P2：玩家侧 happiness +2 在行为层结算
            case EmotionEventKind.FirstKill:
                if (_firstKillDone) return;
                _firstKillDone = true;
                Mood -= 10f * magnitude;
                Trauma += 15f * magnitude;
                break;
        }

        Mood = Mathf.Clamp(Mood, -100f, 100f);
        Trauma = Mathf.Clamp(Trauma, 0f, 100f);
    }

    /// <summary>共同生存/悉心照料的缓慢创伤抚慰（§5.3，P4-4）：mindwiped 时 no-op。</summary>
    public void Soothe(float traumaRelief)
    {
        if (IsMindwiped || traumaRelief <= 0f) return;
        Trauma = Mathf.Max(0f, Trauma - traumaRelief);
    }

    /// <summary>Crisis 中玩家安慰/拥抱直接回升 Mood（菜单调用）。被理会即暂停恶化计时。</summary>
    public void ComfortedByOwner(float amount)
    {
        if (IsMindwiped) return;
        Mood = Mathf.Clamp(Mood + amount, -100f, 100f);
        ResetNeglect();
    }

    /// <summary>玩家理会（安慰/拥抱）→ 崩溃恶化计时归零（Mood 未回升出 Breaking 时仍留在当前阶段）。</summary>
    private void ResetNeglect()
    {
        _crisisNeglectTimer = 0f;
        _despairTimer = 0f;
    }

    /// <summary>mindwipe 完成后调用（P3）：Trauma→0、Mood 锁 0——"空白无情绪的躯壳"。</summary>
    public void MarkMindwiped()
    {
        IsMindwiped = true;
        Mood = 0f;
        Trauma = 0f;
        // 崩溃进程清除：麻木后 Tick 直接返回，不会再由 Mood 重新推导，必须在此显式归零，
        // 否则 Crisis 永久停留在 Despair，伙伴苏醒后一直蜷缩原地。
        Crisis = CompanionCrisisStage.None;
        _breakingTimer = 0f;
        _crisisNeglectTimer = 0f;
        _despairTimer = 0f;
    }

    // ─── 持久化 ───

    public EmotionSnapshot Capture() => new()
    {
        Mood = Mood,
        Trauma = Trauma,
        IsMindwiped = IsMindwiped,
        FirstKillDone = _firstKillDone,
    };

    public void Restore(in EmotionSnapshot data)
    {
        Mood = Mathf.Clamp(data.Mood, -100f, 100f);
        Trauma = Mathf.Clamp(data.Trauma, 0f, 100f);
        _firstKillDone = data.FirstKillDone;
        IsMindwiped = data.IsMindwiped;
        if (IsMindwiped)
        {
            Mood = 0f;
            Trauma = 0f;
        }
        _ownerHitRepeatTimer = 0f;
        _ownerCriticalCooldown = 0f;
        // Crisis 阶段不持久化：由 Mood 重新推导（避免跨层卡死状态）
        Crisis = CompanionCrisisStage.None;
        _breakingTimer = 0f;
        _crisisNeglectTimer = 0f;
        _despairTimer = 0f;
    }

    // ─── 调试（控制台命令注入状态） ───

    internal void DebugSetMood(float value) => Mood = Mathf.Clamp(value, -100f, 100f);
    internal void DebugSetTrauma(float value) => Trauma = Mathf.Clamp(value, 0f, 100f);

    /// <summary>调试命令直接注入崩溃阶段（Mood 同步压入 Breaking 使阶段不被立即重推导清除）。</summary>
    internal void DebugSetCrisis(CompanionCrisisStage stage)
    {
        Crisis = stage;
        if (stage != CompanionCrisisStage.None)
        {
            Mood = Mathf.Min(Mood, -60f);
            _breakingTimer = BreakingToCrisisTime;
        }
        _crisisNeglectTimer = 0f;
        _despairTimer = 0f;
    }
}
