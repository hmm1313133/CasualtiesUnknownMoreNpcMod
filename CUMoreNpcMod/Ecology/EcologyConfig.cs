using System;
using BepInEx.Configuration;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

public enum EcologyDifficulty
{
    Symbiosis,
    Wild,
    HuntingGround,
    Abyss,
    Custom
}

public sealed class EcologyConfig
{
    public EcologyConfig(ConfigFile config)
    {
        Enabled = config.Bind("EcologyGeneral", "Enabled", true,
            "启用新的 NPC 生态与稳态刷新系统。关闭时不进行自动生成。调试命令仍可使用。");
        Difficulty = config.Bind("EcologyGeneral", "Difficulty", EcologyDifficulty.Wild,
            "NPC 生态难度：共生、荒野、猎场、深渊或自定义。");
        Seed = config.Bind("EcologyGeneral", "Seed", 0,
            "生态随机种子。0 表示每局生成随机种子。");

        CustomBaseTarget = config.Bind("RaiderPopulation", "CustomBaseTarget", 6,
            "自定义难度第 1 层 Raider 目标人口。");
        CustomHardCap = config.Bind("RaiderPopulation", "CustomHardCap", 16,
            "自定义难度下 Raider 与 Companion 的全局活体硬上限。");
        CustomMaintenanceInterval = config.Bind("Maintenance", "CustomIntervalSeconds", 25f,
            "自定义难度的 Raider 维护基准间隔。");
        MaintenanceJitter = config.Bind("Maintenance", "IntervalJitter", 0.25f,
            "维护间隔随机抖动比例，范围 0-0.5。");
        MaintenanceBatchLimit = config.Bind("Maintenance", "BatchLimit", 2,
            "每轮最多补充的 Raider 数量。");
        RecycleDistance = config.Bind("Maintenance", "RecycleDistance", 150f,
            "Raider 距所有玩家超过此距离后可进入游离计时。");
        RecycleUnobservedSeconds = config.Bind("Maintenance", "RecycleUnobservedSeconds", 60f,
            "Raider 连续远离且未被观察多久后允许生态回收。");
        CustomLandingGrace = config.Bind("Lifecycle", "CustomLandingGraceSeconds", 90f,
            "自定义难度首层铺设后的适应期。");
        LayerGraceSeconds = config.Bind("Lifecycle", "LayerGraceSeconds", 60f,
            "进入新层并完成深层觉醒铺设后的锁定时间。");
    }

    public ConfigEntry<bool> Enabled { get; }
    public ConfigEntry<EcologyDifficulty> Difficulty { get; }
    public ConfigEntry<int> Seed { get; }
    public ConfigEntry<int> CustomBaseTarget { get; }
    public ConfigEntry<int> CustomHardCap { get; }
    public ConfigEntry<float> CustomMaintenanceInterval { get; }
    public ConfigEntry<float> MaintenanceJitter { get; }
    public ConfigEntry<int> MaintenanceBatchLimit { get; }
    public ConfigEntry<float> RecycleDistance { get; }
    public ConfigEntry<float> RecycleUnobservedSeconds { get; }
    public ConfigEntry<float> CustomLandingGrace { get; }
    public ConfigEntry<float> LayerGraceSeconds { get; }

    public EcologyConfigSnapshot Capture()
    {
        var difficulty = Difficulty.Value;
        var baseTarget = difficulty switch
        {
            EcologyDifficulty.Symbiosis => 4,
            EcologyDifficulty.Wild => 6,
            EcologyDifficulty.HuntingGround => 8,
            EcologyDifficulty.Abyss => 10,
            _ => Mathf.Clamp(CustomBaseTarget.Value, 0, 100)
        };
        var hardCap = difficulty switch
        {
            EcologyDifficulty.Symbiosis => 12,
            EcologyDifficulty.Wild => 16,
            EcologyDifficulty.HuntingGround => 20,
            EcologyDifficulty.Abyss => 26,
            _ => Mathf.Clamp(CustomHardCap.Value, 0, 100)
        };
        var interval = difficulty switch
        {
            EcologyDifficulty.Symbiosis => 40f,
            EcologyDifficulty.Wild => 25f,
            EcologyDifficulty.HuntingGround => 15f,
            EcologyDifficulty.Abyss => 10f,
            _ => Mathf.Clamp(CustomMaintenanceInterval.Value, 1f, 600f)
        };
        var landingGrace = difficulty switch
        {
            EcologyDifficulty.Symbiosis => 120f,
            EcologyDifficulty.Wild => 90f,
            EcologyDifficulty.HuntingGround => 75f,
            EcologyDifficulty.Abyss => 60f,
            _ => Mathf.Clamp(CustomLandingGrace.Value, 0f, 1800f)
        };

        return new EcologyConfigSnapshot(
            difficulty,
            baseTarget,
            hardCap,
            interval,
            Mathf.Clamp(MaintenanceJitter.Value, 0f, 0.5f),
            Mathf.Clamp(MaintenanceBatchLimit.Value, 1, 10),
            Mathf.Max(20f, RecycleDistance.Value),
            Mathf.Max(5f, RecycleUnobservedSeconds.Value),
            landingGrace,
            Mathf.Max(0f, LayerGraceSeconds.Value));
    }
}

public sealed class EcologyConfigSnapshot
{
    private static readonly float[] DepthFactors = { 1f, 1.2f, 1.45f, 1.75f, 2.1f };

    public EcologyConfigSnapshot(
        EcologyDifficulty difficulty,
        int baseRaiderTarget,
        int hardCap,
        float maintenanceInterval,
        float maintenanceJitter,
        int maintenanceBatchLimit,
        float recycleDistance,
        float recycleUnobservedSeconds,
        float landingGraceSeconds,
        float layerGraceSeconds)
    {
        Difficulty = difficulty;
        BaseRaiderTarget = baseRaiderTarget;
        HardCap = hardCap;
        MaintenanceInterval = maintenanceInterval;
        MaintenanceJitter = maintenanceJitter;
        MaintenanceBatchLimit = maintenanceBatchLimit;
        RecycleDistance = recycleDistance;
        RecycleUnobservedSeconds = recycleUnobservedSeconds;
        LandingGraceSeconds = landingGraceSeconds;
        LayerGraceSeconds = layerGraceSeconds;
    }

    public EcologyDifficulty Difficulty { get; }
    public int BaseRaiderTarget { get; }
    public int HardCap { get; }
    public float MaintenanceInterval { get; }
    public float MaintenanceJitter { get; }
    public int MaintenanceBatchLimit { get; }
    public float RecycleDistance { get; }
    public float RecycleUnobservedSeconds { get; }
    public float LandingGraceSeconds { get; }
    public float LayerGraceSeconds { get; }

    public int CalculateRaiderTarget(int layer, int playerCount, int companionCount)
    {
        var depthIndex = Mathf.Clamp(layer - 1, 0, DepthFactors.Length - 1);
        var multiplayerFactor = Mathf.Min(2f, 1f + 0.3f * Mathf.Max(0, playerCount - 1));
        var target = Mathf.RoundToInt(BaseRaiderTarget * DepthFactors[depthIndex] * multiplayerFactor);
        return Mathf.Clamp(target, 0, Mathf.Max(0, HardCap - companionCount));
    }
}
