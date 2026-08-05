using System;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC 技能随机化：围绕基线（本地玩家技能；专用服务器用默认角色模板 BaseSkills(0)={9,8,7}）
/// ±2 浮动，Hostile 按层深 +biomeDepth/2 精锐化。
///
/// 直接写字段 + 手动对齐经验边界（Skills.Setup 同款顺序），绝不调用 AddExp——
/// AddExp 会触发玩家专属的升级 UI/音效（Body.cs 中玩家路径）。
/// 仅权威端执行（客户端 NPC 数值无意义，战斗计算在服务器）。
/// </summary>
public static class NpcSkills
{
    private const int SkillFloor = 1;
    private const int SkillCeiling = 30;

    public static void Randomize(Body? body, NpcDefinition? def, System.Random rng)
    {
        if (body?.skills == null || rng == null)
            return;

        var skills = body.skills;

        // 基线：本地玩家技能 → 默认角色模板
        var baseStr = 9;
        var baseRes = 8;
        var baseInt = 7;
        try
        {
            var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
            if (player?.skills != null)
            {
                baseStr = player.skills.STR;
                baseRes = player.skills.RES;
                baseInt = player.skills.INT;
            }
            else
            {
                var template = Skills.BaseSkills(0);
                if (template is { Length: >= 3 })
                {
                    baseStr = template[0];
                    baseRes = template[1];
                    baseInt = template[2];
                }
            }
        }
        catch { /* 用默认值 */ }

        // Hostile（Raider）按层深缓慢精锐化：每 3 层 +1，避免前期技能过高。
        var depthBonus = 0;
        if (def != null && def.Faction == NpcFaction.Hostile)
        {
            try
            {
                if (WorldGeneration.world != null)
                    depthBonus = WorldGeneration.world.biomeDepth / 3;
            }
            catch { /* 世界未就绪则无加成 */ }
        }

        skills.STR = RollSkill(baseStr, depthBonus, rng);
        skills.RES = RollSkill(baseRes, depthBonus, rng);
        skills.INT = RollSkill(baseInt, 0, rng);

        // 经验边界对齐（Setup 同款顺序：先 UpdateExpBoundaries 再 exp=min）
        skills.UpdateExpBoundaries();
        skills.expSTR = skills.minSTR;
        skills.expRES = skills.minRES;
        skills.expINT = skills.minINT;
    }

    private static int RollSkill(int baseValue, int bonus, System.Random rng)
    {
        return Mathf.Clamp(baseValue + rng.Next(-2, 3) + bonus, SkillFloor, SkillCeiling);
    }
}
