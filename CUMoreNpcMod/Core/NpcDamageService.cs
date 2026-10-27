using CUMoreNpcMod.Controller;
using CUMoreNpcMod.DebugTools;
using UnityEngine;

namespace CUMoreNpcMod.Core
{
    /// <summary>
    /// 统一伤害边界。近战与玩家对 NPC 的单机枪击在原生入口缺失时做最小适配；
    /// NPC 主动枪击仍由 TurretScript.Shoot 原生结算。
    /// </summary>
    internal static class NpcDamageBridge
    {
        internal readonly struct DamageStamp
        {
            public DamageStamp(float brain, float blood, float internalBleeding,
                float skin, float muscle, float bleeding, float pain)
            {
                Brain = brain;
                Blood = blood;
                InternalBleeding = internalBleeding;
                Skin = skin;
                Muscle = muscle;
                Bleeding = bleeding;
                Pain = pain;
            }

            public float Brain { get; }
            public float Blood { get; }
            public float InternalBleeding { get; }
            public float Skin { get; }
            public float Muscle { get; }
            public float Bleeding { get; }
            public float Pain { get; }

            /// <summary>
            /// 两次快照之间的伤害量（行为层威胁表用，非原生字段）：皮肤/肌肉损失 + 出血增量×10 +
            /// 失血 + 脑损伤×2 + 内出血增量。只计伤害方向（治疗与自然恢复记 0）。
            /// </summary>
            public static float Severity(in DamageStamp before, in DamageStamp after) =>
                Mathf.Max(0f, before.Skin - after.Skin)
                + Mathf.Max(0f, before.Muscle - after.Muscle)
                + 10f * Mathf.Max(0f, after.Bleeding - before.Bleeding)
                + Mathf.Max(0f, before.Blood - after.Blood)
                + 2f * Mathf.Max(0f, before.Brain - after.Brain)
                + Mathf.Max(0f, after.InternalBleeding - before.InternalBleeding);
        }

        /// <summary>
        /// 把一次已结算的伤害分发给行为层（行为层重构方案 §4.3）：
        /// 受害者是 NPC → NpcController.OnHit → Behavior.OnDamaged；受害者是玩家 → 以其为主人的伙伴 OnProtecteeDamaged。
        /// </summary>
        private static void DispatchDamage(Body target, int attackerInstanceId, string source, float amount)
        {
            var controller = target.GetComponent<NpcController>();
            if (controller != null)
                controller.OnHit(attackerInstanceId, source, amount);
            else
                NpcController.NotifyPlayerDamaged(target, attackerInstanceId, source, amount);
        }

        internal static bool ShouldBlockPlayerDamage(Body? attacker, Body? target)
        {
            if (Plugin.PlayerCompanionDamageEntry?.Value ?? true)
                return false;
            if (target == null || attacker == null || NpcController.IsNpcBody(attacker))
                return false;

            var controller = target.GetComponent<NpcController>();
            return controller != null && controller.Definition.Faction == NpcFaction.Friendly;
        }

        public static bool TryApplyMeleeHit(Body attacker, Body target, AttackInfo attack)
        {
            if (attacker == null || target == null || attack == null || !target.alive)
                return false;
            if (ShouldBlockPlayerDamage(attacker, target))
                return false;
            if (!NpcKrokMpCompat.IsSpawnAuthority())
                return false;
            if (attacker.limbs == null || attacker.limbs.Length <= 1 || attacker.limbs[1] == null)
                return false;

            var origin = (Vector2)attacker.limbs[1].transform.position;
            var direction = ((Vector2)attacker.targetLookPos - origin).normalized;
            if (direction == Vector2.zero) return false;

            foreach (var hit in Physics2D.RaycastAll(origin, direction, attack.distance))
            {
                if (hit.transform == attacker.transform) continue;
                if (Utils.GetBody(hit.transform.gameObject, out var hitBody))
                {
                    if (hitBody != target) continue;
                    var limb = Body.LimbFromObject(hit.transform.gameObject, hit.point);
                    var attackPower = CalculateAttackPower(attacker, attack);
                    var before = CaptureNativeDamage(target);
                    if (limb == null || !ApplyMeleeWound(limb, attack.damage, attackPower)) continue;

                    CompleteAuthoritativeHit(attacker, target, "melee", before);
                    Sound.Play("gore3", target.transform.position);
                    return true;
                }

                if (hit.transform.CompareTag("BlockGround") || hit.transform.GetComponent<BuildingEntity>() != null)
                    return false;
            }
            return false;
        }

        /// <summary>
        /// 原生 GunScript.Fire 对常规枪击固定设置 ignoreBody=true。单机权威端在
        /// TurretScript.Shoot 之前补齐第一个 NPC 命中的伤害，随后保持原生方块/建筑结算。
        /// </summary>
        public static bool TryApplySinglePlayerGunshot(FireInfo fireInfo)
        {
            if (NpcKrokMpCompat.IsNetworkRunning || !NpcKrokMpCompat.IsSpawnAuthority())
                return false;

            foreach (var hit in Physics2D.RaycastAll(fireInfo.pos, fireInfo.dir, 200f,
                         LayerMask.GetMask("Ground", "Body", "Limb", "Descriptor")))
            {
                if (hit.transform == fireInfo.ignoreTrans)
                    continue;
                if (hit.collider != null && hit.collider.gameObject.layer == 6)
                    return false;
                if (!Utils.GetBody(hit.transform.gameObject, out var target)
                    || !NpcController.IsNpcBody(target))
                    continue;

                var player = PlayerCamera.main != null ? PlayerCamera.main.body : null;
                if (ShouldBlockPlayerDamage(player, target))
                    return false;

                var limb = fireInfo.forceHead ? target.limbs[0] : target.GetClosestLimb(hit.point);
                if (limb == null)
                    return false;

                // 单机（!IsNetworkRunning 已在入口判定）：常规玩家枪击只可能来自本地玩家
                var before = CaptureNativeDamage(target);
                ApplyNativeGunshotWound(target, limb, fireInfo.dir, fireInfo.playerDamageMultiplier);
                CompleteAuthoritativeHit(player, target, "gunshot", before);
                return true;
            }
            return false;
        }

        public static DamageStamp CaptureNativeDamage(Body? target)
        {
            if (target == null) return default;

            var skin = 0f;
            var muscle = 0f;
            var bleeding = 0f;
            var pain = 0f;
            if (target.limbs != null)
            {
                foreach (var limb in target.limbs)
                {
                    if (limb == null) continue;
                    skin += limb.skinHealth;
                    muscle += limb.muscleHealth;
                    bleeding += limb.bleedAmount;
                    pain += limb.pain;
                }
            }
            return new DamageStamp(target.brainHealth, target.bloodVolume, target.internalBleeding,
                skin, muscle, bleeding, pain);
        }

        public static bool CompleteNativeDamage(Body attacker, Body target, DamageStamp before, string source)
        {
            if (attacker == null || target == null || !NpcKrokMpCompat.IsSpawnAuthority())
                return false;

            return ObserveAuthoritativeNativeDamage(target, before, source, queueHealthSync: true,
                attackerInstanceId: attacker.GetInstanceID());
        }

        /// <summary>
        /// 观察已由原生或 KrokMP 结算的一次伤害。该方法绝不写入生命字段；
        /// KrokMP 服务器近战路径已自行排队 MedicalSync，因此调用方可关闭重复同步。
        /// </summary>
        internal static bool ObserveAuthoritativeNativeDamage(Body target, DamageStamp before, string source,
            bool queueHealthSync, int attackerInstanceId = 0)
        {
            if (target == null || !NpcKrokMpCompat.IsSpawnAuthority())
                return false;

            var after = CaptureNativeDamage(target);
            if (Mathf.Approximately(before.Brain, after.Brain)
                && Mathf.Approximately(before.Blood, after.Blood)
                && Mathf.Approximately(before.InternalBleeding, after.InternalBleeding)
                && Mathf.Approximately(before.Skin, after.Skin)
                && Mathf.Approximately(before.Muscle, after.Muscle)
                && Mathf.Approximately(before.Bleeding, after.Bleeding)
                && Mathf.Approximately(before.Pain, after.Pain))
                return false;

            // 透传攻击者：击杀经验归属（NpcController.OnNpcDeath）与行为层威胁表都依赖它；
            // 受害者是玩家时分发给其伙伴（主人受击 → 威胁表 DamageToProtectee）
            DispatchDamage(target, attackerInstanceId, source, DamageStamp.Severity(before, after));
            if (queueHealthSync)
                NpcKrokMpCompat.QueueBodyHealthSync(target);

            NpcDbg.LogThrottled($"damage-{attackerInstanceId}-{target.GetInstanceID()}-{source}", 0.1f,
                $"[DamageBridge] {source} attacker={attackerInstanceId} target={target.GetInstanceID()} " +
                $"network={NpcKrokMpCompat.IsNetworkRunning} authority={NpcKrokMpCompat.IsSpawnAuthority()} " +
                $"sync={(queueHealthSync ? "bridge" : "krokmp")}");
            return true;
        }

        private static float CalculateAttackPower(Body attacker, AttackInfo attack)
        {
            var power = 1f;
            if (attack.physicalSwing)
            {
                var handSlot = attacker.handSlot;
                if (attacker.slots != null && handSlot >= 0 && handSlot < attacker.slots.Length)
                {
                    power = attacker.slots[handSlot].armPowerMult;
                    if (handSlot == 1)
                        power *= 0.75f;
                }

                power *= 1f + attacker.skills.STRFrom10 * 0.0334f;
            }

            if (attack.unarmed)
                power *= attacker.clawDamageCurve.Evaluate(attacker.clawHealth);

            return Mathf.Max(0f, power);
        }

        private static void CompleteAuthoritativeHit(Body? attacker, Body target, string source, DamageStamp before)
        {
            var attackerId = attacker != null ? attacker.GetInstanceID() : 0;
            DispatchDamage(target, attackerId, source, DamageStamp.Severity(before, CaptureNativeDamage(target)));
            NpcKrokMpCompat.QueueBodyHealthSync(target);
            NpcDbg.LogThrottled($"damage-{attackerId}-{target.GetInstanceID()}-{source}", 0.1f,
                $"[DamageBridge] {source} attacker={attackerId} target={target.GetInstanceID()} " +
                $"network={NpcKrokMpCompat.IsNetworkRunning} authority={NpcKrokMpCompat.IsSpawnAuthority()}");
        }

        private static void ApplyNativeGunshotWound(Body target, Limb limb, Vector2 direction, float damageMultiplier)
        {
            var armorReduction = Mathf.Max(0.01f, limb.GetArmorReduction());
            var scaledDamage = Mathf.Max(0f, damageMultiplier) / armorReduction;

            target.DoGoreSound();
            if (target.rb != null)
                target.rb.velocity += direction * 15f * damageMultiplier;
            target.lastTimeStepVelocity += direction * 15f * damageMultiplier;
            target.Ragdoll();

            limb.pain += Random.Range(80f, 100f) * scaledDamage;
            target.adrenaline = 100f;
            limb.skinHealth -= Random.Range(70f, 100f) * scaledDamage;
            limb.muscleHealth -= Random.Range(70f, 100f) * scaledDamage;
            limb.bleedAmount += Random.Range(30f, 40f) * scaledDamage;
            limb.shrapnel = 5;
            limb.DamageWearables(damageMultiplier);
            if (limb.isVital || limb.isHead)
                target.internalBleeding += Random.Range(18f, 22f) * scaledDamage;
            if (Random.value < 0.3f * damageMultiplier)
                limb.BreakBone();
            if (!limb.isHead)
                return;

            target.consciousness = 0f;
            target.brainHealth -= Random.Range(10f, 85f) * scaledDamage;
            if (Random.value < 0.5f * damageMultiplier)
                target.Disfigure();
            else
                target.RemoveEye();
        }

        private static bool ApplyMeleeWound(Limb limb, float attackDamage, float power = 1f)
        {
            if (limb == null || limb.body == null || attackDamage <= 0f)
                return false;

            var definition = limb.body.GetComponent<NpcController>()?.Definition;
            var bleedResistance = definition?.BleedResistance ?? 1f;
            var brainResistance = definition?.BrainDamageResistance ?? 1f;
            var armorReduction = Mathf.Max(0.01f, limb.GetArmorReduction());
            var effectivePower = Mathf.Max(0f, power) / armorReduction;
            var scaledDamage = attackDamage * effectivePower;

            limb.skinHealth -= scaledDamage * 0.3f;
            limb.muscleHealth -= scaledDamage * 0.17f;
            limb.bleedAmount += scaledDamage * 0.02f / bleedResistance;
            limb.pain = Mathf.Max(limb.pain + 5f * effectivePower, scaledDamage);
            limb.DamageWearables(attackDamage * 0.009f * effectivePower);

            var body = limb.body;
            if (limb.isHead)
                body.brainHealth -= scaledDamage * 0.04f / brainResistance;
            body.traumaAmount += 0.2f * effectivePower;
            body.adrenaline += 35f;
            body.eyeScareTime += 0.5f;
            body.DoGoreSound();
            return true;
        }
    }
}
