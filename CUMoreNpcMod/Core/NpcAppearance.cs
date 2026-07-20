using System;
using System.Collections.Generic;
using CUMoreNpcMod.Patches;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC 外观应用：把皮肤包挂到 Body 的可替换渲染器上，并随机对话音色。
/// 应用是幂等的（重复 Attach 复用既有组件），客户端联机重放安全。
/// </summary>
public static class NpcAppearance
{
    // 可替换 sprite 白名单（与 ChangeSkinMP ChangeBody.names 对齐：
    // experiment 全套 34 个原版 sprite 名）。只有当前 sprite 名在名单内的
    // renderer 才会挂替换组件，避免误伤物品图标等无关渲染器；
    // 挂载后拦截按皮肤字典名匹配，不再受白名单限制。
    private static readonly HashSet<string> ReplaceableSpriteNames = new(StringComparer.Ordinal)
    {
        "experimentHead",
        "experimentHeadBack",
        "experimentHeadBackMouth",
        "experimentHeadBackMouthMini",
        "experimentHeadDisfigured1",
        "experimentHeadDisfigured1Healed",
        "experimentHeadDisfigured2",
        "experimentHeadDisfigured2Healed",
        "experimentHeadDisfigured3",
        "experimentHeadDisfigured3Healed",
        "experimentNosebleed",
        "experimentUpTorso",
        "experimentDownTorso",
        "experimentUpArm",
        "experimentDownArm",
        "experimentHandB",
        "experimentHandF",
        "experimentThigh",
        "experimentCrus",
        "experimentFoot",
        "experimentTail",
        "experimentEyeOpen",
        "experimentEyeClosed",
        "experimentEyeHalfClosed",
        "experimentEyeHalfClosedBack",
        "experimentEyeHappy",
        "experimentEyeLookBack",
        "experimentEyePanic",
        "experimentEyeSad",
        "experimentEyeSadBack",
        "experimentEyeScared",
        "experimentEyeScaredBack",
        "experimentEyeGone",
        "experimentEyeGoneHealed",
    };

    /// <summary>
    /// 给 Body 应用皮肤：为白名单渲染器挂 NpcSkinReplacer 并激活。
    /// 皮肤不存在或无可替换渲染器时返回 false（NPC 保持默认干净外观）。
    /// </summary>
    public static bool Apply(Body? body, string? skinName)
    {
        var textures = NpcSkinCatalog.GetSkinTextures(skinName);
        if (body == null || textures == null)
            return false;

        var applied = 0;
        foreach (var renderer in body.gameObject.GetComponentsInChildren<SpriteRenderer>(true))
        {
            var sprite = renderer.sprite;
            if (sprite == null || !ReplaceableSpriteNames.Contains(sprite.name))
                continue;

            NpcSkinReplacer.Attach(renderer, textures).Apply();
            applied++;
        }

        return applied > 0;
    }

    /// <summary>
    /// 随机对话音色 charType ∈ {0,1,2}（三种默认声线）。
    /// charType 仅用于对话/叫声音色，技能数值不吃其模板，随机化无副作用。
    /// </summary>
    public static void RandomizeVoice(Body? body, System.Random rng)
    {
        if (body != null && rng != null)
            body.charType = rng.Next(3);
    }
}
