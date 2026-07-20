using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Util;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC 命令菜单（NPC_REDESIGN §3.4/§5.1）：hover + 按键（E）打开的 OnGUI 自绘菜单。
/// - 悬停 NPC 时由 PlayerCamera_HandlePlayerHover_Patch 调 SetHovered 记录目标；
/// - 距 NPC &lt; 6 格按 E 打开；不暂停游戏（符合原生交易 UI 风格）；
/// - 走出范围/目标死亡/Esc 自动关闭；
/// - 菜单项按类型动态生成（本期仅 Companion：跟随/待命/集合/急救/给予手中物品）。
/// 已知限制：OnGUI 按钮点击不拦截游戏内开火输入（设计 §3.4 接受）；KrokMP 下仅本地生效。
/// </summary>
public static class NpcCommandMenu
{
    private const float InteractRange = 6f;
    private const float HoverStaleTime = 0.15f;

    private static NpcController? _hovered;
    private static float _hoveredSetTime = -1f;
    private static NpcController? _menuTarget;

    /// <summary>菜单是否打开（供 hover patch 判断提示显示）</summary>
    public static bool IsOpen => _menuTarget != null;

    /// <summary>由 hover patch 每帧调用（鼠标悬停在 NPC 上时）。</summary>
    public static void SetHovered(NpcController ctrl)
    {
        _hovered = ctrl;
        _hoveredSetTime = Time.time;
    }

    /// <summary>当前可交互的悬停目标（Companion 接受命令；投降 Raider 可搜身 P3）。</summary>
    public static NpcController? HoveredCommandable
    {
        get
        {
            if (_hovered == null || Time.time - _hoveredSetTime > HoverStaleTime) return null;
            if (!_hovered.IsAlive) return null;
            return _hovered.Behavior switch
            {
                CompanionBehavior => _hovered,
                RaiderBehavior { IsSurrendered: true } => _hovered,
                _ => null,
            };
        }
    }

    /// <summary>由 Plugin.Update 调用：按键开关与自动关闭。</summary>
    public static void Tick()
    {
        var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (player == null)
        {
            _menuTarget = null;
            return;
        }

        if (_menuTarget != null)
        {
            // 目标死亡/走出范围自动关闭（§3.4）
            if (!_menuTarget.IsAlive ||
                Vector2.Distance(player.transform.position, _menuTarget.Body.transform.position) > InteractRange + 1f)
            {
                _menuTarget = null;
                return;
            }
            if (Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.E))
                _menuTarget = null;
            return;
        }

        if (Input.GetKeyDown(KeyCode.E))
        {
            var target = HoveredCommandable;
            if (target != null &&
                Vector2.Distance(player.transform.position, target.Body.transform.position) < InteractRange)
            {
                _menuTarget = target;
            }
        }
    }

    /// <summary>由 Plugin.OnGUI 调用：绘制菜单（按类型动态生成菜单项，§3.4）。</summary>
    public static void OnGUI()
    {
        if (_menuTarget == null) return;

        const float w = 200f;
        const float btnH = 28f;

        switch (_menuTarget.Behavior)
        {
            case CompanionBehavior comp:
            {
                const int btnCount = 7; // 跟随/待命/集合/急救/给予/喂食/关闭
                var h = 34f + btnCount * (btnH + 4f) + 8f;
                var r = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
                GUI.Box(r, _menuTarget.Definition.DisplayName);
                var x = r.x + 10f;
                var y = r.y + 28f;
                var bw = w - 20f;

                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.follow"))) { comp.CommandFollow(); Close(); }
                y += btnH + 4f;
                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.hold"))) { comp.CommandHold(); Close(); }
                y += btnH + 4f;
                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.rally"))) { comp.CommandRally(); Close(); }
                y += btnH + 4f;
                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.firstaid"))) { comp.CommandFirstAid(); Close(); }
                y += btnH + 4f;
                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.give"))) { comp.GiveHeldItem(); Close(); }
                y += btnH + 4f;
                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.feed"))) { comp.FeedWithHeldItem(); Close(); }
                y += btnH + 4f;
                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.close"))) { Close(); }
                break;
            }
            case RaiderBehavior { IsSurrendered: true }:
            {
                const int btnCount = 2; // 搜身/关闭
                var h = 34f + btnCount * (btnH + 4f) + 8f;
                var r = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
                GUI.Box(r, _menuTarget.Definition.DisplayName);
                var x = r.x + 10f;
                var y = r.y + 28f;
                var bw = w - 20f;

                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.loot")))
                {
                    _menuTarget.DropAllLoot();
                    Close();
                }
                y += btnH + 4f;
                if (GUI.Button(new Rect(x, y, bw, btnH), I18n.Tr("npc.menu.close"))) { Close(); }
                break;
            }
            default:
                _menuTarget = null;
                break;
        }
    }

    private static void Close()
    {
        _menuTarget = null;
    }
}
