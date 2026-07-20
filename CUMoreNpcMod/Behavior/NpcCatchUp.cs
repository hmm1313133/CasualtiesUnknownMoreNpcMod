using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 伙伴分级追赶与离屏传送（NPC_REDESIGN §5.6）。
///
/// 距离带：5-20 正常跟随 / 20-45 冲刺 ×1.6（GetSpeedMultiplier） / &gt;45 传送评估。
///
/// 传送 6 条件（全部满足才触发，先跑后传不穿帮）：
/// ① 距离 &gt; 45（滞回，传送后自然重置）
/// ② NPC 不在玩家视野：视口外（viewport 外扩 10%）或 玩家↔NPC 无 LOS
/// ③ 非战斗状态（由调用方保证：仅 Follow/Idle 状态调用本类）
/// ④ NPC 可移动：IsMobile = conscious && standing && shock&lt;=10 && legSpeedMult&gt;0.01
///    （与 Body.cs:3005 ragdoll 条件、:1938 起身条件同源；昏迷/倒地/休克/断腿不传送，
///     不满足时放弃本次，1s 后重试，状态恢复后自然可传）
/// ⑤ 距上次尝试 ≥3s（无玩法冷却，仅摊薄采样开销）
/// ⑥ 玩家存活且意识清醒
///
/// 落点：玩家周围 10-16 格圆环 12 候选，过滤：可站立 + 落点离屏（视口外且无 LOS）
/// + 无危害（TileCache.GetGroundHazard:147 / GetLiquid:140）+ RegionGraph 连通
/// （IsRegionReachable，空气不连通=物理隔绝=必然不可达）+ OverlapBox 防嵌墙
/// （与 IsCorrectionTargetFree 同式，NpcPathfinder.cs:2449）；偏好玩家移动方向侧后方。
/// 全失败 1s 后重试。
///
/// 传送后：velocity 清零、朝向玩家、ResetPathState（ForceRepath+清不可达/卡住计数）、
/// 0.8s 后喘气台词。已知简化：玩家被攻击时落点放宽 16-22 格的边界规则未实现（恒用 10-16）。
/// </summary>
public sealed class NpcCatchUp
{
    private const float SprintMinDist = 20f;
    private const float TeleportDist = 45f;
    private const float TeleportMinInterval = 3f;
    private const float FailRetryInterval = 1f;
    private const int SampleCount = 12;
    private const float RingMin = 10f;
    private const float RingMax = 16f;
    private const float PantDelay = 0.8f;

    // 碰撞盒（与 IsCorrectionTargetFree 同源：origColSize=(1.60,5.00) edgeRadius=0.1）
    private static readonly Vector2 ColSize = new(1.6f, 5.0f);
    private static readonly Vector2 ColOffset = new(0f, 2.5f);

    private readonly Body _npcBody;
    private readonly NpcBehaviorBase _behavior;
    private readonly NpcDialogueHandler _dialogue;

    private float _teleportCooldown;   // ⑤ 最小间隔（兼失败重试节流）
    private float _pantTimer = -1f;    // 传送后喘气台词延迟
    private float _barkCooldown;       // 冲刺台词节流

    /// <summary>
    /// NPC 是否可自主移动（§5.6 条件④）。判定字段与原生 ragdoll/起身条件同源：
    /// conscious（consciousness&gt;30）、standing（非倒地 ragdoll）、shock&lt;=10（原生起身
    /// 门控之一）、legSpeedMult&gt;0.01（双腿 totalForce 归零时 legSpeedMult=0）。
    /// </summary>
    public static bool IsMobile(Body b)
        => b.conscious && b.standing && b.shock <= 10f && b.legSpeedMult > 0.01f;

    public NpcCatchUp(Body npcBody, NpcBehaviorBase behavior, NpcDialogueHandler dialogue)
    {
        _npcBody = npcBody;
        _behavior = behavior;
        _dialogue = dialogue;
    }

    /// <summary>距离带冲刺倍率：20-45 格 ×1.6（§5.6 第一级），其余 1。</summary>
    public float GetSpeedMultiplier(float distToPlayer)
        => distToPlayer is >= SprintMinDist and <= TeleportDist ? 1.6f : 1f;

    /// <summary>每帧调用（仅 Companion Follow/Idle 状态、非待命时）。</summary>
    public void Tick(float dt, Body player)
    {
        // 传送后喘气台词（延迟 0.8s 更自然）
        if (_pantTimer >= 0f)
        {
            _pantTimer -= dt;
            if (_pantTimer < 0f) _dialogue.OnEvent("pant");
        }
        if (_teleportCooldown > 0f) _teleportCooldown -= dt;
        if (_barkCooldown > 0f) _barkCooldown -= dt;

        var npcPos = (Vector2)_npcBody.transform.position;
        var playerPos = (Vector2)player.transform.position;
        var dist = Vector2.Distance(npcPos, playerPos);

        // 冲刺台词（20-45 格带内，概率+节流）
        if (dist is >= SprintMinDist and <= TeleportDist && _barkCooldown <= 0f
            && UnityEngine.Random.value < dt * 0.15f)
        {
            _barkCooldown = 20f;
            _dialogue.OnEvent("catchup");
        }

        // ── 传送 6 条件 ──
        if (dist <= TeleportDist) return;                                   // ①
        if (IsVisibleToPlayer(npcPos, playerPos)) return;                   // ②
        if (!IsMobile(_npcBody)) { _teleportCooldown = FailRetryInterval; return; } // ④
        if (_teleportCooldown > 0f) return;                                 // ⑤
        if (!player.alive || !player.conscious) return;                     // ⑥

        _teleportCooldown = TeleportMinInterval;
        TryTeleport(playerPos, player);
    }

    /// <summary>
    /// 玩家是否"看得见"NPC：视口内（外扩 10%）且 玩家↔NPC 有 LOS。
    /// 隔着厚墙算看不见（允许传）；Camera.main 缺失时视为看不见。
    /// </summary>
    private static bool IsVisibleToPlayer(Vector2 npcPos, Vector2 playerPos)
    {
        var cam = Camera.main;
        if (cam != null)
        {
            var vp = cam.WorldToViewportPoint(npcPos);
            var inViewport = vp.z > 0f && vp.x is >= -0.1f and <= 1.1f && vp.y is >= -0.1f and <= 1.1f;
            if (inViewport && NpcPathfinder.HasLineOfSight(playerPos, npcPos))
                return true;
        }
        return false;
    }

    /// <summary>落点是否离屏（比②更严格：视口外 且 无 LOS，§5.6 落点规则）。</summary>
    private static bool IsOffScreen(Vector2 pos, Vector2 playerPos)
    {
        var cam = Camera.main;
        if (cam != null)
        {
            var vp = cam.WorldToViewportPoint(pos);
            var inViewport = vp.z > 0f && vp.x is >= -0.1f and <= 1.1f && vp.y is >= -0.1f and <= 1.1f;
            if (inViewport) return false;
        }
        return !NpcPathfinder.HasLineOfSight(playerPos, pos);
    }

    /// <summary>传送目的地整个身体盒无 Ground 碰撞（与 IsCorrectionTargetFree 同式，收缩 10%）。</summary>
    private static bool IsLandingBoxFree(Vector2 pos)
    {
        var size = ColSize * 0.9f;
        return Physics2D.OverlapBox(pos + ColOffset, size, 0f, NpcPathfinder.GroundMask) == null;
    }

    private void TryTeleport(Vector2 playerPos, Body player)
    {
        // 玩家移动方向（偏好落点在侧后方=来路方向，增强"一路跑来"观感）
        var playerMove = player.rb != null ? (Vector2)player.rb.velocity : Vector2.zero;
        var preferDir = playerMove.sqrMagnitude > 0.5f ? -playerMove.normalized : Vector2.zero;

        var playerBlock = NpcPathfinder.WorldToBlockPos(playerPos);

        Vector2? best = null;
        var bestScore = float.MinValue;

        for (var i = 0; i < SampleCount; i++)
        {
            var angle = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
            var radius = UnityEngine.Random.Range(RingMin, RingMax);
            var candidate = playerPos + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;

            // 可站立
            if (!NpcPathfinder.TryFindStandableNear(candidate, 3, out var standable)) continue;

            // 落点离屏
            if (!IsOffScreen(standable, playerPos)) continue;

            // 非危害：脚下地面无毒/非冰 + 站格无液体
            var block = NpcPathfinder.WorldToBlockPos(standable);
            if (NpcPathfinder.GetGroundHazard(block.x, block.y - 1) != 0) continue;
            if (NpcPathfinder.GetLiquid(block.x, block.y) != 0) continue;

            // 区域连通（空气不连通=物理隔绝=必然不可达）
            if (!NpcPathfinder.IsRegionReachable(block, playerBlock)) continue;

            // 防嵌墙
            if (!IsLandingBoxFree(standable)) continue;

            // 评分：偏好玩家移动方向侧后方
            var toLanding = (standable - playerPos).normalized;
            var score = preferDir != Vector2.zero ? Vector2.Dot(toLanding, preferDir) : 0f;
            if (score > bestScore)
            {
                bestScore = score;
                best = standable;
            }
        }

        if (best == null)
        {
            _teleportCooldown = FailRetryInterval; // 全失败 1s 重试（玩家停下后自然可传）
            return;
        }

        // ── 传送后处理（§5.6） ──
        _npcBody.transform.position = new Vector3(best.Value.x, best.Value.y, _npcBody.transform.position.z);
        if (_npcBody.rb != null) _npcBody.rb.velocity = Vector2.zero;
        _behavior.FaceTowards(playerPos);
        _behavior.ResetPathState(); // ForceRepath + 清不可达/卡住计数
        _pantTimer = PantDelay;
    }
}
