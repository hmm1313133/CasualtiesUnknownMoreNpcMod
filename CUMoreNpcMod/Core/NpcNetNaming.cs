namespace CUMoreNpcMod.Core;

/// <summary>
/// 联机 NPC 元数据的名字编码通道。
///
/// 原理：KrokMP CharSync.PackData2 会把非玩家 NetBody 的 bodyname 可靠同步给每个客户端，
/// 且 players_requested_info 机制保证迟加入玩家自动补发——这是零成本、迟加入安全的
/// 内建元数据通道（NetBodySyncPacket 本体零外观字段）。
///
/// 格式：CU|{npcKey}|{skinName}|{displayName}（Split('|', 4) 解析，skinName 为 "-" 表示默认外观）。
/// 服务器生成时编码，客户端 NpcKrokMpClientPatches 解码后把 bodyname 还原为 displayName；
/// tooltip 显示经 prefix 补丁剥离编码段兜底。
/// </summary>
public static class NpcNetNaming
{
    public const string PrefixTag = "CU|";
    public const string NoSkin = "-";

    /// <summary>编码 NPC 元数据到名字（displayName 中的分隔符会被替换）。</summary>
    public static string Encode(string npcKey, string? skinName, string displayName)
    {
        var safeDisplay = (displayName ?? npcKey).Replace('|', '/');
        return $"CU|{npcKey}|{skinName ?? NoSkin}|{safeDisplay}";
    }

    /// <summary>尝试解析编码名字。非我方编码（玩家/其他 mod 的 NetBody）返回 false。</summary>
    public static bool TryParse(string? name, out string npcKey, out string? skinName, out string displayName)
    {
        npcKey = string.Empty;
        skinName = null;
        displayName = string.Empty;

        if (string.IsNullOrEmpty(name) || !name.StartsWith(PrefixTag, System.StringComparison.Ordinal))
            return false;

        var parts = name.Split(new[] { '|' }, 4);
        if (parts.Length < 4 || parts[0] != "CU")
            return false;

        npcKey = parts[1];
        skinName = parts[2] == NoSkin ? null : parts[2];
        displayName = parts[3];
        return npcKey.Length > 0;
    }
}
