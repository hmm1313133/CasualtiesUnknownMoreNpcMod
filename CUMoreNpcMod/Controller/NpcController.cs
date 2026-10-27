using System;
using System.Collections.Generic;
using CUMoreNpcMod.Behavior;
using CUMoreNpcMod.Core;
using CUMoreNpcMod.Ecology;
using UnityEngine;

namespace CUMoreNpcMod.Controller;

/// <summary>
/// NPC操作控制器：挂载在每个NPC的Body上，负责AI驱动、生命周期管理。
///
/// 架构变更（v0.3）：
/// - Body创建：通过NpcEntityFactory从干净预制体克隆，不再直接复制玩家实时状态
/// - 原生抑制：仅隔离玩家输入、UI、相机和全局状态副作用
/// - 装备系统：通过NpcEquipment随机分配装备，不再硬编码climbingclaws
/// - 生命状态：Body + Limb 是唯一真相，控制器只观察状态并处理 AI 与死亡业务
/// </summary>
public sealed class NpcController : MonoBehaviour, INpcCommandTarget
{
    // ─── 静态 ───
    private static readonly List<NpcController> _instances = new();
    private static readonly System.Random _appearanceRng = new();
    private const float KillCreditWindow = 15f;

    public static IReadOnlyList<NpcController> Instances => _instances;
    public static int Count => _instances.Count;
    public static int LiveCount => CountByAliveState(true);
    public static int CorpseCount => CountByAliveState(false);

    private static int CountByAliveState(bool alive)
    {
        var count = 0;
        for (var i = 0; i < _instances.Count; i++)
        {
            var npc = _instances[i];
            if (npc != null && npc.IsAlive == alive) count++;
        }
        return count;
    }

    /// <summary>
    /// 创建NPC实例。联机（KrokMP网络运行中）走服务器权威的 NetBody.CreateNewNPC，
    /// 单机走 NpcEntityFactory 干净预制体。仅权威端（单机/服务器）允许调用：
    /// 客户端自行创建会产生 netId 冲突的重复 NPC，直接拒绝。
    /// 无论哪种路径，创建后都会通过CleanBody确保Body状态干净。
    /// </summary>
    public static NpcController? Create(NpcDefinition def, Vector2 pos)
    {
        var depth = 0;
        try { depth = WorldGeneration.world != null ? WorldGeneration.world.biomeDepth + 1 : 0; } catch { }
        return Create(def, pos, NpcSpawnMetadata.CreateLegacy(def.Key, depth, Time.realtimeSinceStartup));
    }

    public static NpcController? Create(NpcDefinition def, Vector2 pos, NpcSpawnMetadata metadata) =>
        Create(def, pos, metadata, null);

    public static NpcController? Create(
        NpcDefinition def,
        Vector2 pos,
        NpcSpawnMetadata metadata,
        NpcCreateOptions? options)
    {
        // 生成权威门控：联机客户端不得生成 NPC
        if (!NpcKrokMpCompat.IsSpawnAuthority())
        {
            Plugin.Log.LogWarning($"[NpcController] Create({def.Key}) rejected: not spawn authority (network client).");
            return null;
        }

        Plugin.Log.LogInfo($"[NpcController] Create({def.Key}) at {pos}");

        // 在实体创建前选定皮肤：KrokMP 路径需要把 skinName 编码进名字通道同步给客户端
        var skinName = options?.SkinName ?? NpcSkinCatalog.PickSkin(def, _appearanceRng);

        Body? body = null;
        object? krokNetBody = null;
        var fromKrokMp = false;

        // 联机会话中走 KrokMP 服务器权威创建（host/专用服务器）。
        // 名字编码 NPC 元数据（CU|key|skinName|显示名）：KrokMP CharSync 会把 bodyname
        // 同步给各客户端（迟加入自动补发），客户端补丁解码后本地重放同一皮肤。
        // 携带既有 CompanionId 重建（快照恢复）时优先编码玩家自定义名。
        if (NpcKrokMpCompat.Available && NpcKrokMpCompat.IsNetworkRunning)
        {
            var initialDisplayName = def.DisplayName;
            if (metadata.CompanionId is Guid existingId
                && CompanionNameStore.TryGet(existingId, out var storedName))
                initialDisplayName = storedName;
            var encodedName = NpcNetNaming.Encode(def.Key, skinName, initialDisplayName);
            Plugin.Log.LogInfo($"[NpcController] KrokMP network active, calling NetBody.CreateNewNPC (name='{encodedName}')...");
            krokNetBody = NpcKrokMpCompat.CreateNetNpc(pos, encodedName);
            body = NpcKrokMpCompat.GetBodyFromNetBody(krokNetBody);
            Plugin.Log.LogInfo($"[NpcController] KrokMP body: {body != null}");
            fromKrokMp = body != null;
        }

        // 联机会话中网络创建失败必须直接失败，禁止创建仅服务端可见的本地幽灵 NPC。
        if (body == null && NpcKrokMpCompat.Available && NpcKrokMpCompat.IsNetworkRunning)
        {
            Plugin.Log.LogError($"[NpcController] Network creation failed for {def.Key}; local fallback is disabled.");
            return null;
        }

        // 单机通过NpcEntityFactory创建（干净预制体克隆）
        if (body == null)
        {
            Plugin.Log.LogInfo("[NpcController] Creating via NpcEntityFactory...");
            body = NpcEntityFactory.CreateBody(pos);
        }

        if (body == null)
        {
            Plugin.Log.LogError("[NpcController] Failed to create Body.");
            return null;
        }

        // ★ KrokMP路径需要额外清理：
        // KrokMP的CHARACTER_PREFAB是"Experiment"的直接克隆（ClientMain._InitializePlayerCharacter中
        // 仅保存铰链状态，无任何状态剥离），保留了玩家全部状态（物品/穿戴/流血/生命体征）。
        // 且_Internal_CreateNetBody在创建后立即SetActive(true)，导致Body.Start()以原始代码运行
        // （NpcMarker尚未添加，Harmony补丁未生效），启动了不需要的协程（LastHappinessUpdater/排便协程）。
        if (fromKrokMp)
        {
            Plugin.Log.LogInfo("[NpcController] KrokMP body needs cleanup: stopping coroutines, adding marker, cleaning state...");
            // 停止Start()启动的协程
            body.StopAllCoroutines();
            // 添加NpcMarker使后续NpcNativeSuppressor补丁生效
            if (body.GetComponent<NpcEntityFactory.NpcMarker>() == null)
                body.gameObject.AddComponent<NpcEntityFactory.NpcMarker>();
            // 清理克隆的玩家状态（物品/穿戴/流血/生命体征）
            NpcEntityFactory.CleanBody(body);
            // KrokMP的CHARACTER_PREFAB同样可能继承克隆时玩家面向左的localScale.x=-1，
            // 与Awake重置的isRight=true矛盾 → 归一化朝向（否则NPC永久镜像朝向、背对玩家攻击）
            NpcEntityFactory.NormalizeFacing(body);
        }

        Plugin.Log.LogInfo($"[NpcController] Adding NpcController to Body '{body.name}', limbs={body.limbs.Length}");
        var ctrl = body.gameObject.AddComponent<NpcController>();
        ctrl.SkinName = skinName;
        ctrl.Metadata = metadata;
        ctrl.InitInternal(def, body, krokNetBody, options);
        Plugin.Log.LogInfo($"[NpcController] NPC created successfully. Total instances: {_instances.Count}");
        return ctrl;
    }

    public static void DestroyAll() => DestroyAll(NpcRemovalReason.WorldReset);

    public static void DestroyAll(NpcRemovalReason reason)
    {
        for (var i = _instances.Count - 1; i >= 0; i--)
        {
            var npc = _instances[i];
            if (EcologyRuntime.Current?.CompanionTransitions.IsCarried(npc) == true)
                continue;
            npc.DestroyNpc(reason);
        }
    }

    public static bool IsNpcBody(Body body) => body != null && (
        body.GetComponent<NpcController>() != null ||
        body.GetComponent<NpcEntityFactory.NpcMarker>() != null);

    private static Body? GetPlayerBody() => PlayerCamera.main != null ? PlayerCamera.main.body : null;

    /// <summary>立即将当前玩家碰撞设置应用到所有在场 NPC。</summary>
    internal static void ApplyPlayerCollisionSetting()
    {
        var player = GetPlayerBody();
        if (player == null || player.col == null) return;

        var collisionEnabled = Plugin.NpcPlayerCollisionEntry?.Value ?? true;
        for (var i = 0; i < _instances.Count; i++)
        {
            var npc = _instances[i];
            if (npc == null || npc.Body == null || npc.Body.col == null) continue;
            Physics2D.IgnoreCollision(player.col, npc.Body.col, !collisionEnabled);
        }
    }

    private void ApplyPlayerCollisionSettingToSelf()
    {
        var player = GetPlayerBody();
        if (player == null || player.col == null || Body == null || Body.col == null) return;
        var collisionEnabled = Plugin.NpcPlayerCollisionEntry?.Value ?? true;
        Physics2D.IgnoreCollision(player.col, Body.col, !collisionEnabled);
    }

    // ─── 实例 ───
    public NpcDefinition Definition { get; private set; } = null!;
    public Body Body { get; private set; } = null!;
    public NpcBehaviorBase? Behavior { get; private set; }
    public NpcSpawnMetadata Metadata { get; private set; } = null!;

    internal void UpdateMetadataForTransition(NpcSpawnMetadata metadata) => Metadata = metadata;

    /// <summary>
    /// 本 NPC 应用的皮肤名（NpcSkinCatalog），null = 默认外观。
    /// 联机下由权威端选定并编码进名字通道，客户端按名本地重放。
    /// </summary>
    public string? SkinName { get; private set; }

    public bool IsAlive => Body != null && Body.alive;
    public string NetworkNpcId => Metadata?.SpawnId.ToString("N") ?? string.Empty;
    public string DisplayName => GetDisplayName();
    public string OwnerPlayerId => Metadata?.OwnerPlayerId ?? string.Empty;
    public bool IsRemote => false;
    public bool IsCompanion => Behavior is CompanionBehavior;
    public bool IsHolding => Behavior is CompanionBehavior companion && companion.IsHolding;
    public Transform TargetTransform => transform;
    public Body? NpcBody => Body;
    public NpcDefinition? DefinitionForCommand => Definition;
    public NpcSpawnMetadata? MetadataForCommand => Metadata;
    NpcDefinition? INpcCommandTarget.Definition => DefinitionForCommand;
    NpcSpawnMetadata? INpcCommandTarget.Metadata => MetadataForCommand;
    public void RequestFollow() { if (Behavior is CompanionBehavior companion) companion.CommandFollow(); }
    public void RequestHold() { if (Behavior is CompanionBehavior companion) companion.CommandHold(); }
    public void RequestRally(Vector3 position) { if (Behavior is CompanionBehavior companion) companion.CommandRally(); }
    public void RequestDismiss() { }
    internal NpcHealthSnapshot Health => NpcHealthState.Capture(Body);

    // ─── 伙伴自定义名（重命名功能） ───

    /// <summary>
    /// 当前显示名：伙伴被玩家取名后优先使用自定义名（CompanionNameStore，按 CompanionId 索引），
    /// 否则回落类型显示名。hover tooltip / 命令菜单标题 / 设置菜单列表 / 联机名字通道共用此出口。
    /// </summary>
    public string GetDisplayName()
    {
        if (Behavior is CompanionBehavior && Metadata?.CompanionId is Guid id
            && CompanionNameStore.TryGet(id, out var custom))
            return custom;
        return Definition.DisplayName;
    }

    /// <summary>
    /// 给伙伴取名/清除自定义名（name 为 null 或清洗后空白时恢复默认名）。仅伙伴有效。
    /// 首次调用时确保归属与 CompanionId 已分配；改名后联机下经 bodyname 通道同步客户端。
    /// </summary>
    public bool RenameCompanion(string? name)
    {
        if (Behavior is not CompanionBehavior || Metadata == null) return false;
        if (!CompanionOwnerResolver.TryAssignNearestOwner(this)) return false;
        Metadata.CompanionId ??= Guid.NewGuid();

        CompanionNameStore.Set(Metadata.CompanionId.Value, name);
        SyncNetworkName();
        Plugin.Log.LogInfo($"[NpcController] Companion {Metadata.CompanionId.Value} renamed to '{GetDisplayName()}'.");
        return true;
    }

    /// <summary>
    /// 联机下把当前显示名重新编码进 KrokMP bodyname 通道（改名后同步给各客户端，
    /// 客户端 NpcKrokMpClientPatches 解码还原显示；KrokMP 缺失/单机/非权威端静默跳过）。
    /// </summary>
    internal void SyncNetworkName()
    {
        try
        {
            if (_krokNetBody == null || NpcKrokMpCompat.BodyNameProperty == null) return;
            if (!NpcKrokMpCompat.IsNetworkRunning || !NpcKrokMpCompat.IsSpawnAuthority()) return;
            var encoded = NpcNetNaming.Encode(Definition.Key, SkinName, GetDisplayName());
            NpcKrokMpCompat.BodyNameProperty.SetValue(_krokNetBody, encoded);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcController] SyncNetworkName failed: {ex.Message}");
        }
    }

    private object? _krokNetBody;
    private bool _wasAlive;
    private bool _deadHandled;
    private int _lastAttackerInstanceId;
    private float _lastHitTime = float.NegativeInfinity;
    private float _cleanupTimer;
    private float _healthSyncTimer;
    private const float CorpseCleanupDelay = 30f;
    private const float HealthSnapshotSyncInterval = 5f;

    // 站立维护
    private float _standRetryTimer;

    internal void InitInternal(NpcDefinition def, Body body, object? krokNetBody, NpcCreateOptions? options)
    {
        Definition = def;
        Body = body;
        _krokNetBody = krokNetBody;

        // 从玩家复制基础移动参数
        CopyMoveParams();

        // 血容量是原生生理输入，只在生成时按目录倍率初始化一次。
        Body.bloodVolume = Mathf.Max(0f, Body.bloodVolume * Definition.BloodVolumeScale);

        // 强制站立
        ForceStand();

        // 应用皮肤（皮肤包缺失/无匹配渲染器时回落默认干净外观）+ 随机对话音色
        if (SkinName != null && !NpcAppearance.Apply(Body, SkinName))
            SkinName = null;
        if (options?.VoiceType is int voiceType)
            Body.charType = voiceType;
        else
            NpcAppearance.RandomizeVoice(Body, _appearanceRng);

        if (options?.Strength is int strength && options.Resistance is int resistance &&
            options.Intelligence is int intelligence && Body.skills != null)
        {
            Body.skills.STR = strength;
            Body.skills.RES = resistance;
            Body.skills.INT = intelligence;
            Body.skills.UpdateExpBoundaries();
            Body.skills.expSTR = Body.skills.minSTR;
            Body.skills.expRES = Body.skills.minRES;
            Body.skills.expINT = Body.skills.minINT;
        }
        else
        {
            NpcSkills.Randomize(Body, def, _appearanceRng);
        }

        if (options?.SkipRandomEquipment != true)
            NpcEquipment.EquipRandom(Body, def);

        // 创建行为系统
        Behavior = NpcBehaviorFactory.Create(def, body);
        var spawn = (Vector2)body.transform.position;
        if (def.Behavior == NpcBehaviorType.Patrol)
            Behavior.SetPathPoints(GeneratePatrolPath(spawn, 5));
        else
            Behavior.SetAnchor(spawn, def.DetectionRange);
        Behavior.OnSpawn();
        _wasAlive = body.alive;
        _instances.Add(this);
        NpcNetworkProtocol.PublishSpawn(this);
        ApplyPlayerCollisionSettingToSelf();
        EcologyEventBus.PublishSpawned(this);
    }

    /// <summary>
    /// 以玩家Body为运动基线，并应用目录速度倍率。
    /// NpcEntityFactory创建的干净模板没有这些运动参数。
    /// v2.3: 全局速度折扣--NPC复制玩家满速后与玩家同速，但NPC永远满速直奔最优路径
    /// （玩家有加减速、迟疑、绕路），体感显著快于玩家。乘0.85保留追击压力又不至于
    /// 始终快人一步。jumpSpeed/moveForce不打折：跳高能力关系路径可达性，打折会破坏
    /// A*建边假设（单跳5.5格）。
    /// </summary>
    private const float NpcSpeedFactor = 0.85f;

    private void CopyMoveParams()
    {
        var player = GetPlayerBody();
        if (player == null)
        {
            // 专用服务器没有本地玩家；采用历史 3.0 的基线，而非把旧 moveSpeed 当绝对速度。
            Body.maxSpeed = 3f * Definition.MoveSpeedMultiplier * NpcSpeedFactor;
            return;
        }

        Body.maxSpeed = player.maxSpeed * Definition.MoveSpeedMultiplier * NpcSpeedFactor;
        Body.jumpSpeed = player.jumpSpeed;
        Body.moveForce = player.moveForce;
    }

    private void ForceStand()
    {
        try { Body.Stand(force: true); }
        catch (Exception ex) { Plugin.Log.LogWarning($"[NpcController] ForceStand failed: {ex.Message}"); }
    }

    // ─── 原生生命状态观察 ───

    /// <summary>
    /// 通知行为系统受到攻击。伤害与死亡状态由原生 Limb/Body 维护。
    /// </summary>
    public void OnHit(int attackerInstanceId = 0, string source = "", float amount = 0f)
    {
        Body? attacker = null;
        if (attackerInstanceId != 0)
        {
            _lastAttackerInstanceId = attackerInstanceId;
            _lastHitTime = Time.time;
            attacker = ResolveBodyByInstanceId(attackerInstanceId);
        }
        Behavior?.OnDamaged(new NpcDamageEvent(attacker, null, source, amount));
    }

    /// <summary>
    /// 玩家受到一次已结算的伤害（伤害桥接层 / 蜘蛛补丁调用，仅权威端）：
    /// 分发给以该玩家为主人的伙伴（行为层重构方案 §4.3，主人受击 → 威胁表 DamageToProtectee）。
    /// </summary>
    internal static void NotifyPlayerDamaged(Body player, int attackerInstanceId, string source, float amount)
    {
        if (player == null || IsNpcBody(player)) return;
        var attacker = attackerInstanceId != 0 ? ResolveBodyByInstanceId(attackerInstanceId) : null;
        NotifyPlayerDamaged(player, new NpcDamageEvent(attacker, null, source, amount));
    }

    /// <summary>同上，攻击者为动物。</summary>
    internal static void NotifyPlayerDamagedByAnimal(Body player, BuildingEntity animal, float amount)
    {
        if (player == null || animal == null || IsNpcBody(player)) return;
        NotifyPlayerDamaged(player, new NpcDamageEvent(null, animal, "animal", amount));
    }

    private static void NotifyPlayerDamaged(Body player, in NpcDamageEvent e)
    {
        for (var i = 0; i < _instances.Count; i++)
        {
            var ctrl = _instances[i];
            if (ctrl == null || !ctrl.IsAlive || ctrl.Behavior is not CompanionBehavior companion) continue;
            if (companion.OwnerBody != player) continue;
            companion.OnProtecteeDamaged(e);
        }
    }

    private static readonly List<Body> _attackerLookupPlayers = new();

    /// <summary>按 Body 实例 ID 解析攻击者：先查 NPC 实例，再查存活玩家（联机含远端玩家）。</summary>
    private static Body? ResolveBodyByInstanceId(int instanceId)
    {
        foreach (var ctrl in Instances)
        {
            if (ctrl != null && ctrl.Body != null && ctrl.Body.GetInstanceID() == instanceId)
                return ctrl.Body;
        }
        NpcKrokMpCompat.CaptureAlivePlayerBodies(_attackerLookupPlayers);
        foreach (var player in _attackerLookupPlayers)
        {
            if (player != null && player.GetInstanceID() == instanceId)
                return player;
        }
        return null;
    }

    private void ObserveAliveEdge()
    {
        if (Body == null) return;
        bool alive = Body.alive;
        if (_wasAlive && !alive && !_deadHandled)
        {
            _deadHandled = true;
            OnNpcDeath();
        }
        _wasAlive = alive;
    }

    // ─── 主循环 ───

    private void Update()
    {
        if (Body == null) { _instances.Remove(this); return; }
        ObserveAliveEdge();

        // 活体NPC维护
        if (Body.alive)
        {
            // 维持站立状态（原生HandleBody现在运行，受伤时shock>10会Ragdoll）
            if (Body.conscious && !Body.standing && Body.shock <= 10f)
            {
                _standRetryTimer += Time.deltaTime;
                if (_standRetryTimer >= 1f)
                {
                    _standRetryTimer = 0f;
                    ForceStand();
                }
            }
            else
            {
                _standRetryTimer = 0f;
            }

            // 失去意识/倒地期间仍需推进的流程（P3：伙伴 mindwipe 演出跨越 Ragdoll/昏迷）
            if (Behavior is IOutOfBodyTick outOfBody)
                outOfBody.TickOutOfBody(Time.deltaTime);

            // 行为Tick
            if (Body.conscious && Body.standing)
                Behavior?.Tick(Time.deltaTime);

            // KrokMP 已经在命中后立即同步；这里仅做低频完整快照补发，覆盖迟加入和丢包。
            if (NpcKrokMpCompat.IsNetworkRunning && NpcKrokMpCompat.IsSpawnAuthority())
            {
                _healthSyncTimer += Time.deltaTime;
                if (_healthSyncTimer >= HealthSnapshotSyncInterval)
                {
                    _healthSyncTimer = 0f;
                    NpcKrokMpCompat.QueueBodyHealthSync(Body, force: true);
                }
            }
        }

        // 尸体清理
        if (_deadHandled)
        {
            _cleanupTimer += Time.deltaTime;
            if (_cleanupTimer > CorpseCleanupDelay) DestroyNpc();
        }
    }

    private void OnNpcDeath()
    {
        EcologyEventBus.PublishDied(this);
        Plugin.Log.LogInfo($"NPC {Definition.Key} died at {Body.transform.position}");

        // 只奖励最近确实伤害过该 NPC 的本地玩家。NPC 互殴、环境伤害、
        // 远程玩家和仅仅站在附近都不会被归因到本地玩家。
        var player = GetPlayerBody();
        if (player != null
            && _lastAttackerInstanceId == player.GetInstanceID()
            && Time.time - _lastHitTime <= KillCreditWindow)
            player.skills.AddExp(1, Definition.RewardScale);

        // 敌对 NPC 的尸体保留背包供玩家搜身；其他 NPC 继续按原逻辑死亡掉落。
        if (Definition.Faction != NpcFaction.Hostile)
            DropAllLoot();
    }

    // ─── 死亡掉落（NPC_REDESIGN §3.3） ───

    /// <summary>
    /// 掉落全部物品：手持物品（武器弹药/耐久随物品保留）+ 穿戴装备 + 按类型杂物表。
    /// 用原生 DropItem/DropWearable 解除父级落地（Body.cs:1727/1814），
    /// 尸体 30s 清理不影响掉落物（独立 GameObject，父级已解除）。
    /// 死亡时由 OnNpcDeath 调用；投降 Raider 被搜身时由 NpcCommandMenu 调用（P3）。
    /// </summary>
    public void DropAllLoot()
    {
        try
        {
            // 手持物品（slot0 武器 / slot1-2 工具；GunScript.roundsInMag 与 Item.condition 随物品保留）
            for (var i = 0; i < Body.slots.Length; i++)
            {
                if (!Body.HoldingItem(i)) continue;
                var item = Body.GetItem(i);
                Body.DropItem(i);
                if (item != null) item.gameObject.AddComponent<FreshItemDrop>();
            }

            // 穿戴装备（含攀爬爪；先拷贝列表，DropWearable 会改父级）
            foreach (var w in Body.GetAllWearables().ToArray())
            {
                Body.DropWearable(w);
                w.gameObject.AddComponent<FreshItemDrop>();
            }

            DropBonusLoot();
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcController] DropAllLoot failed for {Definition.Key}: {ex.Message}");
        }
    }

    /// <summary>
    /// 按类型杂物掉落表（§4.2/§5.5）：分类经 ItemLootPool.AllItemsFromPool 安全抽取
    /// （pool 未初始化/分类缺失返回 null，静默跳过；物品分类名已核对 Item.cs：
    /// medical/drug/food/trash/utility 均存在），Utils.Create 实例化 + FreshItemDrop
    /// （与 TraderScript.DropInventory 同模式，TraderScript.cs:771-786）。
    /// </summary>
    private void DropBonusLoot()
    {
        var depth = 0;
        try { depth = WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : 0; } catch { }

        var pos = (Vector2)Body.transform.position;
        var rng = new System.Random();

        if (Definition.Faction == NpcFaction.Hostile)
        {
            // Raider：bandage 30%、废金属(trash) 40%；深层追加 medical/drug
            if (rng.NextDouble() < 0.3) SpawnLootItem("bandage", pos, rng);
            if (rng.NextDouble() < 0.4) SpawnLootFromCategory("trash", pos, rng);
            if (depth >= 2 && rng.NextDouble() < (depth >= 4 ? 0.5 : 0.3))
                SpawnLootFromCategory("medical", pos, rng);
            if (depth >= 3 && rng.NextDouble() < 0.25)
                SpawnLootFromCategory("drug", pos, rng);
        }
        else if (Definition.Faction == NpcFaction.Friendly)
        {
            // Companion：食物杂物 30%（玩家给予的物品已随手持/穿戴掉落）
            if (rng.NextDouble() < 0.3) SpawnLootFromCategory("food", pos, rng);
        }
    }

    private static void SpawnLootFromCategory(string category, Vector2 pos, System.Random rng)
    {
        try
        {
            if (ItemLootPool.pool == null) return;
            var items = ItemLootPool.AllItemsFromPool(category);
            if (items == null || items.Count == 0) return;
            var (id, _) = items[rng.Next(items.Count)];
            SpawnLootItem(id, pos, rng);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcController] SpawnLootFromCategory(\"{category}\") failed: {ex.Message}");
        }
    }

    private static void SpawnLootItem(string id, Vector2 pos, System.Random rng)
    {
        try
        {
            // Resources.Load 试存在（Utils.Create 内部 Load 失败会抛异常）
            if (Resources.Load(id) == null) return;
            var go = Utils.Create(id, pos, (float)rng.NextDouble() * 360f);
            var item = go.GetComponent<Item>();
            if (item == null) return;
            item.SetCondition(0.3f + (float)rng.NextDouble() * 0.6f);
            go.AddComponent<FreshItemDrop>();
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[NpcController] SpawnLootItem(\"{id}\") failed: {ex.Message}");
        }
    }

    public void DestroyNpc() => DestroyNpc(_deadHandled
        ? NpcRemovalReason.CorpseExpired
        : NpcRemovalReason.Destroyed);

    public void DestroyNpc(NpcRemovalReason reason)
    {
        PublishRemovedOnce(reason);
        PublishNetworkRemovedOnce();
        _instances.Remove(this);
        if (NpcKrokMpCompat.DestroyNetNpc(_krokNetBody))
            return;
        var parent = transform.parent;
        if (parent != null) Destroy(parent.gameObject);
        else Destroy(gameObject);
    }

    private bool _removedPublished;
    private bool _networkRemovedPublished;

    private void PublishRemovedOnce(NpcRemovalReason reason)
    {
        if (_removedPublished || Metadata == null) return;
        _removedPublished = true;
        EcologyEventBus.PublishRemoved(this, reason);
    }

    private void PublishNetworkRemovedOnce()
    {
        if (_networkRemovedPublished) return;
        _networkRemovedPublished = true;
        NpcNetworkProtocol.PublishRemove(this);
    }

    private void OnDestroy()
    {
        PublishRemovedOnce(NpcRemovalReason.Destroyed);
        PublishNetworkRemovedOnce();
        NpcHealthState.Forget(Body);
        _instances.Remove(this);
    }


    /// <summary>
    /// v2架构: B4修复——巡逻点生成后验证可站立性（原圆周随机点可能直接落在实心岩层里，
    /// FindNearestStandable修正半径只有5格 → 寻路失败巡逻NPC卡死）。
    /// 不可站立点经6格半径修正，修正失败丢弃；全部失败退回锚点单点巡逻。
    /// </summary>
    private static List<Vector2> GeneratePatrolPath(Vector2 center, int count)
    {
        var pts = new List<Vector2>(count);
        for (var i = 0; i < count; i++)
        {
            var a = (float)i / count * Mathf.PI * 2f;
            var r = UnityEngine.Random.Range(8f, 15f);
            var candidate = center + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);
            if (CUMoreNpcMod.Behavior.NpcPathfinder.TryFindStandableNear(candidate, 6, out var standable))
                pts.Add(standable);
        }
        if (pts.Count == 0) pts.Add(center);
        return pts;
    }
}
