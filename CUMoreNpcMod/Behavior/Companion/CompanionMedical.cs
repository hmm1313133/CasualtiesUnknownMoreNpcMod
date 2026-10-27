using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>
/// 伙伴医疗/情感结算的纯函数（伤情检索与原生物品效果镜像）。效果字段均对照原生物品 useLimbAction 反编译核实。
/// </summary>
internal static class CompanionMedical
{
    public const float MinBleed = 0.02f;
    public const float MinSkinDamage = 2f;
    public const float BandageDosePerWrap = 1f / 12f;

    /// <summary>需要包扎的肢体（出血优先，其次皮肤损伤）；无伤返回 null。</summary>
    public static Limb? FindInjuredLimb(Body player)
    {
        Limb? best = null;
        var bestScore = 0f;
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            var score = limb.bleedAmount * 10f + Mathf.Max(0f, 100f - limb.skinHealth);
            if (limb.bleedAmount < MinBleed && limb.skinHealth >= 100f - MinSkinDamage)
                continue;
            if (score > bestScore)
            {
                bestScore = score;
                best = limb;
            }
        }
        return best;
    }

    public static Limb? FindEmergencyBleedingLimb(Body player)
    {
        Limb? best = null;
        var bestBleed = MinBleed;
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered || limb.bleedAmount <= bestBleed) continue;
            bestBleed = limb.bleedAmount;
            best = limb;
        }
        return best;
    }

    /// <summary>骨折未固定肢体（排除头/要害——原生 splint useLimbAction 同款过滤）。</summary>
    public static Limb? FindBrokenUnsplintedLimb(Body player)
    {
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            if (limb.broken && !limb.splinted && !limb.isHead && !limb.isVital)
                return limb;
        }
        return null;
    }

    /// <summary>感染肢体（原生 infected 标志，Limb.infectionAmount 累积致病）。</summary>
    public static Limb? FindInfectedLimb(Body player)
    {
        foreach (var limb in player.limbs)
        {
            if (limb == null || limb.dismembered) continue;
            if (limb.infected && limb.disinfectionTime <= 0f)
                return limb;
        }
        return null;
    }

    /// <summary>绷带按引导进度增量施加（原生绷带字段：skinHealAmount/bandageSlowAmount/pain/boneHealTimer/dislocationTimer）。</summary>
    public static void ApplyBandageProgress(Limb? limb, Item? bandage, float dose)
    {
        if (limb == null || bandage == null || dose <= 0f || bandage.condition <= 0f ||
            !NpcKrokMpCompat.IsSpawnAuthority()) return;
        try
        {
            var actualDose = Mathf.Min(dose, bandage.condition);
            bandage.condition -= actualDose;
            limb.skinHealAmount += actualDose * 30f;
            limb.bandageSlowAmount += actualDose * 45f;
            limb.pain = Mathf.Max(0f, limb.pain - actualDose * 60f);
            limb.boneHealTimer -= actualDose * 20f;
            limb.dislocationTimer -= actualDose * 20f;
            if (limb.bleedAmount > 0f && limb.bandageSlowAmount > 0f)
                limb.bleedAmount = Mathf.Min(limb.bleedAmount, 1f);
            NpcKrokMpCompat.QueueBodyHealthSync(limb.body);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplyFirstAid failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 上夹板（P4-7）：字段初始化 1:1 镜像原生 splint/carcasssplint 的 useLimbAction
    /// （GlobalItems 反编译核实）：conditionLossMinute 0.015/0.036、condition 取自物品、
    /// item 记录来源 id（TakeOff 脱落返还用）、临时贴图旋转 -90°/0°、物品整体消耗。
    /// </summary>
    public static bool ApplySplint(Limb limb, Item? splintItem)
    {
        if (splintItem == null || limb.isHead || limb.isVital ||
            limb.GetComponent<SplintLimb>() != null || !NpcKrokMpCompat.IsSpawnAuthority())
            return false;
        try
        {
            Sound.Play("splint", limb.body.transform.position);
            var splint = limb.gameObject.AddComponent<SplintLimb>();
            var isCarcass = splintItem.id == "carcasssplint";
            splint.conditionLossMinute = isCarcass ? 0.036f : 0.015f;
            splint.condition = splintItem.condition;
            splint.item = splintItem.id;
            var renderer = splintItem.GetComponent<SpriteRenderer>();
            var sprite = renderer != null ? renderer.sprite : null;
            if (sprite != null)
                limb.CreateTemporarySprite(sprite, isCarcass ? 0f : -90f, null, scaleLimb: false,
                    1000f, (Limb x) => !x.GetComponent<SplintLimb>());
            Object.Destroy(splintItem.gameObject); // 原生：夹板物品整体消耗
            NpcKrokMpCompat.QueueBodyHealthSync(limb.body);
            return true;
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplySplint failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 感染消毒（P4-7）：复刻原生 disinfectant 的 useLimbAction——"spray" 音效 +
    /// ApplyToLimb(10ml)（内部扣减液体并执行 onHealthUse：SetDisinfect(240)+疼痛，反编译核实）。
    /// </summary>
    public static bool ApplyDisinfect(Limb limb, WaterContainerItem? fluid)
    {
        if (fluid == null || !NpcKrokMpCompat.IsSpawnAuthority()) return false;
        try
        {
            Sound.Play("spray", limb.transform.position);
            fluid.ApplyToLimb(limb, NpcInventoryCache.DisinfectDoseMl);
            NpcKrokMpCompat.QueueBodyHealthSync(limb.body);
            return true;
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplyDisinfect failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>修改玩家 happiness（主机权威 + 健康同步，沿用医疗结算通道）。</summary>
    public static void ApplyPlayerHappiness(Body player, float amount)
    {
        if (!NpcKrokMpCompat.IsSpawnAuthority()) return;
        try
        {
            player.happiness = Mathf.Clamp(player.happiness + amount, -100f, 100f);
            NpcKrokMpCompat.QueueBodyHealthSync(player);
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[Companion] ApplyPlayerHappiness failed: {ex.Message}");
        }
    }

    /// <summary>清零玩家 SelfHarmer 的 timeWasStill（§3.1：伙伴的存在本身就是自残机制的对抗面）。</summary>
    public static void ClearSelfHarmBuildup(Body player)
    {
        try
        {
            var harmer = player.GetComponent<SelfHarmer>();
            if (harmer != null) harmer.timeWasStill = 0f;
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogDebug($"[Companion] ClearSelfHarmBuildup failed: {ex.Message}");
        }
    }
}
