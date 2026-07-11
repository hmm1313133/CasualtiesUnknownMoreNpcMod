# Casualties: Unknown - More NPCs Mod

为《Casualties: Unknown Demo》添加更多NPC的BepInEx模组。NPC使用游戏原生角色系统（克隆 Experiment 对象），具备完整的肢体物理、动画、血液循环和战斗系统。

**版本：v0.3.0** | [GitHub Releases](https://github.com/hmm1313133/CUMoreNpcMod/releases)

## 功能特性

- **6种NPC类型**：巡逻侦察兵、守卫哨兵、游荡流浪者、猎杀追踪者、防御看守者、友好同伴
- **6种行为模式**：巡逻、守卫、游荡、追击、防御、跟随
- **3种阵营**：敌对（攻击玩家）、中立（被动/反击）、友好（跟随玩家）
- **原生系统兼容**：NPC使用游戏原生 `Body` 组件，拥有完整的肢体系统、物理碰撞和动画
- **血液循环与伤害**：复用原生 `HandleBody` 失血/疼痛/休克/意识系统，NPC可被击杀、断肢
- **A\*路点图寻路**：物理感知导航图，支持跳跃/下落/蹬墙攀爬/蹲下通过，LRU路径缓存
- **装备系统**：按NPC类型从装备池随机分配装备（攀爬爪、手电筒、绷带等），支持 `RegisterEquipPool`/`AddToEquipPool` 扩展
- **KrokMP联机兼容**：检测到KrokMP时自动通过反射调用 `NetBody.CreateNewNPC` 实现联机同步
- **多语言支持**：中英文双语，支持自定义语言文件
- **自动更新**：游戏内检查 GitHub Releases，支持一键下载安装
- **调试热键**：F7生成NPC，F8清理NPC，F9查看状态

## 技术架构

```
CUMoreNpcMod/
├── Plugin.cs                     # BepInEx 插件入口、场景加载管理、更新检查
├── Core/                         # 核心框架
│   ├── NpcDefinition.cs          # 数据模型（枚举 + 定义类 + 生成请求/计划）
│   ├── NpcFramework.cs           # 配置管理、NPC目录、权重随机生成计划、KrokMP检测
│   ├── NpcEntityFactory.cs       # 干净预制体工厂（克隆Experiment + 状态剥离）
│   └── NpcEquipment.cs           # 装备系统（按类型随机分配装备池，支持扩展）
├── Controller/                   # 控制器
│   ├── NpcController.cs          # NPC控制器（生命周期、简化生命模型、行为驱动、KrokMP兼容）
│   └── NpcSpawnManager.cs        # 生成管理器（世界生成时注入、运行时补充、场景生命周期）
├── Behavior/                     # 行为系统
│   ├── NpcBehaviorBase.cs        # FSM基类（寻路+感知+战斗+对话）
│   ├── NpcBehaviorFactory.cs     # 行为工厂（按NpcDefinition.Behavior创建对应实例）
│   ├── NpcPathfinder.cs          # A*路点图寻路引擎（TerrainBitmap + 空间网格建边 + LRU缓存）
│   ├── NpcPathFollower.cs        # 路径跟随器（沿PathStep移动 + 动作执行 + 卡住检测）
│   ├── NpcSenses.cs              # 感知系统（OverlapCircle + Linecast + 记忆系统）
│   ├── PatrolBehavior.cs         # 巡逻行为
│   ├── GuardBehavior.cs          # 守卫行为
│   ├── WanderBehavior.cs         # 游荡行为
│   ├── HunterBehavior.cs         # 猎杀行为
│   ├── DefensiveBehavior.cs      # 防御行为
│   └── FollowerBehavior.cs       # 跟随行为
├── Patches/                      # Harmony补丁
│   ├── NpcNativeSuppressor.cs    # 原生逻辑抑制（跳过玩家专属系统，放行血液循环）
│   └── NpcEntityPatches.cs       # 玩家攻击命中NPC、鼠标悬停显示NPC名称
├── Debug/                        # 调试工具
│   └── NpcDebugHotkeys.cs        # F7/F8/F9 热键
├── Util/                         # 工具类
│   ├── I18n.cs                   # 多语言本地化
│   └── UpdateNotifier.cs         # GitHub自动更新（检查/下载/安装）
└── Lang/                         # 语言文件
    ├── EN.json
    └── zh_CN.json
```

### NPC创建机制

1. **干净预制体**：`NpcEntityFactory` 从场景中的 `Experiment` 对象克隆一次，一次性剥离玩家状态（清空物品/装备、重置生命体征、治愈所有肢体），后续所有NPC从此干净模板克隆
2. **原生抑制**：`NpcNativeSuppressor` 通过 Harmony Prefix 对 NPC Body 跳过原生玩家专属逻辑（温度、辐射、音效、视觉特效等），避免干扰NPC行为；通过反射设置关键移动参数（`currentTemperatureMovementMult`/`currentWeightMovementMult`，否则 `legSpeedMult=0` 导致无法移动）
3. **血液循环**：放行原生 `HandleBody`/`HandleCirculation`，NPC享受原生的失血/疼痛/休克/意识/Ragdoll系统。Postfix 补充外出血失血和凝血逻辑
4. **装备分配**：`NpcEquipment` 按行为类型从装备池按权重随机分配装备，攀爬爪保证至少装备（移动系统依赖）。通过原生 `WearWearable`/`PickUpItem` 装备
5. **AI驱动**：通过设置 `Body.moveDir` 和 `Body.targetLookPos` 控制移动和朝向，由游戏原生 `Body.Update()` 自动处理物理和动画
6. **KrokMP兼容**：检测到KrokMP时通过反射调用 `NetBody.CreateNewNPC(pos, name)` 创建NPC，实现联机同步

### 寻路系统

- **NpcPathfinder**：A\*路点图寻路引擎。TerrainBitmap 一次扫描建 `bool[]`，后续 O(1) 查询；自适应扫描半径 `min(30, dist+8)`；空间网格按 x 分桶建边 O(n×k)；LRU 路径缓存（`LinkedList` 实现）。支持跳跃（3种力度多弧线抛物线 + 着陆区验证）、下落、蹬墙攀爬
- **NpcPathFollower**：沿 `PathStep` 移动，按动作（Walk/Jump/Drop/WallClimb）执行。物理节流（探路射线每3帧1次、墙壁检查缓存0.2s）。含卡住检测 + 有限位置修正（上移0.5-1格，每waypoint最多2次）
- **NpcSenses**：`OverlapCircle` + `Linecast` 检测玩家，记忆系统（`LastKnownPlayerPos`）

### 伤害与死亡

NPC 复用原生血液循环系统，完整的伤害链：

```
玩家攻击 -> Limb.ImpactDamage -> internalBleeding + bleedAmount + (头部)brainHealth直伤
  -> HandleBody: bloodVolume -= internalBleeding * dt
  -> HandleCirculation: bloodOxygen 随 bloodVolume 下降
  -> HandleCirculation: brainHealth 随 bloodOxygen 下降
  -> brainHealth <= 0 -> alive=false -> Ragdoll -> 死亡清理
```

### 内置NPC

| NPC | Key | 行为 | 阵营 | 血量 | 速度 | 感知范围 | 攻击力 | 特点 |
|-----|-----|------|------|------|------|----------|--------|------|
| 巡逻侦察兵 | `patrol_scout` | 巡逻 | 敌对 | 80 | 4 | 30 | 18 | 沿路径巡逻，检测到玩家追击 |
| 守卫哨兵 | `guard_sentinel` | 守卫 | 敌对 | 120 | 2.5 | 25 | 22 | 固定区域守卫，脱离范围返回 |
| 游荡流浪者 | `wanderer_drifter` | 游荡 | 中立 | 60 | 3 | 15 | 10 | 随机游荡，不主动攻击 |
| 猎杀追踪者 | `hunter_stalker` | 追击 | 敌对 | 90 | 5 | 40 | 20 | 主动追踪玩家，感知范围最大 |
| 防御看守者 | `defensive_warden` | 防御 | 中立 | 150 | 2 | 18 | 25 | 被动防御，被攻击后反击 |
| 友好同伴 | `friendly_companion` | 跟随 | 友好 | 100 | 3.5 | 30 | 12 | 跟随玩家 |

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

构建后会自动复制DLL和语言文件到 `BepInEx/plugins/CUMoreNpcMod/`。

## 依赖

- BepInEx 5.x
- .NET Framework 4.8
- Unity 2022.3.18
- (可选) [KrokMP](https://github.com/Krokosha/CasualtiesMP) — 联机兼容

## 调试

| 按键 | 功能 |
|------|------|
| F7 | 强制生成3个NPC |
| F8 | 清理所有NPC |
| F9 | 打印当前NPC状态（Key/存活/坐标） |

## License

[MIT](LICENSE)
