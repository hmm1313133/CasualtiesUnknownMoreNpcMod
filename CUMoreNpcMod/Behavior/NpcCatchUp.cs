using System.Collections.Generic;
using CUMoreNpcMod.Ecology;
using UnityEngine;

namespace CUMoreNpcMod.Behavior;

/// <summary>
/// 伙伴分级追赶与离屏传送（NPC_REDESIGN §5.6）。
///
/// 距离带：5-20 正常跟随 / &gt;20 冲刺 ×1.6（GetSpeedMultiplier） / &gt;60 持续离屏才评估传送。
///
/// 普通传送条件（全部满足才触发，优先正常追赶）：
/// ① 距离持续 &gt; 60，回到 48 内完全重置确认
/// ② NPC 连续 6 秒不在玩家视野：视口外（viewport 外扩 10%）或 玩家↔NPC 无 LOS
/// ③ 确认期内没有通过正常奔跑追回至少 6 格
/// ④ 非战斗状态（由调用方保证：仅 Follow/Idle 状态调用本类）
/// ⑤ NPC 可移动：IsMobile = conscious && standing && shock&lt;=10 && legSpeedMult&gt;0.01
///    （与 Body.cs:3005 ragdoll 条件、:1938 起身条件同源；昏迷/倒地/休克/断腿不传送，
///     状态恢复后自然可重新确认）
/// ⑥ 距上次成功评估 ≥30s；落点失败后 3s 再试
/// ⑦ 玩家存活且意识清醒
///
/// 落点：两轮采样——第1轮真离屏环（视口对角线+2~8格，要求视口外，开阔环境首选，
/// 从屏幕外跑进来不穿帮）；第2轮近环10-16格（要求厚墙≥2格遮挡：双向射线测遮挡厚度，
/// 1格薄地板/薄墙不算隐藏，杜绝"穿地板传到玩家正下方/贴脸蹦出"；高差≤8格）。
/// 过滤：可站立 + 隐藏 + 无危害（TileCache.GetGroundHazard / GetLiquid）
/// + RegionGraph 连通（IsRegionReachable，空气不连通=物理隔绝=必然不可达）
/// + OverlapBox 防嵌墙（与 IsCorrectionTargetFree 同式，NpcPathfinder.cs:2449）；
/// 锁定伙伴进入远距离状态时所在的一侧，禁止跨侧出现。全失败 3s 后重试。
/// （旧版近环"视口外或无LOS"过松：1格薄地板即判隐藏 → 传到玩家附近/正下方穿帮；
///   更旧版"视口外且无LOS"过严 → 近环全灭恒不触发；现按轮次分离两种隐藏语义。）
///
/// 传送后：velocity 清零、朝向玩家、ResetPathState（ForceRepath+清不可达/卡住计数）、
/// 0.8s 后喘气台词。已知简化：玩家被攻击时落点放宽 16-22 格的边界规则未实现（恒用 10-16）。
/// </summary>
public sealed class NpcCatchUp
{
    private const float SprintMinDist = 20f;
    private const float TeleportDist = 60f;
    private const float TeleportResetDist = 48f;
    private const float TeleportConfirmTime = 6f;
    private const float MeaningfulCatchUp = 6f;
    private const float TeleportMinInterval = 15f;
    private const float FailRetryInterval = 3f;
    private const int SampleCount = 24;   // v5.6: 12 -> 24。候选是"水平rMin~rMax × 垂直±maxDy"的
                                          // 矩形带内随机点，命中可站立位置本就稀疏；日志实证
                                          // rejStand 常达 8~12/12（整轮零命中），加密采样是廉价提升。
    private const int MaxSameSideFails = 3;   // v5.6: 同侧连续失败次数上限，超过则换侧（见 EvaluateTeleport）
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
    private float _farHiddenTimer;
    private float _farStartDistance;
    private float _lockedApproachSide;
    private float _lockedApproachHeight;
    private int _sameSideFailCount;    // v5.6: 同侧连续落点搜索失败次数，达 MaxSameSideFails 后换侧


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

    /// <summary>距离超过 20 格持续冲刺，优先通过正常移动追上玩家。</summary>
    public float GetSpeedMultiplier(float distToPlayer)
        => distToPlayer >= SprintMinDist ? 1.6f : 1f;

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

        // 只有持续远离且不可见、正常追赶又没有明显进展时，才允许普通传送。
        if (dist <= TeleportResetDist)
        {
            ResetFarConfirmation();
            return;
        }
        if (dist <= TeleportDist || !IsHiddenFromPlayer(npcPos, playerPos) ||
            !IsMobile(_npcBody) || !player.alive || !player.conscious)
        {
            ResetFarConfirmation();
            return;
        }

        if (_farHiddenTimer <= 0f)
        {
            _farStartDistance = dist;
            var sideDelta = npcPos.x - playerPos.x;
            _lockedApproachSide = Mathf.Abs(sideDelta) > 1f ? Mathf.Sign(sideDelta) : 0f;
            _lockedApproachHeight = npcPos.y;
        }
        _farHiddenTimer += dt;

        // 已靠正常奔跑追回明显距离时重新观察，不奖励正在成功的追赶以一次传送。
        if (_farStartDistance - dist >= MeaningfulCatchUp)
        {
            ResetFarConfirmation();
            return;
        }
        if (_farHiddenTimer < TeleportConfirmTime || _teleportCooldown > 0f) return;

        DebugTools.NpcDbg.Log($"[CatchUp] teleport eval after {_farHiddenTimer:F1}s hidden: npc={npcPos} player={playerPos} dist={dist:F1} side={_lockedApproachSide:F0}");
        _teleportCooldown = TeleportMinInterval;
        TryTeleport(playerPos, player, _lockedApproachSide);
        ResetFarConfirmation();
    }

    private void ResetFarConfirmation()
    {
        _farHiddenTimer = 0f;
        _farStartDistance = 0f;
        _lockedApproachSide = 0f;
        _lockedApproachHeight = 0f;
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
        var hiddenCandidates = new List<(Vector2 pos, float dist)>();
        var visibleCandidates = new List<(Vector2 pos, float dist)>();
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
                !IsLandingBoxFree(standable) ||
                !NpcPathfinder.IsRegionReachable(block, playerBlock))
                continue;
            // v5.7: 紧急救援优先离屏/无 LOS 落点；若整片地形找不到隐藏点，
            // 允许在玩家濒死时使用可见落点作为救援例外（日志会标记 visible=true）。
            var hidden = IsHiddenFromPlayer(standable, playerPos);
            (hidden ? hiddenCandidates : visibleCandidates).Add((standable, distance));
        }

        if (hiddenCandidates.Count == 0 && visibleCandidates.Count == 0)
        {
            _emergencyTeleportCooldown = EmergencyTeleportCooldown;
            return false;
        }

        foreach (var (list, hidden) in new[] { (hiddenCandidates, true), (visibleCandidates, false) })
        {
            list.Sort((x, y) => x.dist.CompareTo(y.dist));
            var limit = Mathf.Min(list.Count, 8);
            for (var i = 0; i < limit; i++)
            {
                var (landing, dist) = list[i];
                if (!HasApproachPath(landing, playerPos, out var budgetLimited))
                {
                    if (budgetLimited)
                    {
                        _emergencyTeleportCooldown = 0.1f;
                        return false;
                    }
                    DebugTools.NpcDbg.Log($"[CatchUp] emergency candidate rejected reason=NO_EXECUTABLE_PATH landing={landing}");
                    continue;
                }

                _emergencyTeleportCooldown = EmergencyTeleportCooldown;
                var from = (Vector2)_npcBody.transform.position;
                _npcBody.transform.position = new Vector3(landing.x, landing.y, _npcBody.transform.position.z);
                if (_npcBody.rb != null) _npcBody.rb.velocity = Vector2.zero;
                _behavior.FaceTowards(playerPos);
                _behavior.ResetPathState();
                DebugTools.NpcDbg.Log($"[CatchUp] EMERGENCY RESCUE {from} -> {landing} (dist={dist:F1}, hidden={hidden})");
                return true;
            }
        }

        _emergencyTeleportCooldown = EmergencyTeleportCooldown;
        return false;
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
        return cam != null && ObservationService.IsOffScreen(pos, cam);
    }

    /// <summary>
    /// 厚墙遮挡判定：双向射线测玩家↔该点连线上实心段的近似厚度，≥2 格才算真正隐藏。
    /// 正向射线得玩家侧遮挡起点，反向射线得落点侧遮挡终点，中间夹的实心段即厚度——
    /// 1 格薄地板/薄墙不满足，杜绝"穿地板传到玩家正下方"式穿帮（tilemap 是复合碰撞体，
    /// 无法用碰撞体计数测厚度，双向射线是对复合碰撞体唯一可靠的近似）。
    /// </summary>
    private static bool IsThickWallHidden(Vector2 from, Vector2 to) =>
        ObservationService.IsThickWallHidden(from, to);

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

    private bool HasApproachPath(Vector2 landing, Vector2 playerPos, out bool budgetLimited)
    {
        budgetLimited = false;
        var offsets = new[] { Vector2.zero, Vector2.left * 2f, Vector2.right * 2f };
        foreach (var offset in offsets)
        {
            if (!NpcPathfinder.TryFindStandableNear(playerPos + offset, 3, out var approach)) continue;
            if (HasDirectionalPath(landing, approach, out var limited))
            {
                DebugTools.NpcDbg.Log($"[CatchUp] executable landing={landing} approach={approach}");
                return true;
            }
            if (limited)
            {
                budgetLimited = true;
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// v5.7: 方向性多段路径校验。落点到玩家的距离可能超过局部图 30 格半径，
    /// FindPath 会先返回“到 relay 的部分路径”；旧 HasCompletePath 会把这种长路线
    /// 直接判失败（离屏传送落点常在 30 格外），这里沿 relay 继续搜索，最多 4 段。
    /// </summary>
    private bool HasDirectionalPath(Vector2 from, Vector2 to, out bool budgetLimited)
    {
        budgetLimited = false;
        var current = from;
        var seen = new HashSet<Vector2Int>();
        for (var segment = 0; segment < 4; segment++)
        {
            var path = NpcPathfinder.FindPath(current, to, _npcBody);
            if (NpcPathfinder.LastFindPathBudgetLimited)
            {
                budgetLimited = true;
                return false;
            }
            if (path.Count == 0) return false;

            var end = path[path.Count - 1];
            // 完整路径也要校验实际终点：目标块被投影到 5 格外时，末点不是请求坐标。
            if (NpcPathfinder.LastFindPathReachedGoal)
                return Vector2.Distance(end.Position, to) <= 3f;
            if (Vector2.Distance(end.Position, current) < 1f) return false;
            if (!seen.Add(end.ToBlock)) return false;
            current = end.Position;
        }
        return false;
    }

    private void TryTeleport(Vector2 playerPos, Body player, float lockedSide)
    {
        // 落点必须保持伙伴原本相对玩家的来向；玩家瞬时转向不能让伙伴跨侧出现。
        var playerMove = player.rb != null ? (Vector2)player.rb.velocity : Vector2.zero;
        var movementSide = playerMove.sqrMagnitude > 0.5f ? -Mathf.Sign(playerMove.x) : 0f;
        var approachSide = lockedSide != 0f ? lockedSide : movementSide;
        if (approachSide == 0f) approachSide = -1f;
        var preferDir = new Vector2(approachSide, 0f);

        var playerBlock = NpcPathfinder.BodyCenterToStandableBlock(playerPos);

        // v5.7: 先收集通过基础过滤的候选，再对得分最高的若干个做方向性路径校验。
        // 旧版只保存最高分的一个，路径不可执行时整轮直接放弃（或干脆不校验）。
        var candidates = new List<(Vector2 pos, float score, int round)>();

        // 两轮采样：第1轮真离屏环（视口对角线+2~8格，开阔环境首选——从屏幕外跑进来）；
        // 全失败则第2轮近环10-16格（要求厚墙≥2格遮挡，地下洞穴环境兜底）。
        for (var round = 0; round < 2; round++)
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
                var side = approachSide;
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

                // 先做廉价防嵌墙检查，再做可能触发分块初始化的区域连通查询。
                if (!IsLandingBoxFree(standable)) { rejBox++; continue; }
                if (!NpcPathfinder.IsRegionReachable(block, playerBlock)) { rejRegion++; continue; }

                // 评分：保持原来一侧，并尽量沿伙伴掉队前所在高度从原路追入。
                var toLanding = (standable - playerPos).normalized;
                var directionScore = Vector2.Dot(toLanding, preferDir) * 4f;
                var routeHeightPenalty = Mathf.Abs(standable.y - _lockedApproachHeight) * 0.12f;
                var playerHeightPenalty = Mathf.Abs(standable.y - playerPos.y) * 0.08f;
                var score = directionScore - routeHeightPenalty - playerHeightPenalty;
                candidates.Add((standable, score, round));
            }

            DebugTools.NpcDbg.Log($"[CatchUp] round{round} r={rMin:F0}-{rMax:F0} rejects: stand={rejStand} dy={rejDy} hidden={rejHidden} hazard={rejHazard} region={rejRegion} box={rejBox} accept={candidates.Count}");
        }

        if (candidates.Count == 0)
        {
            FailTeleportSearch();
            return;
        }

        // 离屏轮优先于近环；同一轮内按方向/高度得分排序。
        candidates.Sort((x, y) => x.round != y.round
            ? x.round.CompareTo(y.round)
            : y.score.CompareTo(x.score));
        var limit = Mathf.Min(candidates.Count, 16);
        for (var i = 0; i < limit; i++)
        {
            var landing = candidates[i].pos;
            if (!HasApproachPath(landing, playerPos, out var budgetLimited))
            {
                if (budgetLimited)
                {
                    // 本帧寻路预算用完：不要判定失败，也不要消耗 15s 冷却，稍后重试。
                    _teleportCooldown = 0.25f;
                    return;
                }
                DebugTools.NpcDbg.Log($"[CatchUp] candidate rejected reason=NO_EXECUTABLE_PATH landing={landing}");
                continue;
            }

            _sameSideFailCount = 0;
            var from = (Vector2)_npcBody.transform.position;
            _npcBody.transform.position = new Vector3(landing.x, landing.y, _npcBody.transform.position.z);
            if (_npcBody.rb != null) _npcBody.rb.velocity = Vector2.zero;
            _behavior.FaceTowards(playerPos);
            _behavior.ResetPathState(); // ForceRepath + 清不可达/卡住计数
            _pantTimer = PantDelay;
            DebugTools.NpcDbg.Log($"[CatchUp] TELEPORT {from} -> {landing} (distToPlayer={Vector2.Distance(landing, playerPos):F1}, dy={landing.y - playerPos.y:F1}, offscreen={IsOffScreen(landing)})");
            return;
        }

        FailTeleportSearch();
    }

    private void FailTeleportSearch()
    {
        _teleportCooldown = FailRetryInterval; // 全失败 3s 重试（玩家停下后自然可传）
        // v5.6: 同侧连续失败则换侧。approachSide 锁定的初衷是防"从墙里钻出来"的穿帮，
        // 但若该侧整片地形不可用（深层岩层/虚空），锁定会让普通传送永远失败——日志实证
        // side=-1 连续三轮 eval 全部 best=none（rejStand 高达 8~12/12，该带无任何落脚点）。
        if (++_sameSideFailCount >= MaxSameSideFails)
        {
            _sameSideFailCount = 0;
            _lockedApproachSide = _lockedApproachSide == 0f ? 1f : -_lockedApproachSide;
            DebugTools.NpcDbg.Log($"[CatchUp] side locked exhausted, flip to {_lockedApproachSide:F0}");
        }
    }
}
