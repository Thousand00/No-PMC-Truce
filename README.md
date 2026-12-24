# No PMC Truce

修复 SPT 5.0（EFT 1.3.5.1.48982）里 **USEC 与 BEAR 的 PMC 不互相攻击**的问题。

- GUID：`com.dsh.nopmctruce`
- 版本：2.3.2
- 依赖：BepInEx 5（IL2CPP）、sptushonka（SPT 客户端本体）

## 根因

SPT 服务端在下发 bot 前把每个 PMC 的阵营压成 Savage（`BotController.cs:290-294`，注释写明客户端要求如此）。4.1.x 由客户端补丁在 `BotCreationData.ChooseProfile` 里还原；**2026-12-10 起的 5.0x-dev 官方包已重新带上 `PmcBotSidePatch`**（编在 `SPTushonka.Custom.dll` 里），默认启用。该补丁只还原 Side，不碰敌意表，所以装了官方包的 PMC 仍按原版低概率判定——这正是本 mod 要补的部分。

于是客户端里所有 PMC 的 `Profile.Info.Side` 都是 `Savage`，USEC / BEAR 只剩 `Settings.Role`（51 / 52）的区别。而敌意判定按**目标的 Side** 选行为字段：Bear→`BearPlayerBehaviour`、Usec→`UsecPlayerBehaviour`、**Savage→`SavagePlayerBehaviour`**。地图数据里 PMC 条目的前两者是 `ChancedEnemies`，后者是 `Warn`（只警告不攻击）——所有 PMC 作目标都落到最后一档，服务端那份敌对的表被完全旁路。

## 修复

三层，都只改客户端内存，不碰配置文件与游戏文件。

**1. 还原阵营（旧版兼容兜底，默认关闭）** — 官方 5.0x-dev 包已含 `PmcBotSidePatch`，这层默认无需本 mod 插手。只有搭配未修 Side 的旧版时才需手动开启 `EnableSideRestore`：在 `BotCreationData.ChooseProfile` 与 `BotOwner.Create` 两个 postfix 里，把 pmcBEAR 的 `Info.Side` 写回 `Bear`、pmcUSEC 写回 `Usec`。写的是 `ProfileInfo._Side_k__BackingField`，因为 5.0 里 `Info.Side` 的 setter 是 protected。该逻辑是幂等的（已是目标值就跳过），与官方补丁共存不会冲突。

**2. 跨营敌意** — 在 `BotGroupHostility` 构造前修正服务端下发的敌意表，只动 pmcBEAR / pmcUSEC 条目里指向对方的项。2.1.2 起改为**克隆后替换**：整表深拷贝一份交给原版构造器，服务端下发的那份共享表一个字节都不动（见下方「关于 2.1.2」）。

部分地图（如低等级中心区 `sandbox`）服务端下发的 `AdditionalHostilitySettings` 为 null，原实现会直接跳过。2.3.2 起，遇到空表且当前构造的是 `pmcBEAR` / `pmcUSEC` 组时，插件会构造一份内置 PMC 兜底表（行为字段与 `sandbox_high` / `bigmap` 的 PMC 条目一致），再进入上述克隆 / 修正流程；非 PMC 组（scav、boss 等）保持原样跳过。

**3. 同营敌意** — 原版同阵营永不互打，因为数据里根本没有「指向自己阵营」的概率项，查不到就不掷骰。这里补上该条目，让不同小队的同阵营 PMC 也能开战。小队内部不受影响。

## 配置（F12）

| 节 | 项 | 默认 | 说明 |
|---|---|---|---|
| 1. 核心修复 | `EnableSideRestore` | `false` | **旧版兼容兜底**。官方包已修 Side，默认关闭；搭配未修 Side 的旧版（4.1.6 / 未打补丁的包）时才开 |
| 1. 核心修复 | `EnableHostilityTuning` | `true` | 第 2、3 层的总开关 |
| 2. 跨营敌意 | `Behaviour` | `AlwaysEnemies` | `RespectBackend` 按服务端原值 / `Chanced` 按概率 / `AlwaysEnemies` 无条件敌对 |
| 2. 跨营敌意 | `Chance` | `-1` | `Chanced` 模式下的跨营概率。`-1` 不干预，沿用原值（海关/森林 25、灯塔 35、立交桥 15、迷宫 75） |
| 3. 同营敌意 | `EnableSameFaction` | `true` | 同阵营不同小队之间也可开战 |
| 3. 同营敌意 | `SameFactionChance` | `100` | 同营概率，与跨营独立。`-1` 恢复原版 |
| 4. 关系修正 | `RemovePmcFromNeutral` | `true` | 把对手从 Neutral 移除（中立优先级高于概率） |
| 4. 关系修正 | `RemovePmcFromAlwaysFriends` | `true` | 把对手从 AlwaysFriends 移除（友好优先级最高） |
| 4. 关系修正 | `KeepZryachiyFriendly` | `true` | 保留与 Zryachiy 系（29/30/38/40）的友好，否则会和灯塔守卫打起来 |
| 5. 诊断 | `Verbose` | `false` | 每个补丁点首次命中、每次改动都打日志 |

想要原版手感：`Behaviour = RespectBackend`、`EnableSameFaction = false`。

## 安装

把下载的 zip **解压到 SPT 根目录**（覆盖 `BepInEx/`），即得 `BepInEx/plugins/NoPmcTruce/NoPmcTruce.dll` 与 `NoPmcTruce.deps.json`。包内另含 `LICENSE` 与 `README.md`，可忽略或留存。

配置界面默认中英双语：`Config.Bind` 的节名与描述同时给出英文与中文（节名形如 `1. Core Fix | 核心修复`，描述为英文正文加 `【中文】` 翻译段），键名与默认值不变，开箱即用，无需额外汉化文件。

卸载：删 `BepInEx/plugins/NoPmcTruce/` 目录，**并删** `BepInEx/config/com.dsh.nopmctruce.cfg`，否则重装会沿用旧设置。

## 验证

开 `Verbose = true` 后看 `BepInEx/LogOutput.log`：

```
No PMC Truce 2.3.2 已加载（Side 还原=False，敌意调整=True，跨营=AlwaysEnemies/-1，同营=True/100）。
No PMC Truce: 3 patch(es) applied
[restore/ChooseProfile] pmcUSEC: Savage -> Usec (nick=..., total=1)
[hostility] 服务端敌意表为空（leader=pmcBEAR），使用内置 PMC 兜底表（pmcBEAR + pmcUSEC）。
[hostility] 敌意表已修正（第 1 次应用，PMC 条目 2 条，克隆=True）：跨营模式=AlwaysEnemies，... 同营概率改写 2。
[verify] 克隆表已送达原版构造器（leader=pmcUSEC）：对方 pmcBEAR 在 Enemies=True，在 Friends=False。
```

出现 `Savage -> Usec` / `Savage -> Bear` 即第 1 层生效（默认关闭时不会出现，属正常——Side 由官方包负责）；`同营概率改写 2` 是原版缺失项被补上的证据（正常恒为 2）。另有一行 `[verify] 克隆表已送达原版构造器（leader=...）：对方 ... 在 Enemies=True` 会打印一次，用来确认克隆表确实被原版构造器接收。

`No PMC Truce: 3 patch(es) applied` 是 SPT `ModulePatch.Summarise()` 的输出（2.3.0 起）：三个补丁全部应用成功。若显示 `x/3` 或缺 patch，说明目标方法在当前游戏版本里变了。

## 关于 2.1.2

2.1.1 及更早版本直接在服务端下发的那份**共享**敌意表上原地换掉 `AlwaysEnemies` / `Neutral` / `AlwaysFriends` / `ChancedEnemies` 的底层数组。**一个尚未被证实的假设**是：此前已经构造好的 `BotGroupInnerHostilityData` 可能仍持有旧数组的原生指针，旧数组被 GC 回收后原生侧再读就是 use-after-free。之所以只是假设——原生构造器内部逻辑不可读，`BotGroupInnerHostilityData` 也没有可反编译的托管实现，无法逐行验证。

2.1.2 改为整表克隆后替换：服务端下发的那份共享表一个字节都不动，每次构造都拿一份全新的深拷贝。这个改动消除的是「改写共享可变状态」这一类风险，而不是针对某个已确诊的 bug。

需要说清楚的是：**2.1.2 尚未经过任何实测**。首次进游戏时请留意 `[verify]` 那行日志，它能确认克隆表确实被原版构造器接收。

## 兼容性

已验证游戏版本：**1.3.0.1.48558（SPT 5.0 BE）** 与 **1.3.5.1.48982**。

只 patch `BotCreationData.ChooseProfile`、`BotOwner.Create`、`BotGroupHostility` 构造器三处。已扫描 `BepInEx/plugins` 下全部 DLL，无其它插件占用这些目标。不改刷怪、不写配置，可与 KORD BREACH、For Humanity、BetterEFT、DynamicMaps 等共存。所有补丁体内部 try/catch，失败只记日志，不影响游戏启动。

2.1.2 在 48982 实测（海关局，小记）：三个补丁点全部命中，`ChooseProfile` 还原 12 次（4 BEAR + 8 USEC）全部正确，敌意表按 `AlwaysEnemies` 改写完成，插件零报错。2026-12-10 起官方 `5.0x-dev` 已提交 `SPTushonka.Custom/Patches/Bots/PmcBotSidePatch.cs`（提交 574d584c），Side 还原由官方承担；官方只做这一层，敌意表仍需本 mod 修正。


## 构建

只依赖 .NET SDK，**不需要本机安装游戏**：`NuGet.Config` 已配好 SP-Tushonka 包源，`NoPmcTruce.csproj` 默认从 feed 拉 BepInEx / EscapeFromTushonka.GameLibs / SPTushonka.Modules（含 SPT IL2CPP 分析器 SPT0001–SPT0404）。

```bash
./build.sh
```

产物在 `src/bin/Release/`。如果 feed 尚未跟进某个新的 SPT 版本，可以改用本机安装的程序集：

```bash
./build.sh "D:\EFT-5.0"
# 或 dotnet build src -c Release -p:GameDir="D:\EFT-5.0"
```

（`-p:GameDir=` 是可选项，仓库里没有任何写死的本机路径。）

## 许可

MIT
