using CUMoreNpcMod.Core;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// NPC行为工厂：根据NpcDefinition创建对应的行为实例。
/// </summary>
public static class NpcBehaviorFactory
{
    public static NpcBehaviorBase Create(NpcDefinition def, Body npc, Body? player)
    {
        return def.Behavior switch
        {
            NpcBehaviorType.Patrol => new PatrolBehavior(def, npc),
            NpcBehaviorType.Guard => new GuardBehavior(def, npc),
            NpcBehaviorType.Wander => new WanderBehavior(def, npc),
            NpcBehaviorType.Hunter => new HunterBehavior(def, npc),
            NpcBehaviorType.Defensive => new DefensiveBehavior(def, npc),
            NpcBehaviorType.Follower => new FollowerBehavior(def, npc),
            _ => new WanderBehavior(def, npc),
        };
    }
}
