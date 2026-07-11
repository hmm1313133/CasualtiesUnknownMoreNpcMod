using System;
using System.Collections.Generic;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC装备系统：根据NpcDefinition为NPC随机分配装备。
/// 装备通过Resources.Load加载游戏原生prefab，然后WearWearable/PickUpItem装备到Body上。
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

    /// <summary>
    /// 职业装备池：按行为类型定义可选装备
    /// </summary>
    private static readonly Dictionary<NpcBehaviorType, List<EquipEntry>> _equipPools = new()
    {
        [NpcBehaviorType.Patrol] = new()
        {
            new("climbingclaws", Slot.Passive, 1f),    // 巡逻者必带攀爬爪
            new("flashlight",     Slot.Utility, 0.5f),
            new("bandage",        Slot.Utility, 0.3f),
        },
        [NpcBehaviorType.Guard] = new()
        {
            new("climbingclaws",  Slot.Passive, 0.5f),
            new("flashlight",     Slot.Utility, 0.8f),
            new("bandage",        Slot.Utility, 0.4f),
        },
        [NpcBehaviorType.Wander] = new()
        {
            new("climbingclaws",  Slot.Passive, 0.3f),
            new("flashlight",     Slot.Utility, 0.2f),
        },
        [NpcBehaviorType.Hunter] = new()
        {
            new("climbingclaws",  Slot.Passive, 1f),    // 猎手必带攀爬爪（追击需要）
            new("flashlight",     Slot.Utility, 0.6f),
            new("bandage",        Slot.Utility, 0.3f),
        },
        [NpcBehaviorType.Defensive] = new()
        {
            new("climbingclaws",  Slot.Passive, 0.3f),
            new("bandage",        Slot.Utility, 0.5f),
        },
        [NpcBehaviorType.Follower] = new()
        {
            new("climbingclaws",  Slot.Passive, 1f),    // 跟随者必带攀爬爪
            new("flashlight",     Slot.Utility, 0.7f),
            new("bandage",        Slot.Utility, 0.4f),
        },
    };

    // ─── 装备分配 ───

    private static readonly System.Random _rng = new();

    /// <summary>
    /// 为NPC随机分配装备。
    /// 在NpcController.InitInternal中、Body状态重置后调用。
    /// </summary>
    public static void EquipRandom(Body body, NpcDefinition def)
    {
        if (body == null) return;

        if (!_equipPools.TryGetValue(def.Behavior, out var pool))
        {
            // 无装备池则只装攀爬爪（保证基础移动能力）
            TryEquip(body, "climbingclaws", Slot.Passive);
            return;
        }

        foreach (var entry in pool)
        {
            // Passive槽位（攀爬爪）按权重决定
            // 其他槽位也按权重随机
            if ((float)_rng.NextDouble() < entry.Weight)
            {
                TryEquip(body, entry.ItemId, entry.Slot);
            }
        }

        // 确保至少有攀爬爪（移动系统依赖）
        if (!body.HasWearable("climbingclaws"))
            TryEquip(body, "climbingclaws", Slot.Passive);
    }

    /// <summary>
    /// 尝试装备一个物品到指定槽位。
    /// </summary>
    private static void TryEquip(Body body, string itemId, Slot slot)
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
            itemComp.condition = 100f;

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
