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
///   companionarmed [weapon] [mags] [position] — 生成持枪同伴（枪械满弹匣 + 备用弹匣）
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

        // 逐条隔离注册：单条构造失败（如补全表键冲突）不影响其余命令
        TryRegister("npcspawn", () => new Command(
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

        TryRegister("npcremove", () => new Command(
            "npcremove",
            "Removes NPCs of a given type (closest to player first). (CUMoreNpcMod)",
            RemoveCmd,
            new Dictionary<int, List<string>>
            {
                { 0, NpcFrameworkApi.Catalog.Select(d => d.Key).Concat(new[] { "all" }).ToList() },
            },
            ("string type", "NPC type key, or \"all\""),
            ("int count", "Optional max amount to remove (default: all matching)")));

        TryRegister("npclist", () => new Command(
            "npclist",
            "Lists all active NPCs with type, health and position. (CUMoreNpcMod)",
            ListCmd,
            null));

        TryRegister("npcnav", () => new Command(
            "npcnav",
            "Input-sequence planner: npcnav [stats|on|off|clear|bench [radius] [maxSpans] [warm]|bench stop|simcheck on [all]|simcheck off|report|reset|autotest start [phaseMinutes] [benchRadius] [maxSpans]|autotest stop|status|report]. (CUMoreNpcMod)",
            NavCmd,
            new Dictionary<int, List<string>>
            {
                { 0, new List<string> { "stats", "on", "off", "clear", "bench", "simcheck", "autotest" } },
                { 1, new List<string> { "on", "off", "report", "reset", "stop", "start", "status", "0", "1", "2" } },
            },
            ("string action", "Optional: stats (default), on, off, clear, bench, simcheck"),
            ("string arg", "bench: chunk radius or stop; simcheck: on/off/report/reset"),
            ("string arg2", "bench: max spans; simcheck on: all = include NPCs")));

        TryRegister("npcai", () => new Command(
            "npcai",
            "Behavior task arbiter: npcai [status|log [n]|arbiter on|off|config]. Status/log target the NPC nearest to you. (CUMoreNpcMod)",
            AiCmd,
            new Dictionary<int, List<string>> { { 0, new List<string> { "status", "log", "arbiter" } } },
            ("string action", "Optional: status (default), log, arbiter"),
            ("string value", "log: count (default 8); arbiter: on, off, config")));

        TryRegister("ecologystatus", () => new Command(
            "ecologystatus",
            "Shows NPC ecology phase, timers, population and placement diagnostics. (CUMoreNpcMod)",
            EcologyStatusCmd,
            null));

        TryRegister("companion", () => new Command(
            "companion",
            "Companion emotion debug: companion [mood|trauma|affection <value>] [trigger comfort|hug|crisis|despair|intervene|mindwipe]. (CUMoreNpcMod)",
            CompanionCmd,
            null));

        TryRegister("npcrename", () => new Command(
            "npcrename",
            "Renames your nearest companion: npcrename <name...> (no argument or \"clear\" resets to default). (CUMoreNpcMod)",
            RenameCmd,
            null));

        TryRegister("companionarmed", () => new Command(
            "companionarmed",
            "Spawns a companion armed with a gun and reserve ammo: companionarmed [weapon] [mags] [position]. (CUMoreNpcMod)",
            ArmedCompanionCmd,
            // 补全表只写 key 0：Command 构造器会把下方参数提示元组按序写入后续槽位，
            // 显式占用 key>=1 会与其冲突抛 "same key has already been added"
            new Dictionary<int, List<string>>
            {
                { 0, ArmedWeapons.ToList() },
            },
            ("string weapon", "Optional gun id (default rifle)"),
            ("int mags", "Optional reserve magazines (default 3, max 10)"),
            ("position", "Optional spawn position (default: on ground near player)")));

        _registered = true;
        Plugin.Log.LogInfo("[NpcCmd] Console commands registered: npcspawn / npcremove / npclist / npcnav / npcai / ecologystatus / companion / npcrename / companionarmed");
    }

    /// <summary>注册单条命令，已存在则跳过，构造/添加异常仅警告不中断其余命令。</summary>
    private static void TryRegister(string name, Func<Command> factory)
    {
        try
        {
            if (ConsoleScript.SearchExact(name) == null)
                ConsoleScript.Commands.Add(factory());
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcCmd] Register \"{name}\" failed: {ex.Message}");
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

    // ─── companionarmed（生成持枪同伴，枪械 + 备用弹匣） ───

    /// <summary>可选枪械（与游戏原生 Item.SetupItems 注册表一致）。</summary>
    private static readonly string[] ArmedWeapons = { "rifle", "shotgun", "pistol", "makeshiftrifle" };

    private static void ArmedCompanionCmd(string[] args)
    {
        var def = NpcFrameworkApi.Catalog.FirstOrDefault(d => d.Key.Equals("companion", StringComparison.OrdinalIgnoreCase))
            ?? throw new Exception("Companion NPC definition not found.");

        var weapon = "rifle";
        if (args.Length > 1)
        {
            weapon = args[1].ToLowerInvariant();
            if (!ArmedWeapons.Contains(weapon))
                throw new Exception($"Unknown weapon \"{args[1]}\". Available: {string.Join(", ", ArmedWeapons)}");
        }

        var mags = 3;
        if (args.Length > 2 && (!int.TryParse(args[2], out mags) || mags < 0 || mags > 10))
            throw new Exception($"\"{args[2]}\" is not a valid reserve mag count! (0-10)");

        Vector2? pos = null;
        if (args.Length > 3)
            pos = ParsePosition(args[3]);

        // 记录生成前实例，生成后取差集定位新同伴
        var before = NpcController.Instances.ToList();
        if (NpcSpawnManager.SpawnOfType(def, 1, pos) == 0)
            throw new Exception("Spawn failed (not spawn authority, or entity creation failed - check BepInEx log).");
        var ctrl = NpcController.Instances.Except(before).FirstOrDefault()
            ?? throw new Exception("Companion spawned but controller lookup failed (check BepInEx log).");

        if (!NpcEquipment.EquipSpecific(ctrl.Body, weapon, NpcEquipment.Slot.Weapon))
            throw new Exception($"Weapon \"{weapon}\" equip failed (Resources.Load returned null?).");

        // 满弹匣 + 设置备用弹匣数（弹药模型：备用弹匣抽象计数，见 NpcCombatHandler §3.2）
        var gun = ctrl.Body.GetItem(0)?.GetComponent<GunScript>();
        if (gun != null)
        {
            gun.roundsInMag = gun.magCapacity;
            gun.hasMag = true;
        }
        ctrl.Behavior?.RestoreAmmoState(mags, outOfAmmo: false);

        Echo($"Spawned armed companion: weapon={weapon}, reserveMags={mags}.");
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

    // ─── npcnav ───

    private static void NavCmd(string[] rawArgs)
    {
        // ConsoleScript.TryExecuteCommand 传入的 args[0] 是命令名本身（同 SpawnCmd 用 args[1] 取第一个参数）
        var args = rawArgs.Length > 0 ? rawArgs.Skip(1).ToArray() : rawArgs;
        var action = args.Length > 0 ? args[0].ToLowerInvariant() : "stats";
        switch (action)
        {
            case "on":
                Behavior.SurfaceNavigator.Enabled = true;
                Echo("Input-sequence planner ON");
                return;
            case "off":
                Behavior.SurfaceNavigator.Enabled = false;
                Echo("Input-sequence planner OFF (legacy PathFollower/NpcMotor)");
                return;
            case "clear":
                Behavior.NpcPathfinder.ClearAllCaches();
                Echo("Pathfinding caches cleared (WorldGrid, SurfaceGraph, legacy caches)");
                return;
            case "autotest":
                NpcAutoTest.Handle(args.Skip(1).ToArray());
                return;
            case "dumpmap":
            {
                // npcnav dumpmap [路径]：导出整层地形（方块/属性/液体/绳索/建筑碰撞体）给离线沙盒
                try
                {
                    var p = MapDump.Write(args.Length > 1 ? args[1] : null);
                    Echo($"地图已导出：{p}（绳索 {MapDump.LastRopes}，Climbable {MapDump.LastClimbables}，其中未激活 {MapDump.LastInactiveRopes}，建筑碰撞体 {MapDump.LastBuildings}）");
                }
                catch (Exception ex) { Echo($"导出失败：{ex.Message}"); }
                return;
            }
            case "dump":
            {
                // npcnav dump [halfWidth=30] [halfHeight=18]
                int hw = args.Length > 1 && int.TryParse(args[1], out var w0) ? Mathf.Clamp(w0, 5, 60) : 30;
                int hh = args.Length > 2 && int.TryParse(args[2], out var h0) ? Mathf.Clamp(h0, 5, 40) : 18;
                NavBench.Dump(hw, hh);
                return;
            }
            case "bench":
            {
                // npcnav bench [chunkRadius=0] [maxSpans=300] [warm] | npcnav bench stop
                if (args.Length > 1 && args[1].Equals("stop", StringComparison.OrdinalIgnoreCase)) { NavBench.Stop(); return; }
                int radius = args.Length > 1 && int.TryParse(args[1], out var rr) ? rr : 0;
                int max = args.Length > 2 && int.TryParse(args[2], out var mm) ? mm : 300;
                bool warm = args.Any(a => a.Equals("warm", StringComparison.OrdinalIgnoreCase));
                NavBench.Start(radius, max, !warm);
                return;
            }
            case "simcheck":
            {
                // npcnav simcheck [on|off|report|reset] [all]
                var sub = args.Length > 1 ? args[1].ToLowerInvariant() : "report";
                bool all = args.Any(a => a.Equals("all", StringComparison.OrdinalIgnoreCase));
                switch (sub)
                {
                    case "on":
                        SimCheck.Enabled = true;
                        SimCheck.IncludeNpcs = all;
                        Echo($"simcheck ON ({(all ? "player + NPCs" : "player only")}); jump around, then: npcnav simcheck report");
                        return;
                    case "off":
                        SimCheck.Enabled = false;
                        Echo("simcheck OFF");
                        break;
                    case "reset":
                        SimCheck.Reset();
                        Echo("simcheck results cleared");
                        return;
                }
                foreach (var line in SimCheck.Report()) Echo(line);
                return;
            }
        }

        int launches = Behavior.SurfaceGraph.StatLaunches;
        int ok = Behavior.SurfaceGraph.StatSuccess;
        float rate = launches > 0 ? 100f * ok / launches : 0f;
        Echo($"planner={(Behavior.SurfaceNavigator.Enabled ? "ON" : "OFF")} chunks={Behavior.SurfaceGraph.ChunkCount} buckets={Behavior.SurfaceGraph.BucketCount} ropes={Behavior.NpcTraversalSim.Ropes.Length}");
        Echo($"maneuvers: launched={launches} landedOnTarget={ok} ({rate:F0}%) wrongSpan={Behavior.SurfaceGraph.StatWrongSpan} aborted={Behavior.SurfaceGraph.StatAborted} recovered={Behavior.SurfaceGraph.StatRecovered} rejected={Behavior.SurfaceGraph.StatRejected}");
        Echo($"invalidation: cellChanges={Behavior.SurfaceGraph.StatCellChanges} edgeListsDropped={Behavior.SurfaceGraph.StatEdgeListsDropped} dynamic={Behavior.SurfaceGraph.StatDynamicInvalidations} chunkRebuilds={Behavior.SurfaceGraph.StatChunkRebuilds} spansReused={Behavior.SurfaceGraph.StatSpansReused} maxStep={Behavior.ManeuverGen.StatMaxStepMs:F1}ms");
        var wl = Behavior.SurfaceGraph.ByLaunchSpan;
        var wt = Behavior.SurfaceGraph.ByLandSpan;
        string WidthLine(Behavior.SurfaceGraph.WidthCounters c) => string.Join(" ", Enumerable.Range(0, Behavior.SurfaceGraph.WidthBucketCount)
            .Where(i => c.Launches[i] > 0 || c.Success[i] > 0 || c.WrongSpan[i] > 0 || c.Aborted[i] > 0)
            .Select(i => $"{Behavior.SurfaceGraph.WidthBucketName(i)} launched={c.Launches[i]} ok={c.Success[i]} wrong={c.WrongSpan[i]} aborted={c.Aborted[i]}"));
        Echo($"by launch span width: {WidthLine(wl)}");
        Echo($"by land span width: {WidthLine(wt)}");
        int builds = Behavior.SurfaceGraph.StatEdgeBuilds;
        Echo($"edge builds={builds} sims={Behavior.SurfaceGraph.StatSims} total={Behavior.SurfaceGraph.StatEdgeBuildMs:F0}ms avg={(builds > 0 ? Behavior.SurfaceGraph.StatEdgeBuildMs / builds : 0):F2}ms/span");
        Echo($"prewarm built={Behavior.SurfacePrewarm.StatBuilt} ({Behavior.SurfacePrewarm.StatMs:F0}ms, max slice {Behavior.SurfacePrewarm.StatMaxSliceMs:F1}ms) queued={Behavior.SurfacePrewarm.QueueRemaining} skippedFanOuts={Behavior.ManeuverGen.StatSkippedFanOuts}");
        Echo($"planner max frame {Behavior.SurfacePlanner.StatMaxFrameMs:F1}ms");
        Echo($"NavQuery.CanReach: {Behavior.NavQuery.StatQueries} queries yes={Behavior.NavQuery.StatYes} no={Behavior.NavQuery.StatNo} pending={Behavior.NavQuery.StatPending} cached={Behavior.NavQuery.StatCacheHits}");
        var unav = Behavior.SurfaceNavigator.StatUnavailable;
        int unavTotal = unav.Sum();
        int ticks = Math.Max(1, Behavior.SurfaceNavigator.StatTicks);
        var reasons = string.Join(" ", Enumerable.Range(0, unav.Length).Where(i => unav[i] > 0)
            .Select(i => $"{(Behavior.SurfaceNavigator.UnavReason)i}={unav[i]}"));
        Echo($"fallback to legacy: {100.0 * unavTotal / ticks:F1}% of {ticks} ticks  {reasons}  freeStarts={Behavior.SurfaceNavigator.StatFreeStarts}");
        Echo($"plans={Behavior.SurfacePlanner.StatPlans} found={Behavior.SurfacePlanner.StatFound} partial={Behavior.SurfacePlanner.StatPartial} noPath={Behavior.SurfacePlanner.StatNoPath} budget={Behavior.SurfacePlanner.StatBudget} total={Behavior.SurfacePlanner.StatPlanMs:F0}ms");
    }

    // ─── npcai（阶段 2 任务仲裁器调试） ───

    private static void AiCmd(string[] args)
    {
        var action = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        if (action == "arbiter")
        {
            var value = args.Length > 1 ? args[1].ToLowerInvariant() : "";
            Plugin.TaskArbiterOverride = value switch
            {
                "on" => true,
                "off" => false,
                "config" => null,
                _ => throw new Exception("Usage: npcai arbiter on|off|config"),
            };
            Echo($"Task arbiter {(Plugin.UseTaskArbiter ? "ON" : "OFF (legacy priority chain / FSM)")}" +
                 (Plugin.TaskArbiterOverride.HasValue ? " (console override)" : " (from config)"));
            return;
        }

        var ctrl = FindNearestNpcController()
            ?? throw new Exception("No living NPC nearby.");
        var behavior = ctrl.Behavior ?? throw new Exception("Nearest NPC has no behavior.");
        var arbiter = behavior.TaskArbiter;
        var header = $"{ctrl.Definition.Key}#{ctrl.Body.GetInstanceID()} state={behavior.State} " +
                     $"arbiter={(Plugin.UseTaskArbiter ? "ON" : "OFF")}";
        if (behavior is Behavior.CompanionBehavior companion)
            header += $" order={companion.Order}";

        switch (action)
        {
            case "status":
                Echo(header);
                Echo(arbiter != null ? arbiter.Describe(behavior.Cooldowns) : "arbiter not built (legacy path or not ticked yet)");
                Echo(behavior.Threats.Describe());
                if (behavior is Behavior.CompanionBehavior comp)
                    Echo(comp.DescribeCompanion());
                else if (behavior is Behavior.RaiderBehavior raider)
                    Echo(raider.DescribeRaider());
                return;
            case "log":
            {
                var n = args.Length > 1 && int.TryParse(args[1], out var parsed) ? Mathf.Clamp(parsed, 1, 16) : 8;
                Echo(header);
                if (arbiter == null)
                {
                    Echo("arbiter not built (legacy path or not ticked yet)");
                    return;
                }
                var lines = arbiter.RecentSwitches(n).ToList();
                Echo(lines.Count > 0 ? string.Join("\n", lines) : "no task switches recorded");
                return;
            }
            default:
                throw new Exception("Usage: npcai [status|log [n]|arbiter on|off|config]");
        }
    }

    private static NpcController? FindNearestNpcController()
    {
        var player = PlayerCamera.main?.body;
        if (player == null) return null;
        NpcController? best = null;
        var bestDist = float.MaxValue;
        foreach (var ctrl in NpcController.Instances)
        {
            if (ctrl == null || !ctrl.IsAlive || ctrl.Body == null) continue;
            var d = Vector2.Distance(player.transform.position, ctrl.Body.transform.position);
            if (d < bestDist) { bestDist = d; best = ctrl; }
        }
        return best;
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
