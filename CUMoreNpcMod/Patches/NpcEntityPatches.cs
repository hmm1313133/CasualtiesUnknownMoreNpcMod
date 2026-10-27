using System.Collections.Generic;
using System.Reflection.Emit;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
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
    [HarmonyPatch(typeof(SpiderHandler), nameof(SpiderHandler.DamageLimb))]
    public static class SpiderHandler_DamageLimb_NpcRetaliationPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Limb __0, out NpcDamageBridge.DamageStamp __state)
        {
            __state = NpcDamageBridge.CaptureNativeDamage(__0 != null ? __0.body : null);
        }

        /// <summary>
        /// 动物攻击记入行为层（行为层重构方案 §4.3）：NPC 受害者 → 反击记忆 + 威胁表；
        /// 玩家受害者 → 以其为主人的伙伴威胁表（DamageToProtectee）。仅权威端分发。
        /// </summary>
        [HarmonyPostfix]
        internal static void Postfix(SpiderHandler __instance, Limb __0, NpcDamageBridge.DamageStamp __state)
        {
            var victim = __0 != null ? __0.body : null;
            var animal = __instance != null
                ? __instance.bld ?? __instance.GetComponentInParent<BuildingEntity>()
                : null;
            if (victim == null || animal == null) return;
            var isNpc = NpcController.IsNpcBody(victim);
            if (isNpc)
                NpcAnimalAwareness.RecordAttack(victim, animal);
            if (!NpcKrokMpCompat.IsSpawnAuthority()) return;

            var amount = NpcDamageBridge.DamageStamp.Severity(__state, NpcDamageBridge.CaptureNativeDamage(victim));
            if (isNpc)
                victim.GetComponent<NpcController>()?.Behavior?.OnAnimalAttack(animal, amount);
            else
                NpcController.NotifyPlayerDamagedByAnimal(victim, animal, amount);
        }
    }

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

    [HarmonyPatch(typeof(Body), nameof(Body.AutoPickUpItem))]
    public static class Body_AutoPickUpItem_BackpackPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Body __instance, Item item)
        {
            return !NpcController.IsNpcBody(__instance)
                || !NpcEquipment.TryStoreInContainer(__instance, item);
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
        [HarmonyPrefix]
        public static void Prefix(Body __instance, AttackInfo atk, out bool __state)
        {
            var isPlayer = PlayerCamera.main != null && __instance == PlayerCamera.main.body;
            var isNpc = NpcController.IsNpcBody(__instance);
            __state = isPlayer
                && __instance.conscious
                && __instance.attackCooldown <= 0f
                && NpcKrokMpCompat.IsSpawnAuthority();

            if (isNpc)
                Behavior.NpcCombatHandler.RecordNativeAttack(__instance, atk);
        }

        [HarmonyPostfix]
        public static void Postfix(Body __instance, AttackInfo atk, bool __state)
        {
            // 原生 Attack 未处理 NPC 肢体；统一服务负责射线阻挡、伤口和一次通知。
            if (!__state || __instance.limbs == null || __instance.limbs.Length <= 1) return;

            var origin = (Vector2)__instance.limbs[1].transform.position;
            var dir = ((Vector2)__instance.targetLookPos - origin).normalized;
            if (dir == Vector2.zero) return;
            foreach (var hit in Physics2D.RaycastAll(origin, dir, atk.distance))
            {
                if (hit.transform == __instance.transform) continue;
                if (Utils.GetBody(hit.transform.gameObject, out var targetBody))
                {
                    if (targetBody != __instance && NpcController.IsNpcBody(targetBody)
                        && !NpcKrokMpCompat.IsNetworkRunning)
                        NpcDamageBridge.TryApplyMeleeHit(__instance, targetBody, atk);
                    return;
                }
                if (hit.transform.CompareTag("BlockGround") || hit.transform.GetComponent<BuildingEntity>() != null)
                    return;
            }
        }
    }

    /// <summary>
    /// 补丁：当鼠标悬停在 NPC Body 上时，显示 NPC 名称而非 "You"。
    /// 游戏原生的 HandlePlayerHover 对所有 tag=="Player" 的碰撞体都显示 "You"，
    /// 而 NPC 是从玩家对象克隆的，继承了 "Player" 标签。
    /// </summary>
    [HarmonyPatch(typeof(TurretScript), nameof(TurretScript.Shoot))]
    public static class TurretScript_Shoot_DedicatedServer_Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(ref FireInfo info)
        {
            if (PlayerCamera.main == null)
            {
                info.doTinnitus = false;
                return true;
            }

            // GunScript.Fire 的常规玩家枪击固定 ignoreBody=true，导致原生射线跳过
            // 所有 Body/Limb。命中 NPC 后已由桥接层完成伤害，不再让原生射线继续打到地面。
            if (info.ignoreBody && !NpcKrokMpCompat.IsNetworkRunning
                && NpcDamageBridge.TryApplySinglePlayerGunshot(info))
                return false;

            return true;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var cameraBodyField = AccessTools.Field(typeof(PlayerCamera), nameof(PlayerCamera.body));
            var cloudMethod = AccessTools.Method(typeof(Body), nameof(Body.CreateCloudSmall));
            var safeBodyMethod = AccessTools.Method(typeof(TurretScript_Shoot_DedicatedServer_Patch), nameof(GetVisualBodySafe));
            var safeCloudMethod = AccessTools.Method(typeof(TurretScript_Shoot_DedicatedServer_Patch), nameof(CreateCloudSmallSafe));
            foreach (var instruction in instructions)
            {
                if (instruction.LoadsField(cameraBodyField))
                    yield return new CodeInstruction(OpCodes.Call, safeBodyMethod);
                else if (instruction.Calls(cloudMethod))
                    yield return new CodeInstruction(OpCodes.Call, safeCloudMethod);
                else
                    yield return instruction;
            }
        }

        public static Body? GetVisualBodySafe(PlayerCamera? camera) => camera != null ? camera.body : null;

        public static void CreateCloudSmallSafe(Body? body, Vector2 pos, Vector2? velocity)
        {
            body?.CreateCloudSmall(pos, velocity);
        }
    }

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
                    var name = ctrl.GetDisplayName();
                    var desc = I18n.Tr($"npc.{ctrl.Definition.Key}.desc");

                    // §3.4：记录悬停目标；可交互类型（Companion 命令 / 投降 Raider 搜身）追加提示
                    NpcCommandMenu.SetHovered(ctrl);
                    if (ctrl.Behavior is Behavior.CompanionBehavior
                        or Behavior.RaiderBehavior { IsSurrendered: true })
                    {
                        desc += "\n" + I18n.Tr("npc.menu.command");
                    }

                    // 可查看健康菜单时（如昏迷 NPC）追加按键提示
                    if (NpcWoundViewPatch.CanOpenFor(__instance, body))
                    {
                        desc += "\n" + string.Format(I18n.Tr("npc.menu.healthview"),
                            KeyBinds.GetBindName("woundview"));
                    }
                    if (NpcWoundViewPatch.CanOpenInventoryFor(__instance, body))
                    {
                        desc += "\n" + string.Format(I18n.Tr("npc.menu.inventoryview"),
                            KeyBinds.GetBindName("toggleinventory"));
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
