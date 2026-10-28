# Casualties: Unknown - More NPCs Mod

为《Casualties: Unknown Demo》添加更多 NPC 的 BepInEx 模组。NPC 使用游戏原生角色系统（克隆 Experiment 对象），具备完整的肢体物理、动画、血液循环、战斗与智能寻路。

**版本：v0.11.0** | [GitHub Releases](https://github.com/hmm1313133/CUMoreNpcMod/releases)

## 更新日志

### v0.11.0 - 联机改用 Together，NPC 不再抢玩家反馈

- **联机改成 Together**：旧版支持的 KrokMP 已被作者用 Together 取代，本 Mod 也随之切换——没装 Together 时照常单机，装了就是多人同步（生成、外观、名字、血量、指令、搬运、背包查看）
- **NPC 不再抢你的反馈**：NPC 挨打、濒死或用药不会再让你的屏幕震动、时间变慢、闪屏、放威胁音乐、弹提示或让你的人物说话；NPC 的声音改为从它所在的位置发出，远处打起来不会在耳边响
- **不再重复播放玩家音效**：NPC 克隆体上会重复玩家的饥渴 / 心情提示音和耳鸣循环，已移除
- **药品持续效果对 NPC 生效**：同一种药（肾上腺素、促凝剂、缝合等）以前给第二个人用没效果、反而延长第一个人的时长，现在每个 NPC 各算各的
- **悬停查看更准**：鼠标点在 NPC 手上的物品、脚边掉落物或描述触发区上，也能正常打开健康面板 / 背包
- **联机背包正常显示**：Tab 打开远端 NPC 背包能看到完整物品（以前只显示已装备），物品移动经 Together 同步，不会把客户端复制体改乱
- **修掉"按 R 打开自己的面板"**：装了联机 Mod 时查看 NPC 健康会被它改回玩家，现已排好执行顺序
- **更耐折腾**：没装 Together 也能正常启动；联机出问题只记一条日志，不会拖住整帧

### v0.10.0 - NPC 判断更合理、走位更稳

- **先做最要紧的事**：NPC 不再按固定顺序逐条检查，而是谁最急谁上——重伤的突击者先撤、挨了枪的先还击、主人流血时伙伴先冲过去包扎，不再出现"该跑还在原地转悠"
- **动作不再互相打架**：走位和朝向每帧只由一处决定，几段逻辑同时想动时不会把指令盖成一团，转向和贴墙动作明显更顺
- **伙伴更会护着你**：会盯住正在打你的人（哪怕离它很远），血量太低或空手遇到长老刺背时主动躲到你身后
- **突击者会记仇**：谁打了它就优先还击，也可能把你身边的伙伴当成目标（不想这样可在配置里关掉）
- **伙伴行动更连贯**：救援、包扎、自卫、崩溃、拥抱安慰、守夜、听命令会按紧急程度排队，急事不会被打断后一直卡着
- **寻路更靠谱**：以前算不出来的同高度小缺口、贴墙翻越、绳索换乘现在会走了；传送落点更讲究遮挡，不会直接出现在你面前；你自己走通的路线会被 NPC 学去用
- **新命令**：`npcai` 看最近那个 NPC 此刻在想什么，`npcnav` 看寻路统计
- **修复**：伙伴"解脱"后苏醒会一直蹲着不动；伙伴受伤后可能再也不给自己处理伤口

### v0.9.0 - 寻路 v3：动作契约、绳操作与玩家足迹学习

**新增**

- **显式动作契约 (Pathfinding v3)**：规划层把动作原语（Jump / Drop / CrouchJump / WallClimb / JumpWallClimb / Climb / Bounce）连同目标点一起交给运动层，Motor 以"当前计划动作"为最高优先级输入，崖边保护/头顶净空/无进展抑制不再与计划打架
- **新机动原语**：
  - CrouchJump：3 格净空隧道内保持蹲姿直接起跳，不再"先站起 → 撞头"
  - JumpWallClimb：助跑跳贴墙 + 连续蹬墙上顶合并为一条边，A\* 一次规划即可覆盖"跳向墙 → 蹬墙 → 翻上"
- **规划感知的完成判定**：空中动作要求"曾滞空 + 落地"，蹬墙类动作允许空中直接接续，连续动作链不再被重置打断
- **攀爬绳操作组合 (v3.1)**：地面跳/蹬墙途中空中抓绳、爬到绳顶跳离再接蹬墙、绳中段侧移跳上平台、沿绳下降（不再只能 Drop）；跳离后 1.5s 抓绳冷却，防止"跳离绳端 → 空中又抓回同一根绳"
- **物理仿真可达性 (NpcTraversalSim)**：跳跃/落差判定改用与原生 Body 同口径的逐帧物理仿真（重力、驱动力、碰撞盒扫掠、台阶抬升），消除旧解析抛物线造成的"规划通过、执行必败"边
- **玩家足迹经验边 (PlayerTrail)**：采集玩家真实走过的腾空段（离地 → 落地，位移 ≥3 格）作为"已被玩家验证"的边注入路点图，让 NPC 能走建模不出来的地形；同一条边连续失败 3 次自动停用
- **玩家操作记录器**：把玩家的移动/跳跃/蹲下/抓绳序列写进日志（`[Oracle]`），供与 NPC 侧 `[Motor]` 日志逐条对照、校准 NPC 能力参数

**改进**

- **蹲姿判定修正**：能否站起改为按"头顶净空"判定（不再用整个站立盒，避免恒判可站立被强制站起撞头）；请求蹲下当帧即推进蹲姿并同步碰撞盒，进入蹲姿更及时
- **绳上到达判定**：改用 `climbableProgress`（沿绳弧长）而非世界距离
- **追赶传送可靠性**：落点候选采样 12 → 24；同一侧连续 3 次搜索失败自动换侧，深层地形不再永久传送失败
- **联机 (KrokMP)**：NPC 目标选择使用多人感知的玩家 Body；服务器驱动的 NPC 跳过 NetBody 插值；世界生成的生成检查加门控
- **同节点多动作边**：A\* 记录实际选中的边动作，`Climb 下 / Drop` 并存时不再串动作

### v0.8.0 - 联机 NPC 指令同步

- 客户端可通过 KrokMP 消息层对远端同伴下指令（跟随 / 待命 / 集合），服务器按归属者鉴权后执行，带交互锁防冲突
- 多玩家检测：NPC 扫描全部存活玩家并按视线选择最近目标
- KrokMP 原生搬运：倒地同伴可被搬运，命令菜单出现"搬运"选项
- KrokMP 延迟加载：模组先于 KrokMP 加载时逐帧重试初始化，运行期检测到后重打客户端补丁

### v0.7.0 - v0.7.4

- **v0.7.4**：陷阱感知（尖刺/地雷/捕熊夹/铁丝网等）+ 同伴方向性警示、动物战斗、同伴装备重构、寻路与移动改进、传送可靠性
- **v0.7.3**：前期平衡与修复
- **v0.7.2**：同伴枪械战斗、NPC 自我治疗、玩家开关项、突击者装备重构
- **v0.7.1**：寻路性能优化、击杀归属与技能隔离修复
- **v0.7.0**：NPC 存档/读档、NPC 库存查看、伤口查看修复

### v0.6.0 - 伙伴情感系统

**新增**

- **伙伴情绪模型 (CompanionEmotion)**：双量情绪轴 Mood（-100~+100）/ Trauma（0~100）驱动行为变化
  - 陪伴光环：伙伴靠近玩家时 Mood 缓慢回升（上限 +40），远离时孤独下降
  - 离散情绪事件：目睹玩家受击/濒死/自残/死亡、自身受击、完成急救、被喂食/给予物品/拥抱、首次击杀等，各有去抖冷却与数值权重
  - 心情分层：Content（满足）/ Calm（平静）/ Anxious（焦虑，缩短跟随距离）/ Breaking（崩溃）
  - 崩溃进程：Breaking 持续 60s → Crisis（蹲地崩溃），Crisis 无人理会 300s → Despair（绝望），玩家安慰/拥抱可中断恶化
- **自残干预 (SelfHarmerIntervenePatch)**：玩家触发自残时，25 格内的存活伙伴紧急奔赴阻拦（取消本次自残、180s 冷却）；伙伴不在场则正常发生，归属伙伴遭受 Mood/Trauma 重击
- **Mindwipe（解脱）流程 (CompanionMindwipe)**：1:1 复刻原生 WipeRoutine 抽搐演出（遗言→抽搐→昏睡→苏醒为麻木躯壳），NPC 适配（位置音源、跳过玩家专属 UI）
  - 好感度分级遗言（≥50 深情版），censorMood 开启时去激烈化（不 Ragdoll、温和遗言）
  - 20 格内玩家目睹伙伴自我了断 → traumaAmount +20
  - 苏醒后 Mood/Trauma 永久锁 0，情感行为全部关闭，台词池切换为"……"
- **伙伴自定义名 (CompanionNameStore)**：命令菜单新增"取名"选项，按 CompanionId 持久化到本地 JSON 文件（跨层不丢失，限长 16 字符）
- **扩展医疗任务**：急救从仅绷带扩展到夹板（Splint）与消毒（Disinfect），复用原生 useLimbAction
- **30+ 条新台词**：安慰、拥抱、自残干预、崩溃、遗言、首次击杀、守夜、深夜交心、安全确认、库存播报等中英双语台词
- **调试命令**：`npcemotion mood|trauma|affection|trigger`（trigger: comfort/hug/crisis/despair/intervene/mindwipe）

**改进**

- 命令菜单新增"拥抱"/"安慰"/"解脱"（二次确认）/ "取名"按钮
- `NpcBehaviorBase` 新增 `TickExtra` / `OnTargetKilled` 扩展钩子
- `NpcController` 新增 `GetDisplayName` 统一出口（自定义名优先），联机名字通道同步自定义名
- `NpcNativeSuppressor` 新增睡眠豁免集合（mindwipe 昏睡演出期间允许 sleeping=true）
- `NpcDialogueHandler` 昏迷/睡眠中不说话，mindwiped 后切换"……"台词池
- `CompanionSnapshot` 快照新增情绪数据（Mood/Trauma/IsMindwiped/FirstKillDone/FarewellDone）与自定义名持久化
- 鼠标悬停 tooltip 使用自定义名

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
- **威胁表目标选择**：优先处理刚打自己的目标；可把伙伴也列为目标（`Behavior > RaiderTargetCompanions`，权重可调）

### 同伴 (Companion)

- **命令菜单**：悬停 NPC 按 E 打开命令菜单（跟随/待命/集合/急救/给予物品/喂食/拥抱/安慰/解脱/取名）
- **战场急救**：检测到玩家失血/疼痛/昏迷时自动接近施放（2.5s 引导），消耗绷带止血镇痛，扩展夹板/消毒任务
- **追赶传送**：距离 20-45 格冲刺追赶（×1.6 速度），超过 45 格且离屏时安全传送至玩家附近
- **自卫战斗**：威胁表取最高分可见威胁，交战距离取"到伙伴 / 到主人"的较小值（持枪取射程），血量低于 30% 或无枪遇长老刺背时撤至玩家身后
- **任务仲裁**：急救 / 救援 / 自卫 / 自疗 / 情绪崩溃 / 社交 / 守夜 / 命令按档位竞争，高优先级动作不再被固定分支顺序挡住
- **情感系统**：双量情绪模型（Mood/Trauma），陪伴光环/孤独/崩溃进程驱动行为变化；主动安慰玩家、拥抱互动、自残干预；绝望时可"解脱"（Mindwipe，永久麻木）
- **好感度系统**：急救成功/喂食/拥抱积累好感度，解锁深情遗言、深夜交心等台词
- **自定义命名**：给伙伴取专属名字，跨层持久化不丢失

### 寻路系统 (v3.2 架构)

- **SurfaceNavigator**：输入序列规划管线（默认管线），规划一段逐帧输入脚本交给执行层回放；无法处理时回落旧反应式管线
- **WorldGrid**：规划层唯一地形源（直读 `worldBlocks` 的 64×64 区块缓存 + 动态障碍叠加 + 液体实时查询）
- **SurfaceGraph / ManeuverGen**：地面段图 + 用离散输入原语（Jump / WalkOff / WallChain / Rope）前向仿真生成带脚本的机动边
- **SurfacePlanner / PlanExecutor**：段图 A\*（跨帧增量）→ 逐帧回放 + 闭环纠偏 + 空中恢复 + 落地换段重规划
- **NpcMotor**：按"计划动作"执行的运动层，统一处理障碍跳/跨隙跳/蹲跳（CrouchJump）/蹬墙攀爬/助跑跳墙（JumpWallClimb）/空中抓绳/坠落保护/自动蹲下
- **NpcPathfinder**：A\* 路点图寻路引擎（节点 = block + 姿态，边 = 动作原语），TerrainBitmap 固体缓存 + 空间网格建边 + LRU 路径缓存 + 失败负缓存
- **NpcTraversalSim**：统一物理仿真器，用与原生 Body 同口径的物理语义校验跳跃/落差可达性
- **PlayerTrail**：玩家足迹经验边——把玩家实测走过的路线当作"已验证边"注入路点图，反复失败自动淘汰
- **RegionGraph**：32×32 区域 flood fill（2 列宽 × 3 格高身体截面感知），portal 提取与配对，全局可达性判定
- **FollowPath**：直扑优先（LOS 可达直接追踪），双向驻留防横跳，目标不可达协议（锚定守望 + 定期复查）
- **路径动作**：Walk / Stand / Jump / Drop / Crouch / CrouchJump / WallClimb / JumpWallClimb / Climb / Bounce

### 其他

- **Together 联机兼容**：检测到 Together（KrokMP 继任，程序集 `CasualtiesMP`）时同步 NPC 生成 / 外观 / 名字 / 血量 / 指令 / 搬运 / 背包查看；未安装时按单机运行
- **控制台命令**：`npcspawn` / `npcremove` / `npclist` / `npcnav` / `npcai` 等（注册于原生控制台，带自动补全）
- **多语言支持**：中英文双语，支持自定义语言文件
- **目录外置 JSON**：NPC 属性可经 `CUMoreNpcMod.npcs.json` 运行时调参（负数/-1 不覆盖）
- **自动更新**：游戏内检查 GitHub Releases，支持一键下载安装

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
│   ├── NpcKrokMpCompat.cs        # 联机门面（Together 检测与委托，未安装时纯单机）
│   ├── Multiplayer/
│   │   ├── TogetherBackend.cs    # Together 后端（编译期绑定 CasualtiesMP，无字符串反射）
│   │   └── NpcNetworkWire.cs     # NPC 协议线格式层（Together 自定义消息通道）
│   ├── NpcFeedbackScope.cs       # 本地玩家反馈边界（当前调用域的主体身体栈）
│   └── NpcNetNaming.cs           # 联机命名
├── Controller/                   # 控制器
│   ├── NpcController.cs          # NPC 控制器（生命周期、简化生命模型、行为驱动）
│   ├── NpcSpawnManager.cs        # 生成管理器（世界生成注入、运行时补充、场景生命周期）
│   └── NpcCommandMenu.cs         # 命令菜单（E 键交互、OnGUI 自绘）
├── Behavior/                     # 行为系统
│   ├── NpcBehaviorBase.cs        # 行为基类（意图单出口 Apply + 感知/威胁表/冷却 + 任务仲裁分发 + 旧 FSM 回退）
│   ├── NpcIntent.cs              # 意图单出口（Move 持久 / Look 优先级 / Crouch 逐帧）
│   ├── NpcBehaviorFactory.cs     # 行为工厂（注册表模式，支持外部 Mod 注册自定义行为）
│   ├── NpcTarget.cs              # 统一目标抽象（ITarget: 玩家/NPC/动物 + 阵营警报广播）
│   ├── Arbiter/                  # 任务仲裁器
│   │   ├── NpcTask.cs            # 任务基类（Score/Enter/Tick/Exit + 档位 + 护盾 + 超时）
│   │   ├── NpcTaskArbiter.cs     # 仲裁循环（档位降序 + 同档滞回 + 抢占退出 + 切换日志）
│   │   └── CooldownTable.cs      # 集中冷却表（每帧无条件递减）
│   ├── Perception/               # 感知层
│   │   ├── NpcBlackboard.cs      # 行为统一只读视图（Senses/Combat/Threats/Inventory）
│   │   ├── ThreatBook.cs         # 威胁表（受击/护主/可见敌对 NPC/动物 + 权重与记忆）
│   │   ├── NpcDamageEvent.cs     # 伤害事件（攻击者/动物/来源/严重度）
│   │   ├── NpcInventoryCache.cs  # 背包缓存（按需失效）
│   │   └── CompanionOwnerView.cs # 伙伴归属者视角（联机按主人 Body 判定）
│   ├── SurfaceNavigator.cs       # 输入序列规划入口（规划 + 回放，Unavailable 回落旧管线）
│   ├── WorldGrid.cs              # 区块地形缓存（直读 worldBlocks + 动态障碍）
│   ├── SurfaceGraph.cs           # 地面段图（Span 采样与邻接）
│   ├── SurfacePlanner.cs         # 段图 A*（跨帧增量 + Partial 最近可达段）
│   ├── ManeuverGen.cs            # 机动边生成（输入原语前向仿真 + 起跳窗口）
│   ├── PlanExecutor.cs           # 输入脚本回放（Approach/Replay/Recover/Land）
│   ├── NpcMotor.cs               # 运动层（按计划动作执行：障碍跳/蹲跳/蹬墙/助跑跳墙/抓绳/坠落保护/自动蹲下）
│   ├── NpcPathfinder.cs          # A* 寻路引擎（动作原语边）+ 路径跟随 + RegionGraph 区域连通性分析
│   ├── NpcTraversalSim.cs        # 统一寻路物理仿真器（可达性与执行层同口径）
│   ├── PlayerTrailRecorder.cs    # 玩家足迹采集（离地 → 落地 段）
│   ├── PlayerTrailRegistry.cs    # 玩家足迹经验边注册表（注入建图 / 失败淘汰）
│   ├── NpcSenses.cs              # 感知系统（玩家/动物/敌对 NPC 扫描 + LOS + 记忆 + 战斗处理器）
│   ├── NpcCatchUp.cs             # 同伴追赶/离屏传送
│   ├── RaiderBehavior.cs         # 突击者（任务集：投降/撤退/交战/动物/搜索/自疗/游荡）
│   ├── CompanionBehavior.cs      # 同伴核心（命令/追赶/装备/任务集注册）
│   ├── Companion/                # 同伴任务与子系统
│   │   ├── CompanionBehavior.Emotion.cs  # 情绪行为分支
│   │   ├── CompanionBehavior.Items.cs    # 物品/喂食/分享药品
│   │   ├── CompanionMedical.cs           # 医疗动作（绷带/夹板/消毒/输液）
│   │   ├── CompanionTask.cs              # 任务基类 + 档位定义
│   │   └── Tasks/                        # 救援/止血/干预/自卫/自疗/崩溃/护理/拥抱/守夜/命令
│   ├── CompanionEmotion.cs       # 伙伴情绪模型（Mood/Trauma 双量 + 崩溃进程）
│   ├── CompanionMindwipe.cs      # Mindwipe（解脱）流程驱动器
│   ├── PatrolBehavior.cs         # 巡逻行为
│   ├── GuardBehavior.cs          # 守卫行为
│   ├── WanderBehavior.cs         # 游荡行为
│   └── DefensiveBehavior.cs      # 防御行为
├── Ecology/                      # 生态系统
│   ├── CompanionSnapshot.cs      # 同伴跨层快照（含情绪/自定义名持久化）
│   ├── CompanionNameStore.cs     # 伙伴自定义名持久化存储
│   └── ...                       # 生命周期/生成/回收
├── Patches/                      # Harmony 补丁
│   ├── NpcNativeSuppressor.cs    # 原生逻辑抑制（跳过玩家专属系统，放行血液循环）
│   ├── NpcEntityPatches.cs       # 玩家攻击命中 NPC、鼠标悬停显示名称
│   ├── CompanionEmotionPatches.cs # 自残干预（拦截 SelfHarmer.AttemptHarm）
│   ├── NpcSpriteSkinPatch.cs     # Sprite setter 拦截（皮肤替换）
│   ├── ConsoleCommandsPatch.cs   # 原生控制台命令注册
│   ├── PantSoundBarkPatch.cs     # 同伴命令集合语音过滤
│   ├── TerrainPatch.cs           # 地形变更寻路缓存失效
│   ├── NpcFeedbackIsolation.cs   # 玩家专属反馈隔离（音效/震屏/调速/提示/闪屏/音乐）
│   ├── NpcCoUtilsIsolation.cs    # 定时效果隔离（每个 NPC 独立 CoUtils）
│   └── NpcKrokMpClientPatches.cs # Together 客户端补丁
├── Debug/                        # 调试工具
│   ├── NpcDebugHotkeys.cs        # F10 详细日志开关
│   ├── PlayerOracleRecorder.cs   # 玩家操作序列记录（[Oracle] 日志，对照校准用）
│   └── NpcConsoleCommands.cs     # npcspawn/npcnav/npcai 等控制台命令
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
6. **AI 驱动**：行为层只提交 `NpcIntent`（移动 / 朝向 / 蹲姿），由基类 `Apply` 统一写入 `Body.moveDir` / `Body.targetLookPos`；移动执行走 `SurfaceNavigator`（输入序列规划）或 `NpcMotor`（反应式），物理与动画仍由原生 `Body.Update()` 处理

### 寻路 v3.2 架构

两层规划并存：默认走"输入序列"管线（仿真生成的机动边 + 逐帧输入脚本回放），"动作契约"路点图仍作为回落管线与区域可达性判定使用。

| 层级 | 组件 | 职责 |
|------|------|------|
| 数据 | `WorldGrid` | 地形唯一数据源：64×64 区块缓存（直读 `worldBlocks`）+ 动态障碍叠加 + 液体实时查询 |
| L0 | 原生 `Body` | 唯一真实运动入口：`Jump()` / `moveDir` / `climbingclaws` 连蹬 |
| L1 | `PlanExecutor` / `NpcMotor` | 执行层：前者逐帧回放脚本（Approach / Replay / 纠偏 / 空中恢复 / 落地换段），后者按 PlannedAction 执行反应式动作 |
| L2 | `SurfacePlanner` / `ManeuverGen` | 规划层：段图 A\*（跨帧增量、Partial 返回最近可达段）+ 离散输入原语（Jump / WalkOff / WallChain / Rope）前向仿真生成带脚本的机动边 |
| L2' | `NpcPathfinder`（`WaypointGraph`） | 动作契约路点图：节点 = block + 姿态，边 = 动作原语；LRU 缓存 + 失败负缓存（回落管线） |
| L2'' | `NpcTraversalSim` | 与 Body 同口径的逐帧物理仿真（重力 / 驱动力 / 碰撞盒扫掠 / 台阶抬升），统一"规划可达性"与"执行能力" |
| L2''' | `PlayerTrailRegistry` | 玩家足迹经验边：采集玩家实测路线注入图中，失败 3 次自动淘汰 |
| L3 | `SurfaceGraph` / `RegionGraph` | 地面段图（站立段采样与邻接）/ 32×32 区域 flood fill（2 列宽 × 3 格高身体截面感知）+ portal 配对 + BFS 可达性判定 |
| L4 | `SurfaceNavigator` / `NpcPathFollower` | 导航入口：搜索与执行状态机、失败计数移交不可达协议；动作链推进 + 直扑优先 + 双向驻留 + 锚定守望（定期复查） |

### 行为层架构 (v0.10 任务仲裁)

| 层级 | 组件 | 职责 |
|------|------|------|
| 感知 | `NpcSenses` + `ThreatBook` + `NpcInventoryCache` | 每帧刷新可见玩家 / 最近存活玩家，0.25s 节流扫描动物与敌对 NPC；威胁表按"受击 / 护主 / 可见"生成带权重与记忆的威胁条目 |
| 黑板 | `NpcBlackboard` | 行为只读视图（Senses / Combat / Threats / Inventory），任务不再各自扫世界 |
| 决策 | `NpcTaskArbiter` + `NpcTask` | 任务按档位竞标：`Score → Enter → Tick → Exit`；护盾防低档抢占，同档 1.25× 分数 + 0.5s 驻留防抖，超时 / 重试延迟 / 环形切换日志 |
| 任务 | Raider / Companion 任务集 | 每个任务只负责一种意图（交战 / 急救 / 崩溃 / 拥抱 / 守夜 …），进入与退出各自清理运行态 |
| 输出 | `NpcIntent` + `Apply` | 移动（持久）/ 朝向（优先级 Ambient < Task < Combat）/ 蹲姿（逐帧）在 Tick 末尾一次性写入 Body |
| 回退 | 旧优先级链 / FSM | `Behavior > TaskArbiter` 关闭时，同一组任务按旧固定顺序驱动，Patrol / Guard / Wander / Defensive 仍走原 FSM |

### 联机 (Together)

Together（KrokMP 继任，程序集 `CasualtiesMP`）是软依赖：编译期直接绑定其公开化程序集（签名漂移在构建期报错），运行时只有确认程序集已加载才触碰后端类型，未安装时按单机运行。

| 层级 | 组件 | 职责 |
|------|------|------|
| 门面 | `NpcKrokMpCompat` | 检测 Together 是否加载、缓存权威/客户端判定，所有联机调用先过这里 |
| 后端 | `TogetherBackend` | NetBody 生成 / 销毁、玩家列表与持久 ID、名称与血量同步、搬运、背包焦点、自定义消息注册 |
| 协议 | `NpcNetworkProtocol` + `NpcNetworkWire` | NPC 快照与指令消息；线格式层隔离 LiteNetLib 类型，消息名经 StableHash 映射为消息号 |

### 玩家反馈隔离

原生按"世界里只有一个 Body（本地玩家）"写死了大量玩家专属反馈：2D 音效、震屏、时间流速、提示、闪屏、音乐、让玩家说话、开关面板。NPC 是完整原生 Body，会误触发这些路径。

`NpcFeedbackScope` 维护"当前调用域主体"栈，`NpcFeedbackIsolation` 在身体 / 肢体 / 组件 / 协程 / 碰撞回调等主体明确处压栈，在反馈 API 汇点检查：主体是 NPC 时音效改到该 NPC 位置播放（内感 / 元叙事音静音），其余反馈一律跳过；无主体或主体是玩家时保持原生行为。`NpcCoUtilsIsolation` 用同样思路给每个 NPC 独立 `CoUtils` 实例，让定时药效落在正确的身体上。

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
| `Compatibility > CompatibilityMode` | `AutoSafe` | 检测到 Together 时的行为模式 |
| `WorldSpawn > MinNpcs` | `2` | 世界生成时最少生成的 NPC 数量 |
| `WorldSpawn > MaxNpcs` | `6` | 世界生成时最多生成的 NPC 数量 |
| `EventSpawn > MinNpcs` | `1` | 事件触发时最少生成的 NPC 数量 |
| `EventSpawn > MaxNpcs` | `3` | 事件触发时最多生成的 NPC 数量 |
| `Distribution > AllowDuplicateNpcs` | `true` | 是否允许同一类 NPC 在一次生成计划中出现多次 |
| `Distribution > SpawnCheckIntervalSeconds` | `5` | 世界内 NPC 补充检查的间隔（秒） |
| `Distribution > MaxConcurrentNpcs` | `20` | 同时存在于世界中的最大 NPC 数量 |
| `Distribution > Seed` | `0` | 确定性随机种子（0=运行时随机） |
| `Debug > LogGeneratedPlans` | `true` | 启动时是否在日志中输出生成计划 |
| `Debug > VerboseNpcLogs` | `false` | 详细诊断日志（寻路/蹬墙/传送/威胁决策，F10 切换） |
| `Pathfinding > InputSequencePlanner` | `true` | 输入序列规划管线（关闭回退旧反应式 `NpcMotor` 管线，`npcnav on/off` 可临时切换） |
| `Behavior > TaskArbiter` | `true` | 任务仲裁器（关闭回退旧优先级链/FSM，`npcai arbiter on/off` 可临时切换） |
| `Behavior > RaiderTargetCompanions` | `true` | 突击者是否把伙伴当攻击目标 |
| `Behavior > RaiderCompanionTargetWeight` | `0.8` | 伙伴作为目标时相对玩家的权重（0-2） |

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
- (可选) Together（KrokMP 继任，程序集 `CasualtiesMP`）- 联机兼容

## 调试

### 控制台命令

| 命令 | 说明 |
|------|------|
| `npcspawn [type] [count] [position]` | 生成指定类型 NPC（无参列出类型，position 支持 cursor/player/random/#,#） |
| `npcremove [type\|all] [count]` | 删除指定类型 NPC（按离玩家距离从近到远） |
| `npclist` | 列出当前活动 NPC（类型/血量/坐标/存活） |
| `npcnav [stats\|on\|off\|clear]` | 输入序列规划器开关与统计（规划/命中/部分/无路/预算，默认 stats） |
| `npcai [status\|log [n]\|arbiter on\|off\|config]` | 最近 NPC 的任务仲裁状态、切换日志（默认 8 条）、仲裁器开关/统计 |
| `npcemotion <sub> [args]` | 伙伴情绪调试：`mood <val>` / `trauma <val>` / `affection <val>` / `trigger <comfort\|hug\|crisis\|despair\|intervene\|mindwipe>` |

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
