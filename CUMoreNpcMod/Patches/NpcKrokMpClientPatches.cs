using System.Reflection;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Util;
using HarmonyLib;
using UnityEngine;


namespace CUMoreNpcMod.Patches;

/// <summary>
/// KrokMP 客户端补丁：接收服务器编码在 NPC 名字里的元数据并做本地视觉后处理。
///
/// 挂点（_decompiled_krokmp 已核实）：
/// - CharSync.Client_ReadData2（CharSync.cs:154-161）收到名字后调用
///   NetBody.ApplyNameAndColor → 本补丁 postfix 解码 "CU|key|skin|显示名"
/// - NetBody.DoMouseHoverTooltip → 本补丁 prefix 剥离编码段兜底显示
///
/// 关键约束：
/// - 仅联机客户端生效（host/服务器本地已在 NpcController.Create 管线完整处理）
/// - 客户端只做视觉清理（CleanBodyVisuals），绝不 StripInventory/StripWearables——
///   装备实体由 KrokMP NetObjectRegistry 同步过来，销毁会导致装备丢失
/// - 客户端不挂 NpcController：移动由 30Hz NetBodySyncPacket 驱动，
///   尸体清理由服务器 DestroyNPC → CharSync Client_DeleteObject 负责
/// - 处理幂等：重复收到名字包可安全重放（名字补发/迟加入场景）
///
/// 补丁必须手动应用（KrokMP 缺失时不打），不能使用特性自动补丁。
/// </summary>
public static class NpcKrokMpClientPatches
{
    private static bool _applied;

    /// <summary>KrokMP 可用时手动打补丁。幂等。</summary>
    public static void Apply(Harmony harmony)
    {
        if (_applied)
            return;

        if (!NpcKrokMpCompat.Available || NpcKrokMpCompat.ApplyNameMethod == null)
        {
            Plugin.Log.LogInfo("[NpcKrokMpClientPatches] KrokMP unavailable, client patches skipped.");
            return;
        }

        try
        {
            var postfix = new HarmonyMethod(typeof(NpcKrokMpClientPatches).GetMethod(
                nameof(ApplyNameAndColorPostfix), BindingFlags.NonPublic | BindingFlags.Static));
            harmony.Patch(NpcKrokMpCompat.ApplyNameMethod, postfix: postfix);

            if (NpcKrokMpCompat.TooltipMethod != null)
            {
                var prefix = new HarmonyMethod(typeof(NpcKrokMpClientPatches).GetMethod(
                    nameof(TooltipPrefix), BindingFlags.NonPublic | BindingFlags.Static));
                harmony.Patch(NpcKrokMpCompat.TooltipMethod, prefix: prefix);
            }

            if (NpcKrokMpCompat.NetBodyFixedUpdateMethod != null)
            {
                var fixedUpdatePrefix = new HarmonyMethod(typeof(NpcKrokMpClientPatches).GetMethod(
                    nameof(NetBodyFixedUpdatePrefix), BindingFlags.NonPublic | BindingFlags.Static));
                fixedUpdatePrefix.priority = Priority.First;
                harmony.Patch(NpcKrokMpCompat.NetBodyFixedUpdateMethod, prefix: fixedUpdatePrefix);
            }

            if (NpcKrokMpCompat.ServerMeleeDamageMethod != null)
            {
                var meleePrefix = new HarmonyMethod(typeof(NpcKrokMpClientPatches).GetMethod(
                    nameof(SuppressNpcClientMeleePrediction), BindingFlags.NonPublic | BindingFlags.Static));
                meleePrefix.priority = Priority.First;
                var observePrefix = new HarmonyMethod(typeof(NpcKrokMpClientPatches).GetMethod(
                    nameof(ServerMeleeDamagePrefix), BindingFlags.NonPublic | BindingFlags.Static));
                observePrefix.priority = Priority.First;
                var meleePostfix = new HarmonyMethod(typeof(NpcKrokMpClientPatches).GetMethod(
                    nameof(ServerMeleeDamagePostfix), BindingFlags.NonPublic | BindingFlags.Static));
                harmony.Patch(NpcKrokMpCompat.ServerMeleeDamageMethod, prefix: meleePrefix, postfix: meleePostfix);
                harmony.Patch(NpcKrokMpCompat.ServerMeleeDamageMethod, prefix: observePrefix);
            }

            _applied = true;
            Plugin.Log.LogInfo("[NpcKrokMpClientPatches] KrokMP patches applied (appearance, tooltip, server NPC movement, melee damage).");
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpClientPatches] Apply failed: {ex.Message}");
        }
    }

    // KrokMP 将非玩家 NetBody 当作远端输入实体，55ms 无包便清空 moveDir。
    // 本 Mod NPC 由服务器 NpcController 权威驱动，跳过该插值逻辑以保留 AI 输入。
    private static bool NetBodyFixedUpdatePrefix(object __instance)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority())
            return true;

        var body = NpcKrokMpCompat.GetBodyFromNetBody(__instance);
        return body == null || body.GetComponent<NpcController>() == null;
    }

    // postfix(void ApplyNameAndColor(string bodyname, Color color))
    private static void ApplyNameAndColorPostfix(object __instance, string __0, Color __1)
    {
        // 仅联机客户端：host/服务器在 Create 管线内已完整应用外观
        if (!NpcKrokMpCompat.IsNetworkClient)
            return;

        if (!NpcNetNaming.TryParse(__0, out var npcKey, out var skinName, out var displayName))
            return;

        var localizedKey = $"npc.{npcKey}.name";
        var localizedName = I18n.Tr(localizedKey);
        if (localizedName != localizedKey)
            displayName = localizedName;

        var body = NpcKrokMpCompat.GetBodyFromNetBody(__instance);
        if (body == null)
            return;

        if (body.TryGetComponent<NetworkNpcProxy>(out var proxy))
            NpcCommandMenu.SetHovered(proxy);

        // 标记（NpcNativeSuppressor 生效）+ 仅视觉清理 + 皮肤重放
        if (body.GetComponent<NpcEntityFactory.NpcMarker>() == null)
            body.gameObject.AddComponent<NpcEntityFactory.NpcMarker>();

        NpcEntityFactory.CleanBodyVisuals(body);

        if (skinName != null)
            NpcAppearance.Apply(body, skinName);

        // 直接重放一次显示名。递归 postfix 会因显示名不含编码前缀立即返回。
        // 服务器持有的仍是编码名（迟加入补发不受影响），客户端本地还原只影响本端显示。
        try
        {
            NpcKrokMpCompat.ApplyNameMethod?.Invoke(__instance, new object[] { displayName, __1 });
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpClientPatches] display name restore failed: {ex.Message}");
        }
    }

    // 客户端仍需运行 Body.Attack 以发送攻击意图；仅跳过其后 DoPVPMeleeDamage 的本地预测写入。
    // 服务器会重放同一攻击并由 MedicalSync 返回权威生命状态。
    private static bool SuppressNpcClientMeleePrediction(Limb target, ref float __result, ref Vector2 __5)
    {
        if (!NpcKrokMpCompat.IsNetworkClient || target == null || !NpcController.IsNpcBody(target.body))
            return true;

        __result = 0f;
        __5 = Vector2.zero;
        return false;
    }

    // KrokMP 的远程玩家近战在私有服务器接收器中直接调用 DoPVPMeleeDamage。
    // 这里只保存前态并观察其已完成的权威写入；MedicalSync 已由 KrokMP 在调用方排队。
    private static bool ServerMeleeDamagePrefix(Body attacker, Limb target,
        ref float __result, ref Vector2 __5, out NpcDamageBridge.DamageStamp __state)
    {
        __state = NpcDamageBridge.CaptureNativeDamage(target != null ? target.body : null);
        if (!NpcDamageBridge.ShouldBlockPlayerDamage(attacker, target != null ? target.body : null))
            return true;

        __result = 0f;
        __5 = Vector2.zero;
        return false;
    }

    private static void ServerMeleeDamagePostfix(Body attacker, Limb target, NpcDamageBridge.DamageStamp __state)
    {
        if (target == null || !NpcController.IsNpcBody(target.body))
            return;

        NpcDamageBridge.ObserveAuthoritativeNativeDamage(target.body, __state, "krokmp-melee",
            queueHealthSync: false, attackerInstanceId: attacker != null ? attacker.GetInstanceID() : 0);
    }

    // prefix(void DoMouseHoverTooltip(string tooltipName_text))：编码段兜底剥离（所有端生效）
    private static void TooltipPrefix(object __instance, ref string __0)
    {
        var body = NpcKrokMpCompat.GetBodyFromNetBody(__instance);
        if (body != null && body.TryGetComponent<NetworkNpcProxy>(out var proxy))
            NpcCommandMenu.SetHovered(proxy);

        if (NpcNetNaming.TryParse(__0, out var npcKey, out _, out var displayName))
        {
            var localizedName = I18n.Tr($"npc.{npcKey}.name");
            __0 = localizedName == $"npc.{npcKey}.name" ? displayName : localizedName;
        }
    }
}
