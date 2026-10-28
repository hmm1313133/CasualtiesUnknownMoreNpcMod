using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.DebugTools;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 本地玩家反馈隔离（架构评估 §A，配合 <see cref="NpcFeedbackScope"/>）。
///
/// 结构：
/// 1. 入口表：在"主体身体明确"的原生方法上压栈主体（身体方法、肢体方法、组件方法、
///    协程 MoveNext、碰撞/触发回调、液体使用）。新发现的同类问题优先在这里登记一行。
/// 2. 汇点：玩家专属反馈 API。主体是 NPC 时：2D 音效改为在 NPC 位置播放（内感/元叙事音静音），
///    震屏/调速/提示/闪屏/音乐/威胁音乐/让本地玩家说话/开关健康面板一律跳过。
/// 3. 重定向：少数把效果硬写到 <c>PlayerCamera.main.body</c> 的方法，改为作用于主体。
/// 4. 特例：字段写入还原、ragdoll 键反向泄漏、NPC 跳过回光返照/自残/原生洗脑演出。
/// 无主体（或主体是玩家）时所有汇点保持原生行为。
/// </summary>
public static class NpcFeedbackIsolation
{
    // ─── 1. 入口表 ───

    /// <summary>以 Body 自身为主体的方法（含全部重载）。</summary>
    private static readonly string[] BodyEntryMethods =
    {
        "Update", "FixedUpdate", "HandleCirculation", "Attack", "Jump", "UseItemInHand", "UseItem",
        "Disfigure", "TryExertSound", "StartClimbing", "Eat", "PickUpItem", "WearWearable",
        "AutoPickUpItem", "TakeANap",
    };

    /// <summary>以 Limb.body 为主体的方法。</summary>
    private static readonly string[] LimbEntryMethods = { "ImpactDamage", "Dislocate", "BreakBone" };

    /// <summary>以组件所在身体为主体的组件方法。</summary>
    private static readonly (Type Type, string Method)[] ComponentEntryMethods =
    {
        (typeof(Vomiter), nameof(Vomiter.Vomit)),
        (typeof(Vomiter), nameof(Vomiter.VomitBlood)),
    };

    /// <summary>协程宿主类型：其所有迭代器 MoveNext 以宿主所在身体为主体。</summary>
    private static readonly Type[] CoroutineHostTypes =
    {
        typeof(Body), typeof(Vomiter), typeof(SelfHarmer), typeof(MindwipeScript),
    };

    /// <summary>首个参数（Body / Limb / Collider2D / Collision2D / GameObject）即主体的方法。</summary>
    private static readonly (Type Type, string Method)[] ArgEntryMethods =
    {
        (typeof(BearTrap), "OnTriggerEnter2D"),
        (typeof(BounceShroom), "OnTriggerEnter2D"),
        (typeof(CaveTickSpawner), "OnTriggerEnter2D"),
        (typeof(JumpPadScript), "OnCollisionEnter2D"),
        (typeof(SawbladeScript), "OnCollisionEnter2D"),
        (typeof(SawbladeScript), "OnCollisionStay2D"),
        (typeof(DamagingCrate), "OnCollisionEnter2D"),
        (typeof(CoilScript), "OnCollisionEnter2D"),
        (typeof(CoilScript), nameof(CoilScript.Shock)),
        (typeof(CrystalBehaviour), nameof(CrystalBehaviour.OnCollisionEnter2D)),
        (typeof(SpiderHandler), nameof(SpiderHandler.CheckForLimbDamage)),
        (typeof(WaterContainerItem), nameof(WaterContainerItem.Drink)),
        (typeof(WaterContainerItem), nameof(WaterContainerItem.Inject)),
        (typeof(WaterContainerItem), nameof(WaterContainerItem.ApplyToLimb)),
    };

    private static IEnumerable<MethodBase> DeclaredMethods(Type type, IEnumerable<string> names)
    {
        var set = new HashSet<string>(names);
        foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
                     | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (set.Contains(m.Name) && !m.IsAbstract && !m.IsGenericMethodDefinition)
                yield return m;
        }
    }

    private static MethodBase? Required(Type type, string name)
    {
        var m = AccessTools.Method(type, name);
        if (m == null)
            Plugin.Log.LogWarning($"[FeedbackIsolation] 入口 {type.Name}.{name} 未找到（游戏版本变化？）");
        return m;
    }

    [HarmonyPatch]
    private static class BodyEntries
    {
        private static IEnumerable<MethodBase> TargetMethods() => DeclaredMethods(typeof(Body), BodyEntryMethods);

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(Body __instance, out int __state) => __state = NpcFeedbackScope.Push(__instance);

        [HarmonyFinalizer]
        private static void Finalizer(int __state) => NpcFeedbackScope.Pop(__state);
    }

    [HarmonyPatch]
    private static class LimbEntries
    {
        private static IEnumerable<MethodBase> TargetMethods() => DeclaredMethods(typeof(Limb), LimbEntryMethods);

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(Limb __instance, out int __state) =>
            __state = NpcFeedbackScope.Push(__instance != null ? __instance.body : null);

        [HarmonyFinalizer]
        private static void Finalizer(int __state) => NpcFeedbackScope.Pop(__state);
    }

    [HarmonyPatch]
    private static class ComponentEntries
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            ComponentEntryMethods.Select(e => Required(e.Type, e.Method)).OfType<MethodBase>();

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(Component __instance, out int __state) =>
            __state = NpcFeedbackScope.Push(NpcFeedbackScope.BodyOf(__instance));

        [HarmonyFinalizer]
        private static void Finalizer(int __state) => NpcFeedbackScope.Pop(__state);
    }

    [HarmonyPatch]
    private static class CoroutineEntries
    {
        private static readonly Dictionary<Type, FieldInfo?> HostFields = new();

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var host in CoroutineHostTypes)
            {
                foreach (var nested in host.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                {
                    if (!typeof(IEnumerator).IsAssignableFrom(nested)) continue;
                    var thisField = AccessTools.Field(nested, "<>4__this");
                    var moveNext = AccessTools.Method(nested, "MoveNext");
                    if (thisField == null || moveNext == null) continue;
                    HostFields[nested] = thisField;
                    yield return moveNext;
                }
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(object __instance, out int __state)
        {
            Body? body = null;
            if (__instance != null && HostFields.TryGetValue(__instance.GetType(), out var field) && field != null)
                body = NpcFeedbackScope.BodyOf(field.GetValue(__instance) as Component);
            __state = NpcFeedbackScope.Push(body);
        }

        [HarmonyFinalizer]
        private static void Finalizer(int __state) => NpcFeedbackScope.Pop(__state);
    }

    [HarmonyPatch]
    private static class ArgEntries
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            ArgEntryMethods.Select(e => Required(e.Type, e.Method)).OfType<MethodBase>();

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(object[] __args, out int __state)
        {
            var arg = __args.Length > 0 ? __args[0] : null;
            Body? body = arg switch
            {
                Body b => b,
                Limb l when l != null => l.body,
                Collision2D c when c != null => NpcFeedbackScope.BodyOf(c.gameObject),
                Collider2D c when c != null => NpcFeedbackScope.BodyOf(c.gameObject),
                GameObject g => NpcFeedbackScope.BodyOf(g),
                _ => null,
            };
            __state = NpcFeedbackScope.Push(body);
        }

        [HarmonyFinalizer]
        private static void Finalizer(int __state) => NpcFeedbackScope.Pop(__state);
    }

    /// <summary>
    /// 蜘蛛类生物扫描到身体时播放威胁音乐并把玩家时间流速重置为正常（SpiderHandler.Update）。
    /// 扫描结果是局部变量，前缀在同一帧按原生条件重做同一次 OverlapCircle 取得被发现的身体。
    /// </summary>
    [HarmonyPatch(typeof(SpiderHandler), "Update")]
    private static class SpiderScanScope
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(SpiderHandler __instance, out int __state)
        {
            Body? seen = null;
            var rb = __instance.rb;
            if (rb != null && rb.bodyType != RigidbodyType2D.Static && __instance.moveTime - Time.deltaTime <= 0f)
            {
                var col = Physics2D.OverlapCircle(__instance.transform.position, __instance.seeDistance,
                    LayerMask.GetMask("Body", "Limb"));
                if (col != null) seen = NpcFeedbackScope.BodyOf(col.gameObject);
            }
            __state = NpcFeedbackScope.Push(seen);
        }

        [HarmonyFinalizer]
        private static void Finalizer(int __state) => NpcFeedbackScope.Pop(__state);
    }

    /// <summary>
    /// 炮塔发现温热身体时让本地玩家说"..!"并播放 2D 提示音（TurretScript.Update）。
    /// 前缀按原生条件重做光束检测，记住被锁定的身体直至开火流程结束。
    /// </summary>
    [HarmonyPatch(typeof(TurretScript), "Update")]
    private static class TurretScanScope
    {
        private static readonly Dictionary<int, Body?> Locked = new();

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(TurretScript __instance, out int __state)
        {
            var id = __instance.GetInstanceID();
            if (!__instance.didBeep)
                Locked[id] = FindBeamBody(__instance);
            Locked.TryGetValue(id, out var target);
            __state = NpcFeedbackScope.Push(target);
        }

        [HarmonyFinalizer]
        private static void Finalizer(int __state) => NpcFeedbackScope.Pop(__state);

        private static Body? FindBeamBody(TurretScript turret)
        {
            var cam = PlayerCamera.main;
            if (cam == null || cam.body == null || turret.barrel == null) return null;
            if (Vector2.SqrMagnitude(turret.transform.position - cam.body.transform.position) >= 10000f) return null;
            var hits = Physics2D.RaycastAll(turret.barrel.position, turret.transform.right * turret.transform.localScale.x,
                200f, LayerMask.GetMask("Ground", "Body", "Limb"));
            foreach (var hit in hits)
            {
                if (hit.transform == turret.transform) continue;
                if (hit.transform.gameObject.layer == 6) break;
                if (hit.collider.TryGetComponent<Body>(out var body) && body.temperature > 32f) return body;
                if (hit.collider.TryGetComponent<Limb>(out var limb) && limb.body != null && limb.body.temperature > 32f)
                    return limb.body;
            }
            return null;
        }
    }

    // ─── 2. 汇点 ───

    /// <summary>NPC 主体下直接静音的 2D 音（内感受/元叙事音，空间化后反而违和）。</summary>
    private static readonly string[] MutedClips =
    {
        "headhit", "observerlaugh", "harmSting", "mindwipe", "tinnitus", "laststandheartbeat", "flatline",
        "vomitwarning", "bloodvomitwarning", "disfigure", "crystalenemylaugh", "suicide",
    };

    private static bool IsMuted(string name) =>
        Array.IndexOf(MutedClips, name) >= 0;

    private static int _spatializedLogged;

    /// <summary>
    /// Sound.Play 的字符串重载内部转调 AudioClip 重载，只需拦截后者。
    /// 主体是 NPC 的 2D 音：心跳仅在其健康面板被查看时放行，内感/元叙事音静音，其余改为在 NPC 位置播放。
    /// </summary>
    [HarmonyPatch(typeof(Sound), nameof(Sound.Play), typeof(AudioClip), typeof(Vector2), typeof(bool), typeof(bool),
        typeof(Transform), typeof(float), typeof(float), typeof(bool), typeof(bool))]
    private static class SoundSink
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(AudioClip clip, ref Vector2 pos, ref bool twoDimensional)
        {
            if (!twoDimensional || clip == null) return true;
            var npc = NpcFeedbackScope.NpcSubject;
            if (npc == null) return true;

            var name = clip.name ?? string.Empty;
            if (name.StartsWith("heartthump", StringComparison.Ordinal))
                return NpcWoundViewPatch.IsViewedBody(npc);
            if (IsMuted(name)) return false;

            twoDimensional = false;
            if (pos == Vector2.zero) pos = npc.transform.position;
            if (_spatializedLogged < 20)
            {
                _spatializedLogged++;
                NpcDbg.Log($"[FeedbackIsolation] 2D 音 \"{name}\" 改为在 NPC {npc.name} 位置播放");
            }
            return true;
        }
    }

    /// <summary>NPC 主体下跳过的玩家反馈方法（无返回值）。</summary>
    [HarmonyPatch]
    private static class SkipSinks
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Shaker), nameof(Shaker.Shake));
            yield return AccessTools.Method(typeof(PlayerCamera), nameof(PlayerCamera.SetTimeScale));
            yield return AccessTools.Method(typeof(PlayerCamera), nameof(PlayerCamera.DoAlert));
            yield return AccessTools.Method(typeof(PlayerCamera), nameof(PlayerCamera.PlayBackpackSound));
            yield return AccessTools.Method(typeof(PlayerCamera), nameof(PlayerCamera.SetIrradiateIntensity));
            yield return AccessTools.Method(typeof(PlayerCamera), nameof(PlayerCamera.ToggleWoundView));
            yield return AccessTools.Method(typeof(MusicManager), nameof(MusicManager.PlaySong));
            yield return AccessTools.Method(typeof(MusicManager), nameof(MusicManager.StopSong));
            yield return AccessTools.Method(typeof(SpiderHandler), nameof(SpiderHandler.PlayThreatMusic));
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(MethodBase __originalMethod)
        {
            var npc = NpcFeedbackScope.NpcSubject;
            if (npc == null) return true;
            NpcDbg.LogThrottled($"feedback-skip-{__originalMethod.Name}", 5f,
                $"[FeedbackIsolation] 跳过 NPC {npc.name} 触发的玩家反馈 {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}");
            return false;
        }
    }

    /// <summary>闪屏协程：NPC 主体下返回空协程。</summary>
    [HarmonyPatch(typeof(PlayerCamera), nameof(PlayerCamera.FlashBrief))]
    private static class FlashSink
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(ref IEnumerator __result)
        {
            if (NpcFeedbackScope.NpcSubject == null) return true;
            __result = ((IEnumerable)Array.Empty<object>()).GetEnumerator();
            return false;
        }
    }

    /// <summary>NPC 主体下禁止"本地玩家对 NPC 的遭遇说话"（炮塔锁定 NPC 时玩家说"..!"等）。NPC 自己说话不受影响。</summary>
    [HarmonyPatch]
    private static class LocalPlayerTalkSink
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            typeof(Talker).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => m.Name == nameof(Talker.Talk));

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Talker __instance) =>
            NpcFeedbackScope.NpcSubject == null || !NpcFeedbackScope.IsLocalPlayer(NpcFeedbackScope.BodyOf(__instance));
    }

    // ─── 3. 重定向：PlayerCamera.main.body → 主体 ───

    /// <summary>
    /// 这些方法把效果硬写到 <c>PlayerCamera.main.body</c>：
    /// NPC 徒手打燃烧/电击晶体会烧/电玩家，NPC 碰 EMP 晶体会抽空玩家电池，NPC 打不稳定晶体由玩家受惊。
    /// 把读取 <c>PlayerCamera.body</c> 字段改为"NPC 主体优先"。
    /// </summary>
    [HarmonyPatch]
    private static class PlayerBodyRedirect
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var m in new[]
                     {
                         Required(typeof(CrystalBurning), nameof(CrystalBurning.Hit)),
                         Required(typeof(CrystalElectric), nameof(CrystalElectric.Hit)),
                         Required(typeof(CrystalUnstable), nameof(CrystalUnstable.Hit)),
                         Required(typeof(CrystalEMP), nameof(CrystalEMP.TryEMP)),
                     })
            {
                if (m != null) yield return m;
            }
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var bodyField = AccessTools.Field(typeof(PlayerCamera), nameof(PlayerCamera.body));
            var redirect = AccessTools.Method(typeof(PlayerBodyRedirect), nameof(SubjectOrPlayer));
            var count = 0;
            foreach (var ins in instructions)
            {
                if (ins.LoadsField(bodyField))
                {
                    // 栈布局不变：(PlayerCamera) -> Body；原地改写保留标签与异常块。
                    count++;
                    ins.opcode = OpCodes.Call;
                    ins.operand = redirect;
                }
                yield return ins;
            }
            if (count == 0)
                Plugin.Log.LogWarning($"[FeedbackIsolation] {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name} 未找到 PlayerCamera.body 读取，重定向未生效");
        }

        public static Body SubjectOrPlayer(PlayerCamera cam) => NpcFeedbackScope.NpcSubject ?? cam.body;
    }

    /// <summary>GunScript.body 固定返回玩家（后坐力、听力损失、朝向都作用于玩家）；NPC 持枪时返回持枪者。</summary>
    [HarmonyPatch(typeof(GunScript), "body", MethodType.Getter)]
    private static class GunHolderRedirect
    {
        [HarmonyPostfix]
        private static void Postfix(GunScript __instance, ref Body __result)
        {
            var limb = __instance.GetComponentInParent<Limb>();
            var holder = limb != null ? limb.body : null;
            if (holder != null && NpcFeedbackScope.IsNpc(holder))
                __result = holder;
        }
    }

    // ─── 4. 特例 ───

    /// <summary>Body.Jump / Attack / Eat 会写玩家镜头字段（吞掉玩家跳跃缓冲、攻击冷却显示、热量统计）。NPC 调用后还原。</summary>
    [HarmonyPatch(typeof(Body), nameof(Body.Jump))]
    private static class JumpInputRestore
    {
        [HarmonyPrefix]
        private static void Prefix(Body __instance, out bool? __state) =>
            __state = NpcFeedbackScope.IsNpc(__instance) && PlayerCamera.main != null ? PlayerCamera.main.wantsJumpInput : null;

        [HarmonyFinalizer]
        private static void Finalizer(bool? __state)
        {
            if (__state is bool saved && PlayerCamera.main != null) PlayerCamera.main.wantsJumpInput = saved;
        }
    }

    [HarmonyPatch]
    private static class AttackCooldownRestore
    {
        private static IEnumerable<MethodBase> TargetMethods() => DeclaredMethods(typeof(Body), new[] { nameof(Body.Attack) });

        [HarmonyPrefix]
        private static void Prefix(Body __instance, out float? __state) =>
            __state = NpcFeedbackScope.IsNpc(__instance) && PlayerCamera.main != null ? PlayerCamera.main.lastAttackCool : null;

        [HarmonyFinalizer]
        private static void Finalizer(float? __state)
        {
            if (__state is float saved && PlayerCamera.main != null) PlayerCamera.main.lastAttackCool = saved;
        }
    }

    [HarmonyPatch(typeof(Body), nameof(Body.Eat))]
    private static class CaloriesRestore
    {
        [HarmonyPrefix]
        private static void Prefix(Body __instance, out int? __state) =>
            __state = NpcFeedbackScope.IsNpc(__instance) && PlayerCamera.main != null ? PlayerCamera.main.caloriesConsumed : null;

        [HarmonyFinalizer]
        private static void Finalizer(int? __state)
        {
            if (__state is int saved && PlayerCamera.main != null) PlayerCamera.main.caloriesConsumed = saved;
        }
    }

    /// <summary>反向泄漏：Body.FixedUpdate 直接读玩家 ragdoll 键，玩家按住时所有倒地 NPC 一起爬行。</summary>
    [HarmonyPatch(typeof(Body), "FixedUpdate")]
    private static class RagdollKeyGate
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var getKey = AccessTools.Method(typeof(Input), nameof(Input.GetKey), new[] { typeof(KeyCode) });
            var gate = AccessTools.Method(typeof(RagdollKeyGate), nameof(GetKeyForBody));
            var count = 0;
            foreach (var ins in instructions)
            {
                if (ins.Calls(getKey))
                {
                    // (KeyCode) -> (KeyCode, Body)：追加 this；跳转标签移到新插入的首条指令上。
                    count++;
                    var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
                    loadThis.labels.AddRange(ins.labels);
                    ins.labels.Clear();
                    yield return loadThis;
                    ins.operand = gate;
                }
                yield return ins;
            }
            if (count != 1)
                Plugin.Log.LogWarning($"[FeedbackIsolation] Body.FixedUpdate 预期 1 处 Input.GetKey，实际 {count} 处");
        }

        public static bool GetKeyForBody(KeyCode key, Body body) =>
            NpcFeedbackScope.IsLocalPlayer(body) && Input.GetKey(key);
    }

    /// <summary>
    /// 回光返照：2D 嘲笑、玩家镜头演出、Observer 事件、清空定时效果。NPC 不参与（原 HandleBody 后缀置位存在首帧窗口）。
    /// </summary>
    [HarmonyPatch(typeof(Body), nameof(Body.TryLastStand))]
    private static class NpcNoLastStand
    {
        [HarmonyPrefix]
        private static bool Prefix(Body __instance)
        {
            if (!NpcFeedbackScope.IsNpc(__instance)) return true;
            __instance.triedRollingLastStand = true;
            return false;
        }
    }

    /// <summary>
    /// 原生自残/自杀流程整体是玩家专属：调速、2D 警报循环、抢占玩家小游戏、改音乐、
    /// 自杀时让 <c>PlayerCamera.main.body</c> 掉眼睛。NPC 不运行该组件（伙伴情绪由情感系统自行表现）。
    /// </summary>
    [HarmonyPatch(typeof(SelfHarmer), "Update")]
    private static class NpcNoSelfHarm
    {
        [HarmonyPrefix]
        private static bool Prefix(SelfHarmer __instance) => !NpcFeedbackScope.IsNpc(NpcFeedbackScope.BodyOf(__instance));
    }

    /// <summary>开场穿梭舱触发器：NPC 进入会让玩家说话并消耗开门演出。</summary>
    [HarmonyPatch(typeof(ShuttleStartOpen), "OnTriggerEnter2D")]
    private static class NpcIgnoresShuttleIntro
    {
        [HarmonyPrefix]
        private static bool Prefix(Collider2D collision) =>
            collision == null || !NpcFeedbackScope.IsNpc(NpcFeedbackScope.BodyOf(collision.gameObject));
    }

    /// <summary>
    /// 给 NPC 用 mindwipe：原生 Start/WipeRoutine 会在玩家画布加暗角、2D 音效、玩家色差、
    /// 停止音乐，并清空全局配方记忆（玩家丢失已学配方）。NPC 走只作用于自身身体的同数值版本。
    /// </summary>
    [HarmonyPatch(typeof(MindwipeScript), "Start")]
    private static class NpcMindwipe
    {
        [HarmonyPrefix]
        private static bool Prefix(MindwipeScript __instance)
        {
            var body = NpcFeedbackScope.BodyOf(__instance);
            if (!NpcFeedbackScope.IsNpc(body)) return true;
            if (!__instance.active)
                __instance.StartCoroutine(NpcWipeRoutine(__instance, body!));
            NpcDbg.Log($"[FeedbackIsolation] NPC {body!.name} mindwipe：使用仅作用于自身的流程");
            return false;
        }

        // 数值 1:1 对照原生 MindwipeScript.WipeRoutine，删去全局/玩家副作用。
        private static IEnumerator NpcWipeRoutine(MindwipeScript script, Body body)
        {
            yield return new WaitForSeconds(2f);
            var timer = 0f;
            while (timer < 3f)
            {
                if (body == null) yield break;
                body.Ragdoll();
                body.shock = 20f;
                body.hearingLoss += Time.deltaTime * 50f;
                foreach (var limb in body.limbs)
                {
                    limb.rb.angularVelocity += UnityEngine.Random.Range(-400f, 400f);
                    limb.rb.velocity += UnityEngine.Random.insideUnitCircle * 2f;
                    limb.pain += Time.deltaTime * 100f;
                }
                timer += Time.deltaTime;
                yield return null;
            }
            if (body == null) yield break;
            foreach (var limb in body.limbs) limb.pain = 0f;
            body.consciousness = 0f;
            body.energy = 0f;
            body.sleeping = true;
            body.hearingLoss = 80f;
            if (body.alive) body.brainHealth += 50f;
            body.strokeAmount = 0f;
            if (body.skills != null)
            {
                body.skills.INT = 0;
                body.skills.expINT = 0f;
                body.skills.UpdateExpBoundaries();
            }
            if (script != null) script.active = true;
        }
    }
}
