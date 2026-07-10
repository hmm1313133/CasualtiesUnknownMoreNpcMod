using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using CUMoreNpcMod.Util;

namespace CUMoreNpcMod.Core;

/// <summary>
/// 内置 NPC 目录（默认 NPC 定义）。
/// </summary>
public static class NpcCatalog
{
    public static readonly IReadOnlyList<NpcDefinition> DefaultNpcs = new[]
    {
        new NpcDefinition(
            "patrol_scout", I18n.Tr("npc.patrol_scout.name"),
            NpcBehaviorType.Patrol, NpcFaction.Hostile,
            spawnWeight: 10, minCount: 1, maxCount: 3,
            moveSpeed: 4f, detectionRange: 20f, attackRange: 2f, attackDamage: 18f, maxHealth: 80),

        new NpcDefinition(
            "guard_sentinel", I18n.Tr("npc.guard_sentinel.name"),
            NpcBehaviorType.Guard, NpcFaction.Hostile,
            spawnWeight: 8, minCount: 1, maxCount: 2,
            moveSpeed: 2.5f, detectionRange: 15f, attackRange: 2f, attackDamage: 22f, maxHealth: 120),

        new NpcDefinition(
            "wanderer_drifter", I18n.Tr("npc.wanderer_drifter.name"),
            NpcBehaviorType.Wander, NpcFaction.Neutral,
            spawnWeight: 12, minCount: 1, maxCount: 4,
            moveSpeed: 3f, detectionRange: 10f, attackRange: 1.5f, attackDamage: 10f, maxHealth: 60),

        new NpcDefinition(
            "hunter_stalker", I18n.Tr("npc.hunter_stalker.name"),
            NpcBehaviorType.Hunter, NpcFaction.Hostile,
            spawnWeight: 6, minCount: 1, maxCount: 2,
            moveSpeed: 5f, detectionRange: 30f, attackRange: 2.5f, attackDamage: 20f, maxHealth: 90),

        new NpcDefinition(
            "defensive_warden", I18n.Tr("npc.defensive_warden.name"),
            NpcBehaviorType.Defensive, NpcFaction.Neutral,
            spawnWeight: 7, minCount: 1, maxCount: 2,
            moveSpeed: 2f, detectionRange: 12f, attackRange: 2f, attackDamage: 25f, maxHealth: 150),

        new NpcDefinition(
            "friendly_companion", I18n.Tr("npc.friendly_companion.name"),
            NpcBehaviorType.Follower, NpcFaction.Friendly,
            spawnWeight: 4, minCount: 0, maxCount: 1,
            moveSpeed: 3.5f, detectionRange: 25f, attackRange: 2f, attackDamage: 12f, maxHealth: 100),
    };
}

/// <summary>
/// NPC Mod 配置。
/// </summary>
public sealed class NpcModConfig
{
    public NpcModConfig(ConfigFile config)
    {
        EnableMod = config.Bind(
            "General", "EnableMod", true,
            "NPC 框架主开关。");

        FeatureMode = config.Bind(
            "General", "FeatureMode", NpcFeatureMode.Both,
            "生效的功能：世界生成、事件生成、两者皆有、或关闭。");

        CompatibilityMode = config.Bind(
            "Compatibility", "CompatibilityMode",
            MultiplayerCompatibilityMode.AutoSafe,
            "检测到 KrokMP 时的行为模式。");

        WorldSpawnMinNpcs = config.Bind(
            "WorldSpawn", "MinNpcs", 2,
            "世界生成时最少生成的 NPC 数量。");

        WorldSpawnMaxNpcs = config.Bind(
            "WorldSpawn", "MaxNpcs", 6,
            "世界生成时最多生成的 NPC 数量。");

        EventSpawnMinNpcs = config.Bind(
            "EventSpawn", "MinNpcs", 1,
            "事件触发时最少生成的 NPC 数量。");

        EventSpawnMaxNpcs = config.Bind(
            "EventSpawn", "MaxNpcs", 3,
            "事件触发时最多生成的 NPC 数量。");

        AllowDuplicateNpcs = config.Bind(
            "Distribution", "AllowDuplicateNpcs", true,
            "是否允许同一类 NPC 在一次生成计划中出现多次。");

        SpawnCheckIntervalSeconds = config.Bind(
            "Distribution", "SpawnCheckIntervalSeconds", 5f,
            "世界内 NPC 补充检查的间隔（秒）。");

        MaxConcurrentNpcs = config.Bind(
            "Distribution", "MaxConcurrentNpcs", 20,
            "同时存在于世界中的最大 NPC 数量。");

        Seed = config.Bind(
            "Distribution", "Seed", 0,
            "可选的确定性随机种子。设为 0 则使用运行时随机种子。");

        LogGeneratedPlans = config.Bind(
            "Debug", "LogGeneratedPlans", true,
            "启动时是否在日志中输出生成计划。");
    }

    public ConfigEntry<bool> EnableMod { get; }
    public ConfigEntry<NpcFeatureMode> FeatureMode { get; }
    public ConfigEntry<MultiplayerCompatibilityMode> CompatibilityMode { get; }
    public ConfigEntry<int> WorldSpawnMinNpcs { get; }
    public ConfigEntry<int> WorldSpawnMaxNpcs { get; }
    public ConfigEntry<int> EventSpawnMinNpcs { get; }
    public ConfigEntry<int> EventSpawnMaxNpcs { get; }
    public ConfigEntry<bool> AllowDuplicateNpcs { get; }
    public ConfigEntry<float> SpawnCheckIntervalSeconds { get; }
    public ConfigEntry<int> MaxConcurrentNpcs { get; }
    public ConfigEntry<int> Seed { get; }
    public ConfigEntry<bool> LogGeneratedPlans { get; }
}

/// <summary>
/// NPC 框架核心：管理配置、目录、生成计划。
/// </summary>
public sealed class NpcFramework
{
    private readonly ManualLogSource _log;
    private readonly NpcModConfig _config;
    private readonly bool _krokMpDetected;
    private readonly NpcFeatureMode _effectiveMode;
    private readonly Random _random;
    private readonly IReadOnlyList<NpcDefinition> _catalog;

    public NpcFramework(ConfigFile config, ManualLogSource log)
    {
        _log = log;
        _config = new NpcModConfig(config);
        _krokMpDetected = DetectKrokMp();
        _catalog = NpcCatalog.DefaultNpcs;
        _effectiveMode = ResolveEffectiveMode();
        _random = CreateRandom();
    }

    public bool KrokMpDetected => _krokMpDetected;
    public NpcFeatureMode EffectiveMode => _effectiveMode;
    public IReadOnlyList<NpcDefinition> Catalog => _catalog;
    public NpcModConfig Config => _config;

    public void Initialize()
    {
        NpcFrameworkApi.Register(this);

        _log.LogInfo($"NPC framework initialized. KrokMP detected={KrokMpDetected}, effective mode={_effectiveMode}.");
        _log.LogInfo($"Catalog NPCs available: {_catalog.Count}.");
        _log.LogInfo($"Compatibility summary: {DescribeCompatibility()}");

        if (_config.LogGeneratedPlans.Value)
        {
            var plan = BuildPlan();
            _log.LogInfo($"World spawn plan: {FormatPlan(plan.WorldSpawns)}");
            _log.LogInfo($"Event spawn plan: {FormatPlan(plan.EventSpawns)}");
        }
    }

    public NpcSpawnPlan BuildPlan()
    {
        var worldSpawns = BuildWorldSpawns();
        var eventSpawns = BuildEventSpawns();
        return new NpcSpawnPlan(_effectiveMode, worldSpawns, eventSpawns);
    }

    public IReadOnlyList<NpcSpawnRequest> BuildWorldSpawns()
    {
        if (!IsFeatureEnabledForWorldSpawn())
            return Array.Empty<NpcSpawnRequest>();

        var min = Math.Max(0, _config.WorldSpawnMinNpcs.Value);
        var max = Math.Max(min, _config.WorldSpawnMaxNpcs.Value);
        return BuildRandomSpawnList(min, max, "WorldSpawn");
    }

    public IReadOnlyList<NpcSpawnRequest> BuildEventSpawns()
    {
        if (!IsFeatureEnabledForEventSpawn())
            return Array.Empty<NpcSpawnRequest>();

        var min = Math.Max(0, _config.EventSpawnMinNpcs.Value);
        var max = Math.Max(min, _config.EventSpawnMaxNpcs.Value);
        return BuildRandomSpawnList(min, max, "EventSpawn");
    }

    public string DescribeCompatibility()
    {
        if (KrokMpDetected)
        {
            return _config.CompatibilityMode.Value == MultiplayerCompatibilityMode.AutoSafe
                ? "KrokMP detected; world spawn injection is suppressed to stay safe by default."
                : "KrokMP detected; compatibility mode is forcing the configured feature set.";
        }

        return "KrokMP not detected; full configured feature set is available.";
    }

    private bool IsFeatureEnabledForWorldSpawn()
    {
        if (!_config.EnableMod.Value || _effectiveMode == NpcFeatureMode.Disabled)
            return false;
        return _effectiveMode == NpcFeatureMode.WorldSpawnOnly || _effectiveMode == NpcFeatureMode.Both;
    }

    private bool IsFeatureEnabledForEventSpawn()
    {
        if (!_config.EnableMod.Value || _effectiveMode == NpcFeatureMode.Disabled)
            return false;
        return _effectiveMode == NpcFeatureMode.EventSpawnOnly || _effectiveMode == NpcFeatureMode.Both;
    }

    private NpcFeatureMode ResolveEffectiveMode()
    {
        var configured = _config.FeatureMode.Value;
        if (configured == NpcFeatureMode.Disabled)
            return NpcFeatureMode.Disabled;

        if (!_krokMpDetected)
            return configured;

        switch (_config.CompatibilityMode.Value)
        {
            case MultiplayerCompatibilityMode.PreferEventSpawnOnly:
                return NpcFeatureMode.EventSpawnOnly;
            case MultiplayerCompatibilityMode.ForceConfiguredMode:
                return configured;
            default:
                return configured == NpcFeatureMode.WorldSpawnOnly
                    ? NpcFeatureMode.Disabled
                    : configured == NpcFeatureMode.Both
                        ? NpcFeatureMode.EventSpawnOnly
                        : configured;
        }
    }

    private Random CreateRandom()
    {
        var seed = _config.Seed.Value;
        return seed != 0 ? new Random(seed) : new Random(Environment.TickCount ^ GetHashCode());
    }

    private IReadOnlyList<NpcSpawnRequest> BuildRandomSpawnList(int minNpcs, int maxNpcs, string source)
    {
        var usableCatalog = _catalog.Where(x => x.Enabled).ToList();
        if (usableCatalog.Count == 0 || maxNpcs <= 0)
            return Array.Empty<NpcSpawnRequest>();

        var count = minNpcs == maxNpcs ? minNpcs : _random.Next(minNpcs, maxNpcs + 1);
        var remaining = new List<NpcDefinition>(usableCatalog);
        var results = new List<NpcSpawnRequest>(count);

        for (var i = 0; i < count && remaining.Count > 0; i++)
        {
            var chosen = PickWeighted(remaining);
            var spawnCount = chosen.MinCount == chosen.MaxCount
                ? chosen.MinCount
                : _random.Next(chosen.MinCount, chosen.MaxCount + 1);

            results.Add(new NpcSpawnRequest(chosen.Key, chosen.DisplayName, spawnCount, source));

            if (!_config.AllowDuplicateNpcs.Value)
                remaining.Remove(chosen);
        }

        return results;
    }

    private NpcDefinition PickWeighted(IReadOnlyList<NpcDefinition> items)
    {
        var totalWeight = 0;
        for (var i = 0; i < items.Count; i++)
            totalWeight += Math.Max(1, items[i].SpawnWeight);

        var roll = _random.Next(1, totalWeight + 1);
        var accumulator = 0;
        for (var i = 0; i < items.Count; i++)
        {
            accumulator += Math.Max(1, items[i].SpawnWeight);
            if (roll <= accumulator)
                return items[i];
        }

        return items[items.Count - 1];
    }

    private bool DetectKrokMp()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (var i = 0; i < assemblies.Length; i++)
        {
            var name = assemblies[i].GetName().Name ?? string.Empty;
            if (name.IndexOf("KrokoshaCasualtiesMP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("KrokMP", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatPlan(IReadOnlyList<NpcSpawnRequest> plan)
    {
        if (plan.Count == 0)
            return "<empty>";
        return string.Join(", ", plan.Select(x => x.ToString()));
    }
}

/// <summary>
/// NPC 框架全局 API，供其他系统查询框架状态。
/// </summary>
public static class NpcFrameworkApi
{
    private static NpcFramework? _instance;

    internal static void Register(NpcFramework framework)
    {
        _instance = framework;
    }

    public static bool IsInitialized => _instance != null;
    public static bool IsKrokMpDetected => _instance?.KrokMpDetected ?? false;
    public static NpcFeatureMode EffectiveMode => _instance?.EffectiveMode ?? NpcFeatureMode.Disabled;
    public static IReadOnlyList<NpcDefinition> Catalog => _instance?.Catalog ?? Array.Empty<NpcDefinition>();

    public static IReadOnlyList<NpcSpawnRequest> BuildWorldSpawns()
    {
        return _instance?.BuildWorldSpawns() ?? Array.Empty<NpcSpawnRequest>();
    }

    public static IReadOnlyList<NpcSpawnRequest> BuildEventSpawns()
    {
        return _instance?.BuildEventSpawns() ?? Array.Empty<NpcSpawnRequest>();
    }

    internal static NpcModConfig? GetConfigInternal()
    {
        return _instance?.Config;
    }
}
