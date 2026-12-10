# Casualties: Unknown — More NPCs

给《Casualties: Unknown》加 NPC 的 BepInEx 模组。

NPC 不是贴图，是从游戏里的 Experiment 身体克隆出来的完整角色：会流血、会疼、会断肢，被打倒会 ragdoll，能拿枪也能爬墙。默认只开两种——突击者和同伴；另外四种（巡逻、守卫、游荡、防御）要在配置里手动打开。

当前版本 v0.11.1，对应正式版 1.0.2 和 Together 5.5.8。Demo 时期的版本不再维护。

## 能做什么

**同伴**

- 鼠标悬停按 E 开命令菜单：跟随、待命、集合、急救、给东西、喂食、拥抱、安慰、解脱、取名
- 你流血或者昏迷的时候它会自己跑过来包扎，绷带不够就上夹板、消毒
- 掉队了先冲刺追，离得太远又不在你视线里，就直接传送到附近
- 有情绪。心情差到一定程度会崩溃，你安慰它能拉回来；一直不理会变成绝望，它可能自我解脱，之后就是一台没有情绪的机器
- 会打。谁打你它记谁，血少了会躲到你身后

**突击者**

- 持枪点射，弹匣打空会换弹，弹尽了就转近战
- 血量低到一定程度会撤退或者投降，投降了可以搜身
- 会喊同伴，也会打动物

**寻路**

NPC 走的是“先算一遍再照着做”：规划器用和游戏身体同一套物理逐帧仿真，把跳、蹬墙、抓绳这些动作算成一条条带输入脚本的边，再让运动层照着回放。你自己走通过的路，NPC 也会学着走。算不出来的时候退回旧的反应式管线。

**联机**

装了 Together 就是多人同步（生成、外观、名字、血量、指令、搬运、背包），没装就是单机。

## 安装

1. 装 BepInEx 5.x（x64）
2. 把 `CUMoreNpcMod` 文件夹放进 `BepInEx/plugins/`
3. 启动游戏

也可以从 [Nexus 页面](https://www.nexusmods.com/scavprototype/mods/479) 下载。

## 命令

游戏内控制台：

| 命令 | 作用 |
|---|---|
| `npcspawn [类型] [数量] [位置]` | 生成 NPC，不带参数会列出所有类型 |
| `npcremove [类型\|all] [数量]` | 删 NPC，从离你最近的开始 |
| `npclist` | 列出当前世界里的 NPC |
| `npcai [status\|log\|arbiter on\|off]` | 看最近那个 NPC 此刻在想什么 |
| `npcnav [stats\|on\|off\|clear]` | 寻路统计和开关 |
| `npcemotion ...` | 调同伴情绪，调试用 |

`npcnav bench` 和 `npcnav simcheck` 是给我自己校准用的测量工具，跑完会往 BepInEx 根目录写 CSV，平时用不到。

F10 开关详细日志。

## 配置

第一次启动后会生成 `BepInEx/config/com.cu.morenpcmod.cfg`。常用的几项：

- `General > EnableMod`：总开关
- `WorldSpawn > MinNpcs / MaxNpcs`：每层生成数量
- `Distribution > MaxConcurrentNpcs`：同时存在的上限，默认 20
- `Behavior > RaiderTargetCompanions`：突击者会不会把同伴当目标
- `Pathfinding > InputSequencePlanner`：关掉就退回旧寻路
- `Debug > VerboseNpcLogs`：详细日志

想改单个 NPC 的数值，在配置目录放一个 `CUMoreNpcMod.npcs.json`：

```json
{
  "npcs": [ { "key": "raider", "maxHealth": 120, "moveSpeed": 5.0 } ]
}
```

负数或 -1 表示不改。

## 已知问题

- 寻路 v4（统一查询入口、空闲预建边）刚合进来，没长时间跑过。出问题先把 `InputSequencePlanner` 关掉。
- 我这边 11 月底的日志里，Together 5.5.5 在 1.0.2 上有两个补丁没打上（MovementCourse、FixChunkHashes）。5.5.8 修没修我没验证。
- 同伴的拥抱是直接写玩家身体的，联机下不同步。
- 游戏内自动更新指向的仓库地址是旧的，我已经改成现在这个仓库，但那边还没有 release，所以更新提示暂时不会响。

## 自己编译

需要 .NET SDK 和游戏本体（编译要引用游戏的程序集）。

```
# 先把 vars.targets 里的 BaseGamePath 改成你的游戏目录
dotnet build CUMoreNpcMod/CUMoreNpcMod.csproj -c Release
```

构建完会自动把 DLL 和语言文件拷到 `BepInEx/plugins/CUMoreNpcMod/`。只想编译不想部署，加一个 `-p:BepInExDir=某个临时目录`。

打包用 `python scripts/make_release.py`，会在 `Release/` 下出 zip。

## 目录

```
CUMoreNpcMod/
├── Plugin.cs          入口
├── Core/              框架：定义、目录、实体工厂、装备、皮肤、联机门面
├── Controller/        NPC 控制器、生成、命令菜单、设置菜单
├── Behavior/          行为层：感知、威胁表、任务仲裁、寻路、各类行为
├── Ecology/           人口和生命周期
├── Patches/           Harmony 补丁：原生逻辑抑制、玩家反馈隔离、定时效果隔离
├── Debug/             控制台命令和测量工具
├── Util/              多语言、自动更新
└── Lang/              中英文语言文件
```

改 NPC 行为从 `Behavior/` 入手，改和游戏的交互看 `Patches/`。

## 更新日志

### v0.11.1

适配正式版 1.0.2 和 Together 5.5.8。编译基线从 Demo 切到正式版；Together 把 `ScavPlayer.GetLocalNetBodyNullable` 标成了废弃，换成 `NetBody` 上的同名方法；正式版把 `UnityEngine.AI` 改名成 `UnityEngine.AIModule`，引用跟着改。

### v0.11.0

联机从 KrokMP 换成 Together。顺手修了一批“NPC 抢玩家反馈”的问题：NPC 挨打不再震你的屏、不再放威胁音乐、不再让你的人物替它说话，它的声音改成从它站的地方发出来。药品的持续效果现在每个 NPC 各算各的。

### v0.10.0

行为层重做。NPC 不再按固定顺序逐条检查，而是谁最急谁上。走位和朝向每帧只由一处决定。

### v0.9.0

寻路 v3。规划层把动作连同目标点一起交给运动层，不再各算各的。

更早的版本翻 git 历史。

## 许可证

GPL-2.0，见 [LICENSE](LICENSE)。
