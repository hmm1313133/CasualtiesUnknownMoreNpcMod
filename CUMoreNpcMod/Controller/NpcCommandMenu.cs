using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Ecology;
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
/// - 菜单项按类型动态生成（本期仅 Companion：跟随/待命/集合/急救/给予/喂食/取名；投降 Raider：搜身）。
/// - "取名"打开重命名子面板（TMP_InputField，Enter 确认 / Esc 取消返回），输入期间字母键留给输入框。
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

    private static INpcCommandTarget? _hovered;
    private static float _hoveredSetTime = -1f;
    private static INpcCommandTarget? _menuTarget;
    private static GameObject? _panel;
    private static bool _blockAttacksUntilRelease;
    private static CompanionBehavior? _hugInviteTarget;
    private static GameObject? _hugInvitePanel;

    /// <summary>菜单或伙伴主动拥抱确认框是否打开。</summary>
    public static bool IsOpen => _menuTarget != null || _hugInviteTarget != null;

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
    internal static void SetHovered(INpcCommandTarget target)
    {
        _hovered = target;
        _hoveredSetTime = Time.time;
    }

    /// <summary>当前可交互的悬停目标（Companion 接受命令；投降 Raider 可搜身 P3）。</summary>
    internal static INpcCommandTarget? HoveredCommandable
    {
        get
        {
            if (_hovered == null || Time.time - _hoveredSetTime > HoverStaleTime) return null;
            if (!_hovered.IsAlive) return null;
            if (_hovered.IsRemote) return _hovered.IsCompanion ? _hovered : null;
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

        if (_hugInviteTarget != null)
        {
            if (!_hugInviteTarget.HugInvitePending || !player.alive)
            {
                CloseHugInvite(_hugInviteTarget);
                return;
            }
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                RespondHugInvite(true);
            else if (Input.GetKeyDown(KeyCode.Escape))
                RespondHugInvite(false);
            return;
        }

        if (_menuTarget != null)
        {
            // 目标死亡/走出范围自动关闭（§3.4）
            if (!_menuTarget.IsAlive ||
                Vector2.Distance(player.transform.position, _menuTarget.TargetTransform.position) > InteractRange + 1f)
            {
                Close();
                return;
            }
            // 重命名输入中：Enter 确认、Esc 取消返回命令菜单；字母键（含 E）留给输入框
            if (_renameTarget != null)
            {
                if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                    ConfirmRename();
                else if (Input.GetKeyDown(KeyCode.Escape))
                    CloseRename(true);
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
                Vector2.Distance(player.transform.position, target.TargetTransform.position) < InteractRange)
            {
                if (target.IsRemote)
                {
                    NpcNetworkProtocol.RequestInteraction(target, result =>
                    {
                        if (result == NpcNetworkResult.Success && target.IsAlive)
                            Open(target);
                    });
                }
                else
                {
                    Open(target);
                }
            }
        }
    }

    // ─── uGUI 菜单构建 ───

    /// <summary>显示伙伴主动拥抱的同风格确认框；已有菜单时不抢占玩家操作。</summary>
    public static void OpenHugInvite(CompanionBehavior companion)
    {
        if (companion == null || !companion.HugInvitePending) return;
        if (_menuTarget != null || _hugInviteTarget != null)
        {
            companion.RespondToHugInvite(false);
            return;
        }

        I18n.Reload();
        var gd = GlobalDark.main;
        var font = gd != null && gd.tooltipNameObj != null ? gd.tooltipNameObj.font : null;
        font ??= gd != null && gd.tooltipDescObj != null ? gd.tooltipDescObj.font : null;
        font ??= TMP_Settings.defaultFontAsset;
        if (gd == null || gd.canvas == null || font == null)
        {
            companion.RespondToHugInvite(false);
            return;
        }
        if (gd.canvas.GetComponent<GraphicRaycaster>() == null)
            gd.canvas.gameObject.AddComponent<GraphicRaycaster>();

        _hugInviteTarget = companion;
        var height = Pad * 2f + TitleHeight + Gap + 2f * (ButtonHeight + Gap);
        _hugInvitePanel = new GameObject("NpcHugInvitePanel", typeof(RectTransform), typeof(Image));
        var rt = (RectTransform)_hugInvitePanel.transform;
        rt.SetParent(gd.canvas.transform, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(PanelWidth, height);
        rt.localScale = Vector3.one * gd.uiScale;
        _hugInvitePanel.GetComponent<Image>().color = PanelBg;

        var title = CreateText(rt, I18n.Tr("npc.hug_invite.title"), font, 24f, TitleColor, FontStyles.Bold);
        var titleRt = (RectTransform)title.transform;
        titleRt.anchorMin = titleRt.anchorMax = new Vector2(0.5f, 1f);
        titleRt.pivot = new Vector2(0.5f, 1f);
        titleRt.anchoredPosition = new Vector2(0f, -Pad);
        titleRt.sizeDelta = new Vector2(PanelWidth - Pad * 2f, TitleHeight);

        (string label, UnityAction action)[] buttons =
        {
            (I18n.Tr("npc.hug_invite.accept"), () => RespondHugInvite(true)),
            (I18n.Tr("npc.hug_invite.decline"), () => RespondHugInvite(false)),
        };
        for (var i = 0; i < buttons.Length; i++)
        {
            var btn = CreateButton(rt, buttons[i].label, font, buttons[i].action);
            var btnRt = (RectTransform)btn.transform;
            btnRt.anchorMin = btnRt.anchorMax = new Vector2(0.5f, 1f);
            btnRt.pivot = new Vector2(0.5f, 1f);
            btnRt.anchoredPosition = new Vector2(0f, -(Pad + TitleHeight + Gap + i * (ButtonHeight + Gap)));
            btnRt.sizeDelta = new Vector2(PanelWidth - Pad * 2f, ButtonHeight);
        }
    }

    private static void RespondHugInvite(bool accept)
    {
        var target = _hugInviteTarget;
        CloseHugInvite(target);
        target?.RespondToHugInvite(accept);
    }

    public static void CloseHugInvite(CompanionBehavior? companion)
    {
        if (companion != null && _hugInviteTarget != companion) return;
        _hugInviteTarget = null;
        if (_hugInvitePanel != null)
        {
            Object.Destroy(_hugInvitePanel);
            _hugInvitePanel = null;
        }
    }

    private static void Open(INpcCommandTarget target)
    {
        Close();
        // "解脱"二次确认状态仅在重开同一目标时保留（§5.2）
        if (_releaseConfirmFor != target as NpcController) _releaseConfirmFor = null;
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

        // 标题（伙伴被取名后显示自定义名）
        var title = CreateText(rt, target.DisplayName, font, 26f, TitleColor, FontStyles.Bold);
        var titleRt = (RectTransform)title.transform;
        titleRt.anchorMin = titleRt.anchorMax = new Vector2(0.5f, 1f);
        titleRt.pivot = new Vector2(0.5f, 1f);
        titleRt.anchoredPosition = new Vector2(0f, -Pad);
        titleRt.sizeDelta = new Vector2(PanelWidth - Pad * 2f, TitleHeight);

        // 按钮
        for (var i = 0; i < items.Count; i++)
        {
            var (label, action, enabled) = items[i];
            var btn = CreateButton(rt, label, font, action, enabled);
            var btnRt = (RectTransform)btn.transform;
            btnRt.anchorMin = btnRt.anchorMax = new Vector2(0.5f, 1f);
            btnRt.pivot = new Vector2(0.5f, 1f);
            btnRt.anchoredPosition = new Vector2(0f, -(Pad + TitleHeight + Gap + i * (ButtonHeight + Gap)));
            btnRt.sizeDelta = new Vector2(PanelWidth - Pad * 2f, ButtonHeight);
        }
    }

    /// <summary>"解脱"二次确认状态（§5.2）：记录待确认的伙伴，再次点击确认项才执行。Close 时清除。</summary>
    private static NpcController? _releaseConfirmFor;

    private static System.Collections.Generic.List<(string label, UnityAction action, bool enabled)> BuildItems(INpcCommandTarget target)
    {
        var items = new System.Collections.Generic.List<(string, UnityAction, bool)>();
        if (target.IsRemote && target.IsCompanion)
        {
            items.Add((I18n.Tr("npc.menu.follow"), () => { target.RequestFollow(); Close(); }, true));
            items.Add((I18n.Tr("npc.menu.hold"), () => { target.RequestHold(); Close(); }, true));
            items.Add((I18n.Tr("npc.menu.rally"), () => { target.RequestRally(target.TargetTransform.position); Close(); }, true));
            items.Add((I18n.Tr("npc.menu.close"), Close, true));
            return items;
        }

        if (target is not NpcController localTarget) return items;
        switch (localTarget.Behavior)
        {
            case CompanionBehavior comp:
                // §5.2 麻木躯壳：菜单退化为 跟随/待命/集合/给予/关闭（医疗/喂食/情感项全隐）
                var mindwiped = comp.Emotion.IsMindwiped;
                items.Add((I18n.Tr("npc.menu.follow"), () => { comp.CommandFollow(); Close(); }, true));
                items.Add((I18n.Tr("npc.menu.hold"), () => { comp.CommandHold(); Close(); }, true));
                items.Add((I18n.Tr("npc.menu.rally"), () => { comp.CommandRally(); Close(); }, true));
                if (!mindwiped)
                {
                    items.Add((I18n.Tr("npc.menu.firstaid"), () => { comp.CommandFirstAid(); Close(); }, true));
                    items.Add((I18n.Tr("npc.menu.give"), () => { comp.GiveHeldItem(); Close(); }, true));
                    items.Add((I18n.Tr("npc.menu.feed"), () => { comp.FeedWithHeldItem(); Close(); }, true));
                }
                else
                {
                    items.Add((I18n.Tr("npc.menu.give"), () => { comp.GiveHeldItem(); Close(); }, true));
                }
                // 拥抱（情感重设计 §3.2A）：好感度 ≥10 解锁；冷却中置灰防刷；Crisis 中同样可用（§5.1）
                if (!mindwiped && comp.Affection >= 10)
                    items.Add((I18n.Tr("npc.menu.hug"), () => { comp.TryHugByPlayer(); Close(); },
                        comp.HugCooldownRemaining <= 0f));
                // 安慰（§5.1：伙伴 Crisis/Despair 时救回手段，Mood+10，冷却 60s）
                if (!mindwiped && comp.Emotion.Crisis != CompanionCrisisStage.None)
                    items.Add((I18n.Tr("npc.menu.comfort"), () => { comp.ComfortByPlayer(); Close(); },
                        comp.CrisisComfortCooldownRemaining <= 0f));
                // 解脱（§5.2：Crisis/Despair 时玩家可手动给予 mindwipe，二次确认，无法挽回）
                if (!mindwiped && comp.Emotion.Crisis != CompanionCrisisStage.None)
                {
                    if (_releaseConfirmFor == localTarget)
                        items.Add((I18n.Tr("npc.menu.release_confirm"), () =>
                        {
                            _releaseConfirmFor = null;
                            comp.BeginVoluntaryMindwipe();
                            Close();
                        }, true));
                    else
                        items.Add((I18n.Tr("npc.menu.release"), () =>
                        {
                            _releaseConfirmFor = localTarget;
                            Open(localTarget); // 重开菜单显示确认项（Open 会保留匹配目标的确认状态）
                        }, true));
                }
                // KrokMP 原生携带：仅倒地且已注册为 NetBody 的伙伴可被背起。
                if (NpcKrokMpCompat.CanOfferCarry(localTarget.Body, out var canCarry))
                    items.Add((I18n.Tr("npc.menu.carry"), () =>
                    {
                        NpcKrokMpCompat.TryCarryNpc(localTarget.Body);
                        Close();
                    }, canCarry));
                // 取名（重命名）：打开输入面板；空白确认即恢复默认名
                items.Add((I18n.Tr("npc.menu.rename"), () => OpenRename(localTarget), true));
                items.Add((I18n.Tr("npc.menu.close"), Close, true));
                break;
            case RaiderBehavior { IsSurrendered: true }:
                items.Add((I18n.Tr("npc.menu.loot"), () => { localTarget.DropAllLoot(); Close(); }, true));
                items.Add((I18n.Tr("npc.menu.close"), Close, true));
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

    private static GameObject CreateButton(Transform parent, string label, TMP_FontAsset font,
        UnityAction onClick, bool enabled = true)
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
        colors.disabledColor = new Color(ButtonBg.r, ButtonBg.g, ButtonBg.b, 0.4f);
        colors.fadeDuration = 0.06f;
        btn.colors = colors;
        btn.interactable = enabled;
        btn.onClick.AddListener(onClick);

        var text = CreateText(go.transform, label, font, 22f,
            enabled ? ButtonTextColor : new Color(ButtonTextColor.r, ButtonTextColor.g, ButtonTextColor.b, 0.4f),
            FontStyles.Normal);
        var textRt = (RectTransform)text.transform;
        textRt.anchorMin = Vector2.zero;
        textRt.anchorMax = Vector2.one;
        textRt.offsetMin = textRt.offsetMax = Vector2.zero;
        return go;
    }

    // ─── 伙伴重命名面板（取名）：命令菜单的子状态 ───

    private const float RenamePanelWidth = 320f;
    private const float InputHeight = 36f;
    private static readonly Color InputBg = new(0.04f, 0.05f, 0.07f, 1f);

    private static NpcController? _renameTarget;
    private static GameObject? _renamePanel;
    private static TMP_InputField? _renameInput;

    /// <summary>重命名面板是否打开（输入期间 hover 提示/攻击抑制等仍按菜单打开处理）。</summary>
    public static bool IsRenameOpen => _renameTarget != null;

    private static void OpenRename(NpcController target)
    {
        _releaseConfirmFor = null;
        // 关闭命令菜单面板但保留 _menuTarget：攻击抑制与距离/死亡自动关闭继续生效
        if (_panel != null)
        {
            Object.Destroy(_panel);
            _panel = null;
        }
        CloseRenamePanel();
        _renameTarget = target;

        var gd = GlobalDark.main;
        var font = gd != null && gd.tooltipNameObj != null ? gd.tooltipNameObj.font : null;
        font ??= gd != null && gd.tooltipDescObj != null ? gd.tooltipDescObj.font : null;
        font ??= TMP_Settings.defaultFontAsset;
        if (gd == null || gd.canvas == null || font == null)
        {
            Plugin.Log.LogWarning("[NpcCommandMenu] GlobalDark canvas/字体不可用，无法打开重命名面板");
            _renameTarget = null;
            Open(target);
            return;
        }

        var height = Pad * 2f + TitleHeight + Gap + InputHeight + Gap + 3f * (ButtonHeight + Gap);
        _renamePanel = new GameObject("NpcRenamePanel", typeof(RectTransform), typeof(Image));
        var rt = (RectTransform)_renamePanel.transform;
        rt.SetParent(gd.canvas.transform, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(RenamePanelWidth, height);
        rt.localScale = Vector3.one * gd.uiScale;
        _renamePanel.GetComponent<Image>().color = PanelBg;

        // 标题
        var title = CreateText(rt, I18n.Tr("npc.rename.title"), font, 26f, TitleColor, FontStyles.Bold);
        var titleRt = (RectTransform)title.transform;
        titleRt.anchorMin = titleRt.anchorMax = new Vector2(0.5f, 1f);
        titleRt.pivot = new Vector2(0.5f, 1f);
        titleRt.anchoredPosition = new Vector2(0f, -Pad);
        titleRt.sizeDelta = new Vector2(RenamePanelWidth - Pad * 2f, TitleHeight);

        // 输入框（Image 背景 + RectMask2D 视口 + TMP 文本/占位符，占位符显示默认名）
        var inputGo = new GameObject("NameInput", typeof(RectTransform), typeof(Image), typeof(TMP_InputField));
        inputGo.transform.SetParent(rt, false);
        inputGo.GetComponent<Image>().color = InputBg;
        var inputRt = (RectTransform)inputGo.transform;
        inputRt.anchorMin = inputRt.anchorMax = new Vector2(0.5f, 1f);
        inputRt.pivot = new Vector2(0.5f, 1f);
        inputRt.anchoredPosition = new Vector2(0f, -(Pad + TitleHeight + Gap));
        inputRt.sizeDelta = new Vector2(RenamePanelWidth - Pad * 2f, InputHeight);

        var viewportGo = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D));
        viewportGo.transform.SetParent(inputGo.transform, false);
        var viewportRt = (RectTransform)viewportGo.transform;
        viewportRt.anchorMin = Vector2.zero;
        viewportRt.anchorMax = Vector2.one;
        viewportRt.offsetMin = new Vector2(10f, 3f);
        viewportRt.offsetMax = new Vector2(-10f, -3f);

        var textGo = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
        textGo.transform.SetParent(viewportGo.transform, false);
        var textRt = (RectTransform)textGo.transform;
        textRt.anchorMin = Vector2.zero;
        textRt.anchorMax = Vector2.one;
        textRt.offsetMin = textRt.offsetMax = Vector2.zero;
        var text = textGo.GetComponent<TextMeshProUGUI>();
        text.font = font;
        text.fontSize = 22f;
        text.color = ButtonTextColor;
        text.alignment = TextAlignmentOptions.MidlineLeft;
        text.raycastTarget = false;

        var placeholder = CreateText(viewportGo.transform, target.Definition.DisplayName, font, 22f,
            new Color(ButtonTextColor.r, ButtonTextColor.g, ButtonTextColor.b, 0.35f), FontStyles.Italic);
        var phRt = (RectTransform)placeholder.transform;
        phRt.anchorMin = Vector2.zero;
        phRt.anchorMax = Vector2.one;
        phRt.offsetMin = phRt.offsetMax = Vector2.zero;
        placeholder.alignment = TextAlignmentOptions.MidlineLeft;

        var input = inputGo.GetComponent<TMP_InputField>();
        input.textViewport = viewportRt;
        input.textComponent = text;
        input.placeholder = placeholder;
        input.contentType = TMP_InputField.ContentType.Standard;
        input.lineType = TMP_InputField.LineType.SingleLine;
        input.characterLimit = CompanionNameStore.MaxNameLength;
        input.customCaretColor = true;
        input.caretColor = ButtonTextColor;
        input.selectionColor = new Color(ButtonHover.r, ButtonHover.g, ButtonHover.b, 0.6f);
        // 已有自定义名时预填便于修改；无名留空，占位符提示默认名
        if (target.Metadata?.CompanionId is System.Guid cid && CompanionNameStore.TryGet(cid, out var existing))
            input.text = existing;
        input.onSubmit.AddListener(_ => ConfirmRename());
        _renameInput = input;

        // 按钮：确认 / 恢复默认 / 取消
        (string label, UnityAction action)[] buttons =
        {
            (I18n.Tr("npc.rename.confirm"), ConfirmRename),
            (I18n.Tr("npc.rename.reset"), ResetRename),
            (I18n.Tr("npc.rename.cancel"), CancelRename),
        };
        var btnY = Pad + TitleHeight + Gap + InputHeight + Gap;
        for (var i = 0; i < buttons.Length; i++)
        {
            var btn = CreateButton(rt, buttons[i].label, font, buttons[i].action, true);
            var btnRt = (RectTransform)btn.transform;
            btnRt.anchorMin = btnRt.anchorMax = new Vector2(0.5f, 1f);
            btnRt.pivot = new Vector2(0.5f, 1f);
            btnRt.anchoredPosition = new Vector2(0f, -(btnY + i * (ButtonHeight + Gap)));
            btnRt.sizeDelta = new Vector2(RenamePanelWidth - Pad * 2f, ButtonHeight);
        }

        input.Select();
        input.ActivateInputField();
    }

    private static void ConfirmRename()
    {
        var target = _renameTarget;
        if (target == null)
        {
            CloseRename(false);
            return;
        }
        // 空白确认 = 恢复默认名（Sanitize 后为空即清除自定义名）
        target.RenameCompanion(_renameInput != null ? _renameInput.text : null);
        CloseRename(true);
    }

    private static void ResetRename()
    {
        _renameTarget?.RenameCompanion(null);
        CloseRename(true);
    }

    private static void CancelRename() => CloseRename(true);

    /// <summary>关闭重命名面板；reopenMenu 且目标仍存活时回到命令菜单（标题即新名字）。</summary>
    private static void CloseRename(bool reopenMenu)
    {
        var target = _renameTarget;
        CloseRenamePanel();
        if (reopenMenu && target != null && target.IsAlive && ReferenceEquals(_menuTarget, target))
            Open(target);
    }

    private static void CloseRenamePanel()
    {
        _renameTarget = null;
        _renameInput = null;
        if (_renamePanel != null)
        {
            Object.Destroy(_renamePanel);
            _renamePanel = null;
        }
    }

    private static void Close()
    {
        var closedTarget = _menuTarget;
        _menuTarget = null;
        if (closedTarget?.IsRemote == true)
            NpcNetworkProtocol.EndInteraction(closedTarget);
        CloseRenamePanel();
        if (_panel != null)
        {
            Object.Destroy(_panel);
            _panel = null;
        }
    }
}
