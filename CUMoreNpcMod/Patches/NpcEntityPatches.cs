using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Util;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// Harmony补丁：确保NPC Body不被游戏当作本地玩家处理，
/// 并让玩家攻击能命中NPC。
/// </summary>
public static class NpcEntityPatches
{
    [HarmonyPatch(typeof(Body), nameof(Body.DoPickupCheck))]
    public static class Body_DoPickupCheck_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance, ref bool __result)
        {
            if (NpcController.IsNpcBody(__instance))
            {
                __result = true;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleAttacks")]
    public static class PlayerCamera_HandleAttacks_CommandMenu_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix() => !NpcCommandMenu.ShouldBlockAttacks;
    }

    [HarmonyPatch(typeof(Body), nameof(Body.Attack))]
    public static class Body_Attack_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Body __instance, AttackInfo atk)
        {
            if (PlayerCamera.main == null || __instance != PlayerCamera.main.body) return;

            var origin = (Vector2)__instance.limbs[1].transform.position;
            var dir = ((Vector2)__instance.targetLookPos - origin).normalized;
            if (dir == Vector2.zero) return;

            var hits = Physics2D.RaycastAll(origin, dir, atk.distance);
            foreach (var hit in hits)
            {
                if (hit.transform == __instance.transform) continue;
                if (!Utils.GetBody(hit.transform.gameObject, out var targetBody)) continue;
                if (!NpcController.IsNpcBody(targetBody)) continue;
                if (!targetBody.alive) continue;

                var limb = Body.LimbFromObject(hit.transform.gameObject, hit.point);
                if (limb == null) continue;

                // 使用原生Limb.ImpactDamage - 完整的原生伤害系统
                // Limb_ImpactDamage_Patch会抑制PlayerCamera.shaker.Shake的NRE
                limb.ImpactDamage(atk.damage, dir);

                targetBody.adrenaline += 50f;
                targetBody.Ragdoll();

                Plugin.Log.LogInfo($"[Attack] Hit NPC: limb.isHead={limb.isHead}, damage={atk.damage:F1}, brainHealth={targetBody.brainHealth:F1}, bloodVolume={targetBody.bloodVolume:F1}, internalBleeding={targetBody.internalBleeding:F1}, bleedAmount={limb.bleedAmount:F1}, skinHealth={limb.skinHealth:F1}, muscleHealth={limb.muscleHealth:F1}");

                Sound.Play("gore3", targetBody.transform.position);

                // 通知NPC行为系统被攻击
                var npcCtrl = targetBody.GetComponent<NpcController>();
                npcCtrl?.OnHit();

                break;
            }
        }
    }

    /// <summary>
    /// 补丁：当鼠标悬停在 NPC Body 上时，显示 NPC 名称而非 "You"。
    /// 游戏原生的 HandlePlayerHover 对所有 tag=="Player" 的碰撞体都显示 "You"，
    /// 而 NPC 是从玩家对象克隆的，继承了 "Player" 标签。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandlePlayerHover")]
    public static class PlayerCamera_HandlePlayerHover_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(PlayerCamera __instance, ref int ___cursor)
        {
            // 重新检测鼠标下的碰撞体（与 HandleWorldHover 逻辑一致）
            var mouseWorld = Camera.main.ScreenToWorldPoint(Input.mousePosition);
            var col = Physics2D.OverlapPoint(mouseWorld,
                LayerMask.GetMask("Item", "Ground", "Descriptor", "Limb"));
            if (!col)
                col = Physics2D.OverlapPoint(mouseWorld, LayerMask.GetMask("Body"));

            if (col != null && Utils.GetBody(col.gameObject, out var body))
            {
                var ctrl = body.GetComponent<NpcController>();
                if (ctrl != null)
                {
                    var name = ctrl.Definition.DisplayName;
                    var desc = I18n.Tr($"npc.{ctrl.Definition.Key}.desc");

                    // §3.4：记录悬停目标；可交互类型（Companion 命令 / 投降 Raider 搜身）追加提示
                    NpcCommandMenu.SetHovered(ctrl);
                    if (ctrl.Behavior is Behavior.CompanionBehavior
                        or Behavior.RaiderBehavior { IsSurrendered: true })
                    {
                        desc += "\n" + I18n.Tr("npc.menu.command");
                    }

                    GlobalDark.main.SetTooltip((name, desc));
                    ___cursor = 4;
                    return false; // 跳过原生方法
                }
            }

            return true; // 非 NPC，正常显示 "You"
        }
    }
}
