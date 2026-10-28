using System.Collections.Generic;
using CUMoreNpcMod.Controller;
using UnityEngine;

namespace CUMoreNpcMod.Core;

/// <summary>
/// 本地玩家反馈边界（架构评估 §A）。
///
/// 原版假设世界里只有一个 Body = 本地玩家，大量"玩家专属反馈"（2D 音效、震屏、调速、提示、
/// 闪屏、音乐、让玩家说话）直接写死在身体/陷阱/晶体代码里。NPC 是完整原生 Body，
/// 会触发这些路径。这里维护"当前调用域的主体身体"栈：
/// - 入口（<c>Patches/NpcFeedbackIsolation</c> 的声明式表）在主体明确处压栈；
/// - 汇点（同文件）在玩家反馈 API 上检查栈顶：主体是 NPC 时静音/空间化/跳过。
///
/// 本地判定与联机无关：只有 <c>PlayerCamera.main.body</c> 是本地玩家（Together 同口径）。
/// 汇点只对本 Mod 的 NPC 生效，远端玩家的反馈仍交给联机 Mod 处理。仅主线程访问。
/// </summary>
internal static class NpcFeedbackScope
{
    private readonly struct Entry
    {
        public readonly Body? Body;
        public readonly bool IsNpc;

        public Entry(Body? body, bool isNpc)
        {
            Body = body;
            IsNpc = isNpc;
        }
    }

    private static readonly List<Entry> Stack = new(16);

    // NPC 身份在创建后不会撤销，正向结果可缓存；玩家等负向结果数量极少，每次实时判断
    // （避免 KrokMP/Together 路径中"先建身体、后挂标记"时缓存到错误的负值）。
    private static readonly HashSet<int> KnownNpcIds = new();

    /// <summary>body 是否为本地玩家（<c>PlayerCamera.main.body</c>）。</summary>
    public static bool IsLocalPlayer(Body? body)
    {
        if (body == null) return false;
        var cam = PlayerCamera.main;
        return cam != null && cam.body == body;
    }

    /// <summary>body 是否为本 Mod 的 NPC（带正向缓存）。</summary>
    public static bool IsNpc(Body? body)
    {
        if (body == null) return false;
        var id = body.GetInstanceID();
        if (KnownNpcIds.Contains(id)) return true;
        if (!NpcController.IsNpcBody(body)) return false;
        KnownNpcIds.Add(id);
        return true;
    }

    /// <summary>栈顶主体（可能为 null = 无明确主体或主体已销毁）。</summary>
    public static Body? Subject
    {
        get
        {
            if (Stack.Count == 0) return null;
            var body = Stack[Stack.Count - 1].Body;
            return body != null ? body : null;
        }
    }

    /// <summary>栈顶主体是 NPC 时返回它，否则 null。汇点的唯一判定入口。</summary>
    public static Body? NpcSubject
    {
        get
        {
            if (Stack.Count == 0) return null;
            var top = Stack[Stack.Count - 1];
            return top.IsNpc && top.Body != null ? top.Body : null;
        }
    }

    /// <summary>压入主体（可为 null，表示"本调用域没有明确主体"，同样遮蔽外层）。返回恢复用深度。</summary>
    public static int Push(Body? body)
    {
        Stack.Add(new Entry(body, IsNpc(body)));
        return Stack.Count;
    }

    /// <summary>弹出到 <see cref="Push"/> 前的深度。对异常导致的不配对自愈。</summary>
    public static void Pop(int depth)
    {
        if (depth <= 0) return;
        var keep = depth - 1;
        if (Stack.Count > keep)
            Stack.RemoveRange(keep, Stack.Count - keep);
    }

    /// <summary>Mod 自身代码使用的调用域（using 语法）。</summary>
    public static Scope Enter(Body? body) => new(Push(body));

    public readonly struct Scope : System.IDisposable
    {
        private readonly int _depth;
        public Scope(int depth) => _depth = depth;
        public void Dispose() => Pop(_depth);
    }

    /// <summary>切场景时清空（防止异常路径残留）。</summary>
    public static void Reset()
    {
        Stack.Clear();
        KnownNpcIds.Clear();
    }

    /// <summary>从组件/协程宿主解析所属身体。</summary>
    public static Body? BodyOf(Component? component)
    {
        if (component == null) return null;
        if (component is Body body) return body;
        if (component is Limb limb) return limb.body;
        return component.GetComponent<Body>();
    }

    /// <summary>从碰撞/触发参数解析身体（Body、Limb 或其子物体）。</summary>
    public static Body? BodyOf(GameObject? go)
    {
        if (go == null) return null;
        return Utils.GetBody(go, out var body) ? body : null;
    }
}
