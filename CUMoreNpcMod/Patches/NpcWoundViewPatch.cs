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
    internal static ConfigEntry<float> MaxDistanceEntry { get; set; } = null!;

    private static bool Enabled => EnabledEntry?.Value != false;

    [HarmonyPrefix]
    public static void Prefix(PlayerCamera __instance)
    {
        var view = WoundView.view;
        if (view == null || __instance.woundView == null) return;
        if (__instance.woundView.activeSelf) return; // 关闭路径由 Postfix 复位

        var target = ResolveHoveredNpc(__instance);
        if (target != null)
            SetTarget(view, target);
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
        if (!Enabled || NpcKrokMpCompat.IsNetworkRunning) return null; // 联机交给 KrokMP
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
        if (!Enabled || NpcKrokMpCompat.IsNetworkRunning) return false;
        if (body == null || !NpcController.IsNpcBody(body) || !body.alive) return false;
        if (body.skills == null) return false; // WoundView 技能栏需要 skills
        if (UnconsciousOnlyEntry?.Value == true && body.conscious) return false;
        var playerBody = cam?.body;
        if (playerBody == null || !playerBody.alive || !playerBody.conscious) return false;
        float maxDist = MaxDistanceEntry?.Value ?? 6f;
        return Vector2.Distance(playerBody.transform.position, body.transform.position) <= maxDist;
    }

    private static void SetTarget(WoundView view, Body npc)
    {
        view.body = npc;
        // 睡觉/锻炼按钮操作的是 PlayerCamera.body，查看 NPC 时隐藏，避免误触
        if (view.napbutton != null) view.napbutton.gameObject.SetActive(false);
        var workout = view.transform.Find("WorkoutButton");
        if (workout != null) workout.gameObject.SetActive(false);
        var ctrl = npc.GetComponent<NpcController>();
        view.nameText.text = ctrl != null ? ctrl.GetDisplayName() : "NPC";
        view.bodyStatText.text = "";
    }

    private static void ResetTarget(WoundView view, PlayerCamera cam)
    {
        view.body = cam.body;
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
    }

    /// <summary>
    /// 每帧安全网：查看中的 NPC 被销毁或玩家离开过远时自动关闭，
    /// 避免 UpdateView 空引用与"隔空治疗"。由 Plugin.Update 调用。
    /// </summary>
    internal static void Tick()
    {
        if (!Enabled) return;
        var cam = PlayerCamera.main;
        var view = WoundView.view;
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
