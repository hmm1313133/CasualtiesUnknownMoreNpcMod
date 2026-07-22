using System.Reflection;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Util;
using HarmonyLib;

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

            _applied = true;
            Plugin.Log.LogInfo("[NpcKrokMpClientPatches] Client patches applied (ApplyNameAndColor postfix, tooltip prefix).");
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpClientPatches] Apply failed: {ex.Message}");
        }
    }

    // postfix(void ApplyNameAndColor(string bodyname, string hex_color))
    private static void ApplyNameAndColorPostfix(object __instance, string __0, string __1)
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

        // 标记（NpcNativeSuppressor 生效）+ 仅视觉清理 + 皮肤重放
        if (body.GetComponent<NpcEntityFactory.NpcMarker>() == null)
            body.gameObject.AddComponent<NpcEntityFactory.NpcMarker>();

        NpcEntityFactory.CleanBodyVisuals(body);

        if (skinName != null)
            NpcAppearance.Apply(body, skinName);

        // 把 bodyname 还原为显示名：bodyname 是字段，直接写不会触发 ApplyNameAndColor；
        // 服务器持有的仍是编码名（迟加入补发不受影响），客户端本地还原只影响本端显示。
        try
        {
            NpcKrokMpCompat.BodyNameField?.SetValue(__instance, displayName);
            NpcKrokMpCompat.ApplyNameMethod?.Invoke(__instance, new object[] { displayName, __1 });
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcKrokMpClientPatches] display name restore failed: {ex.Message}");
        }
    }

    // prefix(void DoMouseHoverTooltip(string tooltipName_text))：编码段兜底剥离（所有端生效）
    private static void TooltipPrefix(ref string __0)
    {
        if (NpcNetNaming.TryParse(__0, out var npcKey, out _, out var displayName))
        {
            var localizedName = I18n.Tr($"npc.{npcKey}.name");
            __0 = localizedName == $"npc.{npcKey}.name" ? displayName : localizedName;
        }
    }
}
