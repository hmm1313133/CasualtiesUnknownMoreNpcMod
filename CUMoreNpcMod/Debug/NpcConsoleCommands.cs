using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Ecology;
using UnityEngine;

namespace CUMoreNpcMod.DebugTools;

/// <summary>
/// 游戏原生控制台命令（ConsoleScript.Commands，ConsoleScript.cs:27）：
///   npcspawn [type] [count] [position] — 生成指定类型 NPC（默认玩家附近 15-40 格有地面处）
///   npcremove [type|all] [count]       — 删除指定类型 NPC（按离玩家距离从近到远，默认全部）
///   npclist                            — 列出当前活动 NPC
/// 注册时机：Harmony Postfix 挂在 ConsoleScript.RegisterAllCommands（ConsoleScript.cs:505）之后，
/// 保证原生命令先注册（ConsoleScript.Start:148 只在 Commands.Count==0 时注册原生，
/// 本 Mod 绝不可在其之前写入 Commands，否则原生命令全部丢失）。
/// 命令内抛 Exception 会被 TryExecuteCommand（ConsoleScript.cs:214-221）捕获并以橙色显示在控制台。
/// </summary>
public static class NpcConsoleCommands
{
    private static bool _registered;

    /// <summary>幂等注册（Postfix 与插件启动兜底双入口，重复调用安全）。</summary>
    public static void Register()
    {
        if (_registered) return;
        try
        {
            if (ConsoleScript.SearchExact("npcspawn") == null)
                ConsoleScript.Commands.Add(new Command(
                "npcspawn",
                "Spawns NPCs of a given type. Run without arguments to list types. (CUMoreNpcMod)",
                SpawnCmd,
                new Dictionary<int, List<string>>
                {
                    { 0, NpcFrameworkApi.Catalog.Select(d => d.Key).ToList() },
                },
                ("string type", "NPC type key"),
                ("int count", "Optional amount to spawn (default 1, max 20)"),
                ("position", "Optional spawn position (default: on ground near player)")));

            if (ConsoleScript.SearchExact("npcremove") == null)
                ConsoleScript.Commands.Add(new Command(
                    "npcremove",
                    "Removes NPCs of a given type (closest to player first). (CUMoreNpcMod)",
                    RemoveCmd,
                    new Dictionary<int, List<string>>
                    {
                        { 0, NpcFrameworkApi.Catalog.Select(d => d.Key).Concat(new[] { "all" }).ToList() },
                    },
                    ("string type", "NPC type key, or \"all\""),
                    ("int count", "Optional max amount to remove (default: all matching)")));

            if (ConsoleScript.SearchExact("npclist") == null)
                ConsoleScript.Commands.Add(new Command(
                    "npclist",
                    "Lists all active NPCs with type, health and position. (CUMoreNpcMod)",
                    ListCmd,
                    null));

            if (ConsoleScript.SearchExact("ecologystatus") == null)
                ConsoleScript.Commands.Add(new Command(
                    "ecologystatus",
                    "Shows NPC ecology phase, timers, population and placement diagnostics. (CUMoreNpcMod)",
                    EcologyStatusCmd,
                    null));

            if (ConsoleScript.SearchExact("companion") == null)
                ConsoleScript.Commands.Add(new Command(
                    "companion",
                    "Companion emotion debug: companion [mood|trauma|affection <value>] [trigger comfort|hug|crisis|despair|intervene|mindwipe]. (CUMoreNpcMod)",
                    CompanionCmd,
                    null));

            if (ConsoleScript.SearchExact("npcrename") == null)
                ConsoleScript.Commands.Add(new Command(
                    "npcrename",
                    "Renames your nearest companion: npcrename <name...> (no argument or \"clear\" resets to default). (CUMoreNpcMod)",
                    RenameCmd,
                    null));

            _registered = true;
            Plugin.Log.LogInfo("[NpcCmd] Console commands registered: npcspawn / npcremove / npclist / ecologystatus / companion / npcrename");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcCmd] Register failed: {ex.Message}");
        }
    }

    // ─── npcspawn ───

    private static void SpawnCmd(string[] args)
    {
        // 无参数：列出可用类型（含禁用标记，禁用类型仍可用命令生成——管理命令不受生成开关限制）
        if (args.Length < 2)
        {
            var keys = string.Join(", ", NpcFrameworkApi.Catalog.Select(d => d.Enabled ? d.Key : d.Key + "(disabled)"));
            Echo($"NPC types: {keys}");
            return;
        }

        var def = NpcFrameworkApi.Catalog.FirstOrDefault(d => d.Key.Equals(args[1], StringComparison.OrdinalIgnoreCase))
            ?? throw new Exception($"Unknown NPC type \"{args[1]}\". Types: {string.Join(", ", NpcFrameworkApi.Catalog.Select(d => d.Key))}");

        var count = 1;
        if (args.Length > 2 && (!int.TryParse(args[2], out count) || count < 1))
            throw new Exception($"\"{args[2]}\" is not a valid count! (1-20)");
        count = Mathf.Min(count, 20);

        Vector2? pos = null;
        if (args.Length > 3)
            pos = ParsePosition(args[3]);

        var spawned = NpcSpawnManager.SpawnOfType(def, count, pos);
        if (spawned == 0)
            throw new Exception("Spawn failed (not spawn authority, or entity creation failed - check BepInEx log).");
        Echo($"Spawned {spawned}x \"{def.Key}\".");
    }

    // ─── npcremove ───

    private static void RemoveCmd(string[] args)
    {
        if (args.Length < 2)
            throw new Exception("Expected NPC type key or \"all\".");
        var key = args[1];

        int? count = null;
        if (args.Length > 2)
        {
            if (!int.TryParse(args[2], out var c) || c < 1)
                throw new Exception($"\"{args[2]}\" is not a valid count!");
            count = c;
        }

        // 先收集再删除：DestroyNpc 会修改 Instances 列表
        var player = PlayerCamera.main?.body;
        var matches = NpcController.Instances
            .Where(n => key.Equals("all", StringComparison.OrdinalIgnoreCase)
                || n.Definition.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => player != null && n.Body != null
                ? Vector2.Distance(n.Body.transform.position, player.transform.position)
                : 0f)
            .ToList();
        if (count.HasValue)
            matches = matches.Take(count.Value).ToList();

        if (matches.Count == 0)
        {
            Echo($"No active NPCs matching \"{key}\".");
            return;
        }

        foreach (var npc in matches)
            npc.DestroyNpc();
        Echo($"Removed {matches.Count} NPC(s) matching \"{key}\".");
    }

    // ─── npclist ───

    private static void ListCmd(string[] args)
    {
        if (NpcController.Count == 0)
        {
            Echo("No active NPCs.");
            return;
        }

        var lines = NpcController.Instances.Select(n =>
        {
            var pos = n.Body != null ? (Vector2)n.Body.transform.position : Vector2.zero;
            var fitness = Mathf.RoundToInt(NpcHealthState.Capture(n.Body).CombatFitness * 100f);
            return $"{n.Definition.Key} fitness={fitness}% pos=({pos.x:F0},{pos.y:F0}) alive={n.IsAlive}";
        });
        Echo($"Active NPCs ({NpcController.Count}):\n" + string.Join("\n", lines));
    }

    private static void EcologyStatusCmd(string[] args)
    {
        var runtime = EcologyRuntime.Current;
        if (runtime == null)
        {
            Echo("Ecology runtime unavailable.");
            return;
        }

        var authority = NpcKrokMpCompat.IsSpawnAuthority();
        Echo(string.Format(CultureInfo.InvariantCulture,
            "Ecology: phase={0} authority={1} layer={2}\n" +
            "Raider: target={3} actual={4} pending={5} deficit={6}\n" +
            "Timers: grace={7:0.0}s maintenance={8:0.0}s\n" +
            "Limits: live={9}/{10} corpses={11} reserved={12}\n" +
            "Placement: lastFailure={13}\n" +
            "Companion: roster={14} entities={15} pendingRestore={16}",
            runtime.Phase, authority, runtime.Layer,
            runtime.RaiderTarget, runtime.RaiderActual, runtime.PendingSpawns, runtime.RaiderDeficit,
            runtime.GraceRemainingSeconds, runtime.MaintenanceRemainingSeconds,
            runtime.Ledger.LiveCount, runtime.HardCap, runtime.Ledger.CorpseCount, runtime.Budget.Reserved,
            runtime.LastPlacementFailure, runtime.CompanionRoster.Count,
            runtime.CompanionRoster.ActiveCount, runtime.CompanionRoster.PendingCount));
    }

    // ─── companion（情感系统调试，情感重设计 §6） ───

    private static NpcController? FindNearestCompanionController()
    {
        var player = PlayerCamera.main?.body;
        NpcController? best = null;
        var bestDist = float.MaxValue;
        foreach (var npc in NpcController.Instances)
        {
            if (!npc.IsAlive || npc.Behavior is not Behavior.CompanionBehavior) continue;
            var dist = player != null
                ? Vector2.Distance(npc.Body.transform.position, player.transform.position)
                : 0f;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = npc;
            }
        }
        return best;
    }

    private static Behavior.CompanionBehavior? FindNearestCompanion() =>
        FindNearestCompanionController()?.Behavior as Behavior.CompanionBehavior;

    // ─── npcrename（伙伴重命名，与命令菜单"取名"共用 CompanionNameStore） ───

    private static void RenameCmd(string[] args)
    {
        var ctrl = FindNearestCompanionController()
            ?? throw new Exception("No living companion nearby. Spawn one with: npcspawn companion");

        if (args.Length < 2 || args[1].Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            ctrl.RenameCompanion(null);
            Echo($"Companion name reset to default ({ctrl.Definition.DisplayName}).");
            return;
        }

        // 名字允许含空格：拼接全部参数
        var name = string.Join(" ", args, 1, args.Length - 1);
        if (!ctrl.RenameCompanion(name))
            throw new Exception("Rename failed (no alive player nearby to assign companion ownership).");
        Echo($"Companion renamed to \"{ctrl.GetDisplayName()}\".");
    }

    private static void CompanionCmd(string[] args)
    {
        var comp = FindNearestCompanion()
            ?? throw new Exception("No living companion nearby. Spawn one with: npcspawn companion");

        // 无参数：状态总览
        if (args.Length < 2)
        {
            var e = comp.Emotion;
            Echo(string.Format(CultureInfo.InvariantCulture,
                "Companion: mood={0:0.0} ({1}) trauma={2:0.0} affection={3} mindwiped={4} crisis={5} despairElapsed={6:0}s hugCd={7:0}s mindwipe={8}",
                e.Mood, e.Tier, e.Trauma, comp.Affection, e.IsMindwiped, e.Crisis, e.DespairElapsed, comp.HugCooldownRemaining,
                comp.MindwipeInProgress ? "in-progress" : "none"));
            return;
        }

        var sub = args[1].ToLowerInvariant();
        switch (sub)
        {
            case "mood":
            case "trauma":
            case "affection":
            {
                if (args.Length < 3 || !float.TryParse(args[2], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var value))
                    throw new Exception($"Expected numeric value: companion {sub} <value>");
                if (sub == "mood") comp.Emotion.DebugSetMood(value);
                else if (sub == "trauma") comp.Emotion.DebugSetTrauma(value);
                else comp.DebugSetAffection((int)value);
                Echo($"Companion {sub} set to {value:0.##}.");
                break;
            }
            case "trigger":
            {
                if (args.Length < 3)
                    throw new Exception("Expected: companion trigger comfort|hug|crisis|despair|intervene|mindwipe");
                switch (args[2].ToLowerInvariant())
                {
                    case "comfort":
                        comp.DebugForceComfort();
                        Echo("Companion forced to comfort the player.");
                        break;
                    case "hug":
                        comp.DebugForceHug();
                        Echo("Companion forced to hug the player.");
                        break;
                    case "crisis":
                        comp.Emotion.DebugSetCrisis(Behavior.CompanionCrisisStage.Crisis);
                        Echo("Companion forced into Crisis (crouching breakdown).");
                        break;
                    case "despair":
                        comp.Emotion.DebugSetCrisis(Behavior.CompanionCrisisStage.Despair);
                        Echo("Companion forced into Despair.");
                        break;
                    case "intervene":
                    {
                        var p = PlayerCamera.main?.body;
                        if (p == null || !p.alive)
                            throw new Exception("No living local player to intervene for.");
                        comp.DebugForceIntervention(p);
                        Echo("Companion forced to intervene (self-harm rescue run).");
                        break;
                    }
                    case "mindwipe":
                        if (!comp.BeginVoluntaryMindwipe())
                            throw new Exception("Mindwipe refused (already mindwiped or in progress).");
                        Echo("Companion began mindwipe sequence (lastwords -> convulsion -> sleep).");
                        break;
                    default:
                        throw new Exception($"Unknown trigger \"{args[2]}\". Available: comfort, hug, crisis, despair, intervene, mindwipe");
                }
                break;
            }
            default:
                throw new Exception($"Unknown subcommand \"{args[1]}\". Available: mood, trauma, affection, trigger");
        }
    }

    // ─── 工具 ───

    /// <summary>位置解析，与原生控制台同约定（ConsoleScript.ParsePosition:1421）。</summary>
    private static Vector2? ParsePosition(string s)
    {
        switch (s.ToLowerInvariant())
        {
            case "cursor":
                return Camera.main.ScreenToWorldPoint(Input.mousePosition);
            case "player":
            {
                var p = PlayerCamera.main?.body;
                return p != null ? (Vector2)p.transform.position : null;
            }
            case "random":
                return null; // 走默认"玩家附近找地面"逻辑
            default:
            {
                var parts = s.Split(',');
                if (parts.Length == 2
                    && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                    return new Vector2(x, y);
                throw new Exception($"\"{s}\" is not a valid position! (cursor/player/random/#,#)");
            }
        }
    }

    /// <summary>
    /// 输出到控制台日志与 BepInEx 日志。
    /// ConsoleScript.Alert（ConsoleScript.cs:1509）经 "log" 原生命令写入控制台历史；
    /// 控制台未激活时会顺带打开控制台（命令本就经控制台触发，无副作用）。
    /// </summary>
    private static void Echo(string msg)
    {
        Plugin.Log.LogInfo($"[NpcCmd] {msg}");
        try { ConsoleScript.instance?.Alert(msg); }
        catch (Exception ex) { Plugin.Log.LogDebug($"[NpcCmd] Console echo failed: {ex.Message}"); }
    }
}
