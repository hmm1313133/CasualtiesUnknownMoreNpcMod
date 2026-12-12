# Casualties: Unknown — More NPCs

为《Casualties: Unknown》增加 NPC 的 BepInEx 模组。

NPC 会失血、会疼痛、会断肢，被击倒会进入 ragdoll，可以持枪也可以攀爬。默认只启用突击者和同伴两种，另外四种（巡逻、守卫、游荡、防御）需要在配置中手动开启。

当前版本 v0.11.1，对应正式版 1.0.2 与 Together 5.5.8。Demo 时期的版本不再维护。

## 功能

**同伴**

- 鼠标悬停后按 E 打开命令菜单：跟随、待命、集合、急救、给予物品、喂食、拥抱、安慰、解脱、取名
- 玩家失血或昏迷时，同伴会主动接近并施救，绷带不足时改用夹板或消毒
- 掉队时先冲刺追赶；距离过远且不在玩家视线内时，直接传送到玩家附近
- 具备情绪系统：心情持续低落会进入崩溃，玩家安慰可中断恶化；长期无人理会会转为绝望，可能执行“解脱”，此后情绪行为永久关闭
- 会自卫：记住攻击过玩家的目标，血量过低时撤到玩家身后

**突击者**

- 持枪点射，弹匣打空后换弹，备用弹匣耗尽后转为近战
- 血量低于阈值时可能撤退或投降，投降后玩家可上前搜身
- 会向同阵营 NPC 广播警报，也会攻击敌对动物

**寻路**

NPC 采用“先规划再执行”的方式移动：规划器使用与游戏身体同一口径的逐帧物理仿真，把跳跃、蹬墙、抓绳等动作生成带输入脚本的边，再由运动层回放执行。玩家实际走通过的路线会被记录并复用于 NPC 寻路。规划失败时回退到旧的反应式管线。

**联机**

安装 Together 后启用多人同步（生成、外观、名字、血量、指令、搬运、背包）；未安装时按单机运行。

## 安装

1. 安装 BepInEx 5.x（x64）
2. 将 `CUMoreNpcMod` 文件夹放入 `BepInEx/plugins/`
3. 启动游戏

也可从 [Nexus 页面](https://www.nexusmods.com/scavprototype/mods/479) 下载。

## 命令

游戏内控制台：

| 命令 | 作用 |
|---|---|
| `npcspawn [类型] [数量] [位置]` | 生成 NPC，不带参数时列出所有类型 |
| `npcremove [类型\|all] [数量]` | 删除 NPC，从距离玩家最近的开始 |
| `npclist` | 列出当前世界中的 NPC |
| `npcai [status\|log\|arbiter on\|off]` | 查看最近一个 NPC 当前的任务与决策 |
| `npcnav [stats\|on\|off\|clear]` | 寻路统计与开关 |
| `npcemotion ...` | 调整同伴情绪，调试用 |

`npcnav bench` 与 `npcnav simcheck` 是校准寻路仿真用的测量工具，运行后会在 BepInEx 根目录写入 CSV，日常游玩不需要。

F10 切换详细日志。

## 配置

首次启动后生成 `BepInEx/config/com.cu.morenpcmod.cfg`，常用项：

- `General > EnableMod`：总开关
- `WorldSpawn > MinNpcs / MaxNpcs`：每层生成数量
- `Distribution > MaxConcurrentNpcs`：同时存在的上限，默认 20
- `Behavior > RaiderTargetCompanions`：突击者是否将同伴视为目标
- `Pathfinding > InputSequencePlanner`：关闭后回退到旧寻路管线
- `Debug > VerboseNpcLogs`：详细日志

如需调整单个 NPC 的数值，可在配置目录创建 `CUMoreNpcMod.npcs.json`：

```json
{
  "npcs": [ { "key": "raider", "maxHealth": 120, "moveSpeed": 5.0 } ]
}
```

负数或 -1 表示不覆盖默认值。

## 已知问题

- 寻路 v4（统一查询入口、空闲预建边）刚合入，尚未长时间验证。如出现异常可先关闭 `InputSequencePlanner`。
- 11 月底的运行日志显示，Together 5.5.5 在 1.0.2 上有两个补丁未能应用（MovementCourse、FixChunkHashes）。5.5.8 程序集里这两个补丁类型都在（`Together.MovementCourse_Start_MultiplayerPatch`、`KrokV5Optimization.FixChunkHashes`），但补丁能否成功应用仍需游戏内验证。
- 同伴的拥抱动作直接写入玩家身体，联机下不同步。
- 游戏内自动更新此前指向的仓库地址有误，现已改为本仓库；由于尚未发布 release，更新提示暂时不会触发。

## 编译

需要 .NET SDK 与游戏本体（编译时引用游戏程序集）。

```
# 将 vars.targets 中的 BaseGamePath 改为本机游戏目录
dotnet build CUMoreNpcMod/CUMoreNpcMod.csproj -c Release
```

构建完成后会自动把 DLL 与语言文件复制到 `BepInEx/plugins/CUMoreNpcMod/`。如只需编译而不部署，可附加 `-p:BepInExDir=某个临时目录`。

打包使用 `python scripts/make_release.py`，产物位于 `Release/`。

## 目录

```
CUMoreNpcMod/
├── Plugin.cs          入口
├── Core/              框架：定义、目录、实体工厂、装备、皮肤、联机门面
├── Controller/        NPC 控制器、生成、命令菜单、设置菜单
├── Behavior/          行为层：感知、威胁表、任务仲裁、寻路、各类行为
├── Ecology/           人口与生命周期
├── Patches/           Harmony 补丁：原生逻辑抑制、玩家反馈隔离、定时效果隔离
├── Debug/             控制台命令与测量工具
├── Util/              多语言、自动更新
└── Lang/              中英文语言文件
```

NPC 行为逻辑集中在 `Behavior/`，与游戏的交互补丁在 `Patches/`。

## 更新日志

### v0.11.1

适配正式版 1.0.2 与 Together 5.5.8。编译基线从 Demo 切换到正式版；Together 将 `ScavPlayer.GetLocalNetBodyNullable` 标记为废弃，改用 `NetBody` 上的同名方法；正式版把 `UnityEngine.AI` 改名为 `UnityEngine.AIModule`，引用同步调整。

### v0.11.0

联机支持从 KrokMP 切换到 Together。同时修复了 NPC 触发玩家专属反馈的问题：NPC 被攻击不再震动玩家屏幕、不再播放威胁音乐、不再让玩家角色代为说话，其声音改为从自身位置发出。药品的持续效果改为每个 NPC 独立计算。

### v0.10.0

行为层重做。NPC 不再按固定顺序逐条检查，改为按紧急程度竞争。移动与朝向每帧只由一处决定。

### v0.9.0

寻路 v3。规划层把动作原语连同目标点一并交给运动层，避免两层各自计算。

更早的版本见 git 历史。

## 许可证

GPL-2.0，见 [LICENSE](LICENSE)。
