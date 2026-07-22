using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Util;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC 命令菜单（NPC_REDESIGN §3.4/§5.1）：hover + 按键（E）打开的 uGUI 像素风菜单。
/// - 悬停 NPC 时由 PlayerCamera_HandlePlayerHover_Patch 调 SetHovered 记录目标；
/// - 距 NPC &lt; 6 格按 E 打开；不暂停游戏（符合原生交易 UI 风格）；
/// - 走出范围/目标死亡/Esc 自动关闭；
/// - 菜单项按类型动态生成（本期仅 Companion：跟随/待命/集合/急救/给予/喂食；投降 Raider：搜身）。
///
/// 样式对齐游戏原生 UI（全游戏 uGUI+TMP，零 OnGUI）：
/// - 字体取 GlobalDark.main.tooltipNameObj/tooltipDescObj.font（游戏 tooltip 同款像素字体）；
/// - 深色半透明纯色 Image 背景（与原生控制台 ConsoleScript.cs:96 同风格）；
/// - 挂在 GlobalDark.main.canvas 下，缩放遵循游戏约定 GlobalDark.uiScale=Screen.height/1080。
///
/// 菜单打开期间抑制本地玩家攻击，关闭后等待攻击键释放再恢复；KrokMP 下仅本地生效。
/// </summary>
public static class NpcCommandMenu
{
    private const float InteractRange = 6f;
    private const float HoverStaleTime = 0.15f;

    // ─── 样式常量（1080p 参考像素，根节点按 GlobalDark.uiScale 缩放） ───
    private const float PanelWidth = 280f;
    private const float TitleHeight = 36f;
    private const float ButtonHeight = 34f;
    private const float Gap = 6f;
    private const float Pad = 12f;

    private static readonly Color PanelBg = new(0.07f, 0.08f, 0.11f, 0.94f);
    private static readonly Color TitleColor = new(0.85f, 0.82f, 0.7f, 1f);
    private static readonly Color ButtonBg = new(0.16f, 0.18f, 0.24f, 1f);
    private static readonly Color ButtonHover = new(0.3f, 0.34f, 0.45f, 1f);
    private static readonly Color ButtonPressed = new(0.1f, 0.11f, 0.15f, 1f);
    private static readonly Color ButtonTextColor = new(0.92f, 0.92f, 0.9f, 1f);

    private static NpcController? _hovered;
    private static float _hoveredSetTime = -1f;
    private static NpcController? _menuTarget;
    private static GameObject? _panel;
    private static bool _blockAttacksUntilRelease;

    /// <summary>菜单是否打开（供 hover patch 判断提示显示）</summary>
    public static bool IsOpen => _menuTarget != null;

    /// <summary>菜单打开及关闭后的当前按键周期内，阻止本地玩家攻击。</summary>
    internal static bool ShouldBlockAttacks
    {
        get
        {
            if (IsOpen)
            {
                _blockAttacksUntilRelease = true;
                return true;
            }

            if (!_blockAttacksUntilRelease) return false;

            var attackKey = KeyBinds.GetBind("attack");
            if (attackKey == KeyCode.None || !Input.GetKey(attackKey))
                _blockAttacksUntilRelease = false;
            return _blockAttacksUntilRelease;
        }
    }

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
            Close();
            return;
        }

        if (_menuTarget != null)
        {
            // 目标死亡/走出范围自动关闭（§3.4）
            if (!_menuTarget.IsAlive ||
                Vector2.Distance(player.transform.position, _menuTarget.Body.transform.position) > InteractRange + 1f)
            {
                Close();
                return;
            }
            if (Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.E))
                Close();
            return;
        }

        if (Input.GetKeyDown(KeyCode.E))
        {
            var target = HoveredCommandable;
            if (target != null &&
                Vector2.Distance(player.transform.position, target.Body.transform.position) < InteractRange)
            {
                Open(target);
            }
        }
    }

    // ─── uGUI 菜单构建 ───

    private static void Open(NpcController target)
    {
        Close();
        I18n.Reload();
        _menuTarget = target;

        var gd = GlobalDark.main;
        var font = gd != null && gd.tooltipNameObj != null ? gd.tooltipNameObj.font : null;
        font ??= gd != null && gd.tooltipDescObj != null ? gd.tooltipDescObj.font : null;
        font ??= TMP_Settings.defaultFontAsset;
        if (gd == null || gd.canvas == null || font == null)
        {
            Plugin.Log.LogWarning("[NpcCommandMenu] GlobalDark canvas/字体不可用，无法打开菜单");
            _menuTarget = null;
            return;
        }

        // 菜单项（按类型动态生成，§3.4）
        var items = BuildItems(target);
        if (items.Count == 0)
        {
            _menuTarget = null;
            return;
        }

        // 按钮点击依赖 GraphicRaycaster（tooltip 画布未必自带，防御性补挂）
        if (gd.canvas.GetComponent<GraphicRaycaster>() == null)
            gd.canvas.gameObject.AddComponent<GraphicRaycaster>();

        // 根面板（屏幕中心，按游戏约定 uiScale 缩放）
        var height = Pad * 2f + TitleHeight + Gap + items.Count * (ButtonHeight + Gap);
        _panel = new GameObject("NpcCommandMenuPanel", typeof(RectTransform), typeof(Image));
        var rt = (RectTransform)_panel.transform;
        rt.SetParent(gd.canvas.transform, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(PanelWidth, height);
        rt.localScale = Vector3.one * gd.uiScale;
        _panel.GetComponent<Image>().color = PanelBg;

        // 标题
        var title = CreateText(rt, target.Definition.DisplayName, font, 26f, TitleColor, FontStyles.Bold);
        var titleRt = (RectTransform)title.transform;
        titleRt.anchorMin = titleRt.anchorMax = new Vector2(0.5f, 1f);
        titleRt.pivot = new Vector2(0.5f, 1f);
        titleRt.anchoredPosition = new Vector2(0f, -Pad);
        titleRt.sizeDelta = new Vector2(PanelWidth - Pad * 2f, TitleHeight);

        // 按钮
        for (var i = 0; i < items.Count; i++)
        {
            var (label, action) = items[i];
            var btn = CreateButton(rt, label, font, action);
            var btnRt = (RectTransform)btn.transform;
            btnRt.anchorMin = btnRt.anchorMax = new Vector2(0.5f, 1f);
            btnRt.pivot = new Vector2(0.5f, 1f);
            btnRt.anchoredPosition = new Vector2(0f, -(Pad + TitleHeight + Gap + i * (ButtonHeight + Gap)));
            btnRt.sizeDelta = new Vector2(PanelWidth - Pad * 2f, ButtonHeight);
        }
    }

    private static System.Collections.Generic.List<(string label, UnityAction action)> BuildItems(NpcController target)
    {
        var items = new System.Collections.Generic.List<(string, UnityAction)>();
        switch (target.Behavior)
        {
            case CompanionBehavior comp:
                items.Add((I18n.Tr("npc.menu.follow"), () => { comp.CommandFollow(); Close(); }));
                items.Add((I18n.Tr("npc.menu.hold"), () => { comp.CommandHold(); Close(); }));
                items.Add((I18n.Tr("npc.menu.rally"), () => { comp.CommandRally(); Close(); }));
                items.Add((I18n.Tr("npc.menu.firstaid"), () => { comp.CommandFirstAid(); Close(); }));
                items.Add((I18n.Tr("npc.menu.give"), () => { comp.GiveHeldItem(); Close(); }));
                //items.Add((I18n.Tr("npc.menu.feed"), () => { comp.FeedWithHeldItem(); Close(); }));
                items.Add((I18n.Tr("npc.menu.close"), Close));
                break;
            case RaiderBehavior { IsSurrendered: true }:
                items.Add((I18n.Tr("npc.menu.loot"), () => { target.DropAllLoot(); Close(); }));
                items.Add((I18n.Tr("npc.menu.close"), Close));
                break;
        }
        return items;
    }

    private static TextMeshProUGUI CreateText(Transform parent, string text, TMP_FontAsset font,
        float size, Color color, FontStyles style)
    {
        var go = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
        go.transform.SetParent(parent, false);
        var tmp = go.GetComponent<TextMeshProUGUI>();
        tmp.text = text;
        tmp.font = font;
        tmp.fontSize = size;
        tmp.color = color;
        tmp.fontStyle = style;
        tmp.alignment = TextAlignmentOptions.Center;
        tmp.raycastTarget = false;
        return tmp;
    }

    private static GameObject CreateButton(Transform parent, string label, TMP_FontAsset font, UnityAction onClick)
    {
        var go = new GameObject("Btn_" + label, typeof(RectTransform), typeof(Image), typeof(Button));
        go.transform.SetParent(parent, false);

        // Image 用白色，实际颜色由 Button ColorTint 提供（normal/hover/pressed）
        var img = go.GetComponent<Image>();
        img.color = Color.white;

        var btn = go.GetComponent<Button>();
        btn.transition = Selectable.Transition.ColorTint;
        var colors = btn.colors;
        colors.normalColor = ButtonBg;
        colors.highlightedColor = ButtonHover;
        colors.pressedColor = ButtonPressed;
        colors.fadeDuration = 0.06f;
        btn.colors = colors;
        btn.onClick.AddListener(onClick);

        var text = CreateText(go.transform, label, font, 22f, ButtonTextColor, FontStyles.Normal);
        var textRt = (RectTransform)text.transform;
        textRt.anchorMin = Vector2.zero;
        textRt.anchorMax = Vector2.one;
        textRt.offsetMin = textRt.offsetMax = Vector2.zero;
        return go;
    }

    private static void Close()
    {
        _menuTarget = null;
        if (_panel != null)
        {
            Object.Destroy(_panel);
            _panel = null;
        }
    }
}
