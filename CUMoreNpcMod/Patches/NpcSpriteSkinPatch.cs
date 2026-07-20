using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 皮肤替换组件：挂到 NPC 的 SpriteRenderer 上，持有皮肤贴图（spriteName → Texture2D）。
/// 替换 Sprite 按被替换的原版 sprite 复制 pixelsPerUnit 与归一化 pivot 惰性创建并缓存，
/// 保证不同尺寸的外部贴图不错位（Expie ExpieSpriteUtil 的做法，优于固定 pivot/ppu）。
/// 机制参考 ChangeSkinMP SpriteReplacer，但不复制其 Original!=__0 短路条件——
/// 该条件会让每帧重设同一 sprite 的渲染器（如 FacialExpression 的 head/eyes）永远无法换肤。
/// </summary>
public sealed class NpcSkinReplacer : MonoBehaviour
{
    public SpriteRenderer Renderer = null!;
    public Sprite? Original;
    public bool Active;

    private Dictionary<string, Texture2D>? _skinTextures;
    private readonly Dictionary<string, Sprite> _spriteCache = new(System.StringComparer.Ordinal);

    public static NpcSkinReplacer Attach(SpriteRenderer renderer, Dictionary<string, Texture2D> skinTextures)
    {
        var replacer = renderer.GetComponent<NpcSkinReplacer>();
        if (replacer == null)
            replacer = renderer.gameObject.AddComponent<NpcSkinReplacer>();

        replacer.Renderer = renderer;
        replacer._skinTextures = skinTextures;
        replacer.Active = false;
        return replacer;
    }

    /// <summary>
    /// 激活并通过重设当前 sprite 触发一次 setter 拦截，立即完成替换。
    /// </summary>
    public void Apply()
    {
        if (Renderer == null) return;

        Original = Renderer.sprite;
        Active = true;

        var current = Renderer.sprite;
        Renderer.sprite = null;
        Renderer.sprite = current;
    }

    /// <summary>
    /// 停用并还原原始 sprite。
    /// </summary>
    public void Restore()
    {
        Active = false;
        if (Renderer != null && Original != null)
            Renderer.sprite = Original;
    }

    public bool TryReplace(Sprite value, out Sprite? replacement)
    {
        replacement = null;
        if (value == null || _skinTextures == null)
            return false;
        if (!_skinTextures.TryGetValue(value.name, out var tex) || tex == null)
            return false;

        if (!_spriteCache.TryGetValue(value.name, out var sprite) || sprite == null)
        {
            var rect = value.rect;
            var pivot = new Vector2(
                rect.width > 0f ? value.pivot.x / rect.width : 0.5f,
                rect.height > 0f ? value.pivot.y / rect.height : 0.5f);
            sprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                pivot,
                value.pixelsPerUnit,
                0,
                SpriteMeshType.FullRect);
            _spriteCache[value.name] = sprite;
        }

        replacement = sprite;
        return true;
    }
}

/// <summary>
/// 拦截 SpriteRenderer.sprite setter：游戏任何时刻写 sprite（ragdoll/眨眼/表情/毁容切换）
/// 都按名换成皮肤版。只响应挂了 NpcSkinReplacer 的 renderer，
/// 与 ChangeSkinMP 的同款补丁共存安全（各自只处理自家组件）。
/// </summary>
[HarmonyPatch(typeof(SpriteRenderer), "sprite", MethodType.Setter)]
public static class NpcSpriteSkinPatch
{
    // __0 必须 ref：非 ref 赋值只在补丁内有效，无法改写给 setter 的实参（Harmony003）
    public static bool Prefix(SpriteRenderer __instance, ref Sprite __0)
    {
        if (__0 == null)
            return true;

        var replacer = __instance.GetComponent<NpcSkinReplacer>();
        if (replacer == null || !replacer.Active)
            return true;

        if (replacer.TryReplace(__0, out var replacement) && replacement != null)
            __0 = replacement;

        return true;
    }
}
