using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 失去意识/倒地期间仍需每帧推进的流程接口（NpcController.Update 在行为 Tick 之外调用）。
/// P3：伙伴 mindwipe 演出跨越 Ragdoll/昏迷状态，不能放在需要 conscious&&standing 的行为 Tick 里。
/// </summary>
internal interface IOutOfBodyTick
{
    void TickOutOfBody(float dt);
}

/// <summary>
/// 伙伴服用 mindwipe 的流程驱动器（情感重设计 §5.2，P3）。
///
/// 数值语义 1:1 复刻原生 MindwipeScript.WipeRoutine（反编译确认），仅做 NPC 适配：
/// - 原生 2s 前置等待 → Preparation（遗言台词在此阶段说出）；
/// - 3s 抽搐：每帧 Ragdoll、shock=20、hearingLoss+=dt×50、四肢角速度±400/速度+随机×2、pain+=dt×100；
/// - 结算：四肢 pain 清零、consciousness=0、energy=0、sleeping=true、hearingLoss=80、
///   alive 时 brainHealth+=50、strokeAmount=0、INT/expINT 归零 + UpdateExpBoundaries；
/// - NPC 无配方（跳过 recipes 重置）；MindwipeVignette / bonusAbber / StopSong 是玩家专属 UI/镜头
///   效果，全部跳过；音效原生用 twoDimensional 播放，NPC 改为位置音源让附近玩家听见。
///
/// 与原生差异（设计新增）：
/// - Preparation 阶段按 Affection 分级说遗言（§5.2）；
/// - 20 格内玩家目睹 → traumaAmount += 20（§5.2）；
/// - 结算时 Emotion.MarkMindwiped() 锁定 Mood/Trauma=0；
/// - Body.censorMood 开启时演出/台词去激烈化（P3#5）：不 Ragdoll 不甩动四肢，遗言用温和版本。
/// </summary>
public sealed class CompanionMindwipe
{
    public enum Phase { None, Preparation, Convulsion, Sleep }

    // 与原生 WipeRoutine 对齐的时长
    private const float PreparationTime = 2f;
    private const float ConvulsionTime = 3f;
    // 昏睡时长：原生玩家睡到自然醒，NPC 固定 10s 后苏醒为麻木躯壳（设计未指定，取可测试值）
    private const float SleepTime = 10f;
    private const float WitnessRange = 20f;       // §5.2 目睹范围
    private const float WitnessTrauma = 20f;      // §5.2 目睹创伤
    private const int LastwordsHighAffection = 50; // §2.3：Affection 50+ 遗言系统，分级阈值对齐

    public Phase CurrentPhase { get; private set; } = Phase.None;
    public bool InProgress => CurrentPhase != Phase.None;

    private readonly Body _npcBody;
    private readonly CompanionEmotion _emotion;
    private readonly NpcDialogueHandler _dialogue;
    private float _phaseTimer;
    private int _affection;
    private bool _censored;
    private bool _completed; // 苏醒后置位一次，由 CompanionBehavior 消费（Affection 清零/台词池切换）

    public CompanionMindwipe(Body npcBody, CompanionEmotion emotion, NpcDialogueHandler dialogue)
    {
        _npcBody = npcBody;
        _emotion = emotion;
        _dialogue = dialogue;
    }

    /// <summary>开始 mindwipe 流程（自动 Despair 30s / 菜单"解脱"共用入口）。返回 false = 已在进行/已麻木/已死亡。</summary>
    public bool Begin(int affection)
    {
        if (InProgress || _emotion.IsMindwiped || !_npcBody.alive) return false;

        _affection = affection;
        _censored = Body.censorMood;
        CurrentPhase = Phase.Preparation;
        _phaseTimer = 0f;

        // 遗言（§5.2）：好感 ≥50 触发深情版；censorMood 开启时去激烈化（P3#5）
        var lastwords = _censored ? "lastwords_calm"
            : _affection >= LastwordsHighAffection ? "lastwords_high" : "lastwords_low";
        _dialogue.OnEvent(lastwords);
        return true;
    }

    /// <summary>每帧推进（由 NpcController.Update 经 IOutOfBodyTick 驱动，仅权威端执行物理/结算）。</summary>
    public void Tick(float dt)
    {
        if (!InProgress) return;
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;

        if (!_npcBody.alive)
        {
            Reset(); // 中途死亡：放弃流程，尸体按正常死亡处理
            return;
        }

        _phaseTimer += dt;
        switch (CurrentPhase)
        {
            case Phase.Preparation:
                if (_phaseTimer >= PreparationTime)
                    EnterConvulsion();
                break;

            case Phase.Convulsion:
                TickConvulsion(dt);
                if (_phaseTimer >= ConvulsionTime)
                    EnterSleep();
                break;

            case Phase.Sleep:
                if (_phaseTimer >= SleepTime)
                    Awaken();
                break;
        }
    }

    /// <summary>苏醒完成后返回 true 一次（CompanionBehavior 借此清零 Affection、切换台词池）。</summary>
    public bool ConsumeCompleted()
    {
        if (!_completed) return false;
        _completed = false;
        return true;
    }

    /// <summary>中止并清理（跨层恢复/死亡时调用）。</summary>
    public void Reset()
    {
        if (CurrentPhase == Phase.Sleep)
            Patches.NpcNativeSuppressor.SetSleepAllowed(_npcBody, false);
        CurrentPhase = Phase.None;
        _phaseTimer = 0f;
        _completed = false;
    }

    // ─── 阶段推进 ───

    private void EnterConvulsion()
    {
        CurrentPhase = Phase.Convulsion;
        _phaseTimer = 0f;
        // 原生在 Start 时 twoDimensional 播放；NPC 改为位置音源（§5.2 音效 "mindwipe"）
        Sound.Play("mindwipe", _npcBody.transform.position);
    }

    private void TickConvulsion(float dt)
    {
        if (_censored)
        {
            // P3#5 去激烈化：保持站立轻颤，不 Ragdoll 不甩动四肢
            _npcBody.shock = 10f;
            _npcBody.hearingLoss += dt * 50f;
            return;
        }

        // 1:1 复刻原生 WipeRoutine 抽搐循环
        _npcBody.Ragdoll();
        _npcBody.shock = 20f;
        _npcBody.hearingLoss += dt * 50f;
        try
        {
            foreach (var limb in _npcBody.limbs)
            {
                if (limb?.rb == null) continue;
                limb.rb.angularVelocity += Random.Range(-400f, 400f);
                limb.rb.velocity += Random.insideUnitCircle * 2f;
                limb.pain += dt * 100f;
            }
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[CompanionMindwipe] convulsion failed: {ex.Message}");
        }
    }

    private void EnterSleep()
    {
        CurrentPhase = Phase.Sleep;
        _phaseTimer = 0f;

        // 1:1 复刻原生 WipeRoutine 结算段
        foreach (var limb in _npcBody.limbs)
        {
            if (limb != null) limb.pain = 0f;
        }
        _npcBody.consciousness = 0f;
        _npcBody.energy = 0f;
        _npcBody.sleeping = true; // 需 NpcNativeSuppressor 睡眠豁免（否则被 HandlePhysics 补丁强制清醒）
        _npcBody.hearingLoss = 80f;
        if (_npcBody.alive)
            _npcBody.brainHealth += 50f;
        _npcBody.strokeAmount = 0f;
        // NPC 无配方系统 → 跳过原生 recipes 重置（注释说明）
        _npcBody.skills.INT = 0;
        _npcBody.skills.expINT = 0f;
        _npcBody.skills.UpdateExpBoundaries();
        // 跳过玩家专属：MindwipeVignette、MusicManager.StopSong、bonusAbber

        Patches.NpcNativeSuppressor.SetSleepAllowed(_npcBody, true);

        // §5.2：20 格内玩家目睹伙伴自我了断 → traumaAmount += 20
        try
        {
            var players = new System.Collections.Generic.List<Body>();
            NpcKrokMpCompat.CaptureAlivePlayerBodies(players);
            foreach (var player in players)
            {
                if (player == null) continue;
                if (Vector2.Distance(player.transform.position, _npcBody.transform.position) <= WitnessRange)
                    player.traumaAmount += WitnessTrauma;
            }
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[CompanionMindwipe] witness trauma failed: {ex.Message}");
        }

        // 结算即麻木：Mood/Trauma 锁 0，崩溃进程清除（台词池切换/Affection 清零由苏醒时 CompanionBehavior 完成）
        _emotion.MarkMindwiped();
    }

    private void Awaken()
    {
        Patches.NpcNativeSuppressor.SetSleepAllowed(_npcBody, false);
        _npcBody.sleeping = false;
        _npcBody.consciousness = 100f; // 苏醒为麻木躯壳（NpcController 站立重试会自动 ForceStand）
        _npcBody.shock = 0f;
        CurrentPhase = Phase.None;
        _phaseTimer = 0f;
        _completed = true;
    }
}
