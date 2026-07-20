using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using BepInEx;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC 皮肤目录：启动时扫描皮肤包并建立 skinName → (spriteName → Texture2D) 索引。
///
/// 皮肤包格式（兼容 ChangeSkinMP 生态，skin.cat-bot.de 下载的社区皮肤可直接使用）：
/// - 位置1（自有）：BepInEx/plugins/CUMoreNpcMod/skinpacks/&lt;skinName&gt;/ 或 &lt;skinName&gt;.zip
/// - 位置2（生态兼容，装了 ChangeSkinMP 时共享其皮肤库）：
///   BepInEx/plugins/ChangeSkinMP/resources/&lt;skinName&gt;/ 或 &lt;skinName&gt;.zip
/// - 内容：扁平 PNG，文件名（不含扩展名）= 原版 sprite 名（experimentHead 等）；
///   递归扫描子目录，因此也兼容 Expie 式 Body/Head 子目录布局。
///
/// Sprite 在应用时按被替换的原版 sprite 复制 pixelsPerUnit 与归一化 pivot 创建
///（见 NpcSkinReplacer），保证外部贴图不错位。
/// </summary>
public static class NpcSkinCatalog
{
    private static readonly Dictionary<string, Dictionary<string, Texture2D>> Skins =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly List<string> SkinNames = new();

    // NPC key → 限定皮肤池（null/未注册 = 全池随机）
    private static readonly Dictionary<string, string[]> SkinPools =
        new(StringComparer.OrdinalIgnoreCase);

    private static bool _initialized;

    /// <summary>已加载的皮肤数量。</summary>
    public static int SkinCount => SkinNames.Count;

    /// <summary>所有已加载皮肤名（只读）。</summary>
    public static IReadOnlyList<string> AllSkinNames => SkinNames;

    /// <summary>
    /// 启动时扫描全部皮肤来源。幂等，重复调用只执行一次。
    /// </summary>
    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            // 自有皮肤目录：以本 dll 所在目录为根，避免依赖插件目录名约定
            var pluginDir = Path.GetDirectoryName(typeof(NpcSkinCatalog).Assembly.Location);
            if (!string.IsNullOrEmpty(pluginDir))
                ScanRoot(Path.Combine(pluginDir, "skinpacks"));

            // ChangeSkinMP 生态兼容目录（未安装该 mod 时目录不存在，自动跳过）
            ScanRoot(Path.Combine(Paths.PluginPath, "ChangeSkinMP", "resources"));

            Plugin.Log.LogInfo(SkinNames.Count > 0
                ? $"[NpcSkinCatalog] Loaded {SkinNames.Count} skin(s): {string.Join(", ", SkinNames)}"
                : "[NpcSkinCatalog] No skin packs found; NPCs will use default appearance.");
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"[NpcSkinCatalog] Initialize failed: {e.Message}");
        }
    }

    private static void ScanRoot(string root)
    {
        if (!Directory.Exists(root)) return;

        foreach (var dir in Directory.GetDirectories(root))
            LoadSkinFromFolder(Path.GetFileName(dir), dir);

        foreach (var zip in Directory.GetFiles(root, "*.zip"))
            LoadSkinFromZip(Path.GetFileNameWithoutExtension(zip), zip);
    }

    private static void LoadSkinFromFolder(string skinName, string dir)
    {
        try
        {
            var textures = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
            foreach (var png in Directory.GetFiles(dir, "*.png", SearchOption.AllDirectories))
            {
                var spriteName = Path.GetFileNameWithoutExtension(png);
                var tex = LoadTexture(File.ReadAllBytes(png));
                if (tex != null)
                    textures[spriteName] = tex;
            }

            RegisterSkin(skinName, textures, dir);
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"[NpcSkinCatalog] Failed to load skin folder '{dir}': {e.Message}");
        }
    }

    private static void LoadSkinFromZip(string skinName, string zipPath)
    {
        try
        {
            var textures = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
            using var stream = File.OpenRead(zipPath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    continue;

                var spriteName = Path.GetFileNameWithoutExtension(entry.Name);
                if (string.IsNullOrEmpty(spriteName))
                    continue;

                using var entryStream = entry.Open();
                using var ms = new MemoryStream();
                entryStream.CopyTo(ms);
                var tex = LoadTexture(ms.ToArray());
                if (tex != null)
                    textures[spriteName] = tex;
            }

            RegisterSkin(skinName, textures, zipPath);
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"[NpcSkinCatalog] Failed to load skin zip '{zipPath}': {e.Message}");
        }
    }

    private static void RegisterSkin(string skinName, Dictionary<string, Texture2D> textures, string source)
    {
        if (string.IsNullOrEmpty(skinName) || textures.Count == 0)
            return;

        // 同名皮肤先到先得（自有 skinpacks 优先于 ChangeSkinMP/resources）
        if (Skins.ContainsKey(skinName))
        {
            Plugin.Log.LogInfo($"[NpcSkinCatalog] Duplicate skin '{skinName}' from '{source}' ignored.");
            return;
        }

        Skins[skinName] = textures;
        SkinNames.Add(skinName);
    }

    private static Texture2D? LoadTexture(byte[] pngBytes)
    {
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!ImageConversion.LoadImage(tex, pngBytes))
        {
            UnityEngine.Object.Destroy(tex);
            return null;
        }

        tex.filterMode = FilterMode.Point;
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.Apply();
        return tex;
    }

    /// <summary>皮肤是否存在。</summary>
    public static bool HasSkin(string? skinName)
    {
        return skinName != null && Skins.ContainsKey(skinName);
    }

    /// <summary>
    /// 取皮肤的贴图字典（spriteName → Texture2D），不存在返回 null。
    /// </summary>
    public static Dictionary<string, Texture2D>? GetSkinTextures(string? skinName)
    {
        if (skinName == null)
            return null;
        return Skins.TryGetValue(skinName, out var textures) ? textures : null;
    }

    /// <summary>
    /// 为某类 NPC 限定皮肤池（需在 Initialize 之后、生成之前注册）。
    /// 池中皮肤名不存在时自动忽略；过滤后为空则回退全池。
    /// </summary>
    public static void SetSkinPool(string npcKey, params string[] skinNames)
    {
        if (!string.IsNullOrEmpty(npcKey) && skinNames is { Length: > 0 })
            SkinPools[npcKey] = skinNames;
    }

    /// <summary>
    /// 按 NPC 定义抽取皮肤：优先该 key 的限定池，否则全池均匀随机。
    /// 无任何皮肤可用时返回 null（NPC 保持默认干净外观）。
    /// </summary>
    public static string? PickSkin(NpcDefinition def, System.Random rng)
    {
        if (SkinNames.Count == 0 || rng == null)
            return null;

        if (def != null && SkinPools.TryGetValue(def.Key, out var pool))
        {
            var valid = new List<string>(pool.Length);
            foreach (var name in pool)
            {
                if (HasSkin(name))
                    valid.Add(name);
            }

            if (valid.Count > 0)
                return valid[rng.Next(valid.Count)];
        }

        return SkinNames[rng.Next(SkinNames.Count)];
    }
}
