using CUMoreNpcMod.Core;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// NPC行为工厂（P4：注册表模式替代 switch）。
/// 内置类型在静态构造注册；其他 Mod 可通过 NpcFrameworkApi.RegisterBehavior
/// 注册自定义行为类（配合自定义目录条目使用）。
/// </summary>
public static class NpcBehaviorFactory
{
    private static readonly System.Collections.Generic.Dictionary<NpcBehaviorType, System.Func<NpcDefinition, Body, NpcBehaviorBase>> Ctors = new()
    {
        [NpcBehaviorType.Patrol] = (def, npc) => new PatrolBehavior(def, npc),
        [NpcBehaviorType.Guard] = (def, npc) => new GuardBehavior(def, npc),
        [NpcBehaviorType.Wander] = (def, npc) => new WanderBehavior(def, npc),
        [NpcBehaviorType.Hunter] = (def, npc) => new RaiderBehavior(def, npc),
        [NpcBehaviorType.Defensive] = (def, npc) => new DefensiveBehavior(def, npc),
        [NpcBehaviorType.Follower] = (def, npc) => new CompanionBehavior(def, npc),
    };

    /// <summary>注册/覆盖某行为类型的构造器（供其他 Mod 扩展）。</summary>
    public static void Register(NpcBehaviorType type, System.Func<NpcDefinition, Body, NpcBehaviorBase> ctor)
    {
        Ctors[type] = ctor;
    }

    public static NpcBehaviorBase Create(NpcDefinition def, Body npc)
    {
        return Ctors.TryGetValue(def.Behavior, out var ctor)
            ? ctor(def, npc)
            : new WanderBehavior(def, npc);
    }
}
