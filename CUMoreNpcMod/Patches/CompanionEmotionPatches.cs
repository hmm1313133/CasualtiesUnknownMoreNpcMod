using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 自残干预（情感重设计 §4）：Harmony Prefix 拦截原生 <see cref="SelfHarmer.AttemptHarm"/>。
///
/// 原生机制（反编译确认）：
/// - SelfHarmer.Update 在 totalHappiness &lt;= -70 且 run setting lowmoodevents 开启时累积
///   timeWasStill，&gt;30s 调用 AttemptHarm()（public，可直接 patch）；
/// - AttemptHarm 内部按 plushie → 自残(-70~-90) → 自杀(&lt;=-90) 分流，censorMood 开启时
///   降级为呕吐/室颤；
/// - timeWasStill / cooldownTime 均为 public 字段，可直接读写。
///
/// 干预逻辑：
/// 1. 归属玩家的存活伙伴 ≤25 格：取消本次 AttemptHarm（cooldownTime=180s 对齐原生自残冷却），
///    伙伴 RequestIntervention 紧急奔赴抱住玩家；
/// 2. 伙伴不在场/太远：放行原生流程，归属伙伴通过事件感知 Mood/Trauma 重击（§4 分支 2）。
///
/// v1 多人限制：仅对单机/主机玩家生效（IsSpawnAuthority 门控）——远端玩家的 SelfHarmer
/// 跑在其本地客户端，主机 patch 不到；客户端上该玩家并非生成权威，直接放行。
///
/// P4-8 设计取舍（补全方案，结论 B）：§2.3 解锁表虽将"自残干预"列于 Affection 50+ 档，
/// 但此处刻意不加好感度门槛——低好感伙伴也阻拦更符合"活人不想目睹死亡"的本能叙事，
/// 且自残干预是情感系统核心高潮机制，过早锁档会架空 §4。§2.3 表格视为文案误差。
/// </summary>
[HarmonyPatch(typeof(SelfHarmer), nameof(SelfHarmer.AttemptHarm))]
public static class SelfHarmerIntervenePatch
{
    private const float InterveneMaxRange = 25f;   // §4：距离 ≤25 格才干预
    private const float InterveneCooldown = 180f;  // 对齐原生 SelfHarm 结算冷却

    [HarmonyPrefix]
    public static bool Prefix(SelfHarmer __instance)
    {
        try
        {
            if (!NpcKrokMpCompat.IsSpawnAuthority()) return true;

            var player = __instance.GetComponent<Body>();
            if (player == null || !player.alive) return true;
            if (!NpcKrokMpCompat.TryGetPlayerPersistentId(player, out var ownerId)) return true;

            // 找归属该玩家的最近存活伙伴（同主人多伙伴取最近一个，§10）
            CompanionBehavior? best = null;
            var bestDist = float.MaxValue;
            foreach (var npc in NpcController.Instances)
            {
                if (!npc.IsAlive || npc.Behavior is not CompanionBehavior comp) continue;
                if (comp.Emotion.IsMindwiped) continue; // 麻木躯壳不再干预（§5.2）
                if (npc.Metadata.OwnerPlayerId != ownerId) continue;
                var dist = Vector2.Distance(npc.Body.transform.position, player.transform.position);
                if (dist > InterveneMaxRange) continue;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = comp;
                }
            }

            if (best == null)
            {
                // §4 分支 2：伙伴不在场/太远 → 自残正常发生，归属伙伴事件感知重击
                NotifyDistantCompanions(ownerId);
                return true;
            }

            __instance.cooldownTime = InterveneCooldown;
            __instance.timeWasStill = 0f;
            best.RequestIntervention(player, Body.censorMood);
            return false; // 取消本次自残
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[SelfHarmerIntervene] patch failed, native flow continues: {ex.Message}");
            return true; // 补丁异常时绝不阻断原生流程
        }
    }

    /// <summary>玩家自残发生而伙伴未能阻拦时，归属伙伴 Mood/Trauma 重击（§2.1 OwnerSelfHarm）。</summary>
    private static void NotifyDistantCompanions(string ownerId)
    {
        foreach (var npc in NpcController.Instances)
        {
            if (!npc.IsAlive || npc.Behavior is not CompanionBehavior comp) continue;
            if (npc.Metadata.OwnerPlayerId != ownerId) continue;
            comp.Emotion.Notify(EmotionEventKind.OwnerSelfHarm);
        }
    }
}
