using CUMoreNpcMod.Controller;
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

                var armor = limb.GetArmorReduction();
                limb.DamageWearables(0.4f);
                limb.skinHealth -= atk.damage * 0.6f / armor;
                limb.muscleHealth -= atk.damage * 0.6f / armor;
                limb.pain += atk.damage * 0.4f / armor;
                limb.bleedAmount += atk.damage * 0.15f / armor;
                targetBody.adrenaline += 50f;
                targetBody.Ragdoll();

                Sound.Play("gore3", targetBody.transform.position);
                break;
            }
        }
    }
}
