# Casualties: Unknown - More NPCs Mod

为《Casualties: Unknown Demo》添加更多NPC的BepInEx模组。NPC使用游戏原生角色系统（克隆 Experiment 对象），具备完整的肢体物理、动画和战斗系统。

## 功能特性

- **6种NPC类型**：巡逻侦察兵、守卫哨兵、游荡流浪者、猎杀追踪者、防御看守者、友好同伴
- **6种行为模式**：巡逻、守卫、游荡、追击、防御、跟随
- **3种阵营**：敌对（攻击玩家）、中立（被动）、友好（跟随玩家）
- **原生系统兼容**：NPC使用游戏原生 Body 组件，拥有完整的肢体系统、物理碰撞和动画
- **战斗系统**：NPC可攻击玩家肢体（造成流血、疼痛、骨折），玩家也可攻击NPC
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
│   └── NpcFramework.cs           # 配置管理、NPC目录、生成计划
├── Controller/                   # 控制器
│   ├── NpcController.cs          # NPC操作控制器（克隆Body、AI驱动、生命周期）
│   └── NpcSpawnManager.cs        # 生成管理器（世界生成、运行时补充）
├── Behavior/                     # 行为系统
│   └── NpcBehaviorBase.cs        # 行为基类 + 6种实现 + 工厂
├── Patches/                      # Harmony补丁
│   └── NpcEntityPatches.cs       # 禁用NPC输入、玩家攻击命中NPC
├── Debug/                        # 调试工具
│   └── NpcDebugHotkeys.cs        # F7/F8/F9 热键
├── Util/                         # 工具类
│   ├── I18n.cs                   # 多语言本地化
│   └── UpdateNotifier.cs         # GitHub自动更新
└── Lang/                         # 语言文件
    ├── EN.json
    └── zh_CN.json
```

### NPC加载机制

参考 KrokMP 联机mod的玩家加载机制，完全独立重写：

1. **预制体获取**：克隆游戏原生 `Experiment` 对象作为角色预制体（含完整 Body/Limb/Animator/Rigidbody2D）
2. **NPC创建**：实例化预制体 -> 获取 Body 组件 -> 添加 NpcController 脚本
3. **AI驱动**：通过设置 `Body.moveDir` 和 `Body.targetLookPos` 控制移动和朝向，由游戏原生 `Body.Update()` 自动处理物理和动画
4. **KrokMP兼容**：检测到KrokMP时通过反射调用 `NetBody.CreateNewNPC(pos, name)` 创建NPC，实现联机同步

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
