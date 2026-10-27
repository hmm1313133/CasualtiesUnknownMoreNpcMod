using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 医疗物资缓存（行为层重构方案 §4.1 Inventory）：一次遍历 GetAllItemsThorough 得到全部物资，
/// 1s 节流刷新；给予/消耗物品时 MarkDirty 立即失效。读取时校验缓存引用（已销毁/耗尽则同帧重扫一次）。
/// 原先急救、救援、递药、自疗、守夜水晶各自每帧扫描背包，而该原生方法每次调用都分配新列表。
/// </summary>
public sealed class NpcInventoryCache
{
    private const float RefreshInterval = 1f;
    public const float DisinfectDoseMl = 10f;
    public const float InfusionDoseMl = 80f;
    public const float AntidepressantDoseMl = 20f;

    private readonly Body _body;
    private float _nextRefresh;
    private bool _dirty = true;
    private int _lastRefreshFrame = -1;

    private Item? _bandage;
    private Item? _splint;
    private WaterContainerItem? _disinfectant;
    private WaterContainerItem? _infusion;
    private WaterContainerItem? _antidepressants;
    private bool _soothingCrystal;

    public NpcInventoryCache(Body body)
    {
        _body = body;
    }

    /// <summary>可用绷带（condition &gt; 0）。</summary>
    public Item? Bandage
    {
        get
        {
            EnsureFresh();
            if (!IsBandage(_bandage)) Refresh();
            return IsBandage(_bandage) ? _bandage : null;
        }
    }

    /// <summary>可用夹板（制式 splint 优先于 carcasssplint）。</summary>
    public Item? Splint
    {
        get
        {
            EnsureFresh();
            if (!IsSplint(_splint)) Refresh();
            return IsSplint(_splint) ? _splint : null;
        }
    }

    /// <summary>单一液体且 ≥ 10ml 的消毒剂容器。</summary>
    public WaterContainerItem? Disinfectant
    {
        get
        {
            EnsureFresh();
            if (!IsDisinfectant(_disinfectant)) Refresh();
            return IsDisinfectant(_disinfectant) ? _disinfectant : null;
        }
    }

    /// <summary>单一液体且 ≥ 80ml 的生理盐水/林格液/血液容器。</summary>
    public WaterContainerItem? Infusion
    {
        get
        {
            EnsureFresh();
            if (!IsInfusion(_infusion)) Refresh();
            return IsInfusion(_infusion) ? _infusion : null;
        }
    }

    /// <summary>含 ≥ 20ml 抗抑郁药的容器。</summary>
    public WaterContainerItem? Antidepressants
    {
        get
        {
            EnsureFresh();
            if (!IsAntidepressants(_antidepressants)) Refresh();
            return IsAntidepressants(_antidepressants) ? _antidepressants : null;
        }
    }

    /// <summary>是否携带舒缓水晶碎片（1s 节流精度足够）。</summary>
    public bool HasSoothingCrystal
    {
        get
        {
            EnsureFresh();
            return _soothingCrystal;
        }
    }

    /// <summary>物品给予/消耗后调用：下次读取时重扫。</summary>
    public void MarkDirty() => _dirty = true;

    private void EnsureFresh()
    {
        if (_dirty || Time.time >= _nextRefresh) Refresh();
    }

    private void Refresh()
    {
        // 同一帧最多扫描一次（校验失败触发的重扫不会在同帧反复执行）
        if (_lastRefreshFrame == Time.frameCount && !_dirty) return;
        _lastRefreshFrame = Time.frameCount;
        _dirty = false;
        _nextRefresh = Time.time + RefreshInterval;

        _bandage = null;
        _splint = null;
        _disinfectant = null;
        _infusion = null;
        _antidepressants = null;
        _soothingCrystal = false;
        Item? carcassSplint = null;

        if (_body == null) return;
        try
        {
            foreach (var item in _body.GetAllItemsThorough())
            {
                if (item == null) continue;
                switch (item.id)
                {
                    case "bandage":
                        if (_bandage == null && item.condition > 0f) _bandage = item;
                        continue;
                    case "splint":
                        if (_splint == null && item.condition > 0f) _splint = item;
                        continue;
                    case "carcasssplint":
                        if (carcassSplint == null && item.condition > 0f) carcassSplint = item;
                        continue;
                    case "soothingcrystalshard":
                        _soothingCrystal = true;
                        continue;
                }

                if (!item.TryGetComponent<WaterContainerItem>(out var fluid) || fluid.stack == null) continue;
                if (_disinfectant == null && IsDisinfectant(fluid)) _disinfectant = fluid;
                if (_infusion == null && IsInfusion(fluid)) _infusion = fluid;
                if (_antidepressants == null && IsAntidepressants(fluid)) _antidepressants = fluid;
            }
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcInventory] {_body.name} inventory scan failed: {ex.Message}");
        }
        _splint ??= carcassSplint;
    }

    private static bool IsBandage(Item? item) => item != null && item.condition > 0f;

    private static bool IsSplint(Item? item) => item != null && item.condition > 0f;

    public static bool IsDisinfectant(WaterContainerItem? fluid) =>
        fluid != null && fluid.stack != null && fluid.stack.Count == 1 &&
        fluid.stack[0].liquidId == "disinfectant" && fluid.AmountOf("disinfectant") >= DisinfectDoseMl;

    public static bool IsInfusion(WaterContainerItem? fluid)
    {
        if (fluid == null || fluid.stack == null || fluid.stack.Count != 1) return false;
        var liquid = fluid.stack[0].liquidId;
        return (liquid == "saline" || liquid == "ringersolution" || liquid == "blood") &&
               fluid.AmountOf(liquid) >= InfusionDoseMl;
    }

    private static bool IsAntidepressants(WaterContainerItem? fluid) =>
        fluid != null && fluid.stack != null && fluid.AmountOf("antidepressants") >= AntidepressantDoseMl;
}
