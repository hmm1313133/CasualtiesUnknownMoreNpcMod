using System;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.Core;

namespace CUMoreNpcMod.Ecology;

public enum CompanionStableCommand
{
    Follow,
    Hold
}

public sealed class CompanionSnapshot
{
    public Guid TransitionToken { get; set; }
    public Guid CompanionId { get; set; }
    public string OwnerPlayerId { get; set; } = string.Empty;
    /// <summary>玩家自定义名（重命名功能）：随快照跨层延续，ApplyTo 时写回 CompanionNameStore。</summary>
    public string? CustomName { get; set; }
    public string NpcKey { get; set; } = "companion";
    public string? SkinName { get; set; }
    public int VoiceType { get; set; }
    public int Strength { get; set; }
    public int Resistance { get; set; }
    public int Intelligence { get; set; }
    public CompanionStableCommand Command { get; set; }
    public int Affection { get; set; }
    // ─── 情绪持久化（情感重设计 §9.2，旧存档缺省值即情绪默认值） ───
    public float Mood { get; set; } = 20f;
    public float Trauma { get; set; }
    public bool IsMindwiped { get; set; }
    public bool FirstKillDone { get; set; }
    /// <summary>P4-3：濒死遗言已说（一生一次，跨层延续，§2.3 遗言系统）。</summary>
    public bool FarewellDone { get; set; }
    public BodyStateSnapshot BodyState { get; set; } = new();
    public LimbStateSnapshot[] Limbs { get; set; } = Array.Empty<LimbStateSnapshot>();

    public static CompanionSnapshot? Capture(NpcController companion, Guid transitionToken)
    {
        if (companion == null || !companion.IsAlive || companion.Body == null ||
            companion.Behavior is not CompanionBehavior behavior)
            return null;
        if (!CompanionOwnerResolver.TryAssignNearestOwner(companion) ||
            !companion.Metadata.CompanionId.HasValue || string.IsNullOrWhiteSpace(companion.Metadata.OwnerPlayerId))
            return null;

        var body = companion.Body;
        var limbs = body.limbs ?? Array.Empty<Limb>();
        var limbStates = new LimbStateSnapshot[limbs.Length];
        for (var i = 0; i < limbs.Length; i++)
            limbStates[i] = LimbStateSnapshot.Capture(limbs[i]);

        var snapshot = new CompanionSnapshot
        {
            TransitionToken = transitionToken,
            CompanionId = companion.Metadata.CompanionId.Value,
            OwnerPlayerId = companion.Metadata.OwnerPlayerId!,
            CustomName = CompanionNameStore.TryGet(companion.Metadata.CompanionId.Value, out var cn) ? cn : null,
            NpcKey = companion.Definition.Key,
            SkinName = companion.SkinName,
            VoiceType = body.charType,
            Strength = body.skills?.STR ?? 1,
            Resistance = body.skills?.RES ?? 1,
            Intelligence = body.skills?.INT ?? 1,
            Command = behavior.IsHolding ? CompanionStableCommand.Hold : CompanionStableCommand.Follow,
            Affection = behavior.Affection,
            BodyState = BodyStateSnapshot.Capture(body),
            Limbs = limbStates
        };
        var emotion = behavior.Emotion.Capture();
        snapshot.Mood = emotion.Mood;
        snapshot.Trauma = emotion.Trauma;
        snapshot.IsMindwiped = emotion.IsMindwiped;
        snapshot.FirstKillDone = emotion.FirstKillDone;
        snapshot.FarewellDone = behavior.FarewellDone;
        return snapshot;
    }

    public bool ApplyTo(NpcController companion)
    {
        var body = companion.Body;
        if (body == null || body.limbs == null || body.limbs.Length != Limbs.Length)
            return false;

        BodyState.ApplyTo(body);
        for (var i = 0; i < Limbs.Length; i++)
            Limbs[i].ApplyTo(body.limbs[i]);

        if (body.skills != null)
        {
            body.skills.STR = Strength;
            body.skills.RES = Resistance;
            body.skills.INT = Intelligence;
            body.skills.UpdateExpBoundaries();
            body.skills.expSTR = body.skills.minSTR;
            body.skills.expRES = body.skills.minRES;
            body.skills.expINT = body.skills.minINT;
        }
        body.charType = VoiceType;

        if (companion.Behavior is CompanionBehavior behavior)
        {
            var emotion = new EmotionSnapshot
            {
                Mood = Mood,
                Trauma = Trauma,
                IsMindwiped = IsMindwiped,
                FirstKillDone = FirstKillDone,
            };
            behavior.RestoreStableState(Command == CompanionStableCommand.Hold, Affection, emotion,
                FarewellDone);
        }

        // 自定义名随快照恢复（实体携带路径名字不丢，这里是快照重建路径的兜底）
        if (CustomName != null)
        {
            CompanionNameStore.Set(CompanionId, CustomName);
            companion.SyncNetworkName();
        }
        NpcKrokMpCompat.QueueBodyHealthSync(body, true);
        return true;
    }
}

public sealed class BodyStateSnapshot
{
    public float BloodOxygen { get; set; }
    public float BloodVolume { get; set; }
    public float HeartRate { get; set; }
    public float RespiratoryRate { get; set; }
    public float BloodPressure { get; set; }
    public float BrainHealth { get; set; }
    public float Consciousness { get; set; }
    public float Shock { get; set; }
    public float SepticShock { get; set; }
    public float InternalBleeding { get; set; }
    public float Hemothorax { get; set; }
    public float PainShock { get; set; }
    public float TraumaAmount { get; set; }
    public float Temperature { get; set; }
    public float Hunger { get; set; }
    public float Thirst { get; set; }
    public float Stamina { get; set; }
    public float Energy { get; set; }
    public float SicknessAmount { get; set; }
    public float RadiationSickness { get; set; }
    public float FibrillationProgress { get; set; }
    public bool FibrillationForced { get; set; }
    public float BloodViscosity { get; set; }
    public float StrokeAmount { get; set; }
    public float VenomTotal { get; set; }
    public float VenomCurrent { get; set; }

    public static BodyStateSnapshot Capture(Body body) => new()
    {
        BloodOxygen = body.bloodOxygen,
        BloodVolume = body.bloodVolume,
        HeartRate = body.heartRate,
        RespiratoryRate = body.respiratoryRate,
        BloodPressure = body.bloodPressure,
        BrainHealth = body.brainHealth,
        Consciousness = body.consciousness,
        Shock = body.shock,
        SepticShock = body.septicShock,
        InternalBleeding = body.internalBleeding,
        Hemothorax = body.hemothorax,
        PainShock = body.painShock,
        TraumaAmount = body.traumaAmount,
        Temperature = body.temperature,
        Hunger = body.hunger,
        Thirst = body.thirst,
        Stamina = body.stamina,
        Energy = body.energy,
        SicknessAmount = body.sicknessAmount,
        RadiationSickness = body.radiationSickness,
        FibrillationProgress = body.fibrillationProgress,
        FibrillationForced = body.fibrillationForced,
        BloodViscosity = body.bloodViscosity,
        StrokeAmount = body.strokeAmount,
        VenomTotal = body.venomTotal,
        VenomCurrent = body.venomCurrent
    };

    public void ApplyTo(Body body)
    {
        body.bloodOxygen = BloodOxygen;
        body.bloodVolume = BloodVolume;
        body.heartRate = HeartRate;
        body.respiratoryRate = RespiratoryRate;
        body.bloodPressure = BloodPressure;
        body.brainHealth = BrainHealth;
        body.consciousness = Consciousness;
        body.shock = Shock;
        body.septicShock = SepticShock;
        body.internalBleeding = InternalBleeding;
        body.hemothorax = Hemothorax;
        body.painShock = PainShock;
        body.traumaAmount = TraumaAmount;
        body.temperature = Temperature;
        body.hunger = Hunger;
        body.thirst = Thirst;
        body.stamina = Stamina;
        body.energy = Energy;
        body.sicknessAmount = SicknessAmount;
        body.radiationSickness = RadiationSickness;
        body.fibrillationProgress = FibrillationProgress;
        body.fibrillationForced = FibrillationForced;
        body.bloodViscosity = BloodViscosity;
        body.strokeAmount = StrokeAmount;
        body.venomTotal = VenomTotal;
        body.venomCurrent = VenomCurrent;
    }
}

public sealed class LimbStateSnapshot
{
    public float SkinHealth { get; set; }
    public float MuscleHealth { get; set; }
    public bool Dismembered { get; set; }
    public bool Dislocated { get; set; }
    public bool Broken { get; set; }
    public bool Infected { get; set; }
    public float InfectionAmount { get; set; }
    public float Pain { get; set; }
    public float BleedAmount { get; set; }
    public float DislocationTimer { get; set; }
    public float BoneHealTimer { get; set; }
    public bool BlockedBleeding { get; set; }
    public bool Splinted { get; set; }
    public float BonusRot { get; set; }
    public bool StrokeAffected { get; set; }
    public int Shrapnel { get; set; }
    public float DisinfectionTime { get; set; }
    public float BandageSlowAmount { get; set; }
    public float SkinHealAmount { get; set; }

    public static LimbStateSnapshot Capture(Limb? limb)
    {
        if (limb == null) return new LimbStateSnapshot();
        return new LimbStateSnapshot
        {
            SkinHealth = limb.skinHealth,
            MuscleHealth = limb.muscleHealth,
            Dismembered = limb.dismembered,
            Dislocated = limb.dislocated,
            Broken = limb.broken,
            Infected = limb.infected,
            InfectionAmount = limb.infectionAmount,
            Pain = limb.pain,
            BleedAmount = limb.bleedAmount,
            DislocationTimer = limb.dislocationTimer,
            BoneHealTimer = limb.boneHealTimer,
            BlockedBleeding = limb.blockedBleeding,
            Splinted = limb.splinted,
            BonusRot = limb.bonusRot,
            StrokeAffected = limb.strokeAffected,
            Shrapnel = limb.shrapnel,
            DisinfectionTime = limb.disinfectionTime,
            BandageSlowAmount = limb.bandageSlowAmount,
            SkinHealAmount = limb.skinHealAmount
        };
    }

    public void ApplyTo(Limb? limb)
    {
        if (limb == null) return;
        limb.skinHealth = SkinHealth;
        limb.muscleHealth = MuscleHealth;
        limb.dismembered = Dismembered;
        limb.gameObject.SetActive(!Dismembered);
        limb.dislocated = Dislocated;
        limb.broken = Broken;
        limb.infected = Infected;
        limb.infectionAmount = InfectionAmount;
        limb.pain = Pain;
        limb.bleedAmount = BleedAmount;
        limb.dislocationTimer = DislocationTimer;
        limb.boneHealTimer = BoneHealTimer;
        limb.blockedBleeding = BlockedBleeding;
        limb.splinted = Splinted;
        limb.bonusRot = BonusRot;
        limb.strokeAffected = StrokeAffected;
        limb.shrapnel = Shrapnel;
        limb.disinfectionTime = DisinfectionTime;
        limb.bandageSlowAmount = BandageSlowAmount;
        limb.skinHealAmount = SkinHealAmount;
    }
}
