using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using CUMoreNpcMod.Controller;
using CUMoreNpcMod.DebugTools;
using HarmonyLib;
using UnityEngine;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 定时效果隔离：原生 <see cref="CoUtils"/> 是全局单例，定时效果按字符串 id 登记
/// （"epinephrine"、"procoagulant"、"midgradestimulant"、"suture"+肢体名 等）。
/// 同 id 第二次 DoTimedOp 只延长剩余时长，不会启动新协程，闭包仍指向第一次登记的身体。
/// 原版只有玩家一个身体所以没问题；有 NPC 后表现为：
/// - 给第二个人用同一种药只给第一个人续时长，第二个人没有任何持续效果；
/// - 玩家自己正在药效期时给 NPC 用药，NPC 无效、玩家药效被延长；
/// - NPC 的 onHardStimulants 等读取到的是玩家的兴奋剂时长。
///
/// 做法与 KrokMP 给每个联机玩家独立实例一致：每个 NPC 惰性创建独立 CoUtils，
/// 在 NPC 相关调用域内把 <c>CoUtils.instance</c> 指向它。调用域：
/// - NPC 的 Body.Update（周期检查读兴奋剂时长等）；
/// - 以 NPC 为目标的 WaterContainerItem.Drink / Inject / ApplyToLimb 和 PlayerCamera.ApplyWoundItem；
/// - NPC 实例上运行的定时协程（闭包内的 DurationOf 等二次查询）。
/// 兜底：对全局实例的 DoTimedOp，若闭包捕获的是 NPC 的 Body/Limb，转发到该 NPC 的实例
/// （覆盖缝合、淤伤包等在小游戏回调里才登记的效果）。
/// </summary>
internal static class NpcCoUtilsIsolation
{
    /// <summary>当前调用域的 NPC 实例；null 表示使用原生/ KrokMP 的实例。仅主线程访问。</summary>
    private static CoUtils? _current;

    private static bool _loggedRedirect;

    /// <summary>NPC 身体上的实例持有者；身体销毁时一并销毁独立实例（协程随之停止）。</summary>
    internal sealed class Owner : MonoBehaviour
    {
        internal CoUtils? Instance;

        private void OnDestroy()
        {
            if (Instance != null)
                Destroy(Instance.gameObject);
        }
    }

    /// <summary>标记 NPC 独立实例，并记录归属身体（防止克隆身体复用他人实例）。</summary>
    internal sealed class Tag : MonoBehaviour
    {
        internal Body? Body;
    }

    /// <summary>NPC 身体返回其独立实例（惰性创建）；非 NPC 返回 null。</summary>
    internal static CoUtils? InstanceFor(Body? body)
    {
        if (body == null) return null;

        if (body.TryGetComponent<Owner>(out var owner))
        {
            var existing = owner.Instance;
            if (existing != null && existing.TryGetComponent<Tag>(out var tag) && tag.Body == body)
                return existing;
        }
        else if (!NpcController.IsNpcBody(body))
        {
            return null;
        }

        if (owner == null)
            owner = body.gameObject.AddComponent<Owner>();

        // 独立根对象而非身体子节点：避免影响按子节点遍历身体结构的原生/Mod 代码。
        // 不调用 DontDestroyOnLoad：切场景时随场景销毁，CoUtils.Awake 订阅的切场景 CancelAll 也保留。
        var go = new GameObject($"NpcCoUtils_{body.GetInstanceID()}");
        var instance = go.AddComponent<CoUtils>();
        go.AddComponent<Tag>().Body = body;
        owner.Instance = instance;
        NpcDbg.Log($"CoUtils: 为 NPC {body.name} 创建独立定时效果实例");
        return instance;
    }

    internal static bool IsNpcInstance(CoUtils? instance) =>
        instance != null && instance.TryGetComponent<Tag>(out _);

    /// <summary>进入以 body 为目标的调用域，返回需在退出时恢复的旧值。</summary>
    internal static CoUtils? Enter(Body? body)
    {
        var previous = _current;
        _current = InstanceFor(body);
        return previous;
    }

    internal static void Exit(CoUtils? previous) => _current = previous;

    // ─── CoUtils.instance：调用域内返回 NPC 实例 ───

    [HarmonyPatch(typeof(CoUtils), nameof(CoUtils.instance), MethodType.Getter)]
    private static class InstanceGetterPatch
    {
        // 后缀总会执行（KrokMP 的前缀返回 false 也不影响），排在最后以覆盖 KrokMP 的覆盖实例。
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(ref CoUtils __result)
        {
            var current = _current;
            if (current != null)
                __result = current;
        }
    }

    // ─── 调用域 ───

    [HarmonyPatch(typeof(Body), "Update")]
    private static class BodyUpdateScope
    {
        [HarmonyPrefix]
        private static void Prefix(Body __instance, out CoUtils? __state) => __state = Enter(__instance);

        [HarmonyFinalizer]
        private static void Finalizer(CoUtils? __state) => Exit(__state);
    }

    [HarmonyPatch]
    private static class WaterContainerScope
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(WaterContainerItem), nameof(WaterContainerItem.Drink));
            yield return AccessTools.Method(typeof(WaterContainerItem), nameof(WaterContainerItem.Inject));
            yield return AccessTools.Method(typeof(WaterContainerItem), nameof(WaterContainerItem.ApplyToLimb));
        }

        [HarmonyPrefix]
        private static void Prefix(object[] __args, out CoUtils? __state)
        {
            var target = __args.Length > 0 ? __args[0] : null;
            var body = target switch
            {
                Body b => b,
                Limb l when l != null => l.body,
                _ => null
            };
            __state = Enter(body);
        }

        [HarmonyFinalizer]
        private static void Finalizer(CoUtils? __state) => Exit(__state);
    }

    [HarmonyPatch(typeof(PlayerCamera), nameof(PlayerCamera.ApplyWoundItem))]
    private static class ApplyWoundItemScope
    {
        [HarmonyPrefix]
        private static void Prefix(PlayerCamera __instance, out CoUtils? __state)
        {
            var limb = __instance.selectedLimb;
            __state = Enter(limb != null ? limb.body : null);
        }

        [HarmonyFinalizer]
        private static void Finalizer(CoUtils? __state) => Exit(__state);
    }

    /// <summary>NPC 实例上的定时协程每次推进时进入该 NPC 的调用域（闭包内的 DurationOf 等）。</summary>
    [HarmonyPatch]
    private static class TimedCoroutineScope
    {
        private static FieldInfo? _thisField;

        private static MethodBase? TargetMethod()
        {
            var iterator = AccessTools.Method(typeof(CoUtils), "TimedOperationCoroutine");
            return iterator != null ? AccessTools.EnumeratorMoveNext(iterator) : null;
        }

        private static bool Prepare()
        {
            var target = TargetMethod();
            if (target == null)
            {
                Plugin.Log.LogWarning("CoUtils.TimedOperationCoroutine 未找到，NPC 定时效果协程调用域未安装");
                return false;
            }
            _thisField = AccessTools.Field(target.DeclaringType, "<>4__this");
            if (_thisField == null)
                Plugin.Log.LogWarning("CoUtils 协程状态机缺少 <>4__this，NPC 定时效果协程调用域未安装");
            return _thisField != null;
        }

        [HarmonyPrefix]
        private static void Prefix(object __instance, out CoUtils? __state)
        {
            __state = _current;
            var owner = _thisField?.GetValue(__instance) as CoUtils;
            if (IsNpcInstance(owner))
                _current = owner;
        }

        [HarmonyFinalizer]
        private static void Finalizer(CoUtils? __state) => _current = __state;
    }

    // ─── 兜底：全局实例上登记的 NPC 定时效果转发到 NPC 实例 ───

    [HarmonyPatch(typeof(CoUtils), nameof(CoUtils.DoTimedOp))]
    private static class DoTimedOpRedirect
    {
        [HarmonyPrefix]
        private static bool Prefix(CoUtils __instance, string id, Action operation, float duration)
        {
            if (IsNpcInstance(__instance)) return true;

            var body = ClosureInspector.FindBody(operation);
            if (body == null) return true;
            var npcInstance = InstanceFor(body);
            if (npcInstance == null || npcInstance == __instance) return true;

            if (!_loggedRedirect)
            {
                _loggedRedirect = true;
                Plugin.Log.LogInfo($"CoUtils: 定时效果 \"{id}\" 已转发到 NPC 独立实例（后续同类转发不再提示）");
            }
            NpcDbg.Log($"CoUtils: 转发定时效果 \"{id}\" ({duration:F1}s) 到 NPC {body.name}");
            npcInstance.DoTimedOp(id, operation, duration);
            return false;
        }
    }

    /// <summary>从编译器生成的闭包对象中找出被捕获的 Body / Limb（含嵌套闭包）。</summary>
    private static class ClosureInspector
    {
        private const int MaxDepth = 3;
        private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new();

        public static Body? FindBody(Delegate? operation)
        {
            var target = operation?.Target;
            return target != null ? Scan(target, 0) : null;
        }

        private static Body? Scan(object closure, int depth)
        {
            foreach (var field in GetFields(closure.GetType()))
            {
                var value = field.GetValue(closure);
                switch (value)
                {
                    case Body body when body != null:
                        return body;
                    case Limb limb when limb != null && limb.body != null:
                        return limb.body;
                    case Body:
                    case Limb:
                    case null:
                        continue;
                }
                if (depth < MaxDepth)
                {
                    var nested = Scan(value, depth + 1);
                    if (nested != null) return nested;
                }
            }
            return null;
        }

        private static FieldInfo[] GetFields(Type type)
        {
            if (FieldCache.TryGetValue(type, out var cached)) return cached;

            var result = new List<FieldInfo>();
            if (IsClosureType(type))
            {
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var ft = field.FieldType;
                    if (typeof(Body).IsAssignableFrom(ft) || typeof(Limb).IsAssignableFrom(ft) || IsClosureType(ft))
                        result.Add(field);
                }
            }
            cached = result.ToArray();
            FieldCache[type] = cached;
            return cached;
        }

        private static bool IsClosureType(Type type) =>
            type.IsClass && type.IsDefined(typeof(CompilerGeneratedAttribute), false)
            && type.Name.Contains("DisplayClass");
    }
}
