using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace CUMoreNpcMod.Ecology;

/// <summary>
/// 伙伴自定义名存储：CompanionId → 玩家取名。
/// 游戏原生存档（SaveSystem）只序列化玩家，不保存任何 NPC，因此 Mod 侧自行落盘到
/// persistentDataPath/CUMoreNpcMod/companion_names.json（与游戏存档同目录族，随系统用户配置持久）。
/// CompanionId 在跨层转移（CompanionTransitionService/CompanionSnapshot）中保持稳定，
/// 同一伙伴换层后名字不丢；多伙伴按各自 CompanionId 独立命名。
/// 写入即落盘；文件缺失/损坏时静默回退空表。
/// </summary>
public static class CompanionNameStore
{
    public const int MaxNameLength = 16;

    private static readonly Dictionary<Guid, string> _names = new();
    private static bool _loaded;

    private static string StorePath =>
        Path.Combine(Application.persistentDataPath ?? ".", "CUMoreNpcMod", "companion_names.json");

    /// <summary>清洗玩家输入：去首尾空白、剔除命名通道分隔符 '|' 与控制字符、限长。结果为空白返回 null。</summary>
    public static string? Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var c in raw.Trim())
        {
            if (c == '|' || char.IsControl(c)) continue;
            sb.Append(c);
            if (sb.Length >= MaxNameLength) break;
        }
        var name = sb.ToString().Trim();
        return name.Length > 0 ? name : null;
    }

    public static bool TryGet(Guid companionId, out string name)
    {
        EnsureLoaded();
        return _names.TryGetValue(companionId, out name!);
    }

    /// <summary>设置或清除（name 清洗后为空白则清除）自定义名，立即落盘。</summary>
    public static void Set(Guid companionId, string? name)
    {
        EnsureLoaded();
        var sanitized = Sanitize(name);
        if (sanitized == null) _names.Remove(companionId);
        else _names[companionId] = sanitized;
        Save();
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var path = StorePath;
            if (!File.Exists(path)) return;
            var data = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(path));
            if (data == null) return;
            foreach (var kv in data)
            {
                if (!Guid.TryParse(kv.Key, out var id)) continue;
                var sanitized = Sanitize(kv.Value);
                if (sanitized != null) _names[id] = sanitized;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[CompanionNameStore] Load failed: {ex.Message}");
        }
    }

    private static void Save()
    {
        try
        {
            var path = StorePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var data = new Dictionary<string, string>(_names.Count);
            foreach (var kv in _names)
                data[kv.Key.ToString()] = kv.Value;
            File.WriteAllText(path, JsonConvert.SerializeObject(data));
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[CompanionNameStore] Save failed: {ex.Message}");
        }
    }
}
