using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>伙伴物品交互（命令菜单：喂食、给予）。</summary>
public sealed partial class CompanionBehavior
{
    /// <summary>
    /// 玩家喂食手中食物（P3 §5.1）：食物/药品类可用，伙伴吃掉恢复肢体健康并积累好感。
    /// </summary>
    public bool FeedWithHeldItem()
    {
        var player = GetOwnerBody();
        if (player == null || !player.alive) return false;
        if (!player.HoldingItem(player.handSlot)) return false;

        var item = player.GetItem(player.handSlot);
        var category = item != null && item.Stats != null ? item.Stats.category : null;
        if (category != "food" && category != "drug") return false;

        GainAffection();
        Emotion.Notify(EmotionEventKind.Fed);
        foreach (var limb in NpcBody.limbs)
        {
            if (limb == null) continue;
            limb.skinHealth = Mathf.Min(100f, limb.skinHealth + 15f);
            limb.muscleHealth = Mathf.Min(100f, limb.muscleHealth + 15f);
        }
        Object.Destroy(item!.gameObject); // 吃掉
        Dialogue.OnEvent("thanks");
        return true;
    }

    /// <summary>
    /// 玩家给予手中物品（§5.1）：武器进入主手，其他物品优先进入伙伴背包。
    /// PickUpItem/Container.LoadItem 会自动将物品从玩家手中摘下。
    /// </summary>
    public bool GiveHeldItem()
    {
        var player = GetOwnerBody();
        if (player == null || !player.alive) return false;
        if (!player.HoldingItem(player.handSlot)) return false;

        var item = player.GetItem(player.handSlot);
        if (item == null) return false;

        // 游戏原生 Body.UseItemInHand 从 handSlot 读取物品；枪和 tool 类近战武器必须进主手。
        var isWeapon = item.GetComponent<GunScript>() != null
            || (item.Stats != null && item.Stats.category == "tool" && item.Stats.usableWithLMB);
        Item? oldItem = null;
        if (isWeapon && NpcBody.HoldingItem(0))
        {
            // 事务式替换：新枪接收失败时恢复伙伴原主手，成功后才销毁旧物品。
            oldItem = NpcBody.GetItem(0);
            NpcBody.DropItem(0);
        }

        bool stored;
        if (isWeapon)
        {
            NpcBody.PickUpItem(item, 0, force: true);
            stored = NpcBody.GetItem(0) == item;
        }
        else
        {
            stored = NpcEquipment.StoreItem(NpcBody, item);
        }

        if (!stored)
        {
            if (oldItem != null)
                NpcBody.PickUpItem(oldItem, 0, force: true);
            Dialogue.OnEvent("cantcarry");
            return false;
        }

        if (isWeapon)
        {
            NpcBody.handSlot = 0;
            if (oldItem != null)
                Object.Destroy(oldItem.gameObject);
        }
        Inventory.MarkDirty(); // 医疗物资缓存立即失效（新绷带/药品下一次读取即可用）
        Emotion.Notify(EmotionEventKind.GivenItem);

        // 智能接取（§6.3）：给予绷带/药物时 bark 确认当前库存（信息透明化）
        var category = item.Stats != null ? item.Stats.category : null;
        if (item.id == "bandage")
            Dialogue.SayFormatted("stock_bandage", CountItem("bandage"));
        else if (category == "drug")
            Dialogue.SayFormatted("stock_drug", CountItem(item.id));
        else
            Dialogue.OnEvent("thanks");
        return true;
    }

    /// <summary>统计全 inventory 中某物品 id 的数量（仅给予时调用一次）。</summary>
    private int CountItem(string itemId)
    {
        var count = 0;
        foreach (var it in NpcBody.GetAllItemsThorough())
            if (it != null && it.id == itemId)
                count++;
        return count;
    }
}
