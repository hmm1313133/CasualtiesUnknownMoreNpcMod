# Casualties: Unknown - More NPCs Mod

为《Casualties: Unknown Demo》添加更多NPC的BepInEx模组。NPC使用游戏原生角色系统（克隆 Experiment 对象），具备完整的肢体物理、动画、血液循环和战斗系统。

## 功能特性

- **6种NPC类型**：巡逻侦察兵、守卫哨兵、游荡流浪者、猎杀追踪者、防御看守者、友好同伴
- **6种行为模式**：巡逻、守卫、游荡、追击、防御、跟随
- **3种阵营**：敌对（攻击玩家）、中立（被动）、友好（跟随玩家）
- **原生系统兼容**：NPC使用游戏原生 Body 组件，拥有完整的肢体系统、物理碰撞和动画
- **血液循环与伤害**：复用原生 HandleBody 失血/疼痛/休克/意识系统，NPC可被击杀
- **A*路点图寻路**：物理感知导航图，支持跳跃/下落/蹬墙攀爬，LRU路径缓存
- **装备系统**：按NPC类型随机分配装备（攀爬爪、手电筒、绷带等），支持扩展
- **KrokMP联机兼容**：检测到KrokMP时自动通过反射调用 `NetBody.CreateNewNPC` 实现联机同步
- **多语言支持**：中英文双语
- **自动更新**：GitHub Releases 自动检查与一键更新
- **调试热键**：F7生成NPC，F8清理NPC，F9查看状态

## 技术架构

```
CUMoreNpcMod/
├── Plugin.cs                     # BepInEx 插件入口
├── Core/                         # 核心框架
│   ├── NpcDefinition.cs          # 数据模型（枚举 + 定义类）
│   ├── NpcFramework.cs           # 配置管理、NPC目录、生成计划
│   ├── NpcEntityFactory.cs       # 干净预制体工厂（克隆Experiment + 状态剥离）
│   └── NpcEquipment.cs           # 装备系统（按类型随机分配装备池）
├── Controller/                   # 控制器
│   ├── NpcController.cs          # NPC控制器（生命周期、简化生命模型、行为驱动）
│   └── NpcSpawnManager.cs        # 生成管理器（世界生成、运行时补充）
├── Behavior/                     # 行为系统
│   ├── NpcBehaviorBase.cs        # FSM基类（寻路+感知+战斗+对话）
│   ├── NpcPathfinder.cs          # A*路点图寻路引擎（物理感知导航图）
│   ├── NpcPathFollower.cs        # 路径跟随器（沿PathStep移动+动作执行）
│   ├── NpcSenses.cs              # 感知系统（OverlapCircle+Linecast检测）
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
│   └── UpdateNotifier.cs         # GitHub自动更新
└── Lang/                         # 语言文件
    ├── EN.json
    └── zh_CN.json
```

### NPC创建机制

1. **干净预制体**：`NpcEntityFactory` 从场景中的 `Experiment` 对象克隆一次，一次性剥离玩家状态（清空物品/装备、重置生命体征、治愈所有肢体），后续所有NPC从此干净模板克隆
2. **原生抑制**：`NpcNativeSuppressor` 通过 Harmony Prefix 对 NPC Body 跳过原生玩家专属逻辑（温度、辐射、音效、视觉特效等），避免干扰NPC行为
3. **血液循环**：放行原生 `HandleBody`，NPC享受原生的失血/疼痛/休克/意识/Ragdoll系统。Postfix 补充简化血液循环（bloodOxygen/bloodPressure/brainHealth 衰减 + 外出血失血）
4. **装备分配**：`NpcEquipment` 按行为类型从装备池随机分配装备（攀爬爪/手电筒/绷带），通过原生 `WearWearable`/`PickUpItem` 装备
5. **AI驱动**：通过设置 `Body.moveDir` 和 `Body.targetLookPos` 控制移动和朝向，由游戏原生 `Body.Update()` 自动处理物理和动画
6. **KrokMP兼容**：检测到KrokMP时通过反射调用 `NetBody.CreateNewNPC(pos, name)` 创建NPC，实现联机同步

### 寻路系统

- **NpcPathfinder**：A*路点图寻路引擎。TerrainBitmap一次扫描建bool[]，自适应扫描半径，空间网格建边（O(n*k)），LRU路径缓存。支持跳跃（多弧线抛物线+着陆验证）、下落、蹬墙攀爬
- **NpcPathFollower**：沿PathStep移动，按动作（Walk/Jump/Drop/WallClimb）执行。物理节流（探路射线每3帧1次），卡住检测+位置修正
- **NpcSenses**：OverlapCircle+Linecast检测玩家，记忆系统（LastKnownPlayerPos）

### 伤害与死亡

NPC 复用原生血液循环系统，完整的伤害链：

```
玩家攻击 -> internalBleeding + bleedAmount + (头部)brainHealth直伤
  -> HandleBody: bloodVolume -= internalBleeding * dt * 0.0057
  -> Postfix: bloodVolume -= bleedAmount * dt * 0.1
  -> Postfix: bloodOxygen 随 bloodVolume 下降
  -> Postfix: brainHealth 随 bloodOxygen 下降
  -> brainHealth <= 0 -> alive=false -> Ragdoll -> 死亡清理
```

### 内置NPC

| NPC | 行为 | 阵营 | 血量 | 速度 | 特点 |
|-----|------|------|------|------|------|
| 巡逻侦察兵 | 巡逻 | 敌对 | 80 | 4 | 沿路径巡逻，检测到玩家追击 |
| 守卫哨兵 | 守卫 | 敌对 | 120 | 2.5 | 固定区域守卫，脱离范围返回 |
| 游荡流浪者 | 游荡 | 中立 | 60 | 3 | 随机游荡，不主动攻击 |
| 猎杀追踪者 | 追击 | 敌对 | 90 | 5 | 主动追踪玩家 |
| 防御看守者 | 防御 | 中立 | 150 | 2 | 被动防御，被攻击后反击 |
| 友好同伴 | 跟随 | 友好 | 100 | 3.5 | 跟随玩家 |

## 安装

1. 安装 [BepInEx](https://github.com/BepInEx/BepInEx) 5.x
2. 将 `CUMoreNpcMod` 文件夹放入 `BepInEx/plugins/` 目录
3. 启动游戏

## 构建

```bash
# 修改 vars.targets 中的游戏路径
dotnet build CUMoreNpcMod/CUMoreNpcMod.csproj
```

构建后会自动复制DLL和语言文件到 `BepInEx/plugins/CUMoreNpcMod/`。

## 依赖

- BepInEx 5.x
- .NET Framework 4.8
- Unity 2022.3.18

## 调试

| 按键 | 功能 |
|------|------|
| F7 | 强制生成3个NPC |
| F8 | 清理所有NPC |
| F9 | 打印当前NPC状态 |

## License

MIT
