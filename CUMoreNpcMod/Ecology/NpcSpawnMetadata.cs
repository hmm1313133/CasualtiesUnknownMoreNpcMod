using System;

namespace CUMoreNpcMod.Ecology;

public enum PopulationLedgerKind
{
    Raider,
    Companion,
    Corpse,
    Debug
}

public enum SpawnReason
{
    WorldSeed,
    Maintenance,
    BloodScent,
    HuntWave,
    Retaliation,
    Rescue,
    CompanionEncounter,
    DeepAwakening,
    Debug,
    Legacy,
    /// <summary>读档恢复（save/continue）：NPC 从 Mod 侧存档重建。</summary>
    SaveRestore
}

public enum RecyclePolicy
{
    AllowWhenUnobserved,
    Never
}

/// <summary>权威端持有的 NPC 生态来源信息。</summary>
public sealed class NpcSpawnMetadata
{
    public NpcSpawnMetadata(
        Guid spawnId,
        string npcKey,
        PopulationLedgerKind ledger,
        SpawnReason reason,
        int worldGenerationId,
        int layerId,
        RecyclePolicy recyclePolicy,
        float spawnedAt,
        Guid? companionId = null,
        string? ownerPlayerId = null)
    {
        SpawnId = spawnId;
        NpcKey = npcKey;
        Ledger = ledger;
        Reason = reason;
        WorldGenerationId = worldGenerationId;
        LayerId = layerId;
        RecyclePolicy = recyclePolicy;
        SpawnedAt = spawnedAt;
        CompanionId = companionId;
        OwnerPlayerId = ownerPlayerId;
    }

    public Guid SpawnId { get; }
    public string NpcKey { get; }
    public PopulationLedgerKind Ledger { get; }
    public SpawnReason Reason { get; }
    public int WorldGenerationId { get; }
    public int LayerId { get; }
    public RecyclePolicy RecyclePolicy { get; }
    public float SpawnedAt { get; }
    public Guid? CompanionId { get; internal set; }
    public string? OwnerPlayerId { get; internal set; }

    public static NpcSpawnMetadata Create(
        string npcKey,
        PopulationLedgerKind ledger,
        SpawnReason reason,
        int worldGenerationId,
        int layerId,
        float spawnedAt)
    {
        var recyclePolicy = ledger == PopulationLedgerKind.Raider
            ? RecyclePolicy.AllowWhenUnobserved
            : RecyclePolicy.Never;
        return new NpcSpawnMetadata(
            Guid.NewGuid(), npcKey, ledger, reason, worldGenerationId, layerId, recyclePolicy, spawnedAt);
    }

    public static NpcSpawnMetadata Create(string npcKey, SpawnReason reason, int worldGenerationId, int layerId, float spawnedAt)
    {
        var ledger = string.Equals(npcKey, "raider", StringComparison.OrdinalIgnoreCase)
            ? PopulationLedgerKind.Raider
            : string.Equals(npcKey, "companion", StringComparison.OrdinalIgnoreCase)
                ? PopulationLedgerKind.Companion
                : PopulationLedgerKind.Debug;
        return Create(npcKey, ledger, reason, worldGenerationId, layerId, spawnedAt);
    }

    public static NpcSpawnMetadata CreateCompanion(
        string npcKey,
        SpawnReason reason,
        int worldGenerationId,
        int layerId,
        float spawnedAt,
        Guid companionId,
        string ownerPlayerId) =>
        new(Guid.NewGuid(), npcKey, PopulationLedgerKind.Companion, reason,
            worldGenerationId, layerId, RecyclePolicy.Never, spawnedAt, companionId, ownerPlayerId);

    public static NpcSpawnMetadata CreateLegacy(string npcKey, int layerId, float spawnedAt) =>
        Create(npcKey, SpawnReason.Legacy, 0, layerId, spawnedAt);
}
