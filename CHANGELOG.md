# 更新日志

## 2.3.2（2026-12-24）

### 变更

- **修复低等级中心区 sandbox 不生效**：该类地图服务端 `AdditionalHostilitySettings` 为 null，原 Prefix 直接 `return`。现在当表为 null 且当前构造的组 leader 为 `pmcBEAR`/`pmcUSEC` 时，构造内置 PMC 兜底表（含 pmcBEAR、pmcUSEC 两条，行为字段与 `sandbox_high`/`bigmap` 的 PMC 条目一致：`SavagePlayerBehaviour=Warn`、`BearPlayerBehaviour=ChancedEnemies`/`BearEnemyChance=100`、`UsecPlayerBehaviour=ChancedEnemies`/`UsecEnemyChance=100`），再走现有克隆 / Apply / 钉表 / 替换流程；非 PMC 组（scav、boss 等）保持原行为，直接返回不受影响。
- 新增 `[hostility] 服务端敌意表为空（leader=...），使用内置 PMC 兜底表（pmcBEAR + pmcUSEC）。` 日志便于验证。
- 版本号 2.3.1 → 2.3.2（`Plugin.cs` + `NoPmcTruce.csproj`）。

### 验证

- `./build.sh`：0 警告 0 错误。
- zip 结构沿用 2.3.1：`BepInEx/plugins/NoPmcTruce/NoPmcTruce.dll`、`NoPmcTruce.deps.json`、`LICENSE`、`README.md`。

## 2.3.1（2026-12-23）

### 变更

- **配置界面中英双语**：`Config.Bind` 的节名与描述同时给出英文与中文（节名形如 `1. Core Fix | 核心修复`，描述为英文正文 + `【中文】` 翻译段；键名、默认值、取值范围不变），面向国际社区的同时保留中文说明，开箱即用。
- 发行 zip 顶层改为 SPT 根目录布局（`BepInEx/plugins/NoPmcTruce/...`，含 `LICENSE` 与 `README.md`），解压到 SPT 根目录即装好（Forge 目录结构要求）。
- **默认构建改为 NuGet feed，不再要求本机有 SPT 安装、不再写死任何游戏路径**（社区可构建、可复制）：新增 `NuGet.Config`（SP-Tushonka 包源 + packageSourceMapping），`NoPmcTruce.csproj` 默认 PackageReference `BepInEx.Unity.IL2CPP` / `EscapeFromTushonka.GameLibs` / `SPTushonka.Modules`。分析器随 `SPTushonka.Modules` 自动带入，`src/analyzers/` 目录与对应的 `.gitignore` 条目移除。
- `-p:GameDir=<安装目录>` 保留为可选项：feed 未跟进新 SPT 版本时改用本机安装的 BepInEx / interop / sptushonka 程序集（`build.sh` 位置参数 / `GAME_DIR` 环境变量）。
- 去除 `build.sh` / `csproj` 里写死的本机游戏目录；README 构建段改为 feed 优先，适配 `1.3.5.1.48982`。
- 版本号 2.3.0 → 2.3.1（`Plugin.cs` + `NoPmcTruce.csproj`）。

### 验证

- `dotnet build src -c Release`（feed-only，无游戏安装）：0 警告 0 错误；产物大小/DLL 与本地引用模式一致。
- `dotnet build src -c Release -p:GameDir="D:\EFT-5.0"`（本地引用模式）：0 警告 0 错误。
- 分析器 `SPTushonka.Analyzers.IL2CPP 1.3.5.1-48982.8` 随包加载、0 告警。

## 2.3.0（2026-12-16）

### 我干了什么（SPT 5.0 Mod 开发指南合规修复）

- 通读 `D:\EFT-WORKS\WiKi\5.0 mod\AGENT-GUIDE-SPT-5.0.md`（SPT Wiki head d18c6cddfc），逐条对照 5 个源码文件。
- **P0 合规修复**：三处 patch 全部由直接 Harmony（`[HarmonyPatch]` + `harmony.PatchAll`）迁移到 SPT 强制的 `ModulePatch` 体系（`SPTushonka.Reflection.Patching`）：
  - `BotCreationData.ChooseProfile`、`BotOwner.Create` 两个 postfix 与 `BotGroupHostility` 构造器的 prefix/postfix 全部改继承 `ModulePatch`、attribute 换 `[PatchPrefix]`/`[PatchPostfix]`；
  - `Plugin.cs` 用三个 `.Enable()` + `ModulePatch.Summarise()` 取代 `harmony.PatchAll`，并补 `[BepInDependency("com.sptushonka.core")]`；
  - 指南 SPT0014 明确「直接 Harmony 会被 SPT 禁用」，旧写法属「现在能用、升级即爆」的定时炸弹。
- **消除潜在 SPT0006**：`BotOwner.Create` 的 patch 目标改为显式传六个参数类型，避免未来新增重载时绑定到错误目标。
- **构建期分析器**：`src/analyzers/` 随仓库携带 `SPTushonka.Analyzers.IL2CPP`（从 SP-Tushonka feed 拉取），csproj 加 `<Analyzer Include>`，每次构建自动跑 SPT0001–SPT0404 规则。
- 版本号 2.2.0 → 2.3.0（`Plugin.cs` + `NoPmcTruce.csproj`）。
- 编译验证：0 警告 0 错误；反编译产物确认三个 patch 类均为 `ModulePatch` 子类、attribute 正确；旧 Harmony 标记全清零。
- 新增 csproj 对 `SPTushonka.Reflection.dll`（ModulePatch 所在程序集）的引用（Private=false，不打包）。

### 功能变化

无。本版是合规/健壮性修复，敌意修正逻辑与 2.2.0 完全一致；配置默认值不变。启动日志多一行 `No PMC Truce: N patch(es) applied`（SPT 官方汇总）。

## 2.2.0（2026-12-11）

### 我干了什么

- 排查确认「只装官方包 PMC 仍不互打」的原因：官方补丁只做第一层 Side 还原，没动敌意表——跨营仍是原版低概率，同营敌意条目原版缺失，所以依然不打。官方包不能替代本 mod。
- 确认本 mod 的 Side 还原与官方补丁幂等共存（`TryRestore` 写入前判断已是目标值就跳过），功能上无需适配 20261210 版本。
- `EnableSideRestore` 默认值 `true` → `false`：第一层交给官方，本 mod 专注第 2、3 层。保留旧版兼容——搭配 4.1.6 / 未打补丁的包时手动打开即可，否则敌意修正会因 Side=Savage 落到 Warn 而失效。
- 版本号 2.1.2 → 2.2.0（`Plugin.cs` + `NoPmcTruce.csproj`）。
- 更新 README：根因说明、配置默认值、验证示例，去掉「官方未修复」的旧表述。
- 编译验证：0 警告 0 错误。
- 安装到 `D:\EFT-5.0 BE\BepInEx\plugins\NoPmcTruce\`（DLL + deps.json）。
- 推送 GitHub：`Thousand00/No-PMC-Truce` master，commit `b16f458`。

### 官方修复（2026-12-10）

- 官方提交 `574d584c`「Add bot difficulty and PMC side patches」，新增 `SPTushonka.Custom/Patches/Bots/PmcBotSidePatch.cs`（约 1 KB），经 `PatchManager(this, true)` 默认启用。
- 做法：patch `BotCreationData.ChooseProfile` 的 postfix，按 `Settings.Role` 把 `Info.Side` 写回 `Bear` / `Usec`，抵消服务端 `BotController.cs:290-294` 把 PMC 压成 `Savage` 的行为。
- 能力边界：只还原阵营，不改敌意表。跨营概率仍是原版值（海关/森林 25%、灯塔 35%、立交桥/街区 15%、迷宫 75%），同营敌意条目原版缺失、仍永不互打。
- 一句话：官方修的是「把 PMC 当人看」，没修「让 PMC 互相开枪」。后者仍需本 mod。

## 2.1.2（2026-12-04）

- 敌意表改为整表克隆后替换，不再原地修改服务端下发的共享表，规避 use-after-free 风险；克隆表钉住防 GC，补异常钩子。
- 48982 海关实测：三个补丁点全部命中，`ChooseProfile` 还原 12 次（4 BEAR + 8 USEC）全部正确，插件零报错。

## 2.1.1（2026-12-03）

- 版本号更新 + 补充 48982 兼容性说明，代码逻辑与 2.1.0 完全一致。

## 2.1.0（2026-11-26）

- 初版：修复 SPT 5.0 里 USEC / BEAR 的 PMC 不互相攻击。三层方案——还原 Side、跨营敌意（AlwaysEnemies / 概率）、同营敌意（补齐原版缺失的概率项）。
