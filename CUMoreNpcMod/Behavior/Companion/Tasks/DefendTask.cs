using CUMoreNpcMod.Behavior.Arbiter;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior.CompanionTasks;

/// <summary>
/// 自卫迎击（§5.4，70 档）：目标取威胁表得分最高的可见威胁（威胁主人/自身的动物、敌对 NPC；
/// 主人受击的攻击者因 DamageToProtectee 加权优先）。战斗弱化：迎击，不主动猎杀。
/// - 交战距离取 min(到伙伴, 到主人)：逃离两者的目标会被放弃，靠近主人的目标始终处理；
///   进入距离近战 12 格 / 持枪取射程，运行中退出距离再加 3 格（滞后带）。
/// - 血量 &lt;30% 或无枪遭遇长老刺背时退到主人身后（Evade，按 100 档放行离开待命锚点）。
/// </summary>
internal sealed class DefendTask : CompanionTask
{
    private const float EngageRange = 12f;
    private const float EngageExitMargin = 3f;
    private const float FleeToPlayerFitness = 0.3f;
    private const float ThornbackEvadeDist = 3f;
    private const float HelpBarkInterval = 15f;

    private readonly Cooldown _helpBark;

    public DefendTask(CompanionBehavior companion)
        : base(companion, "Defend", CompanionBands.Defend, CompanionBands.Defend)
    {
        _helpBark = companion.Cooldowns.Create("defend.helpBark");
    }

    private float EnterRange => C.Combat.HasUsableGun() ? NpcCombatHandler.ShootRange : EngageRange;

    /// <summary>交战距离：min(到伙伴, 到存活主人)。</summary>
    private float EngageDistance(ThreatEntry e)
    {
        var dist = e.DistToSelf;
        if (Owner.IsAlive) dist = Mathf.Min(dist, Vector2.Distance(Owner.Position!.Value, e.Position));
        return dist;
    }

    /// <summary>当前存在可交战威胁（急救/救援引导据此中断，交由本任务接管）。</summary>
    public bool HasEngageableThreat =>
        C.Threats.Current is { IsAlive: true } e && EngageDistance(e) <= EnterRange;

    public override float Score() => HasEngageableThreat ? 1f : 0f;

    public override TaskStatus Tick(float dt)
    {
        var entry = C.Threats.Current;
        if (entry == null || !entry.IsAlive || EngageDistance(entry) > EnterRange + EngageExitMargin)
            return TaskStatus.Succeeded;

        var target = entry.Target;
        var targetPos = target.Position;
        var npcPos = NpcPos;
        var dist = Vector2.Distance(npcPos, targetPos);
        var hasGun = C.Combat.HasUsableGun();
        var owner = Owner.IsAlive ? Owner.Body : null;

        // 无枪不与长老刺背正面交锋：退到主人远离动物一侧
        if (!hasGun && target.Animal != null &&
            NpcAnimalAwareness.Classify(target.Animal) == NpcAnimalKind.ElderThornback)
        {
            Vector2 retreat;
            if (owner != null)
            {
                var ownerPos = (Vector2)owner.transform.position;
                var away = (ownerPos - targetPos).normalized;
                if (away == Vector2.zero) away = Vector2.right;
                retreat = ownerPos + away * ThornbackEvadeDist;
            }
            else
            {
                var away = (npcPos - targetPos).normalized;
                if (away == Vector2.zero) away = Vector2.right;
                retreat = npcPos + away * Mathf.Max(10f, C.Definition.DetectionRange * 0.75f);
            }
            // 撤离时不提交朝向：执行层按撤离方向朝向，避免背身倒退
            C.SuspendHoldForTask();
            C.SetMoveTarget(retreat);
            return TaskStatus.Running;
        }

        // 战斗能力过低时逃向主人身后（§5.4）
        if (owner != null && C.Board.Self.CombatFitness < FleeToPlayerFitness)
        {
            var ownerPos = (Vector2)owner.transform.position;
            var awayFromThreat = (ownerPos - targetPos).normalized;
            if (awayFromThreat == Vector2.zero) awayFromThreat = Vector2.right;
            C.SuspendHoldForTask();
            C.SetMoveTarget(ownerPos + awayFromThreat * 1.5f);
            if (_helpBark.Ready)
            {
                _helpBark.Set(HelpBarkInterval);
                C.Dialogue.OnEvent("help");
            }
            return TaskStatus.Running;
        }

        C.FaceTarget(targetPos, LookPriority.Combat);
        var combatRange = hasGun ? NpcCombatHandler.ShootRange : C.Definition.AttackRange;
        if (hasGun && dist <= NpcCombatHandler.ShootRange)
        {
            C.StopMoving();
            C.Combat.TryShoot(targetPos);
        }
        else if (dist > combatRange)
        {
            if (C.CanLeaveAnchorFor(targetPos, Band))
            {
                C.SuspendHoldForTask();
                C.SetMoveTarget(targetPos);
            }
            else
            {
                // 待命且目标离锚点太远：守在原地等它靠近（仍面向目标）
                C.StopMoving();
            }
        }
        else
        {
            C.StopMoving();
            // 有枪但目标进入近身距离时切换到原生武器近战；无枪使用徒手。
            // P4-1：命中后检查目标死亡（动物 health<0.5 / NPC alive==false，与感知过滤同阈值）
            if (target.Animal != null)
            {
                var animal = target.Animal;
                if (C.Combat.TryAttackAnimal(animal) && animal.health < 0.5f)
                    C.NotifyKilled(null, animal);
            }
            else if (target.TargetBody != null)
            {
                var targetBody = target.TargetBody;
                if (C.Combat.TryAttack(targetBody) && !targetBody.alive)
                    C.NotifyKilled(targetBody, null);
            }
        }
        return TaskStatus.Running;
    }

    public override void Exit(TaskExitReason reason) => C.StopMoving();
}
