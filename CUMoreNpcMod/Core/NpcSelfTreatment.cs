using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// NPC 自疗状态机。医疗效果和剂量与游戏原生医疗物品定义保持一致。
/// </summary>
public sealed class NpcSelfTreatment
{
    private enum TaskKind { Bandage, Splint, Disinfect, Infuse }

    private const float ChannelTime = 2.5f;
    private const float InfusionChannelTime = 3f;
    private const float RetryCooldown = 4f;
    private const float InterruptedCooldown = 8f;
    private const float MinBleed = 0.02f;
    private const float BandageDosePerWrap = 1f / 12f;
    private const float DisinfectDoseMl = 10f;
    private const float InfusionDoseMl = 80f;
    private const float InfusionBloodThreshold = 35f;

    private const float NoSupplyRetry = 2f;

    private readonly Body _body;
    private readonly Behavior.NpcInventoryCache _inventory;
    private float _channel = -1f;
    private float _cooldown;
    private TaskKind _task;
    private Limb? _limb;
    private Item? _item;
    private WaterContainerItem? _fluid;

    public NpcSelfTreatment(Body body, Behavior.NpcInventoryCache inventory)
    {
        _body = body;
        _inventory = inventory;
    }

    /// <summary>是否正在施放。</summary>
    public bool IsChanneling => _channel >= 0f;

    /// <summary>冷却递减（行为层每帧无条件调用，B13）。</summary>
    public void TickCooldown(float dt)
    {
        if (_cooldown > 0f) _cooldown -= dt;
    }

    /// <summary>
    /// 是否值得尝试开始自疗（无副作用、不扫描背包）：冷却就绪、无威胁、权威端、存在可处理的伤情。
    /// 物资是否齐备由 <see cref="TryBegin"/> 判定（缺物资时进入 2s 重试冷却，避免每帧查询）。
    /// </summary>
    public bool CanAttempt(bool hasActiveThreat)
    {
        if (IsChanneling || _cooldown > 0f || hasActiveThreat || !_body.alive || !NpcKrokMpCompat.IsSpawnAuthority())
            return false;
        if (_body.bloodVolume < InfusionBloodThreshold) return true;
        var limbs = _body.limbs;
        if (limbs == null) return false;
        foreach (var limb in limbs)
        {
            if (limb == null || limb.dismembered) continue;
            if (limb.bleedAmount >= MinBleed) return true;
            if (limb.broken && !limb.isHead && !limb.isVital && !limb.splinted) return true;
            if (limb.infected && limb.disinfectionTime <= 0f) return true;
        }
        return false;
    }

    /// <summary>选择伤情与物资并开始施放；物资不足返回 false 并进入短重试冷却。</summary>
    public bool TryBegin()
    {
        if (IsChanneling) return true;
        if (TrySelectTask())
        {
            _body.moveDir = Vector2.zero;
            return true;
        }
        _cooldown = Mathf.Max(_cooldown, NoSupplyRetry);
        return false;
    }

    /// <summary>推进施放：Running = 进行中；Succeeded = 本帧完成；Failed = 被威胁/伤情失效中断。</summary>
    public Behavior.Arbiter.TaskStatus TickChannel(float dt, bool hasActiveThreat)
    {
        if (!IsChanneling) return Behavior.Arbiter.TaskStatus.Failed;
        if (!_body.alive || hasActiveThreat || !IsTaskStillValid())
        {
            Cancel(InterruptedCooldown);
            return Behavior.Arbiter.TaskStatus.Failed;
        }

        _body.moveDir = Vector2.zero;
        _channel -= dt;
        if (_channel > 0f) return Behavior.Arbiter.TaskStatus.Running;
        Complete();
        return Behavior.Arbiter.TaskStatus.Succeeded;
    }

    public void OnHit()
    {
        if (_channel >= 0f)
            Cancel(InterruptedCooldown);
    }

    /// <summary>被更高优先级任务抢占时中断进行中的施放（与受击同样进入中断冷却）。</summary>
    public void Interrupt()
    {
        if (_channel >= 0f)
            Cancel(InterruptedCooldown);
    }

    /// <summary>旧链路入口：返回 true 表示本帧由自疗接管移动和行为（冷却由 TickCooldown 单独递减）。</summary>
    public bool Tick(float dt, bool hasActiveThreat)
    {
        if (IsChanneling)
            return TickChannel(dt, hasActiveThreat) != Behavior.Arbiter.TaskStatus.Failed;
        return CanAttempt(hasActiveThreat) && TryBegin();
    }

    private bool TrySelectTask()
    {
        var limbs = _body.limbs;
        if (limbs == null)
            return false;

        Limb? bleedLimb = null;
        Limb? fractureLimb = null;
        Limb? infectedLimb = null;
        var bleedScore = 0f;
        var infectionScore = 0f;

        foreach (var limb in limbs)
        {
            if (limb == null || limb.dismembered)
                continue;

            if (limb.bleedAmount >= MinBleed && limb.bleedAmount > bleedScore)
            {
                bleedScore = limb.bleedAmount;
                bleedLimb = limb;
            }

            if (fractureLimb == null && limb.broken && !limb.isHead && !limb.isVital &&
                !limb.splinted && limb.GetComponent<SplintLimb>() == null)
            {
                fractureLimb = limb;
            }

            if (limb.infected && limb.disinfectionTime <= 0f && limb.infectionAmount > infectionScore)
            {
                infectionScore = limb.infectionAmount;
                infectedLimb = limb;
            }
        }

        if (bleedLimb != null)
        {
            var bandage = FindBandage();
            if (bandage != null)
                return Start(TaskKind.Bandage, bleedLimb, bandage, null, ChannelTime);
        }

        if (fractureLimb != null)
        {
            var splint = FindSplint();
            if (splint != null)
                return Start(TaskKind.Splint, fractureLimb, splint, null, ChannelTime);
        }

        if (infectedLimb != null)
        {
            var disinfectant = FindDisinfectant();
            if (disinfectant != null)
                return Start(TaskKind.Disinfect, infectedLimb, disinfectant.GetComponent<Item>(), disinfectant, ChannelTime);
        }

        if (_body.bloodVolume < InfusionBloodThreshold)
        {
            var infusion = FindInfusion();
            var injectionLimb = GetInjectionLimb();
            if (infusion != null && injectionLimb != null)
                return Start(TaskKind.Infuse, injectionLimb, infusion.GetComponent<Item>(), infusion, InfusionChannelTime);
        }

        return false;
    }

    private bool Start(TaskKind task, Limb limb, Item? item, WaterContainerItem? fluid, float duration)
    {
        _task = task;
        _limb = limb;
        _item = item;
        _fluid = fluid;
        _channel = duration;
        return true;
    }

    private bool IsTaskStillValid()
    {
        if (_limb == null || _limb.dismembered)
            return false;

        return _task switch
        {
            TaskKind.Bandage => _item != null && _item.condition > 0f &&
                                _limb.bleedAmount >= MinBleed,
            TaskKind.Splint => _item != null && !_limb.isHead && !_limb.isVital &&
                              !_limb.splinted && _limb.GetComponent<SplintLimb>() == null,
            TaskKind.Disinfect => _fluid != null && _fluid.AmountOf("disinfectant") >= DisinfectDoseMl &&
                                 _limb.infected && _limb.disinfectionTime <= 0f,
            TaskKind.Infuse => _fluid != null && HasInfusionDose(_fluid) &&
                              _body.bloodVolume < InfusionBloodThreshold,
            _ => false
        };
    }

    private void Complete()
    {
        var limb = _limb;
        if (limb == null || !NpcKrokMpCompat.IsSpawnAuthority())
        {
            Cancel(RetryCooldown);
            return;
        }

        var applied = false;
        try
        {
            switch (_task)
            {
                case TaskKind.Bandage:
                    applied = ApplyBandage(limb, _item);
                    break;
                case TaskKind.Splint:
                    applied = ApplySplint(limb, _item);
                    break;
                case TaskKind.Disinfect:
                    Sound.Play("spray", limb.transform.position);
                    _fluid!.ApplyToLimb(limb, DisinfectDoseMl);
                    applied = true;
                    break;
                case TaskKind.Infuse:
                    _fluid!.Inject(limb, InfusionDoseMl);
                    Sound.Play("syringe", limb.body.transform.position);
                    applied = true;
                    break;
            }
        }
        catch (System.Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcSelfTreatment] {_body.name} treatment failed: {ex.Message}");
        }

        if (applied)
        {
            NpcKrokMpCompat.QueueBodyHealthSync(_body);
            _inventory.MarkDirty();
        }
        Cancel(RetryCooldown);
    }

    private static bool ApplyBandage(Limb limb, Item? bandage)
    {
        if (bandage == null || bandage.condition <= 0f)
            return false;

        Sound.Play("bandage", limb.transform.position);
        var dose = Mathf.Min(BandageDosePerWrap, bandage.condition);
        bandage.condition -= dose;
        limb.skinHealAmount += dose * 30f;
        limb.bandageSlowAmount += dose * 45f;
        limb.pain -= dose * 60f;
        limb.boneHealTimer -= dose * 20f;
        limb.dislocationTimer -= dose * 20f;
        if (bandage.condition <= 0f && bandage.Stats.destroyAtZeroCondition)
            Object.Destroy(bandage.gameObject);
        return true;
    }

    private static bool ApplySplint(Limb limb, Item? splintItem)
    {
        if (splintItem == null || limb.isHead || limb.isVital || limb.GetComponent<SplintLimb>() != null)
            return false;

        Sound.Play("splint", limb.body.transform.position);
        var splint = limb.gameObject.AddComponent<SplintLimb>();
        var isCarcass = splintItem.id == "carcasssplint";
        splint.conditionLossMinute = isCarcass ? 0.036f : 0.015f;
        splint.condition = splintItem.condition;
        splint.item = splintItem.id;
        var renderer = splintItem.GetComponent<SpriteRenderer>();
        if (renderer != null && renderer.sprite != null)
            limb.CreateTemporarySprite(renderer.sprite, isCarcass ? 0f : -90f, null, false,
                1000f, x => !x.GetComponent<SplintLimb>());
        Object.Destroy(splintItem.gameObject);
        return true;
    }

    // 物资查询走共享背包缓存（1s 节流 + 消耗后置脏），不再每次调用 GetAllItemsThorough
    private Item? FindBandage() => _inventory.Bandage;

    private Item? FindSplint() => _inventory.Splint;

    private WaterContainerItem? FindDisinfectant() => _inventory.Disinfectant;

    private WaterContainerItem? FindInfusion() => _inventory.Infusion;

    private static bool HasInfusionDose(WaterContainerItem fluid) =>
        fluid.AmountOf("saline") >= InfusionDoseMl ||
        fluid.AmountOf("ringersolution") >= InfusionDoseMl ||
        fluid.AmountOf("blood") >= InfusionDoseMl;

    private Limb? GetInjectionLimb()
    {
        if (_body.limbs == null)
            return null;
        foreach (var limb in _body.limbs)
            if (limb != null && !limb.dismembered)
                return limb;
        return null;
    }

    private void Cancel(float cooldown)
    {
        _channel = -1f;
        _cooldown = Mathf.Max(_cooldown, cooldown);
        _limb = null;
        _item = null;
        _fluid = null;
    }
}
