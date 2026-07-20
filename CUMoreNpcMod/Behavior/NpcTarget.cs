using CUMoreNpcMod.Controller;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 战斗与移动裁决的统一目标抽象（NPC_REDESIGN §3.1）。
/// 玩家/NPC/动物(BuildingEntity.animal) 三类实体统一为 ITarget，
/// 行为层不再硬编码"目标=玩家"。
/// </summary>
public interface ITarget
{
    /// <summary>目标世界坐标</summary>
    Vector2 Position { get; }

    /// <summary>目标是否存活</summary>
    bool IsAlive { get; }

    /// <summary>是否为玩家</summary>
    bool IsPlayer { get; }

    /// <summary>目标的 Body（玩家/NPC 有值，动物为 null）</summary>
    Body? TargetBody { get; }

    /// <summary>目标的动物实体（动物目标有值，否则 null）</summary>
    BuildingEntity? Animal { get; }
}

/// <summary>玩家目标包装。</summary>
public sealed class PlayerTarget : ITarget
{
    private readonly Body _body;

    public PlayerTarget(Body body) { _body = body; }

    public Vector2 Position => _body.transform.position;
    public bool IsAlive => _body.alive;
    public bool IsPlayer => true;
    public Body? TargetBody => _body;
    public BuildingEntity? Animal => null;
}

/// <summary>其他 NPC 目标包装。</summary>
public sealed class NpcTarget : ITarget
{
    private readonly NpcController _ctrl;

    public NpcTarget(NpcController ctrl) { _ctrl = ctrl; }

    public NpcController Controller => _ctrl;
    public Vector2 Position => _ctrl.Body.transform.position;
    public bool IsAlive => _ctrl.IsAlive;
    public bool IsPlayer => false;
    public Body? TargetBody => _ctrl.Body;
    public BuildingEntity? Animal => null;
}

/// <summary>
/// 动物目标包装（蜘蛛/水晶怪等 BuildingEntity.animal 宿主）。
/// 动物不是 Body：无 limb，伤害直接扣 health + SendMessage("AnimalHit")，
/// 死亡由 BuildingEntity.Update 在 health&lt;0.5f 时自动触发 AnimalDeath（已核对 BuildingEntity.cs:83-100）。
/// </summary>
public sealed class AnimalTarget : ITarget
{
    private readonly BuildingEntity _animal;

    public AnimalTarget(BuildingEntity animal) { _animal = animal; }

    public Vector2 Position => _animal != null ? (Vector2)_animal.transform.position : Vector2.zero;

    // BuildingEntity.Update: health < 0.5f 时销毁并广播 AnimalDeath
    public bool IsAlive => _animal != null && _animal.health >= 0.5f;
    public bool IsPlayer => false;
    public Body? TargetBody => null;
    public BuildingEntity? Animal => _animal;
}

/// <summary>
/// 阵营目标选择规则与警报扩散（NPC_REDESIGN §3.1）。
/// </summary>
public static class NpcTargeting
{
    /// <summary>动物是否存活可战（health>=0.5f 为存活，与 BuildingEntity.Update 死亡阈值一致）。</summary>
    public static bool IsAnimalAlive(BuildingEntity? b) => b != null && b.animal && b.health >= 0.5f;

    /// <summary>
    /// 对动物造成近战伤害。模式与 TurretScript.Shoot 的动物分支一致（TurretScript.cs:151-158）：
    /// 扣 health → SendMessage("AnimalHit") → 血液音效 → 伤害数字。
    /// 死亡（health&lt;0.5f）由 BuildingEntity.Update 下一帧自动处理（AnimalDeath + 掉落）。
    /// </summary>
    public static void DamageAnimal(BuildingEntity animal, float damage, Vector2 hitPoint)
    {
        if (!IsAnimalAlive(animal)) return;
        animal.health -= damage;
        animal.gameObject.SendMessage("AnimalHit", damage);
        Sound.Play("gore" + UnityEngine.Random.Range(1, 6), hitPoint);
        WorldGeneration.CreateDamageNumber(hitPoint, (int)damage);
    }

    /// <summary>
    /// 同类警报扩散：向 radius 格内同阵营存活 NPC 广播警觉位置。
    /// 用于 Raider 接敌吼叫（§4.1）与后续 AlertTo 机制扩展。
    /// </summary>
    public static void BroadcastAlert(NpcController source, Vector2 pos, float radius = 25f)
    {
        if (source == null || !source.IsAlive) return;
        var srcPos = (Vector2)source.Body.transform.position;
        var faction = source.Definition.Faction;

        foreach (var ctrl in NpcController.Instances)
        {
            if (ctrl == source || !ctrl.IsAlive) continue;
            if (ctrl.Definition.Faction != faction) continue;
            if (Vector2.Distance(srcPos, (Vector2)ctrl.Body.transform.position) > radius) continue;
            ctrl.Behavior?.ReceiveAlert(pos);
        }
    }

    /// <summary>
    /// 查找广播源对应的 NpcController（由 Body 反查）。
    /// </summary>
    public static NpcController? FindController(Body body)
    {
        foreach (var ctrl in NpcController.Instances)
        {
            if (ctrl.Body == body) return ctrl;
        }
        return null;
    }
}
