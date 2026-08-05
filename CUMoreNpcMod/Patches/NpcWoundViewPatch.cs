using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.DebugTools;
using CUMoreNpcMod.Util;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 悬停 NPC 按 R（woundview 键）打开该 NPC 的健康菜单（WoundView）。
/// 实现参考 KrokMP 联机 Mod 查看队友健康面板的做法
/// （PlayerCamera_ToggleWoundView_MultiplayerPatch）：打开前把 WoundView.body 切到目标身体，
/// 关闭后复位回玩家身体。WoundView.UpdateView 每帧会把 PlayerCamera.selectedLimb
/// 同步为当前身体的悬停肢体，因此拖药到肢体 / 特殊操作（止血带、取弹片、复位等）
/// 天然作用于 NPC，无需改动用药链路。
/// 联机时让位给 KrokMP（它对 NetBody NPC 已提供同等能力），本补丁仅在单机生效。
/// </summary>
[HarmonyPatch(typeof(PlayerCamera), "ToggleWoundView")]
public static class NpcWoundViewPatch
{
    internal static ConfigEntry<bool> EnabledEntry { get; set; } = null!;
    internal static ConfigEntry<bool> UnconsciousOnlyEntry { get; set; } = null!;
    internal static ConfigEntry<bool> InventoryEnabledEntry { get; set; } = null!;
    internal static ConfigEntry<float> MaxDistanceEntry { get; set; } = null!;

    private static bool Enabled => EnabledEntry?.Value != false;

    private sealed class NpcLimbIcon
    {
        public Image Image { get; }
        public Body Body { get; }

        public NpcLimbIcon(Image image, Body body)
        {
            Image = image;
            Body = body;
        }
    }

    private static readonly List<NpcLimbIcon> NpcLimbIcons = new();

    [HarmonyPrefix]
    public static void Prefix(PlayerCamera __instance)
    {
        var view = WoundView.view;
        if (view == null || __instance.woundView == null) return;
        if (__instance.woundView.activeSelf) return; // 关闭路径由 Postfix 复位

        var target = ResolveHoveredNpc(__instance);
        if (target != null)
            SetTarget(view, target, __instance);
        else if (view.body != __instance.body)
            ResetTarget(view, __instance); // 无 NPC 目标时确保回到玩家自身
    }

    [HarmonyPostfix]
    public static void Postfix(PlayerCamera __instance)
    {
        var view = WoundView.view;
        if (view == null || __instance.woundView == null) return;
        if (!__instance.woundView.activeSelf && view.body != __instance.body)
            ResetTarget(view, __instance);
    }

    /// <summary>本帧玩家按 R 且悬停在可查看的 NPC 上时返回其身体，否则 null。</summary>
    private static Body? ResolveHoveredNpc(PlayerCamera cam)
    {
        if (!Enabled || NpcKrokMpCompat.IsNetworkClient) return null; // 仅联机客户端交给 KrokMP
        if (!Input.GetKeyDown(KeyBinds.GetBind("woundview"))) return null; // 仅响应按键打开（排除 UI 按钮/程序化调用）
        if (PauseHandler.paused || NpcCommandMenu.IsOpen || NpcSettingMenu.IsOpen) return null;

        var mouseWorld = Camera.main.ScreenToWorldPoint(Input.mousePosition);
        var col = Physics2D.OverlapPoint(mouseWorld, LayerMask.GetMask("Item", "Ground", "Descriptor", "Limb"));
        if (col == null) col = Physics2D.OverlapPoint(mouseWorld, LayerMask.GetMask("Body"));
        if (col == null || !Utils.GetBody(col.gameObject, out var body)) return null;

        return CanOpenFor(cam, body) ? body : null;
    }

    /// <summary>当前是否允许查看该 NPC 的健康菜单（供按键解析与悬停提示共用）。</summary>
    internal static bool CanOpenFor(PlayerCamera cam, Body body)
    {
        if (!Enabled || NpcKrokMpCompat.IsNetworkClient) return false;
        if (body == null || !NpcController.IsNpcBody(body) || !body.alive) return false;
        if (body.skills == null) return false; // WoundView 技能栏需要 skills
        if (UnconsciousOnlyEntry?.Value == true && body.conscious) return false;
        var playerBody = cam?.body;
        if (playerBody == null || !playerBody.alive || !playerBody.conscious) return false;
        float maxDist = MaxDistanceEntry?.Value ?? 6f;
        return Vector2.Distance(playerBody.transform.position, body.transform.position) <= maxDist;
    }

    /// <summary>当前通过 Tab 打开的 NPC 背包目标；null 表示原生玩家背包。</summary>
    internal static Body? InventoryTarget { get; private set; }

    internal static bool IsNpcInventoryOpen(PlayerCamera cam)
    {
        return InventoryEnabledEntry?.Value != false && InventoryTarget != null && cam.radialOpen;
    }

    internal static bool CanOpenInventoryFor(PlayerCamera cam, Body body)
    {
        if (InventoryEnabledEntry?.Value == false) return false;
        if (body == null || !NpcController.IsNpcBody(body)) return false;
        if (cam == null || cam.body == null || !cam.body.alive || !cam.body.conscious) return false;
        float maxDist = MaxDistanceEntry?.Value ?? 6f;
        return Vector2.Distance(cam.body.transform.position, body.transform.position) <= maxDist;
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleInput")]
    private static class InventoryInputPatch
    {
        [HarmonyPrefix]
        private static void Prefix(PlayerCamera __instance, ref Body? __state)
        {
            __state = null;
            if (!Input.GetKeyDown(KeyBinds.GetBind("toggleinventory"))) return;

            // NPC 背包已打开：本次 Tab 交给原生逻辑关闭，并立即解除目标绑定。
            if (InventoryTarget != null)
            {
                InventoryTarget = null;
                return;
            }

            if (InventoryEnabledEntry?.Value == false || PauseHandler.paused
                || NpcCommandMenu.IsOpen || NpcSettingMenu.IsOpen)
                return;

            var mouseWorld = Camera.main.ScreenToWorldPoint(Input.mousePosition);
            var col = Physics2D.OverlapPoint(mouseWorld, LayerMask.GetMask("Item", "Ground", "Descriptor", "Limb"));
            if (col == null) col = Physics2D.OverlapPoint(mouseWorld, LayerMask.GetMask("Body"));
            if (col == null || !Utils.GetBody(col.gameObject, out var body)) return;
            if (!CanOpenInventoryFor(__instance, body)) return;

            __state = body;
        }

        [HarmonyPostfix]
        private static void Postfix(PlayerCamera __instance, Body? __state)
        {
            if (__state != null)
            {
                // 原生 HandleInput 负责创建/切换背包 UI；这里明确绑定伙伴并保证其处于打开状态。
                InventoryTarget = __state;
                __instance.radialOpen = true;
                NpcDbg.Log($"Inventory: 已打开伙伴背包 {__state.name}");
                return;
            }

            if (InventoryTarget != null && !CanOpenInventoryFor(__instance, InventoryTarget))
                InventoryTarget = null;
        }
    }

    /// <summary>该身体是否正显示在伤口视图中（供心跳音效等补丁判断，替代原生 woundView.activeSelf 判断）。</summary>
    public static bool IsViewedBody(Body body)
    {
        var view = WoundView.view;
        var cam = PlayerCamera.main;
        return view != null && cam != null && cam.woundView != null
            && cam.woundView.activeSelf && view.body == body;
    }

    // showInfection 是玩家自身肢体的"已诊断感染"记录，WoundView 用它决定感染信息可见性。
    // 查看 NPC 时临时换成空记录，避免玩家自身的诊断状态泄漏到 NPC 视图，也避免诊断写回玩家档案。
    private static bool[]? _savedShowInfection;

    private static void SetTarget(WoundView view, Body npc, PlayerCamera cam)
    {
        view.body = npc;
        RefreshNpcLimbIcons(npc);
        // 睡觉/锻炼按钮操作的是 PlayerCamera.body，查看 NPC 时隐藏，避免误触
        if (view.napbutton != null) view.napbutton.gameObject.SetActive(false);
        var workout = view.transform.Find("WorkoutButton");
        if (workout != null) workout.gameObject.SetActive(false);
        var ctrl = npc.GetComponent<NpcController>();
        view.nameText.text = ctrl != null ? ctrl.GetDisplayName() : "NPC";
        view.bodyStatText.text = "";
        if (cam.showInfection != null && _savedShowInfection == null)
        {
            _savedShowInfection = cam.showInfection;
            cam.showInfection = new bool[cam.showInfection.Length];
        }
    }

    private static void ResetTarget(WoundView view, PlayerCamera cam)
    {
        view.body = cam.body;
        RefreshNpcLimbIcons(cam.body);
        if (view.napbutton != null) view.napbutton.gameObject.SetActive(true);
        var workout = view.transform.Find("WorkoutButton");
        if (workout != null)
        {
            workout.gameObject.SetActive(true);
            var btn = workout.GetComponent<Button>();
            if (btn != null) btn.interactable = true;
        }
        view.nameText.text = "EXPERIMENT";
        // 恢复玩家面板（与 KrokMP 复位逻辑一致）
        view.SetCharDetails(view.cInfo[0], view.cInfo[1], view.cInfo[2], view.cInfo[3]);
        if (_savedShowInfection != null)
        {
            cam.showInfection = _savedShowInfection;
            _savedShowInfection = null;
        }
    }

    internal static void RegisterNpcLimbIcon(Image image, Body body)
    {
        NpcLimbIcons.Add(new NpcLimbIcon(image, body));
        var viewedBody = WoundView.view != null ? WoundView.view.body : null;
        image.enabled = viewedBody == body;
    }

    private static void RefreshNpcLimbIcons(Body? viewedBody)
    {
        for (int i = NpcLimbIcons.Count - 1; i >= 0; i--)
        {
            var icon = NpcLimbIcons[i];
            if (icon.Image == null || icon.Body == null)
            {
                NpcLimbIcons.RemoveAt(i);
                continue;
            }
            icon.Image.enabled = icon.Body == viewedBody;
        }
    }

    /// <summary>
    /// 每帧安全网：查看中的 NPC 被销毁或玩家离开过远时自动关闭，
    /// 避免 UpdateView 空引用与"隔空治疗"。由 Plugin.Update 调用。
    /// </summary>
    internal static void Tick()
    {
        var cam = PlayerCamera.main;
        var view = WoundView.view;

        if (cam != null && InventoryTarget != null)
        {
            float inventoryMaxDist = (MaxDistanceEntry?.Value ?? 6f) * 1.5f;
            bool invalidInventory = InventoryEnabledEntry?.Value == false || !cam.radialOpen || !InventoryTarget
                || cam.body == null
                || Vector2.Distance(cam.body.transform.position, InventoryTarget.transform.position) > inventoryMaxDist;
            if (invalidInventory)
            {
                InventoryTarget = null;
                NpcDbg.Log("Inventory: NPC 目标失效（关闭、销毁、禁用或超距），已解除绑定");
            }
        }

        if (!Enabled) return;
        // 兜底：showInfection 交换后若因异常路径未还原（如切场景），在此恢复
        if (cam != null && _savedShowInfection != null
            && (view == null || cam.woundView == null || !cam.woundView.activeSelf || view.body == cam.body))
        {
            cam.showInfection = _savedShowInfection;
            _savedShowInfection = null;
        }
        if (cam == null || view == null || cam.woundView == null || !cam.woundView.activeSelf) return;
        var body = view.body;
        if (body == null || cam.body == null || body == cam.body) return;

        float maxDist = (MaxDistanceEntry?.Value ?? 6f) * 1.5f; // 滞后可避免临界抖动
        bool invalid = !body // Unity 对象已销毁（回收/切层）
            || Vector2.Distance(cam.body.transform.position, body.transform.position) > maxDist;
        if (invalid)
        {
            cam.ToggleWoundView(sound: false); // Postfix 内复位回玩家
            NpcDbg.Log("WoundView: NPC 目标失效（销毁或超距），已自动关闭");
        }
    }
}

/// <summary>
/// 原生夹板和止血带组件会在 Start 中调用全局 WoundView.AddImageToLimb。
/// NPC 肢体不属于当前 WoundView.body 时，原生 Array.IndexOf 会返回 -1；即使创建成功，
/// 持久图标也会残留在玩家共用的面板节点。临时提供正确身体并按所属身体控制显示。
/// </summary>
[HarmonyPatch(typeof(WoundView), nameof(WoundView.AddImageToLimb))]
public static class WoundView_AddImageToLimb_NpcPatch
{
    [HarmonyPrefix]
    public static void Prefix(WoundView __instance, Limb limb, ref Body? __state)
    {
        var body = limb?.body;
        if (body == null || !NpcController.IsNpcBody(body) || __instance.body == body) return;
        __state = __instance.body;
        __instance.body = body;
    }

    [HarmonyPostfix]
    public static void Postfix(WoundView __instance, Limb limb, WoundView.LimbCondition? removeCondition,
        Image __result, Body? __state)
    {
        if (__state != null)
            __instance.body = __state;

        var body = limb?.body;
        if (removeCondition != null && __result != null && body != null && NpcController.IsNpcBody(body))
            NpcWoundViewPatch.RegisterNpcLimbIcon(__result, body);
    }

    [HarmonyFinalizer]
    public static void Finalizer(WoundView __instance, Body? __state)
    {
        if (__state != null)
            __instance.body = __state;
    }
}

/// <summary>
/// 背包槽按钮修复：原生 InvButton.body 固定返回玩家，NPC 背包打开期间改为返回目标 NPC。
/// </summary>
[HarmonyPatch(typeof(InvButton), "body", MethodType.Getter)]
public static class InvButton_GetBody_NpcInventoryPatch
{
    [HarmonyPostfix]
    public static void Postfix(ref Body __result)
    {
        var cam = PlayerCamera.main;
        if (cam != null && NpcWoundViewPatch.IsNpcInventoryOpen(cam))
            __result = NpcWoundViewPatch.InventoryTarget!;
    }
}

/// <summary>
/// NPC 背包相关方法执行期间临时将 PlayerCamera.body 指向 NPC，返回后立即恢复。
/// 这样完整复用原生槽位、容器、电池、合并、装备、卸装和丢弃逻辑，
/// 同时不会污染玩家移动、战斗、镜头与生命状态。
/// </summary>
[HarmonyPatch]
public static class PlayerCamera_NpcInventoryBodyContextPatch
{
    private static readonly string[] InventoryMethodNames =
    {
        "TryPerformInventoryAction",
        "TryPerformRadialAction",
        "TryPerformWorldActions",
        "UpdateWearables",
        "HandleRadialMenu",
        "HandleTradeMenu"
    };

    public static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var name in InventoryMethodNames)
        {
            var method = AccessTools.Method(typeof(PlayerCamera), name);
            if (method != null) yield return method;
        }
    }

    [HarmonyPrefix]
    public static void Prefix(PlayerCamera __instance, ref Body? __state)
    {
        var target = NpcWoundViewPatch.InventoryTarget;
        if (target == null) return;
        __state = __instance.body;
        __instance.body = target;
    }

    [HarmonyPostfix]
    public static void Postfix(PlayerCamera __instance, Body? __state)
    {
        if (__state != null)
            __instance.body = __state;
    }

    [HarmonyFinalizer]
    public static void Finalizer(PlayerCamera __instance, Body? __state)
    {
        if (__state != null)
            __instance.body = __state;
    }
}

/// <summary>
/// 心电图修复：ECGVisualizer.body 原生固定为 PlayerCamera.body（玩家），
/// 伤口视图打开时改为返回被查看的身体，使心电图/除颤小游戏的心电显示 NPC 的真实心率。
/// </summary>
[HarmonyPatch(typeof(ECGVisualizer), "body", MethodType.Getter)]
public static class ECGVisualizer_GetBody_NpcPatch
{
    [HarmonyPostfix]
    public static void Postfix(ref Body __result)
    {
        var view = WoundView.view;
        var cam = PlayerCamera.main;
        if (view != null && cam != null && cam.woundView != null
            && cam.woundView.activeSelf && view.body != null)
        {
            __result = view.body;
        }
    }
}

/// <summary>
/// 肢体悬停修复：原生用玩家自身的断肢状态决定肢体槽是否可悬停，
/// 查看 NPC 时应以被查看身体的断肢状态为准（NPC 断臂不应可选，玩家断臂不应影响查看 NPC）。
/// </summary>
[HarmonyPatch(typeof(WoundViewLimb), "OnPointerEnter")]
public static class WoundViewLimb_OnPointerEnter_NpcPatch
{
    [HarmonyPrefix]
    public static bool Prefix(WoundViewLimb __instance)
    {
        var view = __instance.woundview;
        var body = view != null ? view.body : null;
        if (view == null || body == null) return false;
        if (__instance.limb >= 0 && __instance.limb < body.limbs.Length
            && !body.limbs[__instance.limb].dismembered)
        {
            view.limbLookingAt = __instance.limb;
            view.limbImageFlash[__instance.limb] = 1f;
        }
        return false;
    }
}

/// <summary>
/// 截肢休克修复：原生截肢时肾上腺素固定加给玩家（PlayerCamera.body），
/// 给 NPC 截肢时应加给被截肢者（limb.body）。Transpiler 将两处
/// PlayerCamera.main.body 替换为 this.limb.body。
/// </summary>
[HarmonyPatch(typeof(AmputationMinigame), "Update")]
public static class AmputationMinigame_Adrenaline_NpcPatch
{
    [HarmonyTranspiler]
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        var mainField = AccessTools.Field(typeof(PlayerCamera), "main");
        var bodyField = AccessTools.Field(typeof(PlayerCamera), "body");
        var limbField = AccessTools.Field(typeof(AmputationMinigame), "limb");
        var limbBodyField = AccessTools.Field(typeof(Limb), "body");
        if (mainField == null || bodyField == null || limbField == null || limbBodyField == null)
        {
            NpcDbg.Log("[Warn] AmputationMinigame transpiler 反射成员缺失，跳过该可选修复");
            return codes;
        }
        int patched = 0;
        for (int i = 0; i + 1 < codes.Count; i++)
        {
            if (codes[i].LoadsField(mainField) && codes[i + 1].LoadsField(bodyField))
            {
                codes[i].opcode = OpCodes.Ldarg_0;
                codes[i].operand = null;
                codes[i + 1].opcode = OpCodes.Ldfld;
                codes[i + 1].operand = limbField;
                codes.Insert(i + 2, new CodeInstruction(OpCodes.Ldfld, limbBodyField));
                patched++;
            }
        }
        if (patched != 2)
            NpcDbg.Log($"[Warn] AmputationMinigame transpiler 预期替换 2 处，实际 {patched} 处");
        return codes;
    }
}

/// <summary>
/// 心跳音效修复：原生伤口视图打开时所有身体的心跳都 2D 化（woundView.activeSelf 判断），
/// 查看 NPC 时会听到玩家自己的心跳。改为仅"正被查看的身体"触发 2D 心跳/监护仪音效，
/// 与 KrokMP 的 Sound_Play 拦截逻辑语义一致（联机兼容）。
/// </summary>
[HarmonyPatch(typeof(Body), "HandleCirculation")]
public static class Body_HandleCirculation_Heartbeat_NpcPatch
{
    [HarmonyTranspiler]
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        var mainField = AccessTools.Field(typeof(PlayerCamera), "main");
        var woundViewField = AccessTools.Field(typeof(PlayerCamera), "woundView");
        var activeSelfGetter = AccessTools.PropertyGetter(typeof(GameObject), "activeSelf");
        var isViewedBody = AccessTools.Method(typeof(NpcWoundViewPatch), nameof(NpcWoundViewPatch.IsViewedBody));
        var play = AccessTools.Method(typeof(Sound), nameof(Sound.Play), new[]
        {
            typeof(string), typeof(Vector2), typeof(bool), typeof(bool), typeof(Transform),
            typeof(float), typeof(float), typeof(bool), typeof(bool)
        });
        var playIfNpcLocalFeedback = AccessTools.Method(
            typeof(Body_HandleCirculation_Heartbeat_NpcPatch), nameof(PlayIfNpcLocalFeedback));
        if (mainField == null || woundViewField == null || activeSelfGetter == null || isViewedBody == null
            || play == null || playIfNpcLocalFeedback == null)
        {
            NpcDbg.Log("[Warn] HandleCirculation transpiler 反射成员缺失，跳过该可选修复");
            return codes;
        }
        int patched = 0;
        int heartbeatPatched = 0;
        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].LoadsField(mainField) && i + 2 < codes.Count
                && codes[i + 1].LoadsField(woundViewField)
                && codes[i + 2].Calls(activeSelfGetter))
            {
                codes[i].opcode = OpCodes.Ldarg_0;
                codes[i].operand = null;
                codes[i + 1].opcode = OpCodes.Call;
                codes[i + 1].operand = isViewedBody;
                codes.RemoveAt(i + 2);
                patched++;
                continue;
            }

            if (codes[i].Calls(play))
            {
                // HandleCirculation 的 critical_loop 是全局玩家反馈音；NPC 不应跨地图播放。
                codes.Insert(i, new CodeInstruction(OpCodes.Ldarg_0));
                codes[i + 1].opcode = OpCodes.Call;
                codes[i + 1].operand = playIfNpcLocalFeedback;
                heartbeatPatched++;
                i++;
            }
        }
        if (patched != 2)
            NpcDbg.Log($"[Warn] HandleCirculation transpiler 预期替换 2 处，实际 {patched} 处");
        if (heartbeatPatched == 0)
            NpcDbg.Log("[Warn] HandleCirculation transpiler 未找到 Sound.Play，critical_loop 过滤未安装");
        return codes;
    }

    public static AudioSource? PlayIfNpcLocalFeedback(
        string clip, Vector2 pos, bool twoDimensional, bool pitchShift, Transform follow,
        float volume, float pitch, bool noReverb, bool ignoreMixer, Body body)
    {
        if (NpcController.IsNpcBody(body)
            && clip.IndexOf("critical_loop", System.StringComparison.OrdinalIgnoreCase) >= 0)
            return null;

        return Sound.Play(clip, pos, twoDimensional, pitchShift, follow, volume, pitch, noReverb, ignoreMixer);
    }
}
