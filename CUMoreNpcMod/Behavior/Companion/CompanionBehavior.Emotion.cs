using CUMoreNpcMod.Behavior.CompanionTasks;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>伙伴情绪驱动（每帧 TickExtra）：主人死亡边沿、目睹受击、陪伴光环、P4 外围情感、崩溃边沿。</summary>
public sealed partial class CompanionBehavior
{
    // ── 陪伴光环（§3.3）：负心情回归减速 20%（lonely 台词抑制已确认不可实现——
    //    原生孤独台词混入 Talker 的 sad/gloomy 公共台词池，无独立分支可 patch） ──
    private const float AuraRange = 8f;
    private const float AuraSlowFraction = 0.2f;
    // P4-5 舒缓水晶碎片强化光环（§5.3）：携带时光环回归减速 20%→30%（背包缓存 1s 节流）
    private const float AuraSlowFractionWithCrystal = 0.3f;
    private float _auraSyncTimer;

    // ── 目睹主人受击/濒死（0.5s 健康签名差分轮询；伤害事件只带来威胁表信息，情绪仍按签名覆盖全部伤害来源） ──
    private const float OwnerHealthPollInterval = 0.5f;
    private const float OwnerHitSignatureDrop = 3f;    // 签名降幅阈值（过滤自然恢复抖动）
    /// <summary>目睹范围：与 mindwipe 目睹创伤一致（CompanionMindwipe.WitnessRange = 20）。</summary>
    private const float OwnerWitnessRange = 20f;
    private float _ownerHealthPollTimer;
    private float _ownerDamageSignature = float.NaN;
    private bool _ownerWasCriticallyDying;

    // P4-1 战斗情绪反馈（§6.4）：击杀后 5-10s 延迟概率性 safe bark
    private float _safeBarkTimer = -1f;              // <0 = 无待播 bark

    // P4-2 台词补全（§7）：lonely_together / hearttalk 节流随机 bark
    private float _lonelyTogetherTimer = 30f;        // 开局 30s 后才可能触发
    private float _hearttalkTimer = 120f;
    private int _hearttalkIndex;                     // 0..3 → hearttalk_1..4 逐条解锁

    // P4-3 濒死遗言（§2.3，Affection 50+，一生一次，快照持久化）
    private bool _farewellDone;
    private bool _selfWasCriticallyDying;

    // P4-4 共同生存缓慢降 Trauma（§5.3）：8 格内共处每满 1 小时 Soothe(3)
    private const float CoSurviveInterval = 3600f;
    private const float CoSurviveTraumaRelief = 3f;
    private float _coSurviveTimer;

    // ── 主人死亡边沿（V3：只有最后解析到的 Body 仍存在且 alive=false 才算确认死亡） ──
    private bool _ownerWasAlive;
    private Body? _lastOwnerBody;
    private bool _ownerUnavailable;

    // ── 崩溃边沿：None → Crisis/Despair 时置位，由 BreakdownTask 首次执行时消费（被更高档任务推迟时顺延） ──
    private CompanionCrisisStage _lastCrisisStage;
    private bool _crisisOnsetPending;

    /// <summary>濒死遗言已说（P4-3，快照持久化）。</summary>
    public bool FarewellDone => _farewellDone;

    /// <summary>消费崩溃开始边沿（BreakdownTask 调用）。</summary>
    internal bool ConsumeCrisisOnset()
    {
        if (!_crisisOnsetPending) return false;
        _crisisOnsetPending = false;
        return true;
    }

    internal void RestoreStableState(bool isHolding, int affection, in EmotionSnapshot emotion,
        bool farewellDone = false)
    {
        Affection = Mathf.Max(0, affection);
        Emotion.Restore(emotion);
        _farewellDone = farewellDone; // P4-3：遗言一生一次，跨层延续
        _ownerWasAlive = false; // 跨层恢复后重新建立死亡边沿
        _lastOwnerBody = null;
        _ownerUnavailable = false;
        OwnerView.Invalidate();
        // 过渡态不跨层延续：全部任务（干预/守夜/拥抱邀请/给药等）、守护、健康签名、延迟 bark 重建
        CancelAllTasks(includeIntervention: true);
        AbortTask(_nightWatch);
        if (SupportsTasks) Tasks.ResetAll();
        _hug.ResetInvite();
        _guard.Clear();
        _ownerDamageSignature = float.NaN;
        _ownerWasCriticallyDying = false;
        _lastCrisisStage = CompanionCrisisStage.None;
        _crisisOnsetPending = false;
        _safeBarkTimer = -1f;
        _selfWasCriticallyDying = false;
        _coSurviveTimer = 0f; // P4-4 共处计数器有意不持久化
        _lonelyTogetherTimer = 30f;
        _hearttalkTimer = 120f;
        // P3：mindwipe 演出不跨层延续；若快照已麻木则恢复麻木台词池
        _mindwipe.Reset();
        Dialogue.IdleEventOverride = Emotion.IsMindwiped ? "mindwiped_idle" : null;
        if (isHolding) CommandHold();
        else CommandFollow();
        FirstAidRequested = false;
    }

    protected override void TickExtra(float dt)
    {
        OwnerView.Refresh();
        _hug.TickInvite(dt);
        if (Order == CompanionOrderKind.Rally && _rally.Ready) EndRally("timeout");
        _catchUp.TickEmergencyCooldown(dt);

        var owner = OwnerView.Body;
        var ownerAlive = OwnerView.IsAlive;
        var distToOwner = OwnerView.Distance;

        TickOwnerDeathEdge(owner, ownerAlive);
        TickOwnerWitness(dt, owner, ownerAlive);
        TickCompanionAura(dt, owner, ownerAlive, distToOwner);
        TickPeripheralEmotion(dt, owner, ownerAlive, distToOwner);

        Emotion.Tick(new EmotionContext
        {
            OwnerValid = owner != null,
            OwnerAlive = ownerAlive,
            DistToOwner = distToOwner,
            Dt = dt,
        });

        var crisis = Emotion.IsMindwiped ? CompanionCrisisStage.None : Emotion.Crisis;
        if (crisis != CompanionCrisisStage.None && _lastCrisisStage == CompanionCrisisStage.None)
            _crisisOnsetPending = true;
        else if (crisis == CompanionCrisisStage.None)
            _crisisOnsetPending = false;
        _lastCrisisStage = crisis;

        // §5.2 自动分支：Despair 持续 30s 无人理会 → 伙伴自行服用 mindwipe 自我了断
        if (Emotion.Crisis == CompanionCrisisStage.Despair && Emotion.DespairElapsed >= DespairToMindwipeTime)
            BeginVoluntaryMindwipe();
    }

    /// <summary>
    /// 玩家死亡边沿 → 情绪重击（§2.1，跨层携带者快照恢复豁免）；P4-2：grieve 台词（麻木躯壳无悲恸，§5.2）。
    /// Resolve 对"已死亡"和"暂时无法解析"（联机断线、远端未完成 worldgen/加载）都可能返回 null，
    /// 因此只有最后解析到的 Body 仍存在且 alive=false 才算确认死亡；Body 已销毁或仍存活但解析失败
    /// 视为不可用：保持边沿待命、不触发 OwnerDied（避免重连玩家看到被"丧主"击垮的伙伴）。
    /// </summary>
    private void TickOwnerDeathEdge(Body? owner, bool ownerAlive)
    {
        if (owner != null) _lastOwnerBody = owner;
        if (ownerAlive)
        {
            if (_ownerUnavailable)
            {
                _ownerUnavailable = false;
                Plugin.Log.LogInfo($"[Companion] #{NpcBody.GetInstanceID()} owner available again.");
            }
            _ownerWasAlive = true;
            return;
        }
        if (!_ownerWasAlive) return;

        if (_lastOwnerBody != null && !_lastOwnerBody.alive)
        {
            _ownerWasAlive = false;
            _ownerUnavailable = false;
            Plugin.Log.LogInfo($"[Companion] #{NpcBody.GetInstanceID()} owner confirmed dead.");
            Emotion.Notify(EmotionEventKind.OwnerDied);
            if (!Emotion.IsMindwiped && !MindwipeInProgress)
                Dialogue.OnEvent("grieve");
        }
        else if (!_ownerUnavailable)
        {
            _ownerUnavailable = true;
            Plugin.Log.LogInfo($"[Companion] #{NpcBody.GetInstanceID()} owner unavailable " +
                $"(bodyDestroyed={_lastOwnerBody == null}); not treated as death.");
        }
    }

    /// <summary>
    /// P4 外围情感驱动（补全方案 P4-1~P4-5）：击杀安抚 bark、深夜互伴、心里话、
    /// 濒死遗言、共同生存降创伤。全部为节流 O(1) 逻辑。
    /// </summary>
    private void TickPeripheralEmotion(float dt, Body? owner, bool ownerAlive, float distToOwner)
    {
        // ── P4-1：击杀后 5-10s 延迟 safe bark；玩家低心情时额外 happiness+2（"有人在保护你"） ──
        if (_safeBarkTimer >= 0f)
        {
            _safeBarkTimer -= dt;
            if (_safeBarkTimer < 0f)
            {
                if (!Emotion.IsMindwiped && !MindwipeInProgress)
                    Dialogue.OnEvent("safe");
                if (ownerAlive && owner != null && owner.totalHappiness < -30f)
                    CompanionMedical.ApplyPlayerHappiness(owner, 2f);
            }
        }

        // ── P4-3：自身濒死边沿 → 遗言（Affection ≥ 50，一生一次，快照持久化） ──
        var selfCritical = NpcBody.isCriticallyDying;
        if (selfCritical && !_selfWasCriticallyDying && !_farewellDone &&
            Affection >= 50 && !Emotion.IsMindwiped && !MindwipeInProgress)
        {
            _farewellDone = true;
            Dialogue.OnEvent("farewell"); // once-only："别管我了……往前走。别回头。"
        }
        _selfWasCriticallyDying = selfCritical;

        if (!ownerAlive || owner == null) return;

        // ── P4-4：共同生存缓慢降 Trauma（§5.3，复用光环 8 格判定；不进快照，跨层重置可接受） ──
        if (distToOwner <= AuraRange)
        {
            _coSurviveTimer += dt;
            if (_coSurviveTimer >= CoSurviveInterval)
            {
                _coSurviveTimer = 0f;
                Emotion.Soothe(CoSurviveTraumaRelief);
            }
        }

        if (Emotion.IsMindwiped || MindwipeInProgress) return; // 麻木躯壳不说话（§5.2）

        // ── P4-2：lonely_together（玩家低心情且伙伴在身边，60-120s 随机，可重复） ──
        if (owner.happiness < -15f && distToOwner <= AuraRange &&
            Emotion.Crisis == CompanionCrisisStage.None)
        {
            _lonelyTogetherTimer -= dt;
            if (_lonelyTogetherTimer <= 0f)
            {
                _lonelyTogetherTimer = Random.Range(60f, 120f);
                Dialogue.OnEvent("lonely_together");
            }
        }

        // ── P4-2：hearttalk_1..4（Affection ≥ 25、Mood ≥ -20、跟随/待命空闲无威胁，
        //    120-300s 随机，once-only 语义天然逐条解锁） ──
        if (_hearttalkIndex < 4 && Affection >= 25 && Emotion.Mood >= -20f &&
            Threats.Current == null && !InSocialTask &&
            Emotion.Crisis == CompanionCrisisStage.None)
        {
            _hearttalkTimer -= dt;
            if (_hearttalkTimer <= 0f)
            {
                _hearttalkTimer = Random.Range(120f, 300f);
                Dialogue.OnEvent($"hearttalk_{_hearttalkIndex + 1}");
                _hearttalkIndex++;
            }
        }
    }

    /// <summary>
    /// 目睹玩家受击/濒死（§2.1）：0.5s 健康签名差分轮询（覆盖摔落、陷阱、环境等不经伤害桥接的伤害）。
    /// 签名=Σ(skin+muscle) - Σ(bleed×0.5) - Σ(pain×0.1)，自然恢复只会抬升签名，不会误报。
    /// </summary>
    private void TickOwnerWitness(float dt, Body? owner, bool ownerAlive)
    {
        _ownerHealthPollTimer += dt;
        if (_ownerHealthPollTimer < OwnerHealthPollInterval) return;
        _ownerHealthPollTimer = 0f;

        if (!ownerAlive || owner == null)
        {
            _ownerDamageSignature = float.NaN;
            _ownerWasCriticallyDying = false;
            return;
        }

        var signature = 0f;
        foreach (var limb in owner.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            signature += limb.skinHealth + limb.muscleHealth - limb.bleedAmount * 0.5f - limb.pain * 0.1f;
        }
        // 签名每次都更新（不在场期间的伤害不会在回到视野后被"补算"成一次目睹）；
        // 只有 20 格内且有视线时才算亲眼看见主人受击。OwnerCritical 不设门槛（濒死呼救可被听见，设计取舍）。
        if (!float.IsNaN(_ownerDamageSignature) && _ownerDamageSignature - signature > OwnerHitSignatureDrop &&
            OwnerView.Distance <= OwnerWitnessRange && OwnerView.HasLineOfSight)
            Emotion.Notify(EmotionEventKind.OwnerHit);
        _ownerDamageSignature = signature;

        var critical = owner.isCriticallyDying;
        if (critical && !_ownerWasCriticallyDying)
            Emotion.Notify(EmotionEventKind.OwnerCritical);
        _ownerWasCriticallyDying = critical;
    }

    /// <summary>
    /// 陪伴光环（§3.3）：伙伴 8 格内时，玩家负心情向 0 回归减速 20%——"有人在，痛苦没那么难熬"。
    /// 补偿量对齐原生回归公式（Body:3142：dt×0.01×moodnormalizationrate，负值区间），只减速不改方向。
    /// P4-5（§5.3）：伙伴携带舒缓水晶碎片（soothingcrystalshard）时减速强化为 30%。
    /// </summary>
    private void TickCompanionAura(float dt, Body? owner, bool ownerAlive, float distToOwner)
    {
        if (Emotion.IsMindwiped) return; // §5.2：麻木躯壳不再提供陪伴光环
        if (!ownerAlive || owner == null || distToOwner > AuraRange || owner.happiness >= 0f) return;
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;

        var slowFraction = Inventory.HasSoothingCrystal ? AuraSlowFractionWithCrystal : AuraSlowFraction;
        owner.happiness = Mathf.Min(0f, owner.happiness +
            dt * 0.01f * slowFraction * WorldGeneration.GetRunSettingFloat("moodnormalizationrate"));
        _auraSyncTimer += dt;
        if (_auraSyncTimer >= 1f)
        {
            _auraSyncTimer = 0f;
            NpcKrokMpCompat.QueueBodyHealthSync(owner, false);
        }
    }
}
