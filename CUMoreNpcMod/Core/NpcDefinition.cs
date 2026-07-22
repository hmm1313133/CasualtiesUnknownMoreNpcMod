using System.Collections.Generic;
using CUMoreNpcMod.Util;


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
        bool enabled = true)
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
    public float MoveSpeed { get; }
    public float DetectionRange { get; }
    public float AttackRange { get; }
    public float AttackDamage { get; }
    public int MaxHealth { get; }
    public bool Enabled { get; }

    /// <summary>返回仅 Enabled 不同的副本（配置开关覆盖目录默认值用）。</summary>
    public NpcDefinition WithEnabled(bool enabled)
    {
        return new NpcDefinition(
            Key, DisplayName, Behavior, Faction,
            SpawnWeight, MinCount, MaxCount,
            MoveSpeed, DetectionRange, AttackRange, AttackDamage, MaxHealth,
            enabled);
    }

    /// <summary>返回应用数值覆盖的副本（P4：目录外置 JSON 调参用，null=不覆盖）。</summary>
    public NpcDefinition WithOverrides(
        bool? enabled = null, int? spawnWeight = null,
        int? minCount = null, int? maxCount = null,
        float? moveSpeed = null, float? detectionRange = null,
        float? attackDamage = null, int? maxHealth = null)
    {
        return new NpcDefinition(
            Key, DisplayName, Behavior, Faction,
            spawnWeight ?? SpawnWeight,
            minCount ?? MinCount, maxCount ?? MaxCount,
            moveSpeed ?? MoveSpeed, detectionRange ?? DetectionRange,
            AttackRange, attackDamage ?? AttackDamage, maxHealth ?? MaxHealth,
            enabled ?? Enabled);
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
