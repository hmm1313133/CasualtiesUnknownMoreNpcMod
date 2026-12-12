// Mod 内部类型的桩：只补算法源码引用到、但沙盒不需要真实实现的部分。
using System;
using UnityEngine;

namespace CUMoreNpcMod.Behavior
{
    /// <summary>WorldGrid.ApplyDynamic 用它取 Ground 层掩码；沙盒没有建筑碰撞体。</summary>
    internal static class NavQuery
    {
        public static int GroundMask => 0;
    }

    /// <summary>SurfacePlanner.BucketFor 会登记用过的能力档；沙盒自己驱动建边，不需要预热队列。</summary>
    internal static class SurfacePrewarm
    {
        public static void NoteBucket(int bucket) { }
    }

    public enum NpcTrapKind { Contact, Mine, Other }

    public readonly struct NpcTrapThreat
    {
        public readonly Component Source;
        public readonly Collider2D? Collider;
        public readonly NpcTrapKind Kind;
        public readonly Vector2 Position;
        public readonly float Radius;

        public NpcTrapThreat(Component source, Collider2D? collider, NpcTrapKind kind, Vector2 position, float radius)
        {
            Source = source; Collider = collider; Kind = kind; Position = position; Radius = radius;
        }
    }

    /// <summary>沙盒地图里没有陷阱：TryIdentify 恒 false，搜索的陷阱代价分支不会触发。</summary>
    internal static class NpcTrapAwareness
    {
        public static bool TryIdentify(Collider2D? col, out NpcTrapThreat threat)
        {
            threat = default;
            return false;
        }

        public static bool IsPointThreatened(in NpcTrapThreat threat, Vector2 point) => false;
    }
}

namespace CUMoreNpcMod.DebugTools
{
    internal static class NpcDbg
    {
        public static bool Verbose;
        public static void Log(string msg)
        {
            if (Verbose) Console.WriteLine(msg);
        }
    }
}

namespace CUMoreNpcMod.Patches
{
    internal static class NpcNativeSuppressor
    {
        public static void SetCrouchRequested(Body body, bool value)
        {
            if (body != null) body.CrouchRequested = value;
        }
    }
}
