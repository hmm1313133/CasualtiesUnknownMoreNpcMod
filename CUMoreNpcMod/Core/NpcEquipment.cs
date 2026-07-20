using System;
using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC装备系统（v0.4 重构）：按阵营 + 层深（biomeDepth）规则随机分配装备。
///
/// - 数据源：游戏原生 ItemLootPool.AllItemsFromPool（medical/drug/utility 等分类，
///   安全 API，分类缺失返回 null；禁用 RandomFromPool——缺分类会抛 KeyNotFoundException）
/// - Hostile（Raider 类）：武器按层深阶梯（0-1层无枪 / 2层40% makeshiftrifle·pistol /
///   3层70% pistol·shotgun / 4+层100% rifle·shotgun），耐久度浅层0.3-0.7深层0.6-1.0，
///   深层 25% 概率携带 drug 池物品
/// - Friendly（Companion 类）：medical 池 2-3 件保底≥1 bandage，50% 一件 utility
/// - Neutral：30% 一件 utility + 30% 一件 medical
/// - 所有 NPC 保底攀爬爪（移动系统依赖）
/// - 实例化前先 Resources.Load 试存在（Utils.Create 内部 Load 失败会抛异常），失败静默跳过
///
/// 扩展接口（RegisterEquipPool/AddToEquipPool，按 BehaviorType）保留：
/// 自定义条目在阵营规则之后按权重追加掷骰。
/// </summary>
public static class NpcEquipment
{
    // ─── 装备表定义 ───

    /// <summary>
    /// 装备槽位类型
    /// </summary>
    public enum Slot
    {
        Head,       // 头部穿戴
        Body,       // 躯干穿戴
        Legs,       // 腿部穿戴
        Feet,       // 脚部穿戴
        Hands,      // 手部穿戴
        Weapon,     // 手持武器（slot 0）
        Utility,    // 手持工具/消耗品（slot 1或2）
        Passive,    // 被动装备（如攀爬爪）
    }

    /// <summary>
    /// 单个装备条目
    /// </summary>
    public readonly struct EquipEntry
    {
        public readonly string ItemId;      // Resources.Load用的物品id
        public readonly Slot Slot;
        public readonly float Weight;       // 随机权重

        public EquipEntry(string itemId, Slot slot, float weight = 1f)
        {
            ItemId = itemId;
            Slot = slot;
            Weight = weight;
        }
    }

    // 扩展装备池（默认空，供其他Mod/配置注册；按 BehaviorType 追加掷骰）
    private static readonly Dictionary<NpcBehaviorType, List<EquipEntry>> _equipPools = new();

    private static readonly System.Random _rng = new();

    // ─── 装备分配 ───

    /// <summary>
    /// 为NPC随机分配装备。
    /// 在NpcController.InitInternal中、Body状态重置后调用。
    /// </summary>
    public static void EquipRandom(Body body, NpcDefinition def)
    {
        if (body == null) return;

        var depth = GetBiomeDepth();

        switch (def.Faction)
        {
            case NpcFaction.Hostile:
                EquipHostile(body, depth);
                break;
            case NpcFaction.Friendly:
                EquipFriendly(body);
                break;
            default:
                EquipNeutral(body);
                break;
        }

        // 扩展池追加（保持旧 API 兼容）
        if (_equipPools.TryGetValue(def.Behavior, out var pool))
        {
            foreach (var entry in pool)
            {
                if ((float)_rng.NextDouble() < entry.Weight)
                    TryEquip(body, entry.ItemId, entry.Slot);
            }
        }

        // 确保至少有攀爬爪（移动系统依赖）
        if (!body.HasWearable("climbingclaws"))
            TryEquip(body, "climbingclaws", Slot.Passive);
    }

    // ─── 阵营规则 ───

    /// <summary>
    /// Hostile（Raider 类）：武器按层深阶梯 + 深层 drug 池。
    /// </summary>
    private static void EquipHostile(Body body, int depth)
    {
        // 武器阶梯（设计文档 §2.3）
        string[]? weaponPool = null;
        var weaponChance = 0f;
        switch (depth)
        {
            case <= 1:
                break; // 无枪，留空
            case 2:
                weaponPool = new[] { "makeshiftrifle", "pistol" };
                weaponChance = 0.4f;
                break;
            case 3:
                weaponPool = new[] { "pistol", "shotgun" };
                weaponChance = 0.7f;
                break;
            default: // 4+
                weaponPool = new[] { "rifle", "shotgun" };
                weaponChance = 1f;
                break;
        }

        // 耐久度随层浮动：浅层 0.3-0.7，深层 0.6-1.0
        // Item.condition 语义为 0..1（Item.cs:21/HandleDecay Clamp01），不可按百分数赋值
        var condition = depth <= 2
            ? 0.3f + (float)_rng.NextDouble() * 0.4f
            : 0.6f + (float)_rng.NextDouble() * 0.4f;

        if (weaponPool != null && (float)_rng.NextDouble() < weaponChance)
            TryEquip(body, weaponPool[_rng.Next(weaponPool.Length)], Slot.Weapon, condition);

        // 深层 25% 携带 drug 池物品
        if (depth >= 3 && (float)_rng.NextDouble() < 0.25f)
            TryEquipFromPool(body, "drug", Slot.Utility);
    }

    /// <summary>
    /// Friendly（Companion 类）：medical 2-3 件保底≥1 bandage，50% 一件 utility。
    /// </summary>
    private static void EquipFriendly(Body body)
    {
        // 保底 1 绷带
        TryEquip(body, "bandage", Slot.Utility);

        // medical 池再补 1-2 件
        var extra = _rng.Next(1, 3); // 1~2
        for (var i = 0; i < extra; i++)
            TryEquipFromPool(body, "medical", Slot.Utility);

        // 50% 一件 utility
        if ((float)_rng.NextDouble() < 0.5f)
            TryEquipFromPool(body, "utility", Slot.Utility);
    }

    /// <summary>
    /// Neutral：轻装。30% 一件 utility + 30% 一件 medical。
    /// </summary>
    private static void EquipNeutral(Body body)
    {
        if ((float)_rng.NextDouble() < 0.3f)
            TryEquipFromPool(body, "utility", Slot.Utility);
        if ((float)_rng.NextDouble() < 0.3f)
            TryEquipFromPool(body, "medical", Slot.Utility);
    }

    // ─── 工具方法 ───

    private static int GetBiomeDepth()
    {
        try { return WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : 0; }
        catch { return 0; }
    }

    /// <summary>
    /// 从 ItemLootPool 分类随机取一件装备。pool 未初始化/分类缺失/抽取失败均静默跳过。
    /// </summary>
    private static void TryEquipFromPool(Body body, string category, Slot slot)
    {
        try
        {
            if (ItemLootPool.pool == null)
                return;

            var items = ItemLootPool.AllItemsFromPool(category);
            if (items == null || items.Count == 0)
                return;

            var (id, _) = items[_rng.Next(items.Count)];
            TryEquip(body, id, slot);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcEquipment] TryEquipFromPool(\"{category}\") failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 尝试装备一个物品到指定槽位。先 Resources.Load 试存在再实例化，失败静默跳过。
    /// condition 为 0..1 耐久（Item.condition 语义）。
    /// </summary>
    private static void TryEquip(Body body, string itemId, Slot slot, float condition = 1f)
    {
        try
        {
            var prefab = Resources.Load(itemId);
            if (prefab == null)
            {
                Plugin.Log.LogWarning($"[NpcEquipment] Resources.Load(\"{itemId}\") returned null");
                return;
            }

            var item = UnityEngine.Object.Instantiate(prefab, body.transform.position, Quaternion.identity) as GameObject;
            if (item == null) return;
            var itemComp = item.GetComponent<Item>();
            if (itemComp == null) return;
            itemComp.condition = condition;

            switch (slot)
            {
                case Slot.Passive:
                case Slot.Head:
                case Slot.Body:
                case Slot.Legs:
                case Slot.Feet:
                case Slot.Hands:
                    // 穿戴型装备
                    body.WearWearable(itemComp);
                    break;

                case Slot.Weapon:
                    // 手持武器 -> slot 0
                    body.PickUpItem(itemComp, 0, force: true);
                    break;

                case Slot.Utility:
                    // 工具 -> slot 1 或 2
                    if (!body.HoldingItem(1))
                        body.PickUpItem(itemComp, 1, force: true);
                    else if (!body.HoldingItem(2))
                        body.PickUpItem(itemComp, 2, force: true);
                    else
                        body.AutoPickUpItem(itemComp);
                    break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcEquipment] Failed to equip \"{itemId}\": {ex.Message}");
        }
    }

    // ─── 扩展接口 ───

    /// <summary>
    /// 注册自定义装备池（供其他Mod或配置扩展）。
    /// 条目在阵营规则之后按权重追加掷骰。
    /// </summary>
    public static void RegisterEquipPool(NpcBehaviorType behavior, List<EquipEntry> entries)
    {
        _equipPools[behavior] = entries;
    }

    /// <summary>
    /// 向现有装备池添加条目。
    /// </summary>
    public static void AddToEquipPool(NpcBehaviorType behavior, EquipEntry entry)
    {
        if (!_equipPools.ContainsKey(behavior))
            _equipPools[behavior] = new List<EquipEntry>();
        _equipPools[behavior].Add(entry);
    }
}
