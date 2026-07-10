using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC操作控制器：挂载在每个NPC的Body上，负责AI驱动、生命周期管理。
/// 参考 KrokMP 的 NetBody 机制，但完全独立实现。
/// KrokMP 存在时通过反射调用 NetBody.CreateNewNPC 实现联机兼容。
/// </summary>
public sealed class NpcController : MonoBehaviour
{
    // ─── 静态 ───
    private static GameObject? _characterPrefab;
    private static readonly List<NpcController> _instances = new();
    private static bool _krokMpChecked;
    private static MethodInfo? _krokCreateNpc;
    private static MethodInfo? _krokDestroyNpc;
    private static PropertyInfo? _krokBodyProp;

    public static IReadOnlyList<NpcController> Instances => _instances;
    public static int Count => _instances.Count;

    public static void InitializeKrokMpCompat()
    {
        if (_krokMpChecked) return;
        _krokMpChecked = true;
        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                (a.GetName().Name ?? "").IndexOf("KrokoshaCasualtiesMP", StringComparison.OrdinalIgnoreCase) >= 0);
            if (asm == null) return;
            var t = asm.GetType("KrokoshaCasualtiesMP.NetBody");
            if (t == null) return;
            _krokCreateNpc = t.GetMethod("CreateNewNPC", BindingFlags.Public | BindingFlags.Static);
            _krokDestroyNpc = t.GetMethod("DestroyNPC", BindingFlags.Public | BindingFlags.Static, null,
                new[] { t }, null);
            _krokBodyProp = t.GetProperty("body");
            Plugin.Log.LogInfo($"KrokMP NPC API: Create={_krokCreateNpc != null}, Destroy={_krokDestroyNpc != null}");
        }
        catch (Exception ex) { Plugin.Log.LogWarning($"KrokMP NPC API init failed: {ex.Message}"); }
    }

    private static void EnsurePrefab()
    {
        if (_characterPrefab != null) return;

        // 方法1: GameObject.Find("Experiment")
        var exp = GameObject.Find("Experiment");
        Plugin.Log.LogInfo($"[NpcController] GameObject.Find(\"Experiment\") => {(exp != null ? "found" : "null")}");

        // 方法2: 通过 PlayerCamera.main.body 找到玩家
        if (exp == null)
        {
            try
            {
                var pc = PlayerCamera.main;
                if (pc != null && pc.body != null)
                {
                    exp = pc.body.transform.parent?.gameObject ?? pc.body.gameObject;
                    Plugin.Log.LogInfo($"[NpcController] Found player via PlayerCamera.main.body => {exp.name}");
                }
            }
            catch (Exception ex) { Plugin.Log.LogWarning($"[NpcController] PlayerCamera lookup failed: {ex.Message}"); }
        }

        // 方法3: 搜索所有Body组件
        if (exp == null)
        {
            var bodies = UnityEngine.Object.FindObjectsOfType<Body>();
            Plugin.Log.LogInfo($"[NpcController] FindObjectsOfType<Body> => {bodies.Length} found");
            if (bodies.Length > 0)
            {
                exp = bodies[0].transform.parent?.gameObject ?? bodies[0].gameObject;
                Plugin.Log.LogInfo($"[NpcController] Using first Body found: {exp.name}");
            }
        }

        if (exp == null)
        {
            Plugin.Log.LogError("[NpcController] Cannot find Experiment/Player object! World may not be loaded.");
            return;
        }

        _characterPrefab = Instantiate(exp);
        _characterPrefab.name = "CUMoreNpc_Prefab";
        _characterPrefab.SetActive(false);

        var prefabBody = _characterPrefab.GetComponentInChildren<Body>();
        Plugin.Log.LogInfo($"[NpcController] Prefab cached. Body component: {(prefabBody != null ? "OK" : "MISSING")}, Limbs: {(prefabBody != null ? prefabBody.limbs.Length : 0)}");
    }

    public static NpcController? Create(NpcDefinition def, Vector2 pos)
    {
        Plugin.Log.LogInfo($"[NpcController] Create({def.Key}) at {pos}");
        EnsurePrefab();
        if (_characterPrefab == null)
        {
            Plugin.Log.LogError("[NpcController] Prefab is null, cannot create NPC.");
            return null;
        }

        Body? body = null;
        object? krokNetBody = null;

        // 尝试 KrokMP
        if (_krokCreateNpc != null)
        {
            Plugin.Log.LogInfo("[NpcController] KrokMP detected, calling NetBody.CreateNewNPC...");
            try
            {
                krokNetBody = _krokCreateNpc.Invoke(null, new object[] { pos, def.Key });
                Plugin.Log.LogInfo($"[NpcController] KrokMP CreateNewNPC returned: {krokNetBody != null}");
                if (krokNetBody != null && _krokBodyProp != null)
                    body = _krokBodyProp.GetValue(krokNetBody) as Body;
                Plugin.Log.LogInfo($"[NpcController] KrokMP body: {body != null}");
            }
            catch (Exception ex) { Plugin.Log.LogWarning($"[NpcController] KrokMP CreateNewNPC failed: {ex.Message}"); }
        }

        // 直接克隆
        if (body == null)
        {
            Plugin.Log.LogInfo("[NpcController] Cloning prefab directly...");
            var obj = Instantiate(_characterPrefab, Vector3.zero, Quaternion.identity);
            obj.name = $"CUNPC_{def.Key}_{Guid.NewGuid():N}".Substring(0, 36);
            obj.SetActive(true);
            body = obj.GetComponentInChildren<Body>();
            Plugin.Log.LogInfo($"[NpcController] Clone body: {body != null}");
            if (body != null) body.transform.position = pos;
        }

        if (body == null)
        {
            Plugin.Log.LogError("[NpcController] Failed to get Body from NPC clone.");
            return null;
        }

        Plugin.Log.LogInfo($"[NpcController] Adding NpcController to Body '{body.name}', limbs={body.limbs.Length}");
        var ctrl = body.gameObject.AddComponent<NpcController>();
        ctrl.InitInternal(def, body, krokNetBody);
        Plugin.Log.LogInfo($"[NpcController] NPC created successfully. Total instances: {_instances.Count}");
        return ctrl;
    }

    public static void DestroyAll()
    {
        for (var i = _instances.Count - 1; i >= 0; i--)
            _instances[i].DestroyNpc();
        _instances.Clear();
    }

    public static bool IsNpcBody(Body body) => body != null && body.GetComponent<NpcController>() != null;

    private static Body? GetPlayerBody() => PlayerCamera.main != null ? PlayerCamera.main.body : null;

    // ─── 实例 ───
    public NpcDefinition Definition { get; private set; } = null!;
    public Body Body { get; private set; } = null!;
    public NpcBehaviorBase? Behavior { get; private set; }
    public bool IsAlive => Body != null && Body.alive;
    private object? _krokNetBody;
    private bool _deadHandled;
    private float _cleanupTimer;
    private const float CorpseCleanupDelay = 30f;

    internal void InitInternal(NpcDefinition def, Body body, object? krokNetBody)
    {
        Definition = def;
        Body = body;
        _krokNetBody = krokNetBody;
        ResetBodyState();
        var player = GetPlayerBody();
        Behavior = NpcBehaviorFactory.Create(def, body, player);
        var spawn = (Vector2)body.transform.position;
        if (def.Behavior == NpcBehaviorType.Patrol)
            Behavior.SetPathPoints(GeneratePatrolPath(spawn, 5));
        else
            Behavior.SetAnchor(spawn, def.DetectionRange);
        _instances.Add(this);
    }

    private void ResetBodyState()
    {
        Body.moveDir = Vector2.zero;
        Body.crouching = false;
        Body.maxSpeed = Definition.MoveSpeed;
        Body.brainHealth = 100f;
        Body.bloodVolume = 100f;
        Body.bloodOxygen = 100f;
        Body.heartRate = 70f;
        Body.stamina = 100f;
        Body.hunger = 80f;
        Body.thirst = 80f;
        Body.energy = 100f;
        Body.temperature = 37f;
        Body.happiness = 0f;
        Body.adrenaline = 0f;
        Body.sicknessAmount = 0f;
        Body.targetLookPos = (Vector2)Body.transform.position + Vector2.right * 10f;
    }

    private void Update()
    {
        if (Body == null) { _instances.Remove(this); return; }
        if (!Body.alive && !_deadHandled) { OnNpcDeath(); _deadHandled = true; }
        if (Behavior != null && Body.alive && Body.conscious)
            Behavior.Tick(Time.deltaTime);
        if (_deadHandled)
        {
            _cleanupTimer += Time.deltaTime;
            if (_cleanupTimer > CorpseCleanupDelay) DestroyNpc();
        }
    }

    private void OnNpcDeath()
    {
        Plugin.Log.LogInfo($"NPC {Definition.Key} died at {Body.transform.position}");
        var p = GetPlayerBody();
        if (p != null && Vector2.Distance(Body.transform.position, p.transform.position) < 32f)
            p.skills.AddExp(1, Definition.MaxHealth / 100f);
    }

    public void DestroyNpc()
    {
        _instances.Remove(this);
        if (_krokNetBody != null && _krokDestroyNpc != null)
        {
            try { _krokDestroyNpc.Invoke(null, new[] { _krokNetBody }); return; }
            catch { }
        }
        var parent = transform.parent;
        if (parent != null) Destroy(parent.gameObject);
        else Destroy(gameObject);
    }

    private void OnDestroy() { _instances.Remove(this); }

    private static List<Vector2> GeneratePatrolPath(Vector2 center, int count)
    {
        var pts = new List<Vector2>(count);
        for (var i = 0; i < count; i++)
        {
            var a = (float)i / count * Mathf.PI * 2f;
            var r = UnityEngine.Random.Range(8f, 15f);
            pts.Add(center + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r));
        }
        return pts;
    }
}
