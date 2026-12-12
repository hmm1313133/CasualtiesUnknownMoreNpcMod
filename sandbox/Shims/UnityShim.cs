// UnityEngine 最小桩：只提供 Mod 算法源码真正用到的类型与成员。
// 语义按 Unity 2022.3 对应 API 实现（Vector2/Mathf 为纯托管运算，可 1:1 复现）。
using System;
using System.Collections.Generic;

namespace UnityEngine
{
    public struct Vector2
    {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }

        public static Vector2 zero => new(0f, 0f);
        public static Vector2 one => new(1f, 1f);

        public float sqrMagnitude => x * x + y * y;
        public float magnitude => MathF.Sqrt(x * x + y * y);
        public Vector2 normalized
        {
            get { float m = magnitude; return m > 1e-9f ? new Vector2(x / m, y / m) : zero; }
        }

        public static float Distance(Vector2 a, Vector2 b) => (a - b).magnitude;
        public static Vector2 Min(Vector2 a, Vector2 b) => new(MathF.Min(a.x, b.x), MathF.Min(a.y, b.y));
        public static Vector2 Max(Vector2 a, Vector2 b) => new(MathF.Max(a.x, b.x), MathF.Max(a.y, b.y));
        public static float Dot(Vector2 a, Vector2 b) => a.x * b.x + a.y * b.y;

        public static Vector2 operator +(Vector2 a, Vector2 b) => new(a.x + b.x, a.y + b.y);
        public static Vector2 operator -(Vector2 a, Vector2 b) => new(a.x - b.x, a.y - b.y);
        public static Vector2 operator -(Vector2 a) => new(-a.x, -a.y);
        public static Vector2 operator *(Vector2 a, float s) => new(a.x * s, a.y * s);
        public static Vector2 operator *(float s, Vector2 a) => new(a.x * s, a.y * s);
        public static Vector2 operator /(Vector2 a, float s) => new(a.x / s, a.y / s);
        public static bool operator ==(Vector2 a, Vector2 b) => a.x == b.x && a.y == b.y;
        public static bool operator !=(Vector2 a, Vector2 b) => !(a == b);

        public override bool Equals(object? o) => o is Vector2 v && this == v;
        public override int GetHashCode() => HashCode.Combine(x, y);
        public override string ToString() => $"({x:F2}, {y:F2})";
    }

    public struct Vector2Int
    {
        public int x, y;
        public Vector2Int(int x, int y) { this.x = x; this.y = y; }
        public static bool operator ==(Vector2Int a, Vector2Int b) => a.x == b.x && a.y == b.y;
        public static bool operator !=(Vector2Int a, Vector2Int b) => !(a == b);
        public override bool Equals(object? o) => o is Vector2Int v && this == v;
        public override int GetHashCode() => HashCode.Combine(x, y);
        public override string ToString() => $"({x}, {y})";
    }

    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 zero => new(0f, 0f, 0f);
        public static implicit operator Vector2(Vector3 v) => new(v.x, v.y);
        public override string ToString() => $"({x:F2}, {y:F2}, {z:F2})";
    }

    public struct Bounds
    {
        public Vector3 min, max;
        public Bounds(Vector3 min, Vector3 max) { this.min = min; this.max = max; }
    }

    public static class Mathf
    {
        public const float PI = 3.14159265358979f;
        public static float Abs(float v) => MathF.Abs(v);
        public static int Abs(int v) => Math.Abs(v);
        public static float Max(float a, float b) => a > b ? a : b;
        public static int Max(int a, int b) => a > b ? a : b;
        public static float Min(float a, float b) => a < b ? a : b;
        public static int Min(int a, int b) => a < b ? a : b;
        public static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;
        public static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
        public static float Clamp01(float v) => Clamp(v, 0f, 1f);
        public static float Sqrt(float v) => MathF.Sqrt(v);
        public static float Floor(float v) => MathF.Floor(v);
        public static int FloorToInt(float v) => (int)MathF.Floor(v);
        public static int CeilToInt(float v) => (int)MathF.Ceiling(v);
        // Unity Mathf.RoundToInt 用 .NET 默认舍入（银行家舍入）
        public static int RoundToInt(float v) => (int)MathF.Round(v, MidpointRounding.ToEven);
        public static float Round(float v) => MathF.Round(v, MidpointRounding.ToEven);
        public static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);
        public static float Sign(float v) => v > 0f ? 1f : v < 0f ? -1f : 0f;
        public static float Exp(float v) => MathF.Exp(v);
        public static float Log(float v) => MathF.Log(v);
        public static float MoveTowards(float a, float b, float maxDelta)
            => MathF.Abs(b - a) <= maxDelta ? b : a + MathF.Sign(b - a) * maxDelta;
    }

    /// <summary>沙盒手动推进：每调用一次 Advance 相当于一个渲染帧 + 一个物理帧。</summary>
    public static class Time
    {
        public static float fixedDeltaTime = 0.02f;
        public static float deltaTime = 0.02f;
        public static float unscaledDeltaTime = 0.02f;
        public static float time;
        public static float fixedTime;
        public static int frameCount;

        public static void Advance(float dt)
        {
            deltaTime = dt;
            unscaledDeltaTime = dt;
            time += dt;
            fixedTime += dt;
            frameCount++;
        }

        public static void Reset()
        {
            fixedDeltaTime = 0.02f;
            deltaTime = unscaledDeltaTime = 0.02f;
            time = fixedTime = 0f;
            frameCount = 0;
        }
    }

    public static class Physics2D
    {
        /// <summary>游戏实测重力 -55（NPC/玩家同一预制体）。</summary>
        public static Vector2 gravity = new(0f, -55f);

        public static int OverlapCircleNonAlloc(Vector2 point, float radius, Collider2D[] results) => 0;

        /// <summary>按 AABB 相交返回建筑碰撞体（忽略 layerMask：沙盒只登记 Ground 层的建筑）。</summary>
        public static Collider2D[] OverlapAreaAll(Vector2 min, Vector2 max, int layerMask) => SandboxPhysics.OverlapArea(min, max);

        public static bool Linecast(Vector2 from, Vector2 to, int layerMask) => false;
    }

    /// <summary>
    /// 沙盒的“物理世界”：只放建筑碰撞体（实验舱等非网格结构）。
    /// 真实地图由 npcnav dumpmap 导出它们的 bounds，游戏里这些碰撞体由 Physics2D 扫出来当动态障碍，
    /// 这里用矩形相交还原，WorldGrid.ApplyDynamic 不需要改任何 Mod 源码。
    /// </summary>
    public static class SandboxPhysics
    {
        public static readonly List<BuildingCollider> Buildings = new();
        private static readonly Collider2D[] _empty = Array.Empty<Collider2D>();

        public static void SetBuildings(IEnumerable<Bounds> bounds)
        {
            Buildings.Clear();
            foreach (var b in bounds)
                Buildings.Add(new BuildingCollider { bounds = b, Entity = new BuildingEntity() });
        }

        public static Collider2D[] OverlapArea(Vector2 min, Vector2 max)
        {
            if (Buildings.Count == 0) return _empty;
            var list = new List<Collider2D>();
            foreach (var c in Buildings)
            {
                var b = c.bounds;
                if (b.max.x < min.x || b.min.x > max.x || b.max.y < min.y || b.min.y > max.y) continue;
                list.Add(c);
            }
            return list.Count == 0 ? _empty : list.ToArray();
        }
    }

    public static class LayerMask
    {
        public static int GetMask(string layerName) => 0;
    }

    public static class Debug
    {
        public static void Log(object? message) => Console.WriteLine(message);
        public static void LogWarning(object? message) => Console.WriteLine("[warn] " + message);
        public static void LogError(object? message) => Console.Error.WriteLine("[error] " + message);
    }

    public class Component
    {
        private static int _next = 1;
        private readonly int _id = _next++;
        public virtual int GetInstanceID() => _id;
    }

    public class Transform : Component
    {
        public Vector3 position;
    }

    public class Collider2D : Component
    {
        public Bounds bounds;
        public virtual bool TryGetComponent<T>(out T component) where T : class { component = null!; return false; }
    }

    /// <summary>建筑碰撞体桩：WorldGrid.ApplyDynamic 只认 TryGetComponent&lt;BuildingEntity&gt; + bounds。</summary>
    public sealed class BuildingCollider : Collider2D
    {
        public BuildingEntity? Entity;

        public override bool TryGetComponent<T>(out T component)
        {
            if (typeof(T) == typeof(BuildingEntity) && Entity != null) { component = (T)(object)Entity; return true; }
            component = null!;
            return false;
        }
    }

    public class BoxCollider2D : Collider2D
    {
        public float edgeRadius;
        public Vector2 size;
        public Vector2 offset;
    }

    public class Rigidbody2D : Component
    {
        public float mass = 10f;
        public float gravityScale = 1f;
        public float drag;
        public Vector2 position;
        public Vector2 velocity;
    }
}
