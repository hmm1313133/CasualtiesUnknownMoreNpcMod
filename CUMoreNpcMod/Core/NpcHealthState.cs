using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using UnityEngine;

namespace CUMoreNpcMod.Core
{
    /// <summary>AI 的原生生理只读视图；不拥有也不写入生命状态。</summary>
    internal readonly struct NpcHealthSnapshot
    {
        public NpcHealthSnapshot(Body? body)
        {
            IsAlive = body?.alive == true;
            IsConscious = body?.conscious == true && IsAlive;
            BrainHealth = body != null ? body.brainHealth : 0f;
            BloodVolume = body != null ? body.bloodVolume : 0f;
            BloodPressure = body != null ? body.bloodPressure : 0f;
            BloodOxygen = body != null ? body.bloodOxygen : 0f;
            InternalBleeding = body != null ? body.internalBleeding : 0f;
            TotalBleedSpeed = body != null ? body.totalBleedSpeed : 0f;
            var externalBleedSpeed = 0f;
            var painResistance = body != null
                ? body.GetComponent<NpcController>()?.Definition.PainResistance ?? 1f
                : 1f;
            Pain = body != null ? body.averagePain / painResistance : 0f;
            Shock = body != null
                ? Mathf.Max(body.shock, Mathf.Max(body.painShock, body.septicShock)) / painResistance
                : 0f;

            float legTotal = 0f;
            int legCount = 0;
            float armTotal = 0f;
            int armCount = 0;
            if (body?.limbs != null)
            {
                foreach (var limb in body.limbs)
                {
                    if (limb == null) continue;
                    if (!limb.dismembered && !limb.blockedBleeding)
                        externalBleedSpeed += limb.bleedAmount * limb.bleedSpeedMult;
                    var function = limb.dismembered ? 0f : Mathf.Clamp01(limb.totalForce);
                    if (limb.isLegLimb) { legTotal += function; legCount++; }
                    if (limb.isArm) { armTotal += function; armCount++; }
                }
            }

            ExternalBleedSpeed = externalBleedSpeed;
            LegFunction = legCount > 0 ? legTotal / legCount : 1f;
            ArmFunction = armCount > 0 ? armTotal / armCount : 1f;
            LegsUsable = LegFunction >= 0.25f;
            HandsUsable = ArmFunction >= 0.25f;
            CombatFitness = CalculateCombatFitness();
            CanFight = IsConscious && HandsUsable && CombatFitness >= 0.2f;
            ShouldFlee = !CanFight || CombatFitness < 0.3f || InternalBleeding >= 20f;
            ShouldSurrender = IsConscious && HandsUsable && CombatFitness < 0.2f;
        }

        public bool IsAlive { get; }
        public bool IsConscious { get; }
        public float BrainHealth { get; }
        public float BloodVolume { get; }
        public float BloodPressure { get; }
        public float BloodOxygen { get; }
        public float ExternalBleedSpeed { get; }
        public float InternalBleeding { get; }
        public float TotalBleedSpeed { get; }
        public float Pain { get; }
        public float Shock { get; }
        public float LegFunction { get; }
        public float ArmFunction { get; }
        public bool LegsUsable { get; }
        public bool HandsUsable { get; }
        public float CombatFitness { get; }
        public bool CanFight { get; }
        public bool ShouldFlee { get; }
        public bool ShouldSurrender { get; }

        private float CalculateCombatFitness()
        {
            if (!IsAlive) return 0f;
            var circulation = Mathf.Min(Mathf.Clamp01(BloodVolume / 100f),
                Mathf.Min(Mathf.Clamp01(BloodPressure / 120f), Mathf.Clamp01(BloodOxygen / 100f)));
            var core = Mathf.Clamp01(BrainHealth / 100f) * 0.35f + circulation * 0.3f;
            var distress = Mathf.Clamp01(TotalBleedSpeed / 8f) * 0.25f
                + Mathf.Clamp01(Pain / 100f) * 0.15f
                + Mathf.Clamp01(Shock / 100f) * 0.2f;
            var fitness = Mathf.Clamp01(core + LegFunction * 0.2f + ArmFunction * 0.15f - distress);
            return IsConscious ? fitness : fitness * 0.1f;
        }
    }

    internal static class NpcHealthState
    {
        private struct CachedSnapshot { public int Frame; public NpcHealthSnapshot Value; }
        private static readonly Dictionary<int, CachedSnapshot> Cache = new();

        /// <summary>同一 Unity 帧复用快照，避免同一 AI Tick 重复遍历所有肢体。</summary>
        public static NpcHealthSnapshot Capture(Body? body)
        {
            if (body == null) return new NpcHealthSnapshot(null);
            var id = body.GetInstanceID();
            var frame = Time.frameCount;
            if (Cache.TryGetValue(id, out var cached) && cached.Frame == frame)
                return cached.Value;

            var snapshot = new NpcHealthSnapshot(body);
            Cache[id] = new CachedSnapshot { Frame = frame, Value = snapshot };
            return snapshot;
        }

        public static float GetCombatFitness(Body? body) => Capture(body).CombatFitness;

        /// <summary>释放已销毁 Body 的帧缓存项，避免长局反复生成 NPC 时字典增长。</summary>
        public static void Forget(Body? body)
        {
            if (body != null)
                Cache.Remove(body.GetInstanceID());
        }

    }
}
