using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.DebugTools;
using CUMoreNpcMod.Ecology;
using CUMoreNpcMod.Util;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC 设置设置菜单（F3，可在菜单内改键）：全屏 uGUI 像素风面板。
/// 功能参考 ExpieNPCMod 的 ExpieSettingsUi（遮罩+居中面板+ScrollRect 滚动区+手工 y 递减布局），
/// 视觉自研 8bit 像素风：程序化硬角边框 sprite（filterMode=Point + Sliced 九宫格）、
/// 复古限色板、块状按钮、标题闪烁光标、硬阴影偏移。
///
/// 挂载/字体/缩放沿用 NpcCommandMenu 已验证约定：GlobalDark.main.canvas、tooltip 像素字体、
/// localScale=uiScale、防御性补挂 GraphicRaycaster。
///
/// 设置改动直接写 BepInEx ConfigEntry 并自动落盘。生态总开关和类型开关即时生效；
/// 难度、人口、维护、回收、宽限和种子在下一次 world-ready 捕获为不可变快照。
/// 生成/删除复用 NpcSpawnManager.SpawnOfType / NpcController.DestroyNpc（与 npcspawn/npcremove 一致）。
///
/// 已知限制（与 Expie/命令菜单一致）：打开时不拦截游戏内开火/移动输入，不暂停游戏。
/// </summary>
public static class NpcSettingMenu
{
    // ─── 布局常量（1080p 参考像素，根面板按 uiScale 缩放） ───
    private const float PanelWidth = 560f;
    private const float PanelHeight = 620f;
    private const float ContentWidth = 488f;
    private const float HeaderHeight = 84f;
    private const float FooterHeight = 60f;
    private const float RowGap = 4f;

    // ─── 8bit 复古限色板 ───
    private static readonly Color MaskColor = new(0.04f, 0.04f, 0.08f, 0.72f);   // #0A0B14
    private static readonly Color PanelBg = Hex("#14152B");
    private static readonly Color HeaderBg = Hex("#1D1F38");
    private static readonly Color RowBg = Hex("#262B44");
    private static readonly Color RowBgHover = Hex("#32395C");
    private static readonly Color RowBgPress = Hex("#1D1F38");
    private static readonly Color Amber = Hex("#F4B41B");
    private static readonly Color Blue = Hex("#41A6F6");
    private static readonly Color Green = Hex("#73D13D");
    private static readonly Color Red = Hex("#E84545");
    private static readonly Color TextMain = Hex("#F0EAD2");
    private static readonly Color TextSub = Hex("#8B9BB4");
    private static readonly Color TextDim = Hex("#5A6478");
    private static readonly Color GreenBg = new(0.10f, 0.28f, 0.12f, 1f);
    private static readonly Color RedBg = new(0.32f, 0.12f, 0.12f, 1f);

    // ─── 状态 ───
    private static GameObject? _root;
    private static TMP_FontAsset? _font;
    private static Sprite? _white;
    private static Sprite? _border;
    private static ScrollRect? _scroll;
    private static RectTransform? _content;
    private static ConfigEntry<KeyCode>? _menuKey;

    private static readonly List<Action> _refreshers = new();
    private static readonly List<GameObject> _listRows = new();
    private static float _y;                    // 构建游标（负值向下递减）
    private static float _listStartY;           // NPC 列表区起始 y
    private static float _listRefreshTimer;
    private static float _blinkTimer;
    private static bool _blinkOn = true;
    private static TextMeshProUGUI? _cursorText;
    private static TextMeshProUGUI? _statusText;
    private static float _statusTimer;
    private static TextMeshProUGUI? _closeHint;
    private static bool _listening;
    private static bool _spawnAtCursor;

    public static bool IsOpen => _root != null && _root.activeSelf;

    /// <summary>由 Plugin.Awake 调用，传入菜单热键配置项。</summary>
    internal static void Init(ConfigEntry<KeyCode> menuKey) => _menuKey = menuKey;

    private static KeyCode MenuKey => _menuKey != null ? _menuKey.Value : KeyCode.F3;
    private static string KeyLabel() => MenuKey.ToString();

    private static Color Hex(string hex)
    {
        ColorUtility.TryParseHtmlString(hex, out var c);
        return c;
    }

    // ─── 主循环（Plugin.Update 驱动） ───

    public static void Tick()
    {
        if (_listening)
        {
            PollKeyListen();
            return;
        }

        if (IsOpen)
        {
            if (Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(MenuKey))
            {
                PlaySnd(PlayerCamera.UISoundType.Close);
                Close();
                return;
            }

            // 标题光标闪烁
            _blinkTimer += Time.unscaledDeltaTime;
            if (_blinkTimer >= 0.53f)
            {
                _blinkTimer = 0f;
                _blinkOn = !_blinkOn;
                if (_cursorText != null) _cursorText.enabled = _blinkOn;
            }

            // 状态行自动清除
            if (_statusTimer > 0f)
            {
                _statusTimer -= Time.unscaledDeltaTime;
                if (_statusTimer <= 0f && _statusText != null) _statusText.text = "";
            }

            // NPC 列表节流刷新（在场数量/HP/距离随时间变化）
            _listRefreshTimer += Time.unscaledDeltaTime;
            if (_listRefreshTimer >= 0.5f)
            {
                _listRefreshTimer = 0f;
                RebuildNpcList();
                RefreshAll();
            }
            return;
        }

        if (!Input.GetKeyDown(MenuKey)) return;
        var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        if (player == null) return; // 仅世界中可开
        Open();
    }

    // ─── 改键监听（参考 ExpieKeybinds） ───

    private static void PollKeyListen()
    {
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            _listening = false;
            RefreshAll();
            return;
        }
        if (!Input.anyKeyDown) return;

        foreach (KeyCode kc in Enum.GetValues(typeof(KeyCode)))
        {
            if (!Input.GetKeyDown(kc) || !IsValidBindKey(kc)) continue;
            if (_menuKey != null) _menuKey.Value = kc;
            _listening = false;
            PlaySnd(PlayerCamera.UISoundType.Click);
            RefreshAll();
            Plugin.Log.LogInfo($"[SettingMenuMenu] Menu key set to {kc}.");
            break;
        }
    }

    private static bool IsValidBindKey(KeyCode k)
    {
        if (k == KeyCode.None || k == KeyCode.Escape) return false;
        var i = (int)k;
        if (i >= 303 && i <= 308) return false; // Ctrl/Alt/Shift/Cmd 修饰键
        if (i >= 323 && i <= 329) return false; // 鼠标键
        return true;
    }

    // ─── 打开/关闭 ───

    private static void Open()
    {
        EnsureAssets();
        var gd = GlobalDark.main;
        if (gd == null || gd.canvas == null || _font == null)
        {
            Plugin.Log.LogWarning("[SettingMenuMenu] GlobalDark canvas/字体不可用，无法打开菜单");
            return;
        }
        if (gd.canvas.GetComponent<GraphicRaycaster>() == null)
            gd.canvas.gameObject.AddComponent<GraphicRaycaster>();

        if (_root == null) Build(gd);
        _root.transform.SetAsLastSibling();
        _root.SetActive(true);
        _listRefreshTimer = 0f;
        if (_scroll != null) _scroll.verticalNormalizedPosition = 1f;
        RefreshAll();
        RebuildNpcList();
        PlaySnd(PlayerCamera.UISoundType.Click);
    }

    private static void Close()
    {
        _listening = false;
        if (_root != null) _root.SetActive(false);
    }

    // ─── 资源：像素 sprite 工厂 ───

    private static void EnsureAssets()
    {
        if (_font == null)
        {
            var gd = GlobalDark.main;
            if (gd != null && gd.tooltipNameObj != null) _font = gd.tooltipNameObj.font;
            if (_font == null && gd != null && gd.tooltipDescObj != null) _font = gd.tooltipDescObj.font;
            if (_font == null) _font = TMP_Settings.defaultFontAsset;
        }
        if (_white == null)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.SetPixel(0, 0, Color.white);
            tex.Apply();
            _white = Sprite.Create(tex, new Rect(0, 0, 1, 1), new Vector2(0.5f, 0.5f), 1f);
        }
        if (_border == null)
            _border = CreateBorderSprite(12, 3);
    }

    /// <summary>硬角像素边框 sprite：白色边框+透明中心，Point 过滤，Sliced 九宫格。ppu=1 → 1 纹素=1 画布像素。</summary>
    private static Sprite CreateBorderSprite(int size, int thickness)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        tex.filterMode = FilterMode.Point;
        var clear = new Color(0f, 0f, 0f, 0f);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var isBorder = x < thickness || y < thickness || x >= size - thickness || y >= size - thickness;
            tex.SetPixel(x, y, isBorder ? Color.white : clear);
        }
        tex.Apply();
        return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 1f, 0,
            SpriteMeshType.FullRect, new Vector4(thickness, thickness, thickness, thickness));
    }

    // ─── 面板构建 ───

    private static void Build(GlobalDark gd)
    {
        _refreshers.Clear();

        // 全屏遮罩（点击关闭）
        _root = new GameObject("NpcSettingMenu", typeof(RectTransform), typeof(Image), typeof(MaskClickHandler));
        _root.GetComponent<MaskClickHandler>().Clicked = () =>
        {
            PlaySnd(PlayerCamera.UISoundType.Close);
            Close();
        };
        var rootRt = (RectTransform)_root.transform;
        rootRt.SetParent(gd.canvas.transform, false);
        rootRt.anchorMin = Vector2.zero;
        rootRt.anchorMax = Vector2.one;
        rootRt.offsetMin = rootRt.offsetMax = Vector2.zero;
        var maskImg = _root.GetComponent<Image>();
        maskImg.sprite = _white;
        maskImg.color = MaskColor;


        // 硬阴影（右下纯黑偏移，无模糊）
        var shadow = NewImage("Shadow", rootRt, _white, new Color(0f, 0f, 0f, 0.55f));
        var shadowRt = shadow.rectTransform;
        shadowRt.anchorMin = shadowRt.anchorMax = new Vector2(0.5f, 0.5f);
        shadowRt.pivot = new Vector2(0.5f, 0.5f);
        shadowRt.anchoredPosition = new Vector2(8f, -8f);
        shadowRt.sizeDelta = new Vector2(PanelWidth, PanelHeight);
        shadowRt.localScale = Vector3.one * gd.uiScale;
        shadow.raycastTarget = false;

        // 主面板：填充 + 琥珀像素边框
        var panelImg = NewImage("Panel", rootRt, _white, PanelBg);
        var panelRt = panelImg.rectTransform;
        panelRt.anchorMin = panelRt.anchorMax = new Vector2(0.5f, 0.5f);
        panelRt.pivot = new Vector2(0.5f, 0.5f);
        panelRt.anchoredPosition = Vector2.zero;
        panelRt.sizeDelta = new Vector2(PanelWidth, PanelHeight);
        panelRt.localScale = Vector3.one * gd.uiScale;
        var panelBorder = NewImage("Border", panelRt, _border, Amber);
        Stretch(panelBorder.rectTransform);
        panelBorder.type = Image.Type.Sliced;
        panelBorder.raycastTarget = false;

        BuildHeader(panelRt);
        BuildScrollArea(panelRt);
        BuildFooter(panelRt);
    }

    private static void BuildHeader(Transform panel)
    {
        var header = NewImage("Header", panel, _white, HeaderBg);
        var headerRt = header.rectTransform;
        headerRt.anchorMin = new Vector2(0f, 1f);
        headerRt.anchorMax = new Vector2(1f, 1f);
        headerRt.pivot = new Vector2(0.5f, 1f);
        headerRt.anchoredPosition = Vector2.zero;
        headerRt.sizeDelta = new Vector2(0f, HeaderHeight);
        header.raycastTarget = false;

        // 底部 4px 琥珀横带 + 1px 暗线
        var band = NewImage("Band", headerRt, _white, Amber);
        band.rectTransform.anchorMin = new Vector2(0f, 0f);
        band.rectTransform.anchorMax = new Vector2(1f, 0f);
        band.rectTransform.pivot = new Vector2(0.5f, 0f);
        band.rectTransform.anchoredPosition = Vector2.zero;
        band.rectTransform.sizeDelta = new Vector2(0f, 4f);
        band.raycastTarget = false;

        var title = I18n.Tr("npc.setting.title");
        // 标题硬阴影（黑字偏移）
        var titleShadow = MakeText(headerRt, title, 30f, new Color(0f, 0f, 0f, 0.8f),
            TextAlignmentOptions.Center, FontStyles.Bold);
        var tsRt = titleShadow.rectTransform;
        tsRt.anchorMin = tsRt.anchorMax = new Vector2(0.5f, 1f);
        tsRt.pivot = new Vector2(0.5f, 1f);
        tsRt.anchoredPosition = new Vector2(3f, -9f);
        tsRt.sizeDelta = new Vector2(480f, 38f);
        var titleTmp = MakeText(headerRt, title, 30f, TextMain, TextAlignmentOptions.Center, FontStyles.Bold);
        var tRt = titleTmp.rectTransform;
        tRt.anchorMin = tRt.anchorMax = new Vector2(0.5f, 1f);
        tRt.pivot = new Vector2(0.5f, 1f);
        tRt.anchoredPosition = new Vector2(0f, -6f);
        tRt.sizeDelta = new Vector2(480f, 38f);

        // 闪烁光标 "_"（8bit 终端风）
        var titleW = titleTmp.GetPreferredValues(title).x;
        _cursorText = MakeText(headerRt, "_", 30f, Amber, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        var cRt = _cursorText.rectTransform;
        cRt.anchorMin = cRt.anchorMax = new Vector2(0.5f, 1f);
        cRt.pivot = new Vector2(0f, 1f);
        cRt.anchoredPosition = new Vector2(titleW / 2f + 10f, -6f);
        cRt.sizeDelta = new Vector2(30f, 38f);

        var sub = MakeText(headerRt, I18n.Tr("npc.setting.subtitle"), 15f, TextSub, TextAlignmentOptions.Center);
        var subRt = sub.rectTransform;
        subRt.anchorMin = subRt.anchorMax = new Vector2(0.5f, 1f);
        subRt.pivot = new Vector2(0.5f, 1f);
        subRt.anchoredPosition = new Vector2(0f, -46f);
        subRt.sizeDelta = new Vector2(480f, 20f);

        _closeHint = MakeText(headerRt, "", 13f, TextDim, TextAlignmentOptions.MidlineRight);
        var hRt = _closeHint.rectTransform;
        hRt.anchorMin = hRt.anchorMax = new Vector2(1f, 1f);
        hRt.pivot = new Vector2(1f, 1f);
        hRt.anchoredPosition = new Vector2(-14f, -62f);
        hRt.sizeDelta = new Vector2(200f, 18f);
        _refreshers.Add(() =>
        {
            if (_closeHint != null)
                _closeHint.text = I18n.TrFmt("npc.setting.close_hint", KeyLabel());
        });
    }

    private static void BuildScrollArea(Transform panel)
    {
        var scrollGo = new GameObject("Scroll", typeof(RectTransform), typeof(Image), typeof(ScrollRect));
        scrollGo.transform.SetParent(panel, false);
        var scrollRt = (RectTransform)scrollGo.transform;
        scrollRt.anchorMin = Vector2.zero;
        scrollRt.anchorMax = Vector2.one;
        scrollRt.pivot = new Vector2(0.5f, 0.5f);
        scrollRt.anchoredPosition = Vector2.zero;
        scrollRt.offsetMin = new Vector2(16f, FooterHeight + 6f);
        scrollRt.offsetMax = new Vector2(-29f, -(HeaderHeight + 4f));
        var scrollImg = scrollGo.GetComponent<Image>();
        scrollImg.sprite = _white;
        scrollImg.color = new Color(0f, 0f, 0f, 0.18f);

        var scroll = scrollGo.GetComponent<ScrollRect>();
        scroll.horizontal = false;
        scroll.vertical = true;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity = 28f;
        _scroll = scroll;

        var viewport = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D), typeof(Image));
        viewport.transform.SetParent(scrollGo.transform, false);
        var vpRt = (RectTransform)viewport.transform;
        vpRt.anchorMin = Vector2.zero;
        vpRt.anchorMax = Vector2.one;
        vpRt.offsetMin = Vector2.zero;
        vpRt.offsetMax = new Vector2(-11f, 0f);
        var vpImg = viewport.GetComponent<Image>();
        vpImg.sprite = _white;
        vpImg.color = new Color(1f, 1f, 1f, 0.01f);

        var content = new GameObject("Content", typeof(RectTransform));
        content.transform.SetParent(viewport.transform, false);
        _content = (RectTransform)content.transform;
        _content.anchorMin = _content.anchorMax = new Vector2(0.5f, 1f);
        _content.pivot = new Vector2(0.5f, 1f);
        _content.anchoredPosition = Vector2.zero;
        _content.sizeDelta = new Vector2(ContentWidth, 900f);

        scroll.viewport = vpRt;
        scroll.content = _content;
        scroll.verticalScrollbar = CreateScrollbar(scrollRt);
        scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;

        BuildContent();
    }

    private static Scrollbar CreateScrollbar(Transform parent)
    {
        var bar = NewImage("VScrollbar", parent, _white, new Color(0.06f, 0.07f, 0.12f, 0.95f));
        var barRt = bar.rectTransform;
        barRt.anchorMin = new Vector2(1f, 0f);
        barRt.anchorMax = new Vector2(1f, 1f);
        barRt.pivot = new Vector2(1f, 0.5f);
        barRt.sizeDelta = new Vector2(9f, 0f);
        barRt.anchoredPosition = new Vector2(-2f, 0f);
        var scrollbar = bar.gameObject.AddComponent<Scrollbar>();

        var area = new GameObject("SlidingArea", typeof(RectTransform));
        area.transform.SetParent(barRt, false);
        var areaRt = (RectTransform)area.transform;
        areaRt.anchorMin = Vector2.zero;
        areaRt.anchorMax = Vector2.one;
        areaRt.offsetMin = new Vector2(1f, 6f);
        areaRt.offsetMax = new Vector2(-1f, -6f);

        var handle = NewImage("Handle", areaRt, _white, Blue);
        handle.rectTransform.sizeDelta = new Vector2(7f, 30f);
        scrollbar.handleRect = handle.rectTransform;
        scrollbar.targetGraphic = handle;
        scrollbar.direction = Scrollbar.Direction.BottomToTop;
        var colors = scrollbar.colors;
        colors.normalColor = Blue;
        colors.highlightedColor = Amber;
        colors.pressedColor = new Color(0.2f, 0.5f, 0.8f, 1f);
        colors.fadeDuration = 0.08f;
        scrollbar.colors = colors;
        return scrollbar;
    }

    private static void BuildFooter(Transform panel)
    {
        var footer = new GameObject("Footer", typeof(RectTransform));
        footer.transform.SetParent(panel, false);
        var ftRt = (RectTransform)footer.transform;
        ftRt.anchorMin = new Vector2(0f, 0f);
        ftRt.anchorMax = new Vector2(1f, 0f);
        ftRt.pivot = new Vector2(0.5f, 0f);
        ftRt.anchoredPosition = Vector2.zero;
        ftRt.sizeDelta = new Vector2(0f, FooterHeight);

        // 顶部 1px 分隔线
        var line = NewImage("Line", ftRt, _white, new Color(1f, 1f, 1f, 0.1f));
        line.rectTransform.anchorMin = new Vector2(0f, 1f);
        line.rectTransform.anchorMax = new Vector2(1f, 1f);
        line.rectTransform.pivot = new Vector2(0.5f, 1f);
        line.rectTransform.anchoredPosition = Vector2.zero;
        line.rectTransform.sizeDelta = new Vector2(-28f, 1f);
        line.raycastTarget = false;

        // 状态行（生成/删除反馈）
        _statusText = MakeText(ftRt, "", 13f, TextSub, TextAlignmentOptions.Center);
        var stRt = _statusText.rectTransform;
        stRt.anchorMin = stRt.anchorMax = new Vector2(0.5f, 1f);
        stRt.pivot = new Vector2(0.5f, 1f);
        stRt.anchoredPosition = new Vector2(0f, -4f);
        stRt.sizeDelta = new Vector2(PanelWidth - 60f, 18f);

        // 关闭按钮（琥珀描边块状）
        var closeBtn = PixelButton(ftRt, I18n.Tr("npc.setting.close"), 17f, Amber, RowBg,
            new Vector2(140f, 32f), () =>
            {
                PlaySnd(PlayerCamera.UISoundType.Close);
                Close();
            });
        var cbRt = (RectTransform)closeBtn.transform;
        cbRt.anchorMin = cbRt.anchorMax = new Vector2(0.5f, 0f);
        cbRt.pivot = new Vector2(0.5f, 0f);
        cbRt.anchoredPosition = new Vector2(0f, 6f);
    }

    // ─── 内容分区 ───

    private static void BuildContent()
    {
        _y = -6f;

        var cfg = NpcFrameworkApi.GetConfigInternal();
        var ecology = EcologyRuntime.Current;
        if (cfg == null || ecology == null || _content == null) return;
        var ecoCfg = ecology.Config;

        // ── 生态系统：只有总开关即时生效，其余值在下一层/新世界捕获 ──
        SectionHeader(I18n.Tr("npc.setting.section.ecology"));
        AddEcologyStatusRow(ecology);
        AddToggleRow(I18n.Tr("npc.setting.ecology_enabled"), ecoCfg.Enabled, true);
        AddDifficultyRow(ecoCfg.Difficulty);
        AddIntStepperRow(I18n.Tr("npc.setting.ecology_seed"), ecoCfg.Seed, 0, 999999);

        SectionHeader(I18n.Tr("npc.setting.section.population"));
        AddIntStepperRow(I18n.Tr("npc.setting.base_target"), ecoCfg.CustomBaseTarget, 0, 100);
        AddIntStepperRow(I18n.Tr("npc.setting.hard_cap"), ecoCfg.CustomHardCap, 0, 100);
        AddNextLayerHint("npc.setting.custom_next_layer_hint");

        SectionHeader(I18n.Tr("npc.setting.section.maintenance"));
        AddFloatStepperRow(I18n.Tr("npc.setting.maintenance_interval"), ecoCfg.CustomMaintenanceInterval, 1f, 600f, "s");
        AddFloatStepperRow(I18n.Tr("npc.setting.landing_grace"), ecoCfg.CustomLandingGrace, 0f, 1800f, "s", 15f);
        AddNextLayerHint("npc.setting.custom_next_layer_hint");
        AddFloatStepperRow(I18n.Tr("npc.setting.maintenance_jitter"), ecoCfg.MaintenanceJitter, 0f, 0.5f, "", 0.05f, "0%");
        AddIntStepperRow(I18n.Tr("npc.setting.batch_limit"), ecoCfg.MaintenanceBatchLimit, 1, 10);
        AddFloatStepperRow(I18n.Tr("npc.setting.recycle_distance"), ecoCfg.RecycleDistance, 20f, 500f, "m", 10f);
        AddFloatStepperRow(I18n.Tr("npc.setting.recycle_unobserved"), ecoCfg.RecycleUnobservedSeconds, 5f, 600f, "s", 5f);
        AddFloatStepperRow(I18n.Tr("npc.setting.layer_grace"), ecoCfg.LayerGraceSeconds, 0f, 600f, "s", 5f);
        AddNextLayerHint("npc.setting.next_layer_hint");

        // ── NPC 类型与调试管理 ──
        SectionHeader(I18n.Tr("npc.setting.section.types"));
        AddSpawnPosRow();
        foreach (var def in NpcFrameworkApi.Catalog)
            AddNpcTypeRow(cfg, def);

        // ── 其他 ──
        SectionHeader(I18n.Tr("npc.setting.section.misc"));
        AddToggleRow(I18n.Tr("npc.setting.healthview"), Patches.NpcWoundViewPatch.EnabledEntry, true);
        AddToggleRow(I18n.Tr("npc.setting.healthview_uncon_only"), Patches.NpcWoundViewPatch.UnconsciousOnlyEntry, true);
        AddToggleRow(I18n.Tr("npc.setting.inventoryview"), Patches.NpcWoundViewPatch.InventoryEnabledEntry, true);
        if (Plugin.NpcPlayerCollisionEntry != null)
            AddToggleRow(I18n.Tr("npc.setting.player_collision"), Plugin.NpcPlayerCollisionEntry, true,
                _ => NpcController.ApplyPlayerCollisionSetting());
        if (Plugin.PlayerCompanionDamageEntry != null)
            AddToggleRow(I18n.Tr("npc.setting.player_companion_damage"), Plugin.PlayerCompanionDamageEntry, true);
        AddFloatStepperRow(I18n.Tr("npc.setting.healthview_dist"), Patches.NpcWoundViewPatch.MaxDistanceEntry, 2f, 20f, "m");
        AddVerboseLogsRow();
        AddKeybindRow();

        // ── NPC 管理（列表在最底部，高度动态） ──
        SectionHeader(I18n.Tr("npc.setting.section.manage"));
        AddDualActionRow(
            I18n.Tr("npc.setting.clear_all"), Red, () => ClearNpcs(null),
            I18n.Tr("npc.setting.clear_dead"), TextDim, () => ClearNpcs(n => !n.IsAlive));

        _listStartY = _y;
    }

    // ─── 行构建器 ───

    private static void SectionHeader(string text)
    {
        var t = MakeText(_content, "> " + text, 17f, Amber, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        var rt = t.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(-ContentWidth / 2f + 4f, _y - 4f);
        rt.sizeDelta = new Vector2(ContentWidth - 8f, 24f);
        _y -= 32f;
    }

    /// <summary>整行可点的开关行：左侧标签，右侧 ON/OFF。</summary>
    private static void AddToggleRow(string label, ConfigEntry<bool> entry, bool appliesImmediately,
        Action<bool>? onChanged = null)
    {
        var row = RowBase(36f, true, () =>
        {
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            var previous = entry.Value;
            entry.Value = !entry.Value;
            LogConfigChange(entry.Definition, previous, entry.Value, appliesImmediately);
            onChanged?.Invoke(entry.Value);
            RefreshAll();
        });
        RowLabel(row, label, 16f, TextMain, 340f);
        var state = RightStateText(row, 18f);
        _refreshers.Add(() => SetOnOff(state, entry.Value));
    }

    private static void AddEcologyStatusRow(EcologyRuntime ecology)
    {
        var row = RowBase(48f, false, null);
        var title = RowLabel(row, I18n.Tr("npc.setting.ecology_status"), 15f, TextMain, 150f);
        title.rectTransform.anchoredPosition = new Vector2(12f, 9f);
        var value = MakeText(row, "", 14f, TextSub, TextAlignmentOptions.MidlineRight, FontStyles.Bold);
        var valueRt = value.rectTransform;
        valueRt.anchorMin = valueRt.anchorMax = new Vector2(1f, 0.5f);
        valueRt.pivot = new Vector2(1f, 0.5f);
        valueRt.anchoredPosition = new Vector2(-12f, 9f);
        valueRt.sizeDelta = new Vector2(300f, 24f);
        var detail = MakeText(row, "", 12f, TextDim, TextAlignmentOptions.MidlineRight);
        var detailRt = detail.rectTransform;
        detailRt.anchorMin = detailRt.anchorMax = new Vector2(1f, 0.5f);
        detailRt.pivot = new Vector2(1f, 0.5f);
        detailRt.anchoredPosition = new Vector2(-12f, -11f);
        detailRt.sizeDelta = new Vector2(450f, 20f);
        _refreshers.Add(() =>
        {
            var pendingDifficulty = ecology.HasActiveSnapshot && ecology.ActiveDifficulty != ecology.Config.Difficulty.Value;
            value.text = $"{ecology.Phase} · {ecology.ActiveDifficulty}" +
                         (pendingDifficulty ? " · " + I18n.Tr("npc.setting.pending") : "");
            value.color = !ecology.Enabled ? Red : pendingDifficulty ? Amber : Green;
            detail.text = I18n.TrFmt("npc.setting.ecology_detail", ecology.RaiderActual,
                ecology.RaiderTarget, ecology.PendingSpawns, ecology.HardCap,
                ecology.CompanionRoster.PendingCount);
        });
    }

    private static void AddDifficultyRow(ConfigEntry<EcologyDifficulty> entry)
    {
        var row = RowBase(36f, true, () =>
        {
            var previous = entry.Value;
            entry.Value = entry.Value switch
            {
                EcologyDifficulty.Symbiosis => EcologyDifficulty.Wild,
                EcologyDifficulty.Wild => EcologyDifficulty.HuntingGround,
                EcologyDifficulty.HuntingGround => EcologyDifficulty.Abyss,
                EcologyDifficulty.Abyss => EcologyDifficulty.Custom,
                _ => EcologyDifficulty.Symbiosis
            };
            LogConfigChange(entry.Definition, previous, entry.Value, false);
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            RefreshAll();
        });
        RowLabel(row, I18n.Tr("npc.setting.difficulty"), 16f, TextMain, 240f);
        var val = RightStateText(row, 16f, 190f);
        _refreshers.Add(() =>
        {
            val.text = I18n.Tr("npc.setting.difficulty." + entry.Value.ToString().ToLowerInvariant());
            val.color = entry.Value == EcologyDifficulty.Custom ? Amber : Green;
        });
    }

    private static void AddNextLayerHint(string localizationKey)
    {
        if (_content == null) return;
        var text = MakeText(_content, I18n.Tr(localizationKey), 12f, TextDim,
            TextAlignmentOptions.MidlineRight);
        var rt = text.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, _y);
        rt.sizeDelta = new Vector2(ContentWidth - 8f, 20f);
        _y -= 24f;
    }

    private static void AddIntStepperRow(string label, ConfigEntry<int> entry, int min, int max,
        Action<int>? afterSet = null)
    {
        var row = RowBase(36f, false, null);
        RowLabel(row, label, 16f, TextMain, 280f);
        var val = RightStateText(row, 16f, 56f, 52f);
        _refreshers.Add(() => val.text = entry.Value.ToString());
        StepperButton(row, "<", 112f, () =>
        {
            var previous = entry.Value;
            entry.Value = Mathf.Clamp(entry.Value - 1, min, max);
            LogConfigChange(entry.Definition, previous, entry.Value, false);
            afterSet?.Invoke(entry.Value);
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            RefreshAll();
        });
        StepperButton(row, ">", 14f, () =>
        {
            var previous = entry.Value;
            entry.Value = Mathf.Clamp(entry.Value + 1, min, max);
            LogConfigChange(entry.Definition, previous, entry.Value, false);
            afterSet?.Invoke(entry.Value);
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            RefreshAll();
        });
    }

    private static void AddFloatStepperRow(string label, ConfigEntry<float> entry, float min, float max,
        string suffix, float step = 1f, string? zeroLabel = null)
    {
        var row = RowBase(36f, false, null);
        RowLabel(row, label, 16f, TextMain, 280f);
        var val = RightStateText(row, 16f, 72f, 48f);
        _refreshers.Add(() =>
        {
            if (zeroLabel != null)
                val.text = Mathf.RoundToInt(entry.Value * 100f) + "%";
            else
                val.text = Mathf.RoundToInt(entry.Value) + suffix;
        });
        StepperButton(row, "<", 124f, () =>
        {
            var previous = entry.Value;
            entry.Value = Mathf.Clamp(entry.Value - step, min, max);
            LogConfigChange(entry.Definition, previous, entry.Value, false);
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            RefreshAll();
        });
        StepperButton(row, ">", 14f, () =>
        {
            var previous = entry.Value;
            entry.Value = Mathf.Clamp(entry.Value + step, min, max);
            LogConfigChange(entry.Definition, previous, entry.Value, false);
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            RefreshAll();
        });
    }

    private static void AddSpawnPosRow()
    {
        var row = RowBase(36f, true, () =>
        {
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            _spawnAtCursor = !_spawnAtCursor;
            RefreshAll();
        });
        RowLabel(row, I18n.Tr("npc.setting.spawn_pos"), 16f, TextMain, 240f);
        var val = RightStateText(row, 16f, 140f);
        _refreshers.Add(() =>
        {
            val.text = I18n.Tr(_spawnAtCursor ? "npc.setting.pos.cursor" : "npc.setting.pos.near");
            val.color = _spawnAtCursor ? Amber : Green;
        });
    }

    private static void AddVerboseLogsRow()
    {
        var entry = Plugin.VerboseLogsEntry;
        if (entry != null)
        {
            AddToggleRow(I18n.Tr("npc.setting.verbose_logs"), entry, true, v => NpcDbg.Enabled = v);
        }
        else
        {
            // 兜底（不应发生）：会话级开关
            var row = RowBase(36f, true, () =>
            {
                NpcDbg.Enabled = !NpcDbg.Enabled;
                RefreshAll();
            });
            RowLabel(row, I18n.Tr("npc.setting.verbose_logs"), 16f, TextMain, 340f);
            var state = RightStateText(row, 18f);
            _refreshers.Add(() => SetOnOff(state, NpcDbg.Enabled));
        }
    }

    private static void AddKeybindRow()
    {
        var row = RowBase(36f, true, () =>
        {
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            _listening = true;
            RefreshAll();
        });
        RowLabel(row, I18n.Tr("npc.setting.menu_key"), 16f, TextMain, 240f);
        var val = RightStateText(row, 16f, 180f);
        _refreshers.Add(() =>
        {
            val.text = _listening ? I18n.Tr("npc.setting.press_key") : "[" + KeyLabel() + "]";
            val.color = _listening ? Amber : TextSub;
        });
    }

    /// <summary>NPC 类型行（高 66）：名称+在场数+启用开关 / 权重步进+生成×1×5+清除。</summary>
    private static void AddNpcTypeRow(NpcModConfig cfg, NpcDefinition def)
    {
        var row = RowBase(66f, false, null);

        // 名称（上排左）
        var name = MakeText(row, def.DisplayName, 18f, TextMain, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        var nRt = name.rectTransform;
        nRt.anchorMin = nRt.anchorMax = new Vector2(0f, 1f);
        nRt.pivot = new Vector2(0f, 1f);
        nRt.anchoredPosition = new Vector2(12f, -4f);
        nRt.sizeDelta = new Vector2(220f, 28f);

        // 在场数量（名称右侧，动态）
        var count = MakeText(row, "", 13f, TextSub, TextAlignmentOptions.MidlineLeft);
        var ctRt = count.rectTransform;
        ctRt.anchorMin = ctRt.anchorMax = new Vector2(0f, 1f);
        ctRt.pivot = new Vector2(0f, 1f);
        ctRt.anchoredPosition = new Vector2(236f, -9f);
        ctRt.sizeDelta = new Vector2(120f, 20f);
        _refreshers.Add(() =>
        {
            var n = NpcController.Instances.Count(x => x.Definition.Key == def.Key);
            count.text = I18n.TrFmt("npc.setting.alive_count", n);
            count.color = n > 0 ? Green : TextDim;
        });

        // 启用开关（上排右）
        var enableEntry = cfg.GetEnableEntry(def.Key);
        var hasJsonOverride = NpcFrameworkApi.TryGetJsonEnabledOverride(def.Key, out var jsonEnabled);
        var toggleBtn = PixelButton(row, "", 15f, TextDim, RedBg, new Vector2(86f, 26f), () =>
        {
            if (enableEntry == null || hasJsonOverride)
            {
                if (hasJsonOverride) ShowStatus(I18n.Tr("npc.setting.json_override"), true);
                return;
            }
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            var previous = enableEntry.Value;
            enableEntry.Value = !enableEntry.Value;
            LogConfigChange(enableEntry.Definition, previous, enableEntry.Value, true);
            RefreshAll();
        });
        var tbRt = (RectTransform)toggleBtn.transform;
        tbRt.anchorMin = tbRt.anchorMax = new Vector2(1f, 1f);
        tbRt.pivot = new Vector2(1f, 1f);
        tbRt.anchoredPosition = new Vector2(-12f, -6f);
        var toggleLabel = toggleBtn.GetComponentInChildren<TextMeshProUGUI>();
        var toggleImg = toggleBtn.GetComponent<Image>();
        _refreshers.Add(() =>
        {
            var on = hasJsonOverride ? jsonEnabled : enableEntry == null || enableEntry.Value;
            toggleLabel.text = hasJsonOverride
                ? "JSON " + I18n.Tr(on ? "npc.setting.on" : "npc.setting.off")
                : I18n.Tr(on ? "npc.setting.on" : "npc.setting.off");
            toggleLabel.color = hasJsonOverride ? Amber : on ? Green : Red;
            toggleImg.color = Color.white;
            var cb = toggleBtn.colors;
            cb.normalColor = hasJsonOverride ? RowBgPress : on ? GreenBg : RedBg;
            toggleBtn.colors = cb;
        });

        var source = MakeText(row,
            def.Key == "raider" ? I18n.Tr("npc.setting.type.ecology") : I18n.Tr("npc.setting.type.debug"),
            12f, TextDim, TextAlignmentOptions.MidlineLeft);
        var sourceRt = source.rectTransform;
        sourceRt.anchorMin = sourceRt.anchorMax = new Vector2(0f, 0f);
        sourceRt.pivot = new Vector2(0f, 0f);
        sourceRt.anchoredPosition = new Vector2(12f, 8f);
        sourceRt.sizeDelta = new Vector2(180f, 22f);

        // 生成/清除按钮（下排右）
        BottomButton(row, "+1", Amber, -144f, () => DoSpawn(def, 1));
        BottomButton(row, "+5", Amber, -80f, () => DoSpawn(def, 5));
        BottomButton(row, I18n.Tr("npc.setting.clear_type"), Red, -12f, () => ClearNpcs(n => n.Definition.Key == def.Key));
    }

    /// <summary>底部双动作行（清除全部/清除尸体）。</summary>
    private static void AddDualActionRow(string leftLabel, Color leftColor, UnityAction leftAction,
        string rightLabel, Color rightColor, UnityAction rightAction)
    {
        var h = 32f;
        var row = new GameObject("DualAction", typeof(RectTransform));
        row.transform.SetParent(_content, false);
        var rt = (RectTransform)row.transform;
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, _y);
        rt.sizeDelta = new Vector2(ContentWidth, h);
        _y -= h + RowGap;

        var w = (ContentWidth - 8f) / 2f;
        var left = PixelButton(rt, leftLabel, 15f, leftColor, RowBg, new Vector2(w, h), () =>
        {
            PlaySnd(PlayerCamera.UISoundType.Click);
            leftAction();
        });
        var lRt = (RectTransform)left.transform;
        lRt.anchorMin = lRt.anchorMax = new Vector2(0f, 0f);
        lRt.pivot = new Vector2(0f, 0f);
        lRt.anchoredPosition = Vector2.zero;

        var right = PixelButton(rt, rightLabel, 15f, rightColor, RowBg, new Vector2(w, h), () =>
        {
            PlaySnd(PlayerCamera.UISoundType.Click);
            rightAction();
        });
        var rRt = (RectTransform)right.transform;
        rRt.anchorMin = rRt.anchorMax = new Vector2(1f, 0f);
        rRt.pivot = new Vector2(1f, 0f);
        rRt.anchoredPosition = Vector2.zero;
    }

    // ─── NPC 管理操作 ───

    private static void DoSpawn(NpcDefinition def, int count)
    {
        Vector2? pos = null;
        if (_spawnAtCursor && Camera.main != null)
            pos = Camera.main.ScreenToWorldPoint(Input.mousePosition);

        var spawned = NpcSpawnManager.SpawnOfType(def, count, pos);
        if (spawned <= 0)
            ShowStatus(I18n.Tr("npc.setting.spawn_failed"), true);
        else
            ShowStatus(I18n.TrFmt("npc.setting.spawned", spawned, def.DisplayName), false);
        RefreshAll();
        RebuildNpcList();
    }

    /// <summary>删除 NPC：predicate null=全部；先收集再 DestroyNpc（防迭代修改，同 NpcConsoleCommands.RemoveCmd）。</summary>
    private static void ClearNpcs(Func<NpcController, bool>? predicate)
    {
        var matches = NpcController.Instances
            .Where(n => predicate == null || predicate(n))
            .ToList();
        foreach (var npc in matches)
            npc.DestroyNpc();
        ShowStatus(I18n.TrFmt("npc.setting.removed", matches.Count), false);
        RefreshAll();
        RebuildNpcList();
    }

    // ─── NPC 列表（动态区，菜单打开期间 0.5s 节流重建） ───

    private static void RebuildNpcList()
    {
        if (_content == null) return;
        foreach (var go in _listRows)
            if (go != null) Object.Destroy(go);
        _listRows.Clear();

        var y = _listStartY;
        var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
        var list = NpcController.Instances
            .OrderBy(n => player != null && n.Body != null
                ? Vector2.Distance(n.Body.transform.position, player.transform.position)
                : 0f)
            .ToList();

        if (list.Count == 0)
        {
            var empty = MakeText(_content, I18n.Tr("npc.setting.no_npcs"), 14f, TextDim,
                TextAlignmentOptions.Center);
            var eRt = empty.rectTransform;
            eRt.anchorMin = eRt.anchorMax = new Vector2(0.5f, 1f);
            eRt.pivot = new Vector2(0.5f, 1f);
            eRt.anchoredPosition = new Vector2(0f, y - 4f);
            eRt.sizeDelta = new Vector2(ContentWidth, 24f);
            _listRows.Add(empty.gameObject);
            y -= 30f;
        }

        foreach (var npc in list)
        {
            _listRows.Add(BuildNpcListRow(npc, player, y));
            y -= 36f;
        }

        _content.sizeDelta = new Vector2(ContentWidth, Mathf.Max(420f, -y + 24f));
    }

    private static GameObject BuildNpcListRow(NpcController npc, Body? player, float y)
    {
        var row = NewImage("NpcRow", _content, _white, HeaderBg);
        var rt = row.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, y);
        rt.sizeDelta = new Vector2(ContentWidth, 32f);
        row.raycastTarget = false;

        var alive = npc.IsAlive;
        var name = MakeText(rt, npc.GetDisplayName(), 15f, alive ? TextMain : TextDim,
            TextAlignmentOptions.MidlineLeft);
        var nRt = name.rectTransform;
        nRt.anchorMin = nRt.anchorMax = new Vector2(0f, 0.5f);
        nRt.pivot = new Vector2(0f, 0.5f);
        nRt.anchoredPosition = new Vector2(10f, 0f);
        nRt.sizeDelta = new Vector2(150f, 32f);

        var fitness = Mathf.RoundToInt(npc.Health.CombatFitness * 100f);
        var dist = player != null && npc.Body != null
            ? Mathf.RoundToInt(Vector2.Distance(npc.Body.transform.position, player.transform.position)) + "m"
            : "-";
        var info = alive ? $"FIT {fitness}% · {dist}" : $"{I18n.Tr("npc.setting.dead")} · {dist}";
        var infoTmp = MakeText(rt, info, 13f, alive ? TextSub : Red, TextAlignmentOptions.MidlineRight);
        var iRt = infoTmp.rectTransform;
        iRt.anchorMin = iRt.anchorMax = new Vector2(1f, 0.5f);
        iRt.pivot = new Vector2(1f, 0.5f);
        iRt.anchoredPosition = new Vector2(-70f, 0f);
        iRt.sizeDelta = new Vector2(160f, 32f);

        var target = npc;
        var delBtn = PixelButton(rt, I18n.Tr("npc.setting.delete"), 13f, Red, RedBg,
            new Vector2(52f, 22f), () =>
            {
                PlaySnd(PlayerCamera.UISoundType.Click);
                target.DestroyNpc();
                ShowStatus(I18n.TrFmt("npc.setting.removed", 1), false);
                RefreshAll();
                RebuildNpcList();
            });
        var dRt = (RectTransform)delBtn.transform;
        dRt.anchorMin = dRt.anchorMax = new Vector2(1f, 0.5f);
        dRt.pivot = new Vector2(1f, 0.5f);
        dRt.anchoredPosition = new Vector2(-8f, 0f);

        return row.gameObject;
    }

    // ─── 通用控件 ───

    /// <summary>内容区行容器（anchor 顶中，_y 游标递减）。clickable 时整行是 Button（ColorTint hover 提亮）。</summary>
    private static RectTransform RowBase(float height, bool clickable, UnityAction? onClick)
    {
        var go = new GameObject("Row", typeof(RectTransform), typeof(Image));
        go.transform.SetParent(_content, false);
        var rt = (RectTransform)go.transform;
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, _y);
        rt.sizeDelta = new Vector2(ContentWidth, height);
        _y -= height + RowGap;

        var img = go.GetComponent<Image>();
        img.sprite = _white;
        if (clickable)
        {
            img.color = Color.white;
            var btn = go.AddComponent<Button>();
            btn.transition = Selectable.Transition.ColorTint;
            var colors = btn.colors;
            colors.normalColor = RowBg;
            colors.highlightedColor = RowBgHover;
            colors.pressedColor = RowBgPress;
            colors.fadeDuration = 0.05f;
            btn.colors = colors;
            if (onClick != null) btn.onClick.AddListener(onClick);
        }
        else
        {
            img.color = RowBg;
        }
        return rt;
    }

    private static TextMeshProUGUI RowLabel(RectTransform row, string text, float size, Color color, float width)
    {
        var t = MakeText(row, text, size, color, TextAlignmentOptions.MidlineLeft);
        var rt = t.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(0f, 0.5f);
        rt.pivot = new Vector2(0f, 0.5f);
        rt.anchoredPosition = new Vector2(12f, 0f);
        rt.sizeDelta = new Vector2(width, 30f);
        return t;
    }

    /// <summary>右侧状态文本（rightInset=右边缘内缩）。</summary>
    private static TextMeshProUGUI RightStateText(RectTransform row, float size, float width = 72f,
        float rightInset = 14f)
    {
        var t = MakeText(row, "", size, TextSub, TextAlignmentOptions.MidlineRight, FontStyles.Bold);
        var rt = t.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(1f, 0.5f);
        rt.pivot = new Vector2(1f, 0.5f);
        rt.anchoredPosition = new Vector2(-rightInset, 0f);
        rt.sizeDelta = new Vector2(width, 30f);
        return t;
    }

    /// <summary>步进器按钮（位于行右侧，rightInset=右边缘内缩）。</summary>
    private static void StepperButton(RectTransform row, string label, float rightInset, UnityAction onClick)
    {
        var btn = PixelButton(row, label, 16f, TextDim, RowBgPress, new Vector2(32f, 26f), onClick);
        var rt = (RectTransform)btn.transform;
        rt.anchorMin = rt.anchorMax = new Vector2(1f, 0.5f);
        rt.pivot = new Vector2(1f, 0.5f);
        rt.anchoredPosition = new Vector2(-rightInset, 0f);
    }

    /// <summary>NPC 类型行下排右侧按钮（rightInset 为负坐标即距右缘内缩）。</summary>
    private static void BottomButton(RectTransform row, string label, Color borderColor, float rightInset,
        UnityAction onClick)
    {
        var btn = PixelButton(row, label, 13f, borderColor, RowBgPress, new Vector2(56f, 22f), () =>
        {
            PlaySnd(PlayerCamera.UISoundType.MiniClick);
            onClick();
        });
        var rt = (RectTransform)btn.transform;
        rt.anchorMin = rt.anchorMax = new Vector2(1f, 0f);
        rt.pivot = new Vector2(1f, 0f);
        rt.anchoredPosition = new Vector2(rightInset, 8f);
    }

    /// <summary>块状像素按钮：填充 + 像素边框子图，ColorTint 提供 hover/pressed。</summary>
    private static Button PixelButton(Transform parent, string label, float fontSize, Color borderColor,
        Color bgColor, Vector2 size, UnityAction onClick)
    {
        var go = new GameObject("Btn_" + label, typeof(RectTransform), typeof(Image), typeof(Button));
        go.transform.SetParent(parent, false);
        var rt = (RectTransform)go.transform;
        rt.sizeDelta = size;

        var img = go.GetComponent<Image>();
        img.sprite = _white;
        img.color = Color.white;

        var border = NewImage("Border", rt, _border, borderColor);
        Stretch(border.rectTransform);
        border.type = Image.Type.Sliced;
        border.raycastTarget = false;

        var btn = go.GetComponent<Button>();
        btn.transition = Selectable.Transition.ColorTint;
        var colors = btn.colors;
        colors.normalColor = bgColor;
        colors.highlightedColor = Brighten(bgColor, 1.35f);
        colors.pressedColor = Brighten(bgColor, 0.7f);
        colors.fadeDuration = 0.05f;
        btn.colors = colors;
        btn.onClick.AddListener(onClick);

        if (!string.IsNullOrEmpty(label))
        {
            var t = MakeText(rt, label, fontSize, TextMain, TextAlignmentOptions.Center);
            Stretch(t.rectTransform);
        }
        return btn;
    }

    private static Color Brighten(Color c, float mul) =>
        new(Mathf.Clamp01(c.r * mul), Mathf.Clamp01(c.g * mul), Mathf.Clamp01(c.b * mul), c.a);

    private static Image NewImage(string name, Transform parent, Sprite? sprite, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        var img = go.GetComponent<Image>();
        img.sprite = sprite;
        img.color = color;
        return img;
    }

    private static TextMeshProUGUI MakeText(Transform parent, string text, float size, Color color,
        TextAlignmentOptions align, FontStyles style = FontStyles.Normal)
    {
        var go = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
        go.transform.SetParent(parent, false);
        var tmp = go.GetComponent<TextMeshProUGUI>();
        tmp.text = text;
        tmp.font = _font;
        tmp.fontSize = size;
        tmp.color = color;
        tmp.fontStyle = style;
        tmp.alignment = align;
        tmp.raycastTarget = false;
        return tmp;
    }

    private static void Stretch(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = rt.offsetMax = Vector2.zero;
    }

    // ─── 刷新与反馈 ───

    private static void LogConfigChange<T>(ConfigDefinition definition, T previous, T current,
        bool appliesImmediately)
    {
        if (EqualityComparer<T>.Default.Equals(previous, current)) return;
        Plugin.Log.LogInfo($"[NpcSettings] {definition.Section}.{definition.Key}: {previous} -> {current}; " +
                           $"applies={(appliesImmediately ? "immediately" : "next-world-ready")}");
    }

    private static void RefreshAll()
    {
        if (!IsOpen) return;
        foreach (var r in _refreshers)
        {
            try { r(); }
            catch (Exception ex) { Plugin.Log.LogDebug($"[SettingMenuMenu] refresher failed: {ex.Message}"); }
        }
    }

    private static void SetOnOff(TextMeshProUGUI state, bool on)
    {
        state.text = I18n.Tr(on ? "npc.setting.on" : "npc.setting.off");
        state.color = on ? Green : Red;
    }

    private static void ShowStatus(string msg, bool isError)
    {
        if (_statusText == null) return;
        _statusText.text = msg;
        _statusText.color = isError ? Red : Green;
        _statusTimer = 3f;
    }

    private static void PlaySnd(PlayerCamera.UISoundType type)
    {
        try { PlayerCamera.main?.PlayUISound(type); }
        catch { /* 音效失败不影响功能 */ }
    }

    private sealed class MaskClickHandler : MonoBehaviour, IPointerClickHandler
    {
        public Action? Clicked { get; set; }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.pointerCurrentRaycast.gameObject != gameObject) return;
            Clicked?.Invoke();
        }
    }
}
