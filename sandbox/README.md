# 寻路离线沙盒（NavSandbox）

不用启动游戏，直接在**合成地图**（回归用）或**游戏导出的真实整层地图**上跑 Mod 的**真实算法源码**（建边 / 规划 / 执行器），用来快速迭代寻路改动。

## 怎么跑

```powershell
cd L:\CasualtiesUnknownMoreNpcMod\sandbox
dotnet run -c Release -- all --region 96 --pairs 20 --out out
```

命令：

| 命令 | 作用 |
|---|---|
| `gen` | 只生成合成地图并输出 `map.png` |
| `bench` | 逐段建边：ms/段、仿真/段、单步最大耗时、**单步最大仿真数**、按段宽分组、阶段占比 |
| `plan` | 随机起终点对跑 A*：Found/Partial/NoPath、跨帧数、步数、耗时 |
| `exec` | 规划 + 执行器回放：可规划对数与到达率、落点成功率、按段宽分组、轨迹图 |
| `all` | 以上全跑 |

常用参数：`--seed` `--w` `--h` `--region`（区域半宽，格） `--pairs` `--maxframes` `--scale`（PNG 每格像素） `--out` `--binary`（开窗口二分） `--verbose` `--startcell`（起点用段中心格，而不是 `ManeuverGen.FreeX` 找到的可站立位置；仅供对照）。
真实地图：`--map <文件>` `--cx` `--cy`（区域中心，格） `--dumpmap <文件>`（按导出布局写出） `--buildings N`（往合成地图塞测试建筑）。
身体参数：`--maxspeed` `--jumpspeed` `--forcem` `--slowdown` `--wallslide` `--legmult` `--gravity`。

产物（`out/`）：`map.png` `bench.png` `exec_1..3.png` `bench.csv` `plan.csv` `exec.csv` `blocked.txt`（exec 里每次 blocked 的现场记录）。
PNG 里：灰=地形、绿=毒地、蓝=打滑、深蓝=水、红=烫水、黄=绳索；段按宽度着色（红 ≤2 / 橙 3-5 / 黄 6-15 / 绿 >15）；白线=规划路径，青线=执行轨迹。

## 真实地图（游戏内导出）

1. 游戏里进到目标层，控制台执行 `npcnav dumpmap`（可带路径），得到 `CUMoreNpcMod_map_layer{层}_{时间}.bin`。
   文件是**整层**的：世界尺寸与层信息、方块网格、方块属性（毒性/打滑）、液体、竖直绳、Ground 层建筑碰撞体 AABB，整体 gzip。
2. 沙盒加载：

```powershell
dotnet run -c Release -- bench --map "M:\...\CUMoreNpcMod_map_layer0_20261210_235959.bin" --cx 512 --cy 300 --region 96 --out out_real
```

`--cx/--cy` 是区域中心（格坐标，默认地图中心），`--region` 是半宽。渲染只画这个窗口（窗口超过 4096 像素时自动降 scale），
所以整层 1024×1024 也不会出超大 PNG。PNG 里紫框 = 建筑碰撞体 AABB。

不改游戏也能验证加载器：`--dumpmap <文件>` 把当前地图按同一布局写出，再用 `--map` 读回，建边结果必须逐段一致。
已验证：合成地图与带 6 块测试建筑的地图往返后，`xMin/xMax/width/y/sims/edges/maxStepSims` 全 0 差异。

`--buildings N` 往合成地图里塞 N 块测试建筑，用来确认桩物理确实被 `WorldGrid.ApplyDynamic` 采信
（实测 6 块建筑让段数 73→77、总仿真 10098→10635、总边数 521→547）。
### 各层统一仿真

`run_all_maps.ps1`：扫描游戏目录里的 `CUMoreNpcMod_map_layer*.bin`（每层取最新一个），逐层跑整层 `bench` + `exec`，
日志与产物写到 `out_layers/layer{N}_{bench,exec}`。

```powershell
cd L:\CasualtiesUnknownMoreNpcMod\sandbox
powershell -ExecutionPolicy Bypass -File .\run_all_maps.ps1
powershell -ExecutionPolicy Bypass -File .\run_all_maps.ps1 -ExecRegion 128 -Pairs 30
```

默认 `--region 4000`（整层）；`exec` 的 `--region` 可用 `-ExecRegion` 收窄。脚本是纯 ASCII（PowerShell 5.1 读无 BOM 的 .ps1 会按 ANSI 解码，中文会变乱码）。

导出地图前请确认游戏里装的是带绳索导出修复的 DLL，否则 `dumpmap` 会写出 0 根绳索
（`MapDump` 现在导出前强制 `NpcTraversalSim.RefreshRopes(force: true)`，并在控制台回显绳索数 / Climbable 总数 / 未激活数）。

## 沙盒测的是什么

工程通过 `<Compile Include>` **直接链接** `CUMoreNpcMod/Behavior` 下的
`NpcTraversalSim` / `WorldGrid` / `SurfaceGraph` / `ManeuverGen` / `SurfacePlanner` / `PlanExecutor`。
改算法源码后沙盒立刻跟着变，不需要同步副本，也不会分叉。

桩（`Shims/`）只提供算法真正用到的 13 个外部类型：

- `UnityEngine`：Vector2/Vector2Int/Vector3/Bounds、Mathf、Time（沙盒手动推进）、Physics2D（重力 -55，其余查询返回空）、Collider2D/Rigidbody2D/BoxCollider2D/Transform/LayerMask。
- 游戏对象：`WorldGeneration`（worldBlocks + halfWidth/halfHeight + GetBlockInfo）、`FluidManager`、`Climbable`、`BuildingEntity`。
- `Body`：内部用 `NpcTraversalSim.State` 承载物理，`FixedUpdate()` 调 `Step` 推进，再把状态镜像回
  grounded / jumpCooldown / sliding* / crouchAmount / currentClimbable 等字段，所以 `PlanExecutor` 读到的东西和仿真器一致。
  `Jump()` 只做原生门控（冷却 / 地面 / 土狼 / 液体 / 蹬墙窗口），速度与冷却由下一步 `Step` 施加；
  `SetCrouchRequested` 会显式传蹲姿半高——不这样做身体钻不进 3 格高的通道，会被 `BlockedTimeout` 判失败（实测到达率从 40% 升到 94%）。
- Mod 内部：`NavQuery.GroundMask`、`SurfacePrewarm.NoteBucket`、`NpcTrapAwareness`（恒无陷阱）、`NpcDbg`、`NpcNativeSuppressor`。

身体参数默认取游戏实测：max=25.4、jump=25.4、force/m=81、drag=0、dt=0.02、重力 -55、col 1.6×5 edgeRadius 0.1。
`slowdownAmount` / `wallSlideSlowdown` 游戏预制体值未实测，默认用 `Params.FromBody` 的兜底值（0.2 / 0.1），可用参数覆盖。

## 怎么读结果（重要）

- **仿真次数是确定性的**（同种子同参数每次完全一致），**毫秒数有噪声**：本机同参数两次运行 ms/段 可差 20%。
  所以 A/B 优先看仿真次数、阶段占比、落点成功率；毫秒只在同一次运行内做相对比较。
- 工程已关闭分层 JIT（`TieredCompilation=false`）：否则 Tier0→Tier1 的晋升时机会让两次运行差一倍。
- **绝对耗时不能和游戏内比**：沙盒是 CoreCLR 全优化，游戏内是 Unity Mono，实测 ms/sim 0.022 vs 0.066（约 3 倍差距）。
  游戏内"单步可达 15ms"在沙盒里复现不出来（这里单步最大 1.6ms），要衡量分步粒度请用**单步最大仿真数**（当前 10）。

## 与游戏的差异

- 建筑等动态障碍只在**真实地图**里还原（按导出的 AABB 做矩形相交，游戏里是真实碰撞体形状）；合成地图默认没有建筑。
  没有陷阱代价，没有 NPC 互相碰撞。
- 地图是合成的：平台宽度分布刻意偏向窄段（≈50% ≤2 格），并带竖井、洞穴、水池、短绳与 25–40 格长绳竖坑；
  真实世界的地形分布不同，绝对数值不可直接对比，**趋势与 A/B 差异**才有意义。
- 液体是静态快照（游戏里 FluidManager 每帧流动）。
- 执行器按 1 渲染帧 = 1 物理帧驱动；游戏里两者可能不同步。

## 执行器卡死（blocked）与助跑

`blocked` 来自 `PlanExecutor.Drive`：有方向输入但 `|vel.x| < 0.3` 连续超过 `BlockedTimeout = 1.5s` 就判 `Failed`。

- **起点**：沙盒默认用 `ManeuverGen.FreeX` 找可站立起点。旧行为把身体摆在段中心格，1 格宽段紧邻实心格时半宽 0.9 会嵌进墙里，
  而仿真器没有脱困逻辑（`TryStepUpNative` 明确「射线起点在实心里：不处理」）。`--startcell` 保留旧行为。
- **blocked 现场**（`blocked.txt`）：pair / frame / kind / 是否嵌进实心 / pos / vel / grounded / crouch / moveX / 所站段，外加周围地形字符图。
  诊断时**必须用 `WorldGrid.WorldToGridF(pos)` 换算**，不要把格坐标和世界坐标混用（混用会得到「嵌进实心=0」的假结果）。
- **助跑体检**（bench 末尾）：口径与 `PlanExecutor.FailRunup` 一致——统计「需要助跑」和「助跑不可能」的边数与类型。
  `ManeuverGen.ReachLimit(span, dir)` 给出身体中心在该方向能到达的极限（端点外 y..y+4 任一行实心时退 0.4），执行器与建边共用。

## 当前基线（种子 12345、192×96、整图、`all`）

- 段 73 个（≤2 格 28、3-5 格 19、6-15 格 17、>15 格 9），ms/段 avg 3.27 / p90 9.31，仿真/段 avg 136 / p90 343，单步最大仿真数 10（绳索/蹬墙链/窗口都切成"一次仿真一步"后，从 39 降下来；剩余 10 来自 walkoff 与 jump 的 `FanOut`）。
- 阶段占比：jump 39.4%、window 37.3%、wallchain 9.3%、rope 8.2%、walkoff 5.8%。
- 助跑体检：边 517，需要助跑 102，助跑不可能 14（全是 WalkOff）。
- 规划 20 对：Found 7、Partial 8、NoPath 5；规划器单帧最大 8.53ms。
- 执行 20 对：可规划 14 对，其中到达 11 对（79%）；launched 49 / landedOnTarget 40（82%），wrongSpan 4、aborted 5、recovered 10，平均重规划 3.4 次，blocked 1 次。
- 窗口二分（`--binary`）把 window 阶段仿真数与耗时各降约 10%，总 ms/段 降约 4%，收益很小。

### 真实地图基线（层 0，1024×1024，绳索 0，建筑碰撞体 207）

- 整层 bench：段 10,148、边 70,972、仿真/段 avg 85 / p90 214、单步最大仿真数 10；
  阶段占比 window 45.5% / jump 38.0% / walkoff 9.7% / wallchain 6.8% / rope 0%。
- 助跑体检：需要助跑 21,316，助跑不可能 7,860（全是 WalkOff，约 11%）。
- `exec --region 128`：可规划 17/20，到达 11（65%）；launched 91 / landedOnTarget 73（80%），wrongSpan 3、aborted 29、
  平均重规划 3.7 次，run-up 快速判失败 14 次，blocked 1 次。

注意：`all` 会先跑 bench，plan/exec 阶段边缓存已经是热的（所以 Found 的跨帧数与耗时接近 0）。
想看冷启动规划开销，请单独跑 `plan`（它会重新收集段并从空缓存开始）。

## 仓库自带的真实地图

`sandbox/maps/` 里有层 0–10 共 11 张真实地图导出（约 2 MB），不装游戏也能复现真实地图上的建边/规划/执行结果：

```powershell
cd L:\CasualtiesUnknownMoreNpcMod\sandbox
dotnet run -c Release -- bench --map .\maps\CUMoreNpcMod_map_layer0_20261211_164229.bin --region 4000 --out out_l0
powershell -ExecutionPolicy Bypass -File .\run_all_maps.ps1 -MapDir .\maps -OutRoot .\out_layers
```

重新导出：游戏里进到目标层，控制台执行 `npcnav dumpmap`，把新文件放进 `sandbox/maps/` 即可。
