using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using Random = System.Random;
using BepInEx.Logging;
using CUMoreNpcMod.Util;

namespace CUMoreNpcMod.Core;

/// <summary>
/// 内置 NPC 目录（默认 NPC 定义）。
/// NPC_REDESIGN §2.1：仅 raider（敌对）+ companion（友好）参与生成，
/// 旧 4 类代码保留但默认 enabled:false（可经 BepInEx 配置逐类重新启用）。
/// </summary>
public static class NpcCatalog
{
    public static readonly IReadOnlyList<NpcDefinition> DefaultNpcs = new[]
    {
        new NpcDefinition(
            "raider", I18n.Tr("npc.raider.name"),
            NpcBehaviorType.Hunter, NpcFaction.Hostile,
            spawnWeight: 10, minCount: 1, maxCount: 3,
            moveSpeed: 4.0f, detectionRange: 30f, attackRange: 3f, attackDamage: 14f, maxHealth: 90,
            enabled: true),

        new NpcDefinition(
            "companion", I18n.Tr("npc.companion.name"),
            NpcBehaviorType.Follower, NpcFaction.Friendly,
            spawnWeight: 4, minCount: 0, maxCount: 1,
            moveSpeed: 3.5f, detectionRange: 30f, attackRange: 3f, attackDamage: 12f, maxHealth: 100,
            enabled: true),
        // 下列NPC类型还未完善暂时屏蔽
        // new NpcDefinition(
        //     "patrol_scout", I18n.Tr("npc.patrol_scout.name"),
        //     NpcBehaviorType.Patrol, NpcFaction.Hostile,
        //     spawnWeight: 10, minCount: 1, maxCount: 3,
        //     moveSpeed: 4f, detectionRange: 30f, attackRange: 3f, attackDamage: 18f, maxHealth: 80,
        //     enabled: false),

        // new NpcDefinition(
        //     "guard_sentinel", I18n.Tr("npc.guard_sentinel.name"),
        //     NpcBehaviorType.Guard, NpcFaction.Hostile,
        //     spawnWeight: 8, minCount: 1, maxCount: 2,
        //     moveSpeed: 2.5f, detectionRange: 25f, attackRange: 3f, attackDamage: 22f, maxHealth: 120,
        //     enabled: false),

        // new NpcDefinition(
        //     "wanderer_drifter", I18n.Tr("npc.wanderer_drifter.name"),
        //     NpcBehaviorType.Wander, NpcFaction.Neutral,
        //     spawnWeight: 12, minCount: 1, maxCount: 4,
        //     moveSpeed: 3f, detectionRange: 15f, attackRange: 2.5f, attackDamage: 10f, maxHealth: 60,
        //     enabled: false),

        // new NpcDefinition(
        //     "defensive_warden", I18n.Tr("npc.defensive_warden.name"),
        //     NpcBehaviorType.Defensive, NpcFaction.Neutral,
        //     spawnWeight: 7, minCount: 1, maxCount: 2,
        //     moveSpeed: 2f, detectionRange: 18f, attackRange: 3f, attackDamage: 25f, maxHealth: 150,
        //     enabled: false),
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

        // ── NPC_REDESIGN §2.1：每类开关。raider/companion 默认启用，旧 4 类默认关闭 ──
        EnableRaider = config.Bind(
            "NpcTypes", "EnableRaider", true,
            "是否生成掠袭者（敌对）。");

        EnableCompanion = config.Bind(
            "NpcTypes", "EnableCompanion", true,
            "是否生成伙伴（友好）。");

        EnablePatrolScout = config.Bind(
            "NpcTypes", "EnablePatrolScout", false,
            "是否生成巡逻侦察兵（旧类型，默认关闭）。");

        EnableGuardSentinel = config.Bind(
            "NpcTypes", "EnableGuardSentinel", false,
            "是否生成守卫哨兵（旧类型，默认关闭）。");

        EnableWandererDrifter = config.Bind(
            "NpcTypes", "EnableWandererDrifter", false,
            "是否生成游荡流浪者（旧类型，默认关闭）。");

        EnableDefensiveWarden = config.Bind(
            "NpcTypes", "EnableDefensiveWarden", false,
            "是否生成防御看守者（旧类型，默认关闭）。");

        // ── 设置菜单：每类 NPC 生成参数覆盖（默认 -1=使用目录值；目录值已含 JSON 覆盖，配置项优先级更高） ──
        foreach (var d in NpcCatalog.DefaultNpcs)
        {
            var k = d.Key;
            _spawnWeightOverrides[k] = config.Bind(
                "NpcTypes", $"{k}.SpawnWeight", -1,
                $"{k} 的生成权重覆盖（0-100，-1=使用目录默认值）。");
            _minCountOverrides[k] = config.Bind(
                "NpcTypes", $"{k}.MinCount", -1,
                $"{k} 的每次生成最少数量覆盖（-1=使用目录默认值）。");
            _maxCountOverrides[k] = config.Bind(
                "NpcTypes", $"{k}.MaxCount", -1,
                $"{k} 的每次生成最多数量覆盖（-1=使用目录默认值）。");
        }
    }

    private readonly Dictionary<string, ConfigEntry<int>> _spawnWeightOverrides = new();
    private readonly Dictionary<string, ConfigEntry<int>> _minCountOverrides = new();
    private readonly Dictionary<string, ConfigEntry<int>> _maxCountOverrides = new();

    /// <summary>该类 NPC 的生效生成权重（配置覆盖 ≥0 时优先，否则目录/JSON 值）。</summary>
    public int GetSpawnWeight(string key, int catalogDefault) =>
        _spawnWeightOverrides.TryGetValue(key, out var e) && e.Value >= 0 ? e.Value : catalogDefault;

    /// <summary>该类 NPC 的生效每次生成最少数量。</summary>
    public int GetMinCount(string key, int catalogDefault) =>
        _minCountOverrides.TryGetValue(key, out var e) && e.Value >= 0 ? e.Value : catalogDefault;

    /// <summary>该类 NPC 的生效每次生成最多数量。</summary>
    public int GetMaxCount(string key, int catalogDefault) =>
        _maxCountOverrides.TryGetValue(key, out var e) && e.Value >= 0 ? e.Value : catalogDefault;

    /// <summary>设置菜单用：设置权重覆盖（夹取 0-100；传 -1 恢复目录默认）。</summary>
    public void SetSpawnWeightOverride(string key, int weight)
    {
        if (_spawnWeightOverrides.TryGetValue(key, out var e))
            e.Value = weight < 0 ? -1 : Mathf.Clamp(weight, 0, 100);
    }

    /// <summary>按 key 查询某类 NPC 是否启用（BepInEx 配置覆盖目录默认）。</summary>
    public bool IsNpcEnabled(string key) => key switch
    {
        "raider" => EnableRaider.Value,
        "companion" => EnableCompanion.Value,
        "patrol_scout" => EnablePatrolScout.Value,
        "guard_sentinel" => EnableGuardSentinel.Value,
        "wanderer_drifter" => EnableWandererDrifter.Value,
        "defensive_warden" => EnableDefensiveWarden.Value,
        _ => true,
    };

    /// <summary>按 key 取启用开关 ConfigEntry（设置菜单行内切换用；未知 key 返回 null）。</summary>
    public ConfigEntry<bool>? GetEnableEntry(string key) => key switch
    {
        "raider" => EnableRaider,
        "companion" => EnableCompanion,
        "patrol_scout" => EnablePatrolScout,
        "guard_sentinel" => EnableGuardSentinel,
        "wanderer_drifter" => EnableWandererDrifter,
        "defensive_warden" => EnableDefensiveWarden,
        _ => null,
    };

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
    public ConfigEntry<bool> EnableRaider { get; }
    public ConfigEntry<bool> EnableCompanion { get; }
    public ConfigEntry<bool> EnablePatrolScout { get; }
    public ConfigEntry<bool> EnableGuardSentinel { get; }
    public ConfigEntry<bool> EnableWandererDrifter { get; }
    public ConfigEntry<bool> EnableDefensiveWarden { get; }
}

/// <summary>
/// NPC 框架核心：管理配置、目录、生成计划。
/// </summary>
public sealed class NpcFramework
{
    private readonly ManualLogSource _log;
    private readonly NpcModConfig _config;
    private readonly bool _krokMpDetected;
    private readonly Random _random;
    private readonly IReadOnlyList<NpcDefinition> _catalog;
    // JSON 覆盖中的 enabled 记录（key→enabled）：动态启用判定时优先于 BepInEx 配置（与构造期覆盖顺序一致）
    private readonly Dictionary<string, bool> _jsonEnabledOverrides = new();

    public NpcFramework(ConfigFile config, ManualLogSource log)
    {
        _log = log;
        _config = new NpcModConfig(config);
        _krokMpDetected = DetectKrokMp();
        // NPC_REDESIGN §2.1：按每类配置开关覆盖目录默认 Enabled
        _catalog = NpcCatalog.DefaultNpcs
            .Select(d => d.WithEnabled(_config.IsNpcEnabled(d.Key)))
            .ToList();
        _catalog = ApplyJsonOverrides(_catalog);
        _random = CreateRandom();
    }

    public bool KrokMpDetected => _krokMpDetected;
    // 动态解析：设置菜单运行时改 FeatureMode 即时生效
    public NpcFeatureMode EffectiveMode => ResolveEffectiveMode();
    public IReadOnlyList<NpcDefinition> Catalog => _catalog;
    public NpcModConfig Config => _config;

    public void Initialize()
    {
        NpcFrameworkApi.Register(this);

        _log.LogInfo($"NPC framework initialized. KrokMP detected={KrokMpDetected}, effective mode={EffectiveMode}.");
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
        return new NpcSpawnPlan(EffectiveMode, worldSpawns, eventSpawns);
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
                ? "KrokMP detected; server-authoritative spawning active (server/host spawns, clients receive NPCs via sync)."
                : "KrokMP detected; compatibility mode is adjusting the configured feature set.";
        }

        return "KrokMP not detected; full configured feature set is available.";
    }

    private bool IsFeatureEnabledForWorldSpawn()
    {
        if (!_config.EnableMod.Value || EffectiveMode == NpcFeatureMode.Disabled)
            return false;
        return EffectiveMode == NpcFeatureMode.WorldSpawnOnly || EffectiveMode == NpcFeatureMode.Both;
    }

    private bool IsFeatureEnabledForEventSpawn()
    {
        if (!_config.EnableMod.Value || EffectiveMode == NpcFeatureMode.Disabled)
            return false;
        return EffectiveMode == NpcFeatureMode.EventSpawnOnly || EffectiveMode == NpcFeatureMode.Both;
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
                // AutoSafe：自 v0.4 起联机采用服务器权威生成（仅服务器/host 执行生成，
                // 客户端由 KrokMP CharSync 自动获得 NPC），世界生成在权威端是安全的，不再降级。
                return configured;
        }
    }

    private Random CreateRandom()
    {
        var seed = _config.Seed.Value;
        return seed != 0 ? new Random(seed) : new Random(Environment.TickCount ^ GetHashCode());
    }

    /// <summary>
    /// 动态启用判定：JSON 覆盖的 enabled 优先（与构造期覆盖顺序一致），否则实时读 BepInEx 配置。
    /// 设置菜单运行时切换 Enable* 即时生效。
    /// </summary>
    private bool IsEnabledDynamic(NpcDefinition d) =>
        _jsonEnabledOverrides.TryGetValue(d.Key, out var jsonEnabled)
            ? jsonEnabled
            : _config.IsNpcEnabled(d.Key);

    internal bool IsNpcEnabledEffective(string key)
    {
        var definition = _catalog.FirstOrDefault(d => d.Key == key);
        return definition != null && IsEnabledDynamic(definition);
    }

    internal bool TryGetJsonEnabledOverride(string key, out bool enabled) =>
        _jsonEnabledOverrides.TryGetValue(key, out enabled);

    private IReadOnlyList<NpcSpawnRequest> BuildRandomSpawnList(int minNpcs, int maxNpcs, string source)
    {
        var usableCatalog = _catalog.Where(IsEnabledDynamic).ToList();
        if (usableCatalog.Count == 0 || maxNpcs <= 0)
            return Array.Empty<NpcSpawnRequest>();

        var count = minNpcs == maxNpcs ? minNpcs : _random.Next(minNpcs, maxNpcs + 1);
        var remaining = new List<NpcDefinition>(usableCatalog);
        var results = new List<NpcSpawnRequest>(count);

        for (var i = 0; i < count && remaining.Count > 0; i++)
        {
            var chosen = PickWeighted(remaining);
            var minC = Math.Max(0, _config.GetMinCount(chosen.Key, chosen.MinCount));
            var maxC = Math.Max(minC, _config.GetMaxCount(chosen.Key, chosen.MaxCount));
            var spawnCount = minC == maxC ? minC : _random.Next(minC, maxC + 1);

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
            totalWeight += Math.Max(1, _config.GetSpawnWeight(items[i].Key, items[i].SpawnWeight));

        var roll = _random.Next(1, totalWeight + 1);
        var accumulator = 0;
        for (var i = 0; i < items.Count; i++)
        {
            accumulator += Math.Max(1, _config.GetSpawnWeight(items[i].Key, items[i].SpawnWeight));
            if (roll <= accumulator)
                return items[i];
        }

        return items[items.Count - 1];
    }

    // ─── P4：目录外置 JSON 覆盖 ───

    [Serializable]
    private class NpcOverrideEntry
    {
        public string key = "";
        public int enabled = -1;          // -1=不覆盖, 0/1
        public float spawnWeight = -1f;   // 负数=不覆盖
        public int minCount = -1;
        public int maxCount = -1;
        public float moveSpeed = -1f; // legacy absolute speed (base 3.0)
        public float moveSpeedMultiplier = -1f;
        public float detectionRange = -1f;
        public float attackDamage = -1f;
        public float maxHealth = -1f; // legacy reward-scale source
        public float rewardScale = -1f;
        public float bleedResistance = -1f;
        public float painResistance = -1f;
        public float brainDamageResistance = -1f;
        public float bloodVolumeScale = -1f;
    }

    [Serializable]
    private class NpcCatalogOverride
    {
        public NpcOverrideEntry[] npcs = Array.Empty<NpcOverrideEntry>();
    }

    /// <summary>
    /// P4：目录外置 JSON——读取 BepInEx 配置目录下 CUMoreNpcMod.npcs.json，
    /// 按 key 覆盖数值参数与启用状态（负数/-1 字段不覆盖）。文件缺失或解析失败静默回退默认目录。
    /// </summary>
    private IReadOnlyList<NpcDefinition> ApplyJsonOverrides(IReadOnlyList<NpcDefinition> catalog)
    {
        try
        {
            var path = Path.Combine(Paths.ConfigPath, "CUMoreNpcMod.npcs.json");
            if (!File.Exists(path)) return catalog;

            var wrapper = JsonUtility.FromJson<NpcCatalogOverride>(File.ReadAllText(path));
            if (wrapper?.npcs == null) return catalog;

            if (wrapper.npcs.Any(x => x.moveSpeed >= 0f || x.maxHealth >= 0f))
                _log?.LogWarning(
                    "[NPC] JSON 使用旧字段 moveSpeed/maxHealth；请迁移为 moveSpeedMultiplier/rewardScale。" +
                    "旧值仍兼容，换算为 moveSpeed / 3.0 与 maxHealth / 100.0。");

            var applied = 0;
            var result = catalog.Select(d =>
            {
                var o = wrapper.npcs.FirstOrDefault(x => x.key == d.Key);
                if (o == null) return d;
                applied++;
                // 记录 JSON 的 enabled 覆盖：动态启用判定时优先于 BepInEx 配置
                if (o.enabled >= 0)
                    _jsonEnabledOverrides[d.Key] = o.enabled == 1;
                return d.WithOverrides(
                    o.enabled >= 0 ? o.enabled == 1 : null,
                    o.spawnWeight >= 0f ? (int)o.spawnWeight : null,
                    o.minCount >= 0 ? o.minCount : null,
                    o.maxCount >= 0 ? o.maxCount : null,
                    o.moveSpeed >= 0f ? o.moveSpeed : null,
                    o.detectionRange >= 0f ? o.detectionRange : null,
                    o.attackDamage >= 0f ? o.attackDamage : null,
                    o.maxHealth >= 0f ? (int)o.maxHealth : null,
                    o.moveSpeedMultiplier >= 0f ? o.moveSpeedMultiplier : null,
                    o.rewardScale >= 0f ? o.rewardScale : null,
                    o.bleedResistance >= 0f ? o.bleedResistance : null,
                    o.painResistance >= 0f ? o.painResistance : null,
                    o.brainDamageResistance >= 0f ? o.brainDamageResistance : null,
                    o.bloodVolumeScale >= 0f ? o.bloodVolumeScale : null);
            }).ToList();

            if (applied > 0)
                _log?.LogInfo($"[NPC] 应用 JSON 目录覆盖 {applied} 条（{path}）");
            return result;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[NPC] JSON 目录覆盖解析失败，回退默认目录: {ex.Message}");
            return catalog;
        }
    }

    private bool DetectKrokMp()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (var i = 0; i < assemblies.Length; i++)
        {
            var name = assemblies[i].GetName().Name ?? string.Empty;
            // Together（KrokMP 继任，程序集 CasualtiesMP）；旧 KrokMP 名称保留仅用于诊断提示。
            if (string.Equals(name, "CasualtiesMP", StringComparison.Ordinal) ||
                name.IndexOf("KrokoshaCasualtiesMP", StringComparison.OrdinalIgnoreCase) >= 0)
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

    /// <summary>P4：注册自定义行为类（覆盖内置构造器）。供其他 Mod 扩展行为类型。</summary>
    public static void RegisterBehavior(NpcBehaviorType type, Func<NpcDefinition, Body, Behavior.NpcBehaviorBase> ctor)
    {
        Behavior.NpcBehaviorFactory.Register(type, ctor);
    }

    internal static NpcModConfig? GetConfigInternal()
    {
        return _instance?.Config;
    }

    internal static bool IsNpcEnabledEffective(string key) =>
        _instance?.IsNpcEnabledEffective(key) ?? false;

    internal static bool TryGetJsonEnabledOverride(string key, out bool enabled)
    {
        if (_instance != null) return _instance.TryGetJsonEnabledOverride(key, out enabled);
        enabled = false;
        return false;
    }
}
