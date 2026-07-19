using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 猎手行为：主动搜索并追击玩家，检测范围大，低血量时逃跑，调查更执着（差异化参数）。
/// v2重构: Chase/Attack/Investigate/Flee使用基类共享实现。
/// </summary>
public sealed class HunterBehavior : NpcBehaviorBase
{
    public HunterBehavior(NpcDefinition def, Body npcBody) : base(def, npcBody)
    {
        AggressiveOnDetect = true;
        FleeWhenLowHealth = true;
        FleeHealthPercent = 0.25f;
        InvestigateLastPos = true;
    }

    // 猎手调查更执着：最大调查10s（默认8s）
    protected override float InvestigateMaxTime => 10f;

    protected override void ReturnToDefaultBehavior()
    {
        ChangeState(NpcState.Wander);
    }

    protected override void TickDefaultState(float dt)
    {
        // 猎手主动朝玩家方向游荡（比普通游荡更积极）
        if (!HasMoveTarget || Vector2.Distance(NpcBody.transform.position, CurrentMoveTarget) < 2f)
        {
            // 50%概率朝玩家方向游荡
            var player = PlayerCamera.main?.body;
            if (player != null && UnityEngine.Random.value < 0.5f)
            {
                var dir = ((Vector2)player.transform.position - (Vector2)NpcBody.transform.position).normalized;
                SetMoveTarget((Vector2)NpcBody.transform.position + dir * UnityEngine.Random.Range(8f, 15f));
            }
            else
            {
                SetMoveTarget(RandomPointAroundAnchor());
            }
        }
    }

    protected override float GetSpeedMultiplier() => State switch
    {
        NpcState.Chase => 1.3f,
        NpcState.Flee => 1.6f,
        NpcState.Wander => 0.7f,
        _ => 1f,
    };
}
