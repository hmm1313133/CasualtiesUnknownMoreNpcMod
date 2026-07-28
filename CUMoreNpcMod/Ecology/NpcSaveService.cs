using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using Newtonsoft.Json;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

/// <summary>
/// NPC 存档服务：补齐游戏原生 SaveSystem 只序列化玩家、不保存任何 NPC 的缺口，
/// 兼容 save/continue（存档加载）机制。
///
/// 生命周期与原生存档 save.sv 对齐（一次性继续语义）：
/// - SaveSystem.SaveGame Postfix → 捕获全部存活 NPC 写入 save.npcs.sv（gzip + JSON，UTF-8）；
/// - SaveSystem.TryLoadGame Postfix → 原生存档被成功消费（save.sv 已删除）后，
///   读取 save.npcs.sv 到内存并删除文件（读档失败/新开局时保留，不消费）；
/// - EcologyRuntime.OnWorldReady → 世界重建完成后从内存快照重建 NPC。
///
/// 世界在读档时是重新随机生成的（游戏无存世界种子），因此存档坐标只做参考：
/// 伙伴直接落在归属玩家附近（同跨层恢复），其他 NPC 先尝试原坐标附近可站立点，
/// 失败则按生态隐藏位重新放置。身体/肢体/技能/皮肤/装备/伙伴情感全部还原。
/// </summary>
public static class NpcSaveService
{
    private const int CurrentVersion = 1;

    private static NpcSaveData? _pendingRestore;

    /// <summary>是否有待恢复的读档快照（世界就绪后消费一次）。</summary>
    public static bool HasPendingRestore => _pendingRestore != null;

    private static string SavePath =>
        Path.Combine(Application.persistentDataPath ?? ".", "save.npcs.sv");

    private static string GameSavePath =>
        Path.Combine(Application.persistentDataPath ?? ".", "save.sv");

    // ─── 保存（SaveSystem.SaveGame Postfix 调用） ───

    public static void CaptureAndSave()
    {
        try
        {
            // 联机（KrokMP 网络会话）不写单机存档，也不触碰已有文件
            if (NpcKrokMpCompat.Available && NpcKrokMpCompat.IsNetworkRunning) return;

            var data = new NpcSaveData { Version = CurrentVersion };
            for (var i = 0; i < NpcController.Instances.Count; i++)
            {
                var npc = NpcController.Instances[i];
                if (npc == null || !npc.IsAlive || npc.Body == null) continue;
                var saved = SavedNpc.Capture(npc);
                if (saved != null) data.Npcs.Add(saved);
            }

            var json = JsonConvert.SerializeObject(data, Formatting.None);
            File.WriteAllBytes(SavePath, Zip(json));
            Plugin.Log.LogInfo($"[NpcSave] Saved {data.Npcs.Count} NPCs to {SavePath}.");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcSave] CaptureAndSave failed: {ex.Message}");
        }
    }

    // ─── 读档消费（SaveSystem.TryLoadGame Postfix 调用） ───

    public static void OnGameLoaded()
    {
        try
        {
            // 非读档开局（loadedRun=false）或读档失败（save.sv 未被消费）时不触碰 NPC 存档。
            // 原生 TryLoadGame 成功后必然删除 save.sv，以此作为"读档成功"信号。
            if (!SaveSystem.loadedRun || File.Exists(GameSavePath)) return;
            if (!File.Exists(SavePath)) return;

            var json = Unzip(File.ReadAllBytes(SavePath));
            var data = JsonConvert.DeserializeObject<NpcSaveData>(json);
            File.Delete(SavePath);

            if (data == null)
            {
                Plugin.Log.LogWarning("[NpcSave] Save file parsed to null; NPC restore skipped.");
                return;
            }
            if (data.Version > CurrentVersion)
                Plugin.Log.LogWarning($"[NpcSave] Save version {data.Version} newer than supported {CurrentVersion}; attempting restore anyway.");

            _pendingRestore = data;
            Plugin.Log.LogInfo($"[NpcSave] Loaded {data.Npcs.Count} NPC snapshots; will restore when world is ready.");
        }
        catch (Exception ex)
        {
            _pendingRestore = null;
            Plugin.Log.LogWarning($"[NpcSave] OnGameLoaded failed: {ex.Message}");
        }
    }

    // ─── 世界就绪恢复（EcologyRuntime.OnWorldReady 调用） ───

    public static void TryRestorePendingSave(int worldGenerationId, int layerId)
    {
        var data = _pendingRestore;
        if (data == null) return;
        _pendingRestore = null;

        if (NpcKrokMpCompat.Available && NpcKrokMpCompat.IsNetworkRunning)
        {
            Plugin.Log.LogInfo("[NpcSave] Network session active; NPC save restore skipped.");
            return;
        }
        if (!NpcKrokMpCompat.IsSpawnAuthority() || !NpcFrameworkApi.IsInitialized) return;

        var config = NpcFrameworkApi.GetConfigInternal();
        var hardCap = config != null ? Math.Max(0, config.MaxConcurrentNpcs.Value) : int.MaxValue;

        var restored = 0;
        for (var i = 0; i < data.Npcs.Count; i++)
        {
            if (NpcController.LiveCount >= hardCap)
            {
                Plugin.Log.LogInfo($"[NpcSave] Hard cap {hardCap} reached; remaining {data.Npcs.Count - i} saved NPCs dropped.");
                break;
            }
            try
            {
                if (RestoreOne(data.Npcs[i], worldGenerationId, layerId)) restored++;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[NpcSave] Restore failed for '{data.Npcs[i].NpcKey}': {ex.Message}");
            }
        }
        Plugin.Log.LogInfo($"[NpcSave] Restore complete: {restored}/{data.Npcs.Count} NPCs restored (layer={layerId}).");
    }

    private static bool RestoreOne(SavedNpc saved, int worldGenerationId, int layerId)
    {
        var def = FindDefinition(saved.NpcKey);
        if (def == null)
        {
            Plugin.Log.LogWarning($"[NpcSave] Definition not found: {saved.NpcKey}; skipped.");
            return false;
        }
        if (!NpcFrameworkApi.IsNpcEnabledEffective(def.Key))
        {
            Plugin.Log.LogInfo($"[NpcSave] NPC type '{def.Key}' disabled in config; skipped.");
            return false;
        }

        var isCompanion = saved.CompanionId.HasValue;
        Vector2 pos;
        if (isCompanion)
        {
            // 伙伴落在归属玩家附近（单机读档时唯一在线玩家即归属者，与跨层恢复同策略）
            var owner = PlayerCamera.main != null ? PlayerCamera.main.body : null;
            if (owner == null)
            {
                Plugin.Log.LogWarning("[NpcSave] No player body for companion restore; skipped.");
                return false;
            }
            var near = SpawnPlacementService.FindNearPlayer(
                new SpawnPlacementRequest(SpawnReason.SaveRestore, 3f, 9f,
                    requireHidden: false, requireRegion: true, candidateCount: 40, standableSearchRadius: 8),
                owner);
            var fallback = near.Success ? near : SpawnPlacementService.FindAutomatic(
                new SpawnPlacementRequest(SpawnReason.SaveRestore, 5f, 20f,
                    requireHidden: false, requireRegion: true, candidateCount: 40, standableSearchRadius: 8));
            if (!fallback.Success)
            {
                Plugin.Log.LogWarning($"[NpcSave] Companion placement failed: {fallback.Failure}; skipped.");
                return false;
            }
            pos = fallback.Position;
        }
        else
        {
            // 读档后世界重新随机生成，原坐标仅作参考：先试原坐标附近可站立点，失败则隐藏位重放
            var exact = SpawnPlacementService.ValidateExplicit(saved.Position, 6);
            if (exact.Success)
            {
                pos = exact.Position;
            }
            else
            {
                var auto = SpawnPlacementService.FindAutomatic(
                    new SpawnPlacementRequest(SpawnReason.SaveRestore, 15f, 70f,
                        requireHidden: true, requireRegion: true, candidateCount: 40, standableSearchRadius: 8));
                if (!auto.Success)
                {
                    Plugin.Log.LogWarning($"[NpcSave] Placement failed for '{saved.NpcKey}': {auto.Failure}; skipped.");
                    return false;
                }
                pos = auto.Position;
            }
        }

        NpcSpawnMetadata metadata;
        if (isCompanion)
        {
            metadata = NpcSpawnMetadata.CreateCompanion(
                def.Key, SpawnReason.SaveRestore, worldGenerationId, layerId,
                Time.realtimeSinceStartup, saved.CompanionId!.Value, saved.OwnerPlayerId ?? string.Empty);
            // 无归属记录时置空，让 CompanionOwnerResolver 在生成事件中重新解析最近玩家
            if (string.IsNullOrEmpty(saved.OwnerPlayerId)) metadata.OwnerPlayerId = null;
        }
        else
        {
            metadata = NpcSpawnMetadata.Create(
                def.Key, SpawnReason.SaveRestore, worldGenerationId, layerId, Time.realtimeSinceStartup);
        }

        var options = new NpcCreateOptions
        {
            SkinName = saved.SkinName,
            VoiceType = saved.VoiceType,
            Strength = saved.Strength,
            Resistance = saved.Resistance,
            Intelligence = saved.Intelligence,
            SkipRandomEquipment = true, // 装备按存档精确还原
        };

        var ctrl = NpcController.Create(def, pos, metadata, options);
        if (ctrl == null) return false;

        saved.ApplyStateTo(ctrl);
        RestoreEquipment(ctrl.Body, saved.Items);
        Plugin.Log.LogInfo($"[NpcSave] Restored '{def.Key}' at {pos}.");
        return true;
    }

    // ─── 装备还原（算法镜像原生 SaveSystem.TryLoadGame 的物品恢复顺序） ───

    private static void RestoreEquipment(Body? body, List<SavedNpcItem> items)
    {
        if (body == null || items.Count == 0) return;
        foreach (var saved in items)
        {
            try
            {
                if (string.IsNullOrEmpty(saved.Id) || Resources.Load(saved.Id) == null) continue;
                var go = UnityEngine.Object.Instantiate(
                    Resources.Load(saved.Id), body.transform.position, Quaternion.identity) as GameObject;
                var item = go != null ? go.GetComponent<Item>() : null;
                if (item == null)
                {
                    if (go != null) UnityEngine.Object.Destroy(go);
                    continue;
                }

                item.condition = saved.Condition;
                item.favourited = saved.Favourited;
                var gun = go!.GetComponent<GunScript>();
                if (gun != null)
                {
                    if (saved.RoundsInMag.HasValue) gun.roundsInMag = saved.RoundsInMag.Value;
                    if (saved.RoundInChamber.HasValue)
                        gun.roundInChamber = (GunScript.RoundInChamber)saved.RoundInChamber.Value;
                }

                if (saved.Slot >= 0)
                {
                    if (body.HoldingItem(saved.Slot))
                    {
                        // 槽位已被容器物品占用：本条为其内容物，装入容器
                        var container = body.GetItem(saved.Slot) != null
                            ? body.GetItem(saved.Slot).GetComponent<Container>()
                            : null;
                        if (container != null) container.LoadItem(item);
                        else UnityEngine.Object.Destroy(go);
                    }
                    else
                    {
                        body.PickUpItem(item, saved.Slot, force: true);
                    }
                }
                else
                {
                    var worn = body.GetWearableBySlotID(saved.WearSlot);
                    if (worn != null)
                    {
                        var container = worn.GetComponent<Container>();
                        if (container != null) container.LoadItem(item);
                        else UnityEngine.Object.Destroy(go);
                    }
                    else
                    {
                        body.WearWearable(item);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[NpcSave] Restore item '{saved.Id}' failed: {ex.Message}");
            }
        }
    }

    private static NpcDefinition? FindDefinition(string key)
    {
        foreach (var d in NpcFrameworkApi.Catalog)
            if (d.Key == key) return d;
        return null;
    }

    // ─── gzip（UTF-8，兼容自定义名等非 ASCII 内容；原生 Zip 用 ASCII 会损坏中文名） ───

    private static byte[] Zip(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal))
        using (var writer = new StreamWriter(gz, new UTF8Encoding(false)))
            writer.Write(text);
        return ms.ToArray();
    }

    private static string Unzip(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

/// <summary>NPC 存档文件根对象。</summary>
public sealed class NpcSaveData
{
    public int Version { get; set; } = 1;
    public List<SavedNpc> Npcs { get; set; } = new();
}

/// <summary>单个 NPC 的存档快照（通用 + 伙伴扩展字段）。</summary>
public sealed class SavedNpc
{
    public string NpcKey { get; set; } = string.Empty;
    public float PosX { get; set; }
    public float PosY { get; set; }
    public string? SkinName { get; set; }
    public int VoiceType { get; set; }
    public int Strength { get; set; } = 1;
    public int Resistance { get; set; } = 1;
    public int Intelligence { get; set; } = 1;
    public int ReserveMags { get; set; }
    public bool OutOfAmmo { get; set; }

    // ─── 伙伴扩展（非伙伴为空/默认值） ───
    public Guid? CompanionId { get; set; }
    public string? OwnerPlayerId { get; set; }
    public string? CustomName { get; set; }
    public bool IsHolding { get; set; }
    public int Affection { get; set; }
    public float Mood { get; set; } = 20f;
    public float Trauma { get; set; }
    public bool IsMindwiped { get; set; }
    public bool FirstKillDone { get; set; }
    public bool FarewellDone { get; set; }

    public BodyStateSnapshot BodyState { get; set; } = new();
    public LimbStateSnapshot[] Limbs { get; set; } = Array.Empty<LimbStateSnapshot>();
    public List<SavedNpcItem> Items { get; set; } = new();

    [JsonIgnore]
    public Vector2 Position => new(PosX, PosY);

    public static SavedNpc? Capture(NpcController npc)
    {
        var body = npc.Body;
        if (body == null) return null;

        var limbs = body.limbs ?? Array.Empty<Limb>();
        var limbStates = new LimbStateSnapshot[limbs.Length];
        for (var i = 0; i < limbs.Length; i++)
            limbStates[i] = LimbStateSnapshot.Capture(limbs[i]);

        var (reserveMags, outOfAmmo) = npc.Behavior != null
            ? npc.Behavior.CaptureAmmoState()
            : (0, false);

        var saved = new SavedNpc
        {
            NpcKey = npc.Definition.Key,
            PosX = body.transform.position.x,
            PosY = body.transform.position.y,
            SkinName = npc.SkinName,
            VoiceType = body.charType,
            Strength = body.skills?.STR ?? 1,
            Resistance = body.skills?.RES ?? 1,
            Intelligence = body.skills?.INT ?? 1,
            ReserveMags = reserveMags,
            OutOfAmmo = outOfAmmo,
            BodyState = BodyStateSnapshot.Capture(body),
            Limbs = limbStates,
            Items = CaptureItems(body),
        };

        if (npc.Behavior is CompanionBehavior behavior)
        {
            // 确保归属与 CompanionId 已分配（未分配时按最近玩家解析）
            CompanionOwnerResolver.TryAssignNearestOwner(npc);
            saved.CompanionId = npc.Metadata.CompanionId;
            saved.OwnerPlayerId = npc.Metadata.OwnerPlayerId;
            saved.CustomName = npc.Metadata.CompanionId.HasValue
                && CompanionNameStore.TryGet(npc.Metadata.CompanionId.Value, out var cn) ? cn : null;
            saved.IsHolding = behavior.IsHolding;
            saved.Affection = behavior.Affection;
            var emotion = behavior.Emotion.Capture();
            saved.Mood = emotion.Mood;
            saved.Trauma = emotion.Trauma;
            saved.IsMindwiped = emotion.IsMindwiped;
            saved.FirstKillDone = emotion.FirstKillDone;
            saved.FarewellDone = behavior.FarewellDone;
        }
        return saved;
    }

    /// <summary>还原身体/肢体/伙伴行为状态（技能与皮肤已在 Create 时经 NpcCreateOptions 应用）。</summary>
    public void ApplyStateTo(NpcController ctrl)
    {
        var body = ctrl.Body;
        if (body == null) return;

        BodyState.ApplyTo(body);
        if (body.limbs != null && body.limbs.Length == Limbs.Length)
            for (var i = 0; i < Limbs.Length; i++)
                Limbs[i].ApplyTo(body.limbs[i]);

        ctrl.Behavior?.RestoreAmmoState(ReserveMags, OutOfAmmo);

        if (ctrl.Behavior is CompanionBehavior behavior)
        {
            behavior.RestoreStableState(IsHolding, Affection, new EmotionSnapshot
            {
                Mood = Mood,
                Trauma = Trauma,
                IsMindwiped = IsMindwiped,
                FirstKillDone = FirstKillDone,
            }, FarewellDone);

            if (CustomName != null && CompanionId.HasValue)
            {
                CompanionNameStore.Set(CompanionId.Value, CustomName);
                ctrl.SyncNetworkName();
            }
        }
    }

    /// <summary>
    /// 扁平化捕获手持/穿戴物品（容器内容物紧随其后、与父同槽位，同原生 SaveSystem.SaveGame）。
    /// </summary>
    private static List<SavedNpcItem> CaptureItems(Body body)
    {
        var list = new List<SavedNpcItem>();
        for (var i = 0; i < body.slots.Length; i++)
        {
            if (!body.HoldingItem(i)) continue;
            var item = body.GetItem(i);
            if (item == null) continue;
            list.Add(SavedNpcItem.Capture(item, i, null));
            if (item.GetComponent<Container>() == null) continue;
            foreach (Transform child in item.transform)
                if (child.TryGetComponent<Item>(out var childItem))
                    list.Add(SavedNpcItem.Capture(childItem, i, null));
        }
        foreach (var wearable in body.GetAllWearables())
        {
            var wearSlot = wearable.Stats != null ? wearable.Stats.wearSlotId : null;
            list.Add(SavedNpcItem.Capture(wearable, -1, wearSlot));
            if (wearable.GetComponent<Container>() == null) continue;
            foreach (Transform child in wearable.transform)
                if (child.TryGetComponent<Item>(out var childItem))
                    list.Add(SavedNpcItem.Capture(childItem, -1, wearSlot));
        }
        return list;
    }
}

/// <summary>单个物品条目（slot >= 0 手持槽；slot == -1 穿戴，wearSlot 为穿戴槽 id）。</summary>
public sealed class SavedNpcItem
{
    public string Id { get; set; } = string.Empty;
    public float Condition { get; set; } = 1f;
    public bool Favourited { get; set; }
    public int Slot { get; set; }
    public string? WearSlot { get; set; }
    public int? RoundsInMag { get; set; }
    public int? RoundInChamber { get; set; }

    public static SavedNpcItem Capture(Item item, int slot, string? wearSlot)
    {
        var saved = new SavedNpcItem
        {
            Id = item.id,
            Condition = item.condition,
            Favourited = item.favourited,
            Slot = slot,
            WearSlot = wearSlot,
        };
        var gun = item.GetComponent<GunScript>();
        if (gun != null)
        {
            saved.RoundsInMag = gun.roundsInMag;
            saved.RoundInChamber = (int)gun.roundInChamber;
        }
        return saved;
    }
}
