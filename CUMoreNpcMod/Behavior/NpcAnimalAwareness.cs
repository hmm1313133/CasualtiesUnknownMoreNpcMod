using System.Runtime.CompilerServices;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

internal enum NpcAnimalKind
{
    Other,
    Spider,
    WallBiter,
    SandStalker,
    ElderThornback,
}

/// <summary>物种识别和受击来源记录，供所有阵营共享动物决策。</summary>
internal static class NpcAnimalAwareness
{
    private const float RetaliationMemory = 10f;
    private static readonly ConditionalWeakTable<Body, AttackRecord> Attackers = new();

    private sealed class AttackRecord
    {
        public BuildingEntity Animal = null!;
        public float Time;
    }

    public static NpcAnimalKind Classify(BuildingEntity animal)
    {
        if (animal.GetComponentInParent<ElderThornbackBehaviour>() != null)
            return NpcAnimalKind.ElderThornback;

        var key = string.Concat(animal.id, " ", animal.fullName, " ", animal.name).ToLowerInvariant();
        if (key.Contains("wallbiter") || key.Contains("wall biter")) return NpcAnimalKind.WallBiter;
        if (key.Contains("sandstalker") || key.Contains("sand stalker")) return NpcAnimalKind.SandStalker;
        if (key.Contains("spider") || animal.GetComponentInParent<SpiderHandler>() != null)
            return NpcAnimalKind.Spider;
        return NpcAnimalKind.Other;
    }

    public static bool IsProactivelyHostile(BuildingEntity animal)
    {
        var kind = Classify(animal);
        return kind is NpcAnimalKind.WallBiter or NpcAnimalKind.SandStalker or NpcAnimalKind.ElderThornback;
    }

    public static void RecordAttack(Body victim, BuildingEntity animal)
    {
        if (victim == null || animal == null) return;
        Attackers.Remove(victim);
        Attackers.Add(victim, new AttackRecord { Animal = animal, Time = Time.time });
    }

    public static BuildingEntity? GetRecentAttacker(Body victim)
    {
        if (!Attackers.TryGetValue(victim, out var record)) return null;
        if (record.Animal == null || record.Animal.health < 0.5f || Time.time - record.Time > RetaliationMemory)
        {
            Attackers.Remove(victim);
            return null;
        }
        return record.Animal;
    }
}
