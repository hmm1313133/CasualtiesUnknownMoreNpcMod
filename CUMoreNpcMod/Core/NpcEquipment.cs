using System;
using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC装备系统（v0.4 重构）：按阵营 + 层深（biomeDepth）规则随机分配装备。
///
/// - 数据源：游戏原生 ItemLootPool.AllItemsFromPool（medical/drug/utility 等分类，
///   安全 API，分类缺失返回 null；禁用 RandomFromPool——缺分类会抛 KeyNotFoundException）
/// - Hostile（Raider 类）：武器、防护装备和耐久度均随 biomeDepth 提升；深层更高概率使用 rifle、riothelmet、traumarig，
///   并保留深层药品和医疗物资生成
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

        EquipBackpack(body, def.Faction);

        switch (def.Faction)
        {
            case NpcFaction.Hostile:
                EquipHostile(body, depth);
                break;
            case NpcFaction.Friendly:
                EquipFriendly(body, depth);
                break;
            default:
                EquipNeutral(body);
                break;
        }

        // 扩展池追加（保持旧 API 兼容）；前两层敌对 NPC 禁止任何武器绕过限制。
        if (_equipPools.TryGetValue(def.Behavior, out var pool))
        {
            foreach (var entry in pool)
            {
                if (def.Faction == NpcFaction.Hostile && depth <= 1 && entry.Slot == Slot.Weapon)
                    continue;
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
    /// Hostile（Raider 类）：层深同时影响武器、头部防护、躯干防护和装备耐久。
    /// 物品 ID 与游戏原生 Item.SetupItems 注册表一致：rifle/shotgun、riothelmet、traumarig 等。
    /// </summary>
    private static void EquipHostile(Body body, int depth)
    {
        // 前两层敌对 NPC 只保留近战，不生成任何枪械；第三层开始才逐步开放远程武器。
        string[] weaponPool;
        var weaponChance = 0f;
        switch (depth)
        {
            case <= 1:
                weaponPool = Array.Empty<string>();
                weaponChance = 0f;
                break;
            case 2:
                weaponPool = new[] { "pistol", "makeshiftrifle", "shotgun" };
                weaponChance = 0.55f;
                break;
            case 3:
                weaponPool = new[] { "pistol", "shotgun", "rifle" };
                weaponChance = 0.75f;
                break;
            default:
                weaponPool = new[] { "shotgun", "rifle", "rifle" };
                weaponChance = 0.95f;
                break;
        }

        var weaponCondition = RollCondition(depth);
        if ((float)_rng.NextDouble() < weaponChance)
            TryEquip(body, weaponPool[_rng.Next(weaponPool.Length)], Slot.Weapon, weaponCondition);

        // 头盔：深层从临时头盔/自行车头盔提升到防暴头盔。
        var helmet = depth switch
        {
            <= 0 => "makeshifthelmet",
            1 => (float)_rng.NextDouble() < 0.6f ? "makeshifthelmet" : "bikehelmet",
            2 => "bikehelmet",
            3 => (float)_rng.NextDouble() < 0.45f ? "riothelmet" : "bikehelmet",
            _ => "riothelmet"
        };
        var helmetChance = depth switch
        {
            <= 0 => 0.25f,
            1 => 0.45f,
            2 => 0.65f,
            3 => 0.8f,
            _ => 0.95f
        };
        if ((float)_rng.NextDouble() < helmetChance)
            TryEquip(body, helmet, Slot.Head, RollCondition(depth));

        // 躯干：中层加入 bellyarmor，深层使用更强的 carapace/traumarig。
        var bodyArmor = depth switch
        {
            <= 1 => "bellyarmor",
            2 => (float)_rng.NextDouble() < 0.55f ? "bellyarmor" : "carapace",
            3 => (float)_rng.NextDouble() < 0.5f ? "carapace" : "traumarig",
            _ => "traumarig"
        };
        var bodyArmorChance = depth switch
        {
            <= 0 => 0.15f,
            1 => 0.3f,
            2 => 0.55f,
            3 => 0.75f,
            _ => 0.9f
        };
        if ((float)_rng.NextDouble() < bodyArmorChance)
            TryEquip(body, bodyArmor, Slot.Body, RollCondition(depth));

        // Raider 有概率携带可用于自疗的标准医疗物资；治疗仍以实际背包物品为前提。
        if ((float)_rng.NextDouble() < 0.65f)
            TryEquip(body, "bandage", Slot.Utility);
        if (depth >= 2 && (float)_rng.NextDouble() < 0.2f)
            TryEquip(body, "splint", Slot.Utility);
        if (depth >= 3 && (float)_rng.NextDouble() < 0.15f)
            TryEquip(body, "saline", Slot.Utility);

        // 深层 25% 携带 drug 池物品
        if (depth >= 3 && (float)_rng.NextDouble() < 0.25f)
            TryEquipFromPool(body, "drug", Slot.Utility);
    }

    private static float RollCondition(int depth)
    {
        var min = depth switch
        {
            <= 0 => 0.3f,
            1 => 0.4f,
            2 => 0.5f,
            3 => 0.65f,
            _ => 0.78f
        };
        var max = depth switch
        {
            <= 0 => 0.55f,
            1 => 0.7f,
            2 => 0.8f,
            3 => 0.95f,
            _ => 1f
        };
        return min + (float)_rng.NextDouble() * (max - min);
    }

    /// <summary>
    /// Friendly（Companion 类）：随机武器与防具，medical 3-5 件且保底绷带，65% 一件 utility。
    /// </summary>
    private static void EquipFriendly(Body body, int depth)
    {
        var weaponPool = depth >= 2
            ? new[] { "pistol", "makeshiftrifle", "shotgun", "rifle" }
            : new[] { "flimsyknife", "pistol", "makeshiftrifle" };
        if ((float)_rng.NextDouble() < 0.8f)
            TryEquip(body, weaponPool[_rng.Next(weaponPool.Length)], Slot.Weapon, RollFriendlyCondition());

        var helmetPool = new[] { "makeshifthelmet", "bikehelmet", "riothelmet" };
        if ((float)_rng.NextDouble() < 0.65f)
            TryEquip(body, helmetPool[_rng.Next(helmetPool.Length)], Slot.Head, RollFriendlyCondition());

        var armorPool = new[] { "bellyarmor", "carapace", "traumarig" };
        if ((float)_rng.NextDouble() < 0.65f)
            TryEquip(body, armorPool[_rng.Next(armorPool.Length)], Slot.Body, RollFriendlyCondition());

        TryEquip(body, "bandage", Slot.Utility);
        var extra = _rng.Next(2, 5); // 加上保底共 3~5 件药品
        for (var i = 0; i < extra; i++)
            TryEquipFromPool(body, "medical", Slot.Utility);

        if ((float)_rng.NextDouble() < 0.65f)
            TryEquipFromPool(body, "utility", Slot.Utility);
    }

    private static float RollFriendlyCondition() => 0.55f + (float)_rng.NextDouble() * 0.4f;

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

    private static void EquipBackpack(Body body, NpcFaction faction)
    {
        string[] pool;
        float chance;
        switch (faction)
        {
            case NpcFaction.Friendly:
                pool = new[] { "smallpack", "duffelbag", "bigpack" };
                chance = 1f;
                break;
            case NpcFaction.Hostile:
                pool = new[] { "smallpack", "duffelbag", "slingbag" };
                chance = 0.75f;
                break;
            default:
                pool = new[] { "smallpack", "slingbag" };
                chance = 0.5f;
                break;
        }

        if ((float)_rng.NextDouble() < chance)
            TryEquip(body, pool[_rng.Next(pool.Length)], Slot.Body, RollFriendlyCondition());
    }

    /// <summary>优先装入穿戴容器，其次手持容器，最后才占用普通物品槽。</summary>
    public static bool StoreItem(Body body, Item item)
    {
        if (body == null || item == null) return false;
        if (TryStoreInContainer(body, item)) return true;

        if (body.slots != null)
        {
            for (var i = 1; i < body.slots.Length; i++)
            {
                if (body.HoldingItem(i)) continue;
                body.PickUpItem(item, i, force: true);
                if (body.GetItem(i) == item) return true;
            }
        }

        body.AutoPickUpItem(item);
        return body.GetAllItemsThorough().Contains(item);
    }

    public static bool TryStoreInContainer(Body body, Item item)
    {
        if (body == null || item == null) return false;

        var wearables = body.GetAllWearables();
        foreach (var wearable in wearables)
        {
            if (wearable?.Stats?.wearSlotId != "back") continue;
            if (TryLoadContainer(wearable.GetComponent<Container>(), item)) return true;
        }
        foreach (var wearable in wearables)
        {
            if (wearable?.Stats?.wearSlotId == "back") continue;
            var container = wearable != null ? wearable.GetComponent<Container>() : null;
            if (TryLoadContainer(container, item)) return true;
        }

        if (body.slots == null) return false;
        for (var i = 0; i < body.slots.Length; i++)
        {
            var held = body.GetItem(i);
            var container = held != null ? held.GetComponent<Container>() : null;
            if (TryLoadContainer(container, item)) return true;
        }
        return false;
    }

    private static bool TryLoadContainer(Container? container, Item item)
    {
        if (container == null || container.mItem == item || !container.CanHoldItem(item)) return false;
        container.LoadItem(item);
        return item.ParentContainer() == container;
    }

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
    /// 为NPC精确装备指定物品（控制台命令等确定性配装用）。成功装备返回 true。
    /// </summary>
    public static bool EquipSpecific(Body body, string itemId, Slot slot, float condition = 1f) =>
        body != null && TryEquip(body, itemId, slot, condition);

    /// <summary>
    /// 尝试装备一个物品到指定槽位。先 Resources.Load 试存在再实例化，失败静默跳过。
    /// condition 为 0..1 耐久（Item.condition 语义）。成功返回 true。
    /// </summary>
    private static bool TryEquip(Body body, string itemId, Slot slot, float condition = 1f)
    {
        GameObject? item = null;
        try
        {
            var prefab = Resources.Load(itemId);
            if (prefab == null)
            {
                Plugin.Log.LogWarning($"[NpcEquipment] Resources.Load(\"{itemId}\") returned null");
                return false;
            }

            item = UnityEngine.Object.Instantiate(prefab, body.transform.position, Quaternion.identity) as GameObject;
            if (item == null) return false;
            var itemComp = item.GetComponent<Item>();
            if (itemComp == null)
            {
                UnityEngine.Object.Destroy(item);
                return false;
            }
            itemComp.condition = condition;

            switch (slot)
            {
                case Slot.Passive:
                case Slot.Head:
                case Slot.Body:
                case Slot.Legs:
                case Slot.Feet:
                case Slot.Hands:
                    body.WearWearable(itemComp);
                    if (!itemComp.transform.IsChildOf(body.transform))
                    {
                        UnityEngine.Object.Destroy(item);
                        return false;
                    }
                    break;

                case Slot.Weapon:
                    if (body.slots == null || body.slots.Length == 0)
                    {
                        UnityEngine.Object.Destroy(item);
                        return false;
                    }

                    // 事务式替换主手：新武器失败时恢复旧武器，成功后才销毁旧武器。
                    var oldItem = body.GetItem(0);
                    if (oldItem != null)
                        body.DropItem(0);

                    body.PickUpItem(itemComp, 0, force: true);
                    if (body.GetItem(0) != itemComp)
                    {
                        Plugin.Log.LogWarning($"[NpcEquipment] Weapon \"{itemId}\" was not placed in slot 0");
                        UnityEngine.Object.Destroy(item);
                        if (oldItem != null)
                            body.PickUpItem(oldItem, 0, force: true);
                        return false;
                    }

                    body.handSlot = 0;
                    if (oldItem != null)
                        UnityEngine.Object.Destroy(oldItem.gameObject);
                    break;

                case Slot.Utility:
                    if (body.slots == null || body.slots.Length < 3)
                    {
                        UnityEngine.Object.Destroy(item);
                        return false;
                    }

                    StoreItem(body, itemComp);

                    if (!body.GetAllItemsThorough().Contains(itemComp))
                    {
                        UnityEngine.Object.Destroy(item);
                        return false;
                    }
                    break;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (item != null && !item.transform.IsChildOf(body.transform))
                UnityEngine.Object.Destroy(item);
            Plugin.Log.LogWarning($"[NpcEquipment] Failed to equip \"{itemId}\": {ex.Message}");
            return false;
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
