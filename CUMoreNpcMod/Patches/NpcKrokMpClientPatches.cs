using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Util;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 联机（Together）下的 NPC 客户端外观与近战伤害补丁方法。补丁由
/// <see cref="Core.Multiplayer.TogetherBackend.ApplyPatches"/> 手动应用（Together 缺失时不打）。
///
/// 外观：Together 不同步 NPC 名字（客户端为 bot_&lt;id&gt;），类型/皮肤/显示名由本 Mod 快照包下发，
/// 客户端收到后调用 <see cref="ApplyClientAppearance"/>。客户端只做视觉清理（CleanBodyVisuals），
/// 绝不 StripInventory/StripWearables——装备实体由 Together 同步过来，销毁会导致装备丢失。
/// 客户端不挂 NpcController：移动由 SyncBody 复制，尸体由服务器 DestroyNPC 跟随销毁。
/// </summary>
public static class NpcKrokMpClientPatches
{
    /// <summary>客户端按快照还原 NPC 外观与显示名。幂等（皮肤/名字变化时重放）。</summary>
    internal static void ApplyClientAppearance(Body body, string npcKey, string? skinName, string displayName,
        ref string? appliedSkin, ref string? appliedName)
    {
        if (body == null) return;
        if (body.GetComponent<NpcEntityFactory.NpcMarker>() == null)
        {
            body.gameObject.AddComponent<NpcEntityFactory.NpcMarker>();
            NpcEntityFactory.CleanBodyVisuals(body);
        }

        if (!string.IsNullOrEmpty(skinName) && skinName != appliedSkin)
        {
            NpcAppearance.Apply(body, skinName!);
            appliedSkin = skinName;
        }

        if (!string.IsNullOrEmpty(npcKey))
        {
            var localizedKey = $"npc.{npcKey}.name";
            var localized = I18n.Tr(localizedKey);
            if (localized != localizedKey && string.IsNullOrWhiteSpace(displayName))
                displayName = localized;
        }

        if (!string.IsNullOrWhiteSpace(displayName) && displayName != appliedName)
        {
            NpcKrokMpCompat.SetNetworkName(NpcKrokMpCompat.GetNetBodyFromBody(body), displayName);
            appliedName = displayName;
        }
    }

    // DoPVPMeleeDamage(Body attacker, Limb target, AttackInfo atk, float armstrength, Item used_tool, out Vector2 knockback)
    // 客户端：仍需运行 Body.Attack 以发送攻击意图，仅跳过对 NPC 的本地预测写入（服务器重放并经 MedicalSync 回传）。
    // 服务器：保存前态；若伤害被友伤规则拦截则直接返回 0。
    internal static bool MeleeDamagePrefix(Body attacker, Limb target, ref float __result, ref Vector2 __5,
        out NpcDamageBridge.DamageStamp __state)
    {
        var victim = target != null ? target.body : null;
        __state = NpcDamageBridge.CaptureNativeDamage(victim);

        if (NpcKrokMpCompat.IsNetworkClient)
        {
            if (victim == null || !NpcController.IsNpcBody(victim)) return true;
            __result = 0f;
            __5 = Vector2.zero;
            return false;
        }

        if (!NpcDamageBridge.ShouldBlockPlayerDamage(attacker, victim)) return true;
        __result = 0f;
        __5 = Vector2.zero;
        return false;
    }

    // 服务器：观察联机 Mod 已完成的权威写入并分发给行为层；MedicalSync 已由调用方排队。
    internal static void MeleeDamagePostfix(Body attacker, Limb target, NpcDamageBridge.DamageStamp __state)
    {
        if (NpcKrokMpCompat.IsNetworkClient) return;
        if (target == null || !NpcController.IsNpcBody(target.body)) return;
        NpcDamageBridge.ObserveAuthoritativeNativeDamage(target.body, __state, "together-melee",
            queueHealthSync: false, attackerInstanceId: attacker != null ? attacker.GetInstanceID() : 0);
    }
}
