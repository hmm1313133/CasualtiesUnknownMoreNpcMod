using System.Collections.Generic;
using CUMoreNpcMod.Util;
using UnityEngine;


namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC 行为模式枚举。
/// </summary>
public enum NpcBehaviorType
{
    /// <summary>沿预设路径巡逻</summary>
    Patrol = 0,

    /// <summary>在固定区域守卫</summary>
    Guard = 1,

    /// <summary>在区域内随机游荡</summary>
    Wander = 2,

    /// <summary>主动追击玩家</summary>
    Hunter = 3,

    /// <summary>被动防御，被攻击后反击</summary>
    Defensive = 4,

    /// <summary>跟随玩家</summary>
    Follower = 5,
}

/// <summary>
/// NPC 阵营枚举。
/// </summary>
public enum NpcFaction
{
    Neutral = 0,
    Friendly = 1,
    Hostile = 2,
}

/// <summary>
/// 功能开关模式。
/// </summary>
public enum NpcFeatureMode
{
    Disabled = 0,
    WorldSpawnOnly = 1,
    EventSpawnOnly = 2,
    Both = 3,
}

/// <summary>
/// 多人游戏兼容性模式。
/// </summary>
public enum MultiplayerCompatibilityMode
{
    AutoSafe = 0,
    PreferEventSpawnOnly = 1,
    ForceConfiguredMode = 2,
}

/// <summary>
/// NPC 定义：描述一种 NPC 的属性与生成参数。
/// </summary>
public sealed class NpcDefinition
{
    public NpcDefinition(
        string key,
        string displayName,
        NpcBehaviorType behavior,
        NpcFaction faction,
        int spawnWeight,
        int minCount,
        int maxCount,
        float moveSpeed = 3f,
        float detectionRange = 15f,
        float attackRange = 2f,
        float attackDamage = 15f,
        int maxHealth = 100,
        bool enabled = true,
        float? moveSpeedMultiplier = null,
        float? rewardScale = null,
        float bleedResistance = 1f,
        float painResistance = 1f,
        float brainDamageResistance = 1f,
        float bloodVolumeScale = 1f)
    {
        Key = key;
        _fallbackDisplayName = displayName;
        Behavior = behavior;
        Faction = faction;
        SpawnWeight = spawnWeight;
        MinCount = minCount;
        MaxCount = maxCount;
        MoveSpeed = moveSpeed;
        DetectionRange = detectionRange;
        AttackRange = attackRange;
        AttackDamage = attackDamage;
        MaxHealth = maxHealth;
        MoveSpeedMultiplier = Mathf.Max(0f, moveSpeedMultiplier ?? (moveSpeed > 0f ? moveSpeed / 3f : 1f));
        RewardScale = Mathf.Max(0f, rewardScale ?? (maxHealth > 0 ? maxHealth / 100f : 0f));
        BleedResistance = Mathf.Max(0.01f, bleedResistance);
        PainResistance = Mathf.Max(0.01f, painResistance);
        BrainDamageResistance = Mathf.Max(0.01f, brainDamageResistance);
        BloodVolumeScale = Mathf.Max(0.01f, bloodVolumeScale);
        Enabled = enabled;
    }

    public string Key { get; }
    public string DisplayName => ResolveDisplayName();
    public NpcBehaviorType Behavior { get; }

    private string ResolveDisplayName()
    {
        var localized = I18n.Tr($"npc.{Key}.name");
        return localized == $"npc.{Key}.name" ? _fallbackDisplayName : localized;
    }

    private readonly string _fallbackDisplayName;
    public NpcFaction Faction { get; }
    public int SpawnWeight { get; }
    public int MinCount { get; }
    public int MaxCount { get; }
    /// <summary>Legacy JSON absolute speed retained for compatibility.</summary>
    public float MoveSpeed { get; }

    /// <summary>应用于玩家或服务器基线 maxSpeed 的明确倍率。</summary>
    public float MoveSpeedMultiplier { get; }

    public float DetectionRange { get; }
    public float AttackRange { get; }
    public float AttackDamage { get; }

    /// <summary>
    /// Legacy JSON compatibility value. Native Body/Limb physiology owns survivability;
    /// this value only preserves the historical death reward scale.
    /// </summary>
    public int MaxHealth { get; }
    /// <summary>死亡奖励倍率；旧 maxHealth 仅在未提供本字段时作为兼容回退。</summary>
    public float RewardScale { get; }
    public float LegacyRewardScale => RewardScale;
    /// <summary>伤口适配层的出血输入倍率；数值越大，越不易出血。</summary>
    public float BleedResistance { get; }
    /// <summary>仅影响 AI 对疼痛/休克的评估，不改写原生疼痛。</summary>
    public float PainResistance { get; }
    /// <summary>伤害适配层对脑部输入的防护倍率。</summary>
    public float BrainDamageResistance { get; }
    /// <summary>生成时对原生血容量作一次初始化倍率。</summary>
    public float BloodVolumeScale { get; }

    public bool Enabled { get; }

    /// <summary>返回仅 Enabled 不同的副本（配置开关覆盖目录默认值用）。</summary>
    public NpcDefinition WithEnabled(bool enabled)
    {
        return new NpcDefinition(
            Key, DisplayName, Behavior, Faction,
            SpawnWeight, MinCount, MaxCount,
            MoveSpeed, DetectionRange, AttackRange, AttackDamage, MaxHealth,
            enabled, MoveSpeedMultiplier, RewardScale, BleedResistance, PainResistance,
            BrainDamageResistance, BloodVolumeScale);
    }

    /// <summary>返回应用数值覆盖的副本（P4：目录外置 JSON 调参用，null=不覆盖）。</summary>
    public NpcDefinition WithOverrides(
        bool? enabled = null, int? spawnWeight = null,
        int? minCount = null, int? maxCount = null,
        float? moveSpeed = null, float? detectionRange = null,
        float? attackDamage = null, int? maxHealth = null,
        float? moveSpeedMultiplier = null, float? rewardScale = null,
        float? bleedResistance = null, float? painResistance = null,
        float? brainDamageResistance = null, float? bloodVolumeScale = null)
    {
        return new NpcDefinition(
            Key, DisplayName, Behavior, Faction,
            spawnWeight ?? SpawnWeight,
            minCount ?? MinCount, maxCount ?? MaxCount,
            moveSpeed ?? MoveSpeed, detectionRange ?? DetectionRange,
            AttackRange, attackDamage ?? AttackDamage, maxHealth ?? MaxHealth,
            enabled ?? Enabled, moveSpeedMultiplier ?? MoveSpeedMultiplier,
            rewardScale ?? RewardScale, bleedResistance ?? BleedResistance,
            painResistance ?? PainResistance, brainDamageResistance ?? BrainDamageResistance,
            bloodVolumeScale ?? BloodVolumeScale);
    }

    public override string ToString()
    {
        return $"{DisplayName} ({Key}) x{MinCount}-{MaxCount}, Behavior={Behavior}, Faction={Faction}, W={SpawnWeight}";
    }
}

/// <summary>
/// NPC 生成请求。
/// </summary>
public sealed class NpcSpawnRequest
{
    public NpcSpawnRequest(string npcKey, string displayName, int count, string source)
    {
        NpcKey = npcKey;
        DisplayName = displayName;
        Count = count;
        Source = source;
    }

    public string NpcKey { get; }
    public string DisplayName { get; }
    public int Count { get; }
    public string Source { get; }

    public override string ToString() => $"{DisplayName} x{Count} [{Source}]";
}

/// <summary>
/// NPC 生成计划。
/// </summary>
public sealed class NpcSpawnPlan
{
    public NpcSpawnPlan(
        NpcFeatureMode effectiveMode,
        IReadOnlyList<NpcSpawnRequest> worldSpawns,
        IReadOnlyList<NpcSpawnRequest> eventSpawns)
    {
        EffectiveMode = effectiveMode;
        WorldSpawns = worldSpawns;
        EventSpawns = eventSpawns;
    }

    public NpcFeatureMode EffectiveMode { get; }
    public IReadOnlyList<NpcSpawnRequest> WorldSpawns { get; }
    public IReadOnlyList<NpcSpawnRequest> EventSpawns { get; }
}
