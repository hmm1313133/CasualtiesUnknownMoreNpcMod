# Casualties: Unknown - More NPCs Mod

为《Casualties: Unknown Demo》添加更多 NPC 的 BepInEx 模组。NPC 使用游戏原生角色系统（克隆 Experiment 对象），具备完整的肢体物理、动画、血液循环、战斗与智能寻路。

**版本：v0.5.0** | [GitHub Releases](https://github.com/hmm1313133/CUMoreNpcMod/releases)

## 更新日志

### v0.5.0 - NPC 生态系统

**新增**

- **NPC 生态系统 (Ecology)**：全新服务器权威的对局生命周期运行时，替代旧的固定间隔生成检查
  - 阶段化生命周期：Seeding → LandingGrace → Exploring → LayerTransition → LayerGrace，含 Suspended 挂起态
  - 4 档难度预设：共生 / 荒野 / 猎场 / 深渊，另支持自定义难度
  - 动态人口维护：Raider 目标人口随地下深度递增（1×→2.1×），随联机人数倍增（×1.3/人，上限×2），自动定时补充
  - 远距离回收：距所有玩家超阈值且持续未被观察的 Raider 自动回收，释放人口预算
  - 尸体管理：自动清理最旧尸体（上限 6 具）
  - 生成预算：强制全局活体硬上限，防止过载

- **同伴跨层持久化**：世界重建（下潜新层）时快照同伴状态（好感度/待命/皮肤/技能），新层就绪后自动恢复
  - 通过联机玩家列表解析同伴归属，支持多玩家各跟各的同伴
  - 后台逐帧恢复，不阻塞 Raider 生态

- **联机多玩家支持**：获取所有在线存活玩家、按持久 ID 解析玩家、服务器权威检查增强（绑定缺失时拒绝生成，防止客户端幽灵）

**改进**

- 世界就绪检测改为等待世界生成完成并稳定（2 帧），避免生成中途误判就绪
- `NpcSpawnManager` 重构：放置逻辑移至 `SpawnPlacementService`，`ActiveCount` 改用 `LiveCount`（排除尸体）
- `ObservationService` 统一视线/离屏/厚墙遮挡判定，`NpcCatchUp` 复用
- 设置菜单新增生态状态面板（阶段/目标/实际/待生成/层数/倒计时）
- KrokMP 客户端补丁修复 `ApplyNameAndColor` 参数类型（string→Color）

### v0.4.2 - 寻路与传送可靠性改进

## 功能特性

### NPC 角色

- **6 种 NPC 类型**：默认启用 2 种（突击者、同伴），另有 4 种传统类型可通过配置启用
- **3 种阵营**：敌对（攻击玩家）、中立（被动/反击）、友好（跟随并保护玩家）
- **原生系统兼容**：NPC 使用游戏原生 `Body` 组件，拥有完整的肢体系统、物理碰撞、Ragdoll 和动画
- **血液循环与伤害**：复用原生失血/疼痛/休克/意识系统，NPC 可被击杀、断肢
- **社区皮肤包**：支持通过皮肤包替换 NPC 外观（34 个 experiment 系列 sprite 惰性替换，保留原版 pivot/ppu）

### 突击者 (Raider)

- **持枪战斗**：使用原生 `TurretScript.Shoot` 弹道，3-5 发点射 + 0.8-1.5s 停歇，散布随距离/目标速度/移动/后坐力增大
- **换弹系统**：弹匣打空自动换弹（2.5s），备用弹匣耗尽永久转近战，换弹时边退边走并播台词
- **接敌警报**：发现目标后向 25 格内同阵营 NPC 广播警觉位置
- **战术撤退**：血量低于 25% 时按地下深度概率逃跑（深层 35% / 浅层 70%），弹尽劣势也会撤离
- **投降机制**：血量低于 20% 时有概率投降（丢武器进入待机），玩家走近 6 格可按 E 搜身
- **动物反击**：感知到敌对动物进入射程时自动开火

### 同伴 (Companion)

- **命令菜单**：悬停 NPC 按 E 打开命令菜单（跟随/待命/集合/急救/给予物品/喂食）
- **战场急救**：检测到玩家失血/疼痛/昏迷时自动接近施放（2.5s 引导），消耗绷带止血镇痛
- **追赶传送**：距离 20-45 格冲刺追赶（×1.6 速度），超过 45 格且离屏时安全传送至玩家附近
- **自卫战斗**：感知到威胁时近战交战（12 格限），血量低于 30% 撤至玩家身后
- **好感度系统**：急救成功/喂食积累好感度（基础框架，后续解锁扩展）

### 寻路系统 (v2 架构)

- **NpcMotor**：反应式运动层，统一处理障碍跳/跨隙跳/蹬墙攀爬/翻越前压/抓绳/坠落保护/自动蹲下
- **NpcPathfinder**：A\* 路点图寻路引擎，TerrainBitmap 固体缓存 + 空间网格建边 + LRU 路径缓存 + 失败负缓存
- **RegionGraph**：32×32 区域 flood fill 空气连通性分析，portal 提取与配对，全局可达性判定
- **FollowPath**：直扑优先（LOS 可达直接追踪），双向驻留防横跳，目标不可达协议（锚定守望 + 定期复查）
- **路径动作**：Walk / Jump / Drop / WallClimb / Crouch / Climb / Bounce

### 其他

- **KrokMP 联机兼容**：检测到 KrokMP 时通过反射调用 `NetBody.CreateNewNPC` 实现联机同步
- **控制台命令**：`npcspawn` / `npcremove` / `npclist`（注册于原生控制台，带自动补全）
- **多语言支持**：中英文双语，支持自定义语言文件
- **目录外置 JSON**：NPC 属性可经 `CUMoreNpcMod.npcs.json` 运行时调参（负数/-1 不覆盖）
- **自动更新**：游戏内检查 GitHub Releases，支持一键下载安装
- **调试热键**：F7 生成 NPC，F8 清理 NPC，F9 查看状态

## 技术架构

```
CUMoreNpcMod/
├── Plugin.cs                     # BepInEx 插件入口、场景加载管理、更新检查
├── Core/                         # 核心框架
│   ├── NpcDefinition.cs          # 数据模型（枚举 + 定义类 + 生成请求/计划）
│   ├── NpcFramework.cs           # 配置管理、NPC 目录、权重随机生成、JSON 调参覆盖
│   ├── NpcEntityFactory.cs       # 干净预制体工厂（克隆 Experiment + 状态剥离）
│   ├── NpcEquipment.cs           # 装备系统（按类型随机分配装备池，支持扩展）
│   ├── NpcAppearance.cs          # 皮肤外观（sprite 白名单 + 惰性替换）
│   ├── NpcSkinCatalog.cs         # 皮肤纹理目录（社区皮肤包加载）
│   ├── NpcSkills.cs              # 技能随机化
│   ├── NpcKrokMpCompat.cs        # KrokMP 联机兼容
│   └── NpcNetNaming.cs           # 联机命名
├── Controller/                   # 控制器
│   ├── NpcController.cs          # NPC 控制器（生命周期、简化生命模型、行为驱动）
│   ├── NpcSpawnManager.cs        # 生成管理器（世界生成注入、运行时补充、场景生命周期）
│   └── NpcCommandMenu.cs         # 命令菜单（E 键交互、OnGUI 自绘）
├── Behavior/                     # 行为系统
│   ├── NpcBehaviorBase.cs        # FSM 基类（模板化 TickState + 寻路 + 感知 + 战斗 + 对话）
│   ├── NpcBehaviorFactory.cs     # 行为工厂（注册表模式，支持外部 Mod 注册自定义行为）
│   ├── NpcTarget.cs              # 统一目标抽象（ITarget: 玩家/NPC/动物 + 阵营警报广播）
│   ├── NpcMotor.cs               # 反应式运动层（障碍跳/蹬墙/抓绳/坠落保护/自动蹲下）
│   ├── NpcPathfinder.cs          # A* 寻路引擎 + RegionGraph 区域连通性分析
│   ├── NpcSenses.cs              # 感知系统（玩家/动物扫描 + LOS + 记忆 + 战斗处理器）
│   ├── NpcCatchUp.cs             # 同伴追赶/离屏传送
│   ├── RaiderBehavior.cs         # 突击者（持枪战斗/换弹/投降/撤退/动物反击）
│   ├── CompanionBehavior.cs      # 同伴（命令/急救/喂食/追赶/自卫）
│   ├── PatrolBehavior.cs         # 巡逻行为
│   ├── GuardBehavior.cs          # 守卫行为
│   ├── WanderBehavior.cs         # 游荡行为
│   └── DefensiveBehavior.cs      # 防御行为
├── Patches/                      # Harmony 补丁
│   ├── NpcNativeSuppressor.cs    # 原生逻辑抑制（跳过玩家专属系统，放行血液循环）
│   ├── NpcEntityPatches.cs       # 玩家攻击命中 NPC、鼠标悬停显示名称
│   ├── NpcSpriteSkinPatch.cs     # Sprite setter 拦截（皮肤替换）
│   ├── ConsoleCommandsPatch.cs   # 原生控制台命令注册
│   ├── PantSoundBarkPatch.cs     # 同伴命令集合语音过滤
│   ├── TerrainPatch.cs           # 地形变更寻路缓存失效
│   └── NpcKrokMpClientPatches.cs # KrokMP 客户端补丁
├── Debug/                        # 调试工具
│   ├── NpcDebugHotkeys.cs        # F7/F8/F9 热键
│   └── NpcConsoleCommands.cs     # npcspawn/npcremove/npclist 控制台命令
├── Util/                         # 工具类
│   ├── I18n.cs                   # 多语言本地化
│   └── UpdateNotifier.cs         # GitHub 自动更新
└── Lang/                         # 语言文件
    ├── EN.json
    └── zh_CN.json
```

### NPC 创建机制

1. **干净预制体**：`NpcEntityFactory` 从场景 `Experiment` 对象克隆一次，一次性剥离玩家状态（清空物品/装备、重置生命体征、治愈肢体），后续所有 NPC 从此模板克隆
2. **原生抑制**：`NpcNativeSuppressor` 通过 Harmony Prefix 跳过玩家专属逻辑（温度/辐射/音效/视觉特效等），通过反射设置关键移动参数（否则 `legSpeedMult=0` 无法移动）
3. **血液循环**：放行原生 `HandleBody`/`HandleCirculation`，NPC 享受原生的失血/疼痛/休克/意识/Ragdoll 系统
4. **装备分配**：`NpcEquipment` 按行为类型从装备池按权重随机分配（攀爬爪保证至少装备），通过原生 `WearWearable`/`PickUpItem` 装备
5. **皮肤替换**：`NpcAppearance` 为白名单渲染器挂载 `NpcSkinReplacer`，惰性复制被替换原版 sprite 的 ppu + 归一化 pivot，不依赖 Resources 模板
6. **AI 驱动**：通过 `NpcMotor.SetDestination` + `Body.moveDir` + `Body.targetLookPos` 控制移动和朝向，由游戏原生 `Body.Update()` 处理物理和动画

### 寻路 v2 架构

| 层级 | 组件 | 职责 |
|------|------|------|
| L0 | `NpcMotor` | 反应式运动：障碍跳/跨隙跳/蹬墙/抓绳/坠落保护/自动蹲下/无进展抑制 |
| L1 | `NpcPathfinder` | A\* 路点图：TerrainBitmap + 空间网格建边 + LRU 缓存 + 失败负缓存 + LEDGE_JUMP 边 |
| L2 | `RegionGraph` | 32×32 区域 flood fill 空气连通性 + portal 配对 + BFS 可达性判定 |
| L3 | `FollowPath` | 直扑优先 + 双向驻留 + 不可达协议（锚定守望 + 定期复查） |

### 伤害与死亡

NPC 复用原生血液循环系统，完整的伤害链：

```
玩家攻击 -> Limb.ImpactDamage -> internalBleeding + bleedAmount + (头部)brainHealth 直伤
  -> HandleBody: bloodVolume -= internalBleeding * dt
  -> HandleCirculation: bloodOxygen 随 bloodVolume 下降
  -> HandleCirculation: brainHealth 随 bloodOxygen 下降
  -> brainHealth <= 0 -> alive=false -> Ragdoll -> 死亡清理/掉落
```

## 内置 NPC

| NPC | Key | 行为 | 阵营 | 血量 | 速度 | 感知范围 | 默认启用 | 特点 |
|-----|-----|------|------|------|------|----------|----------|------|
| 突击者 | `raider` | 追击 | 敌对 | 90 | 4.5 | 35 | 是 | 持枪点射/换弹/投降/撤退/动物反击 |
| 同伴 | `companion` | 跟随 | 友好 | 100 | 3.5 | 30 | 是 | 命令菜单/急救/追赶传送/自卫/好感度 |
| 巡逻侦察兵 | `patrol_scout` | 巡逻 | 敌对 | 80 | 4 | 30 | 否 | 沿路径巡逻，检测到玩家追击 |
| 守卫哨兵 | `guard_sentinel` | 守卫 | 敌对 | 120 | 2.5 | 25 | 否 | 固定区域守卫，脱离范围返回 |
| 游荡流浪者 | `wanderer_drifter` | 游荡 | 中立 | 60 | 3 | 15 | 否 | 随机游荡，不主动攻击 |
| 防御看守者 | `defensive_warden` | 防御 | 中立 | 150 | 2 | 18 | 否 | 被动防御，被攻击后反击 |

> 默认仅 `raider` 和 `companion` 参与世界生成。旧 4 类可在 `BepInEx/config/com.cu.morenpcmod.cfg` 中逐类启用。

## 配置项

游戏首次启动后，配置文件生成于 `BepInEx/config/com.cu.morenpcmod.cfg`：

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `General > EnableMod` | `true` | NPC 框架主开关 |
| `General > FeatureMode` | `Both` | 生效的功能（世界生成/事件生成/两者/关闭） |
| `Compatibility > CompatibilityMode` | `AutoSafe` | 检测到 KrokMP 时的行为模式 |
| `WorldSpawn > MinNpcs` | `2` | 世界生成时最少生成的 NPC 数量 |
| `WorldSpawn > MaxNpcs` | `6` | 世界生成时最多生成的 NPC 数量 |
| `EventSpawn > MinNpcs` | `1` | 事件触发时最少生成的 NPC 数量 |
| `EventSpawn > MaxNpcs` | `3` | 事件触发时最多生成的 NPC 数量 |
| `Distribution > AllowDuplicateNpcs` | `true` | 是否允许同一类 NPC 在一次生成计划中出现多次 |
| `Distribution > SpawnCheckIntervalSeconds` | `5` | 世界内 NPC 补充检查的间隔（秒） |
| `Distribution > MaxConcurrentNpcs` | `20` | 同时存在于世界中的最大 NPC 数量 |
| `Distribution > Seed` | `0` | 确定性随机种子（0=运行时随机） |
| `Debug > LogGeneratedPlans` | `true` | 启动时是否在日志中输出生成计划 |

### NPC 属性调参

在 BepInEx 配置目录创建 `CUMoreNpcMod.npcs.json` 可覆盖 NPC 属性：

```json
{
  "npcs": [
    {
      "key": "raider",
      "maxHealth": 120,
      "moveSpeed": 5.0,
      "detectionRange": 40
    }
  ]
}
```

负数或 -1 的字段表示不覆盖（保留目录默认值）。

## 安装

1. 安装 [BepInEx](https://github.com/BepInEx/BepInEx) 5.x
2. 从 [Releases](https://github.com/hmm1313133/CUMoreNpcMod/releases) 下载最新版本
3. 将 `CUMoreNpcMod` 文件夹放入 `BepInEx/plugins/` 目录
4. 启动游戏

> 若已安装旧版本，模组支持游戏内自动更新：启动游戏后在主菜单左上角查看更新提醒，点击即可一键下载安装。

## 构建

```bash
# 修改 vars.targets 中的 BaseGamePath 为你的游戏路径
dotnet build CUMoreNpcMod/CUMoreNpcMod.csproj
```

构建后会自动复制 DLL 和语言文件到 `BepInEx/plugins/CUMoreNpcMod/`。

## 依赖

- BepInEx 5.x
- .NET Framework 4.8
- Unity 2022.3.18
- (可选) [KrokMP](https://github.com/Krokosha/CasualtiesMP) - 联机兼容

## 调试

| 按键 | 功能 |
|------|------|
| F7 | 强制生成 3 个 NPC |
| F8 | 清理所有 NPC |
| F9 | 打印当前 NPC 状态（Key/存活/坐标） |

### 控制台命令

| 命令 | 说明 |
|------|------|
| `npcspawn [type] [count] [position]` | 生成指定类型 NPC（无参列出类型，position 支持 cursor/player/random/#,#） |
| `npcremove [type\|all] [count]` | 删除指定类型 NPC（按离玩家距离从近到远） |
| `npclist` | 列出当前活动 NPC（类型/血量/坐标/存活） |

## API 扩展

其他 Mod 可通过 `NpcFrameworkApi` 扩展功能：

```csharp
// 注册自定义行为
NpcFrameworkApi.RegisterBehavior(NpcBehaviorType.Hunter, (def, body) => new MyCustomBehavior(def, body));

// 注册自定义装备池
NpcEquipment.RegisterEquipPool(NpcBehaviorType.Hunter, new Dictionary<string, float> { ... });

// 访问当前 NPC 目录
var catalog = NpcFrameworkApi.Catalog;
```
