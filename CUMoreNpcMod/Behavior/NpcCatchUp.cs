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
/// 落点：两轮采样——第1轮真离屏环（视口对角线+2~8格，要求视口外，开阔环境首选，
/// 从屏幕外跑进来不穿帮）；第2轮近环10-16格（要求厚墙≥2格遮挡：双向射线测遮挡厚度，
/// 1格薄地板/薄墙不算隐藏，杜绝"穿地板传到玩家正下方/贴脸蹦出"；高差≤8格）。
/// 过滤：可站立 + 隐藏 + 无危害（TileCache.GetGroundHazard / GetLiquid）
/// + RegionGraph 连通（IsRegionReachable，空气不连通=物理隔绝=必然不可达）
/// + OverlapBox 防嵌墙（与 IsCorrectionTargetFree 同式，NpcPathfinder.cs:2449）；
/// 偏好玩家移动方向侧后方。全失败 1s 后重试。
/// （旧版近环"视口外或无LOS"过松：1格薄地板即判隐藏 → 传到玩家附近/正下方穿帮；
///   更旧版"视口外且无LOS"过严 → 近环全灭恒不触发；现按轮次分离两种隐藏语义。）
///
/// 传送后：velocity 清零、朝向玩家、ResetPathState（ForceRepath+清不可达/卡住计数）、
/// 0.8s 后喘气台词。已知简化：玩家被攻击时落点放宽 16-22 格的边界规则未实现（恒用 10-16）。
/// </summary>
public sealed class NpcCatchUp
{
    private const float SprintMinDist = 20f;
    private const float TeleportDist = 45f;
    private const float TeleportMinInterval = 8f;   // 两次传送最小间隔（3s 太短会演变成"靠传送赶路"）
    private const float FailRetryInterval = 1f;
    private const int SampleCount = 12;
    private const float RingMin = 10f;
    private const float RingMax = 16f;
    private const float PantDelay = 0.8f;
    private const float EmergencyTeleportMinDist = 20f;
    private const float EmergencyTeleportCooldown = 30f;
    private const float EmergencyRingMin = 3f;
    private const float EmergencyRingMax = 7f;


    // 碰撞盒（与 IsCorrectionTargetFree 同源：origColSize=(1.60,5.00) edgeRadius=0.1）
    // 枢轴约定：transform.position = 碰撞体中心，offset=0（腿部在中心下方2.5，不可偏移+2.5，否则落点腿埋地里）
    private static readonly Vector2 ColSize = new(1.6f, 5.0f);
    private static readonly Vector2 ColOffset = Vector2.zero;

    private readonly Body _npcBody;
    private readonly NpcBehaviorBase _behavior;
    private readonly NpcDialogueHandler _dialogue;

    private float _teleportCooldown;   // ⑤ 最小间隔（兼失败重试节流）
    private float _pantTimer = -1f;    // 传送后喘气台词延迟
    private float _barkCooldown;       // 冲刺台词节流
    private float _emergencyTeleportCooldown;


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

    public void TickEmergencyCooldown(float dt)
    {
        if (_emergencyTeleportCooldown > 0f) _emergencyTeleportCooldown -= dt;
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
        if (!IsHiddenFromPlayer(npcPos, playerPos))                         // ②
        {
            DebugTools.NpcDbg.LogThrottled("catchup_gate", 2f,
                $"[CatchUp] gate2 blocked: NPC visible at {npcPos}, dist={dist:F1}");
            return;
        }
        if (!IsMobile(_npcBody))                                            // ④
        {
            DebugTools.NpcDbg.LogThrottled("catchup_gate", 2f,
                $"[CatchUp] gate4 blocked: not mobile (conscious={_npcBody.conscious} standing={_npcBody.standing} shock={_npcBody.shock:F1} legMult={_npcBody.legSpeedMult:F2})");
            _teleportCooldown = FailRetryInterval;
            return;
        }
        if (_teleportCooldown > 0f) return;                                 // ⑤
        if (!player.alive || !player.conscious) return;                     // ⑥

        DebugTools.NpcDbg.Log($"[CatchUp] teleport eval: npc={npcPos} player={playerPos} dist={dist:F1}");
        _teleportCooldown = TeleportMinInterval;
        TryTeleport(playerPos, player);
    }

    /// <summary>
    /// 玩家濒死且伙伴持有适用物资时的有限紧急跃迁。落点始终经过站立、危害、液体、
    /// 区域连通和碰撞盒检查；不会直接传到玩家坐标。
    /// </summary>
    public bool TryEmergencyRescueTeleport(Body player)
    {
        if (!player.alive || !player.isCriticallyDying || !IsMobile(_npcBody) ||
            _emergencyTeleportCooldown > 0f)
            return false;

        var playerPos = (Vector2)player.transform.position;
        if (Vector2.Distance(_npcBody.transform.position, playerPos) <= EmergencyTeleportMinDist)
            return false;

        var playerBlock = NpcPathfinder.BodyCenterToStandableBlock(playerPos);
        Vector2? best = null;
        var bestDist = float.MaxValue;
        for (var i = 0; i < SampleCount * 2; i++)
        {
            var side = i % 2 == 0 ? -1f : 1f;
            var candidate = playerPos + new Vector2(
                side * UnityEngine.Random.Range(EmergencyRingMin, EmergencyRingMax),
                UnityEngine.Random.Range(-3f, 3f));
            if (!NpcPathfinder.TryFindStandableNear(candidate, 3, out var standable)) continue;
            var distance = Vector2.Distance(standable, playerPos);
            if (distance < EmergencyRingMin || distance > EmergencyRingMax + 2f) continue;
            if (Mathf.Abs(standable.y - playerPos.y) > 3f) continue;
            if (standable.y < playerPos.y - 1f) continue;
            var block = NpcPathfinder.BodyCenterToStandableBlock(standable);
            if (NpcPathfinder.GetGroundHazard(block.x, block.y - 1) != 0 ||
                NpcPathfinder.GetLiquid(block.x, block.y) != 0 ||
                !NpcPathfinder.IsRegionReachable(block, playerBlock) ||
                !IsLandingBoxFree(standable))
                continue;
            if (distance < bestDist)
            {
                bestDist = distance;
                best = standable;
            }
        }

        if (best == null)
        {
            _emergencyTeleportCooldown = EmergencyTeleportCooldown;
            return false;
        }
        if (!HasApproachPath(best.Value, playerPos))
        {
            _emergencyTeleportCooldown = NpcPathfinder.LastFindPathBudgetLimited
                ? 0.1f
                : EmergencyTeleportCooldown;
            DebugTools.NpcDbg.Log($"[CatchUp] emergency candidate rejected reason=NO_EXECUTABLE_PATH landing={best.Value}");
            return false;
        }
        _emergencyTeleportCooldown = EmergencyTeleportCooldown;

        var from = (Vector2)_npcBody.transform.position;
        _npcBody.transform.position = new Vector3(best.Value.x, best.Value.y, _npcBody.transform.position.z);
        if (_npcBody.rb != null) _npcBody.rb.velocity = Vector2.zero;
        _behavior.FaceTowards(playerPos);
        _behavior.ResetPathState();
        DebugTools.NpcDbg.Log($"[CatchUp] EMERGENCY RESCUE {from} -> {best.Value} (dist={bestDist:F1})");
        return true;
    }

    /// <summary>
    /// 条件②（NPC 自身是否被玩家看见）专用：视口外（外扩 10%）或 无 LOS。
    /// 距玩家 45+ 格才评估传送，薄墙遮挡即可视为未被注视（传送发生在远处，穿帮无感）。
    /// 落点过滤不用此判定——落点在玩家 10-16 格近旁，薄墙"隐藏"会穿帮。
    /// </summary>
    private static bool IsHiddenFromPlayer(Vector2 pos, Vector2 playerPos)
    {
        if (IsOffScreen(pos)) return true;
        return !NpcPathfinder.HasLineOfSight(playerPos, pos);
    }

    /// <summary>该点是否在玩家视口外（外扩 10%）。Camera.main 缺失时按"非离屏"处理。</summary>
    private static bool IsOffScreen(Vector2 pos)
    {
        var cam = Camera.main;
        if (cam == null) return false;
        var vp = cam.WorldToViewportPoint(pos);
        return !(vp.z > 0f && vp.x is >= -0.1f and <= 1.1f && vp.y is >= -0.1f and <= 1.1f);
    }

    /// <summary>
    /// 厚墙遮挡判定：双向射线测玩家↔该点连线上实心段的近似厚度，≥2 格才算真正隐藏。
    /// 正向射线得玩家侧遮挡起点，反向射线得落点侧遮挡终点，中间夹的实心段即厚度——
    /// 1 格薄地板/薄墙不满足，杜绝"穿地板传到玩家正下方"式穿帮（tilemap 是复合碰撞体，
    /// 无法用碰撞体计数测厚度，双向射线是对复合碰撞体唯一可靠的近似）。
    /// </summary>
    private static bool IsThickWallHidden(Vector2 from, Vector2 to)
    {
        var delta = to - from;
        var dist = delta.magnitude;
        if (dist < 0.5f) return false;
        var dir = delta / dist;
        var fwd = Physics2D.Raycast(from, dir, dist, NpcPathfinder.GroundMask);
        if (fwd.collider == null) return false; // 无遮挡=看得见
        var bwd = Physics2D.Raycast(to, -dir, dist, NpcPathfinder.GroundMask);
        var thickness = dist - fwd.distance - (bwd.collider != null ? bwd.distance : 0f);
        return thickness >= 2f;
    }

    /// <summary>
    /// 玩家到视口四角的最大世界距离（开阔地落点须超出此半径才真正离屏）。
    /// Camera.main 缺失时返回近环下限。
    /// </summary>
    private static float OffScreenRadius(Vector2 playerPos)
    {
        var cam = Camera.main;
        if (cam == null) return RingMin;
        var pv = cam.WorldToViewportPoint(playerPos);
        var max = 0f;
        for (var cx = 0; cx <= 1; cx++)
        for (var cy = 0; cy <= 1; cy++)
        {
            var w = cam.ViewportToWorldPoint(new Vector3(cx, cy, pv.z));
            var d = Vector2.Distance(playerPos, w);
            if (d > max) max = d;
        }
        return max;
    }

    /// <summary>传送目的地整个身体盒无 Ground 碰撞（与 IsCorrectionTargetFree 同式，收缩 10%）。</summary>
    private static bool IsLandingBoxFree(Vector2 pos)
    {
        var size = ColSize * 0.9f;
        return Physics2D.OverlapBox(pos + ColOffset, size, 0f, NpcPathfinder.GroundMask) == null;
    }

    private bool HasApproachPath(Vector2 landing, Vector2 playerPos)
    {
        var offsets = new[] { Vector2.zero, Vector2.left * 2f, Vector2.right * 2f };
        foreach (var offset in offsets)
        {
            if (!NpcPathfinder.TryFindStandableNear(playerPos + offset, 3, out var approach)) continue;
            if (NpcPathfinder.HasCompletePath(landing, approach, _npcBody, out var path))
            {
                DebugTools.NpcDbg.Log($"[CatchUp] executable landing={landing} approach={approach} steps={path.Count}");
                return true;
            }
            if (NpcPathfinder.LastFindPathBudgetLimited) return false;
        }
        return false;
    }

    private void TryTeleport(Vector2 playerPos, Body player)
    {
        // 玩家移动方向（偏好落点在侧后方=来路方向，增强"一路跑来"观感）
        var playerMove = player.rb != null ? (Vector2)player.rb.velocity : Vector2.zero;
        var preferDir = playerMove.sqrMagnitude > 0.5f ? -playerMove.normalized : Vector2.zero;

        var playerBlock = NpcPathfinder.BodyCenterToStandableBlock(playerPos);

        Vector2? best = null;
        var bestScore = float.MinValue;

        // 两轮采样：第1轮真离屏环（视口对角线+2~8格，开阔环境首选——从屏幕外跑进来）；
        // 全失败则第2轮近环10-16格（要求厚墙≥2格遮挡，地下洞穴环境兜底）。
        for (var round = 0; round < 2 && best == null; round++)
        {
            float rMin, rMax, maxDy;
            if (round == 0)
            {
                var vr = OffScreenRadius(playerPos);
                DebugTools.NpcDbg.Log($"[CatchUp] round0 offscreen radius={vr:F1}");
                if (vr <= RingMax) continue; // 视口比近环还小（近距变焦），直接走近环
                rMin = vr + 2f;
                rMax = vr + 8f;
                maxDy = 12f;
            }
            else
            {
                rMin = RingMin;
                rMax = RingMax;
                maxDy = 5f; // 近环限高差：杜绝传到玩家正下方/头顶深层洞穴
            }

            // 诊断：各过滤阶段的拒绝计数
            var rejStand = 0; var rejDy = 0; var rejHidden = 0; var rejHazard = 0; var rejRegion = 0; var rejBox = 0;

            for (var i = 0; i < SampleCount; i++)
            {
                // 水平带采样：圆周随机在44格半径配合|dy|<=12会先天淘汰约3/4候选。
                // 传送目标是从视野左右外侧跑入，故独立采样水平距离和受控高差。
                var side = UnityEngine.Random.value < 0.5f ? -1f : 1f;
                if (preferDir != Vector2.zero && Mathf.Abs(preferDir.x) > 0.25f && i < SampleCount / 2)
                    side = Mathf.Sign(preferDir.x);
                var candidate = playerPos + new Vector2(
                    side * UnityEngine.Random.Range(rMin, rMax),
                    UnityEngine.Random.Range(-maxDy, maxDy));

                // 可站立
                if (!NpcPathfinder.TryFindStandableNear(candidate, 3, out var standable)) { rejStand++; continue; }

                // 实际距离下限：standable 修正可能把候选拉回玩家同层近旁（贴脸蹦出）
                if (Vector2.Distance(standable, playerPos) < 12f) { rejDy++; continue; }

                // 高差限制；普通追赶不落到玩家下方错层。确需跨层时由正常寻路完成。
                if (Mathf.Abs(standable.y - playerPos.y) > maxDy || standable.y < playerPos.y - 1f) { rejDy++; continue; }

                // 隐藏：离屏轮要求视口外；近环要求厚墙(≥2格)遮挡
                var hidden = round == 0
                    ? IsOffScreen(standable)
                    : IsThickWallHidden(playerPos, standable);
                if (!hidden) { rejHidden++; continue; }

                // 非危害：脚下地面无毒/非冰 + 站格无液体
                var block = NpcPathfinder.BodyCenterToStandableBlock(standable);
                if (NpcPathfinder.GetGroundHazard(block.x, block.y - 1) != 0) { rejHazard++; continue; }
                if (NpcPathfinder.GetLiquid(block.x, block.y) != 0) { rejHazard++; continue; }

                // 区域连通（空气不连通=物理隔绝=必然不可达）
                if (!NpcPathfinder.IsRegionReachable(block, playerBlock)) { rejRegion++; continue; }

                // 防嵌墙
                if (!IsLandingBoxFree(standable)) { rejBox++; continue; }

                // 评分：偏好玩家移动方向侧后方
                var toLanding = (standable - playerPos).normalized;
                var score = preferDir != Vector2.zero ? Vector2.Dot(toLanding, preferDir) : 0f;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = standable;
                }
            }

            DebugTools.NpcDbg.Log($"[CatchUp] round{round} r={rMin:F0}-{rMax:F0} rejects: stand={rejStand} dy={rejDy} hidden={rejHidden} hazard={rejHazard} region={rejRegion} box={rejBox} best={(best.HasValue ? best.Value.ToString() : "none")}");
        }

        if (best == null)
        {
            _teleportCooldown = FailRetryInterval; // 全失败 1s 重试（玩家停下后自然可传）
            return;
        }
        if (!HasApproachPath(best.Value, playerPos))
        {
            _teleportCooldown = NpcPathfinder.LastFindPathBudgetLimited ? 0.1f : FailRetryInterval;
            DebugTools.NpcDbg.Log($"[CatchUp] candidate rejected reason=NO_EXECUTABLE_PATH landing={best.Value}");
            return;
        }

        // ── 传送后处理（§5.6） ──
        var from = (Vector2)_npcBody.transform.position;
        _npcBody.transform.position = new Vector3(best.Value.x, best.Value.y, _npcBody.transform.position.z);
        if (_npcBody.rb != null) _npcBody.rb.velocity = Vector2.zero;
        _behavior.FaceTowards(playerPos);
        _behavior.ResetPathState(); // ForceRepath + 清不可达/卡住计数
        _pantTimer = PantDelay;
        DebugTools.NpcDbg.Log($"[CatchUp] TELEPORT {from} -> {best.Value} (distToPlayer={Vector2.Distance(best.Value, playerPos):F1}, dy={best.Value.y - playerPos.y:F1}, offscreen={IsOffScreen(best.Value)})");
    }
}
