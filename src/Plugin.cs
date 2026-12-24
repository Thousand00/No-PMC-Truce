using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using SPTushonka.Reflection.Patching;

namespace NoPmcTruce;

/// <summary>
/// No PMC Truce —— 修复 SPT 5.0 里 USEC 与 BEAR 的 PMC 不互相攻击。
///
/// 根因：服务端 Controllers/BotController.cs:290-294 在下发前把每个 PMC 的 Info.Side
/// 强制压成 Savage（注释：Client expects Side for PMCs to be Savage）。4.1.x 靠客户端补丁
/// PmcBotSidePatch 在 BotCreationData.ChooseProfile 的 postfix 里还原，5.0 发行版没有这个补丁，
/// 于是客户端把所有 PMC 当成 Savage 单位，敌意判定落到 SavagePlayerBehaviour=Warn 而非敌对，
/// 服务端地图数据里那份 100% 敌对 / 最高 75% 概率的表被完全旁路。
///
/// 本插件做三件事，都只改客户端内存，不碰任何配置文件：
///   1) 还原 Side：把 pmcBEAR/pmcUSEC 的 Info.Side 改回 Bear/Usec（前提条件）；
///   2) 跨营敌意：在 BotGroupHostility 构造前修正 AHS 表里「USEC ↔ BEAR」的行为/概率；
///   3) 同营敌意：让不同小队的同阵营 PMC 之间也可能开战（原版同营永不互打）。
/// </summary>
[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInDependency("com.sptushonka.core")]
public sealed class Plugin : BasePlugin
{
    public const string PluginGuid = "com.dsh.nopmctruce";
    public const string PluginName = "No PMC Truce";
    public const string PluginVersion = "2.3.2";

    internal static ManualLogSource Logger = null!;

    // ---------- 开关 ----------

    internal static ConfigEntry<bool> EnableSideRestore = null!;
    internal static ConfigEntry<bool> EnableHostilityTuning = null!;

    // ---------- 跨营敌意 ----------

    internal static ConfigEntry<string> CrossFactionBehaviour = null!;
    internal static ConfigEntry<int> CrossFactionChance = null!;

    // ---------- 同营敌意 ----------

    internal static ConfigEntry<bool> EnableSameFaction = null!;
    internal static ConfigEntry<int> SameFactionChance = null!;

    // ---------- 关系修正 ----------

    internal static ConfigEntry<bool> RemovePmcFromNeutral = null!;
    internal static ConfigEntry<bool> RemovePmcFromAlwaysFriends = null!;
    internal static ConfigEntry<bool> KeepZryachiyFriendly = null!;

    // ---------- 诊断 ----------

    internal static ConfigEntry<bool> VerboseLog = null!;

    /// <summary>每个补丁点首次命中时无条件打一行，用于确认补丁是否真的被调用。</summary>
    private static readonly HashSet<string> AnnouncedSites = new();

    internal static int RestoredFromChooseProfile;
    internal static int RestoredFromBotOwnerCreate;
    internal static int SeenFromChooseProfile;
    internal static int SeenFromBotOwnerCreate;

    public override void Load()
    {
        Logger = Log;

        EnableSideRestore = Config.Bind(
            "1. Core Fix | 核心修复",
            "EnableSideRestore",
            false,
            "Legacy compatibility fallback: restores PMC Info.Side from Savage to Bear / Usec.\n"
            + "Official 5.0x-dev builds since 2026-12-10 already include PmcBotSidePatch, so keep this false to avoid overlapping;\n"
            + "only enable it for older builds without the Side fix (4.1.6 / builds without the official patch).\n"
            + "Otherwise layers 2 and 3 will not work, because target Side=Savage falls back to Warn.\n"
            + "【中文】旧版兼容兜底：把 PMC 的 Info.Side 从 Savage 还原成 Bear / Usec。\n"
            + "5.0x-dev（2026-12-10 起）的官方包已含 PmcBotSidePatch，默认应保持 false 避免重复；\n"
            + "只有搭配未修复 Side 的旧版（4.1.6 / 未打官方补丁的包）时才需开启，\n"
            + "否则第 2、3 层的敌意修正会因目标 Side=Savage 落到 Warn 而失效。");

        EnableHostilityTuning = Config.Bind(
            "1. Core Fix | 核心修复",
            "EnableHostilityTuning",
            true,
            "Enables cross-faction hostility, same-faction hostility and relationship fixes.\n"
            + "When disabled, only the server's original hostility table is used.\n"
            + "【中文】允许「跨营敌意」「同营敌意」「关系修正」各项生效。\n"
            + "关闭后只用服务端下发的原始敌意表。");

        CrossFactionBehaviour = Config.Bind(
            "2. Cross-Faction Hostility | 跨营敌意 (USEC <-> BEAR)",
            "Behaviour",
            "AlwaysEnemies",
            new ConfigDescription(
                "How USEC and BEAR treat each other.\n"
                + "RespectBackend = use the server's original value, no override;\n"
                + "Chanced = roll against Chance below;\n"
                + "AlwaysEnemies = always hostile, fight on sight (most intense).\n"
                + "【中文】USEC 与 BEAR 之间的敌对方式。\n"
                + "RespectBackend = 完全按服务端原值，不做任何覆盖；\n"
                + "Chanced = 按下面的 Chance 掷骰；\n"
                + "AlwaysEnemies = 无条件敌对，见面就打（最激烈）。",
                new AcceptableValueList<string>("RespectBackend", "Chanced", "AlwaysEnemies")));

        CrossFactionChance = Config.Bind(
            "2. Cross-Faction Hostility | 跨营敌意 (USEC <-> BEAR)",
            "Chance",
            -1,
            new ConfigDescription(
                "Cross-faction hostility probability (percent) when Behaviour = Chanced.\n"
                + "-1 = no override, use server value (Customs/Woods 25, Lighthouse 35, Interchange/Streets 15, Labyrinth 75);\n"
                + "0 = never attack each other; 100 = always attack each other.\n"
                + "Ignored when Behaviour is AlwaysEnemies or RespectBackend.\n"
                + "【中文】当 Behaviour = Chanced 时的跨营敌对概率（百分比）。\n"
                + "-1 = 不干预，沿用服务端原值（海关/森林 25、灯塔 35、立交桥/街区 15、迷宫 75）；\n"
                + "0 = 永不互相攻击；100 = 必然互相攻击。\n"
                + "Behaviour 为 AlwaysEnemies 或 RespectBackend 时此项不起作用。",
                new AcceptableValueRange<int>(-1, 100)));

        EnableSameFaction = Config.Bind(
            "3. Same-Faction Hostility | 同营敌意 (USEC <-> USEC / BEAR <-> BEAR)",
            "EnableSameFaction",
            true,
            "Lets PMCs of the same faction but in different squads attack each other.\n"
            + "Vanilla treats same-faction PMCs as friendly forever; enabling this makes them roll against the chance below.\n"
            + "Members of the same squad are not affected.\n"
            + "【中文】让同阵营、但属于不同小队的 PMC 之间也可能互相攻击。\n"
            + "原版设计里同阵营永远是友军（USEC 见 USEC 不打），开启后改为按下面的概率判定。\n"
            + "同一小队内部的成员不会被这条影响。");

        SameFactionChance = Config.Bind(
            "3. Same-Faction Hostility | 同营敌意 (USEC <-> USEC / BEAR <-> BEAR)",
            "SameFactionChance",
            100,
            new ConfigDescription(
                "Same-faction hostility probability (percent), independent of the cross-faction chance.\n"
                + "-1 = no override (vanilla: same-faction never fights each other);\n"
                + "0 = never attack; 100 = always attack.\n"
                + "For vanilla feel set -1 or disable the toggle above.\n"
                + "【中文】同阵营之间的互相敌对概率（百分比），与跨营概率完全独立。\n"
                + "-1 = 不干预（保持原版同营永不互打）；\n"
                + "0 = 永不攻击；100 = 必然互相攻击。\n"
                + "想保留原版手感就设 -1 或关掉上面的开关。",
                new AcceptableValueRange<int>(-1, 100)));

        RemovePmcFromNeutral = Config.Bind(
            "4. Relationship Fixes | 关系修正",
            "RemovePmcFromNeutral",
            true,
            "Removes opposing PMCs from the Neutral list.\n"
            + "Neutral takes priority over probability; staying in Neutral means they never fight.\n"
            + "【中文】把对手 PMC 从 Neutral（中立）列表里移除。\n"
            + "中立优先级高于概率，留在 Neutral 里会导致永远不打。");

        RemovePmcFromAlwaysFriends = Config.Bind(
            "4. Relationship Fixes | 关系修正",
            "RemovePmcFromAlwaysFriends",
            true,
            "Removes opposing PMCs from the AlwaysFriends list.\n"
            + "AlwaysFriends has the highest priority; leaving them there makes any fight impossible.\n"
            + "【中文】把对手 PMC 从 AlwaysFriends（永远友好）列表里移除。\n"
            + "友好优先级最高，留着就绝无可能交火。");

        KeepZryachiyFriendly = Config.Bind(
            "4. Relationship Fixes | 关系修正",
            "KeepZryachiyFriendly",
            true,
            "Keeps PMCs friendly with the Zryachiy group (bossZryachiy / followerZryachiy / related event roles).\n"
            + "When disabled those roles are also removed from the friendly list and PMCs will fight the Lighthouse guards.\n"
            + "【中文】保持 PMC 与 Zryachiy 系（bossZryachiy / followerZryachiy / 相关事件角色）的友好关系。\n"
            + "关闭后这些角色也会被从友好列表里清掉，PMC 会和灯塔守卫打起来。");

        VerboseLog = Config.Bind(
            "5. Diagnostics | 诊断",
            "Verbose",
            false,
            "Log each patch site on first hit, and every Side restore / hostility table change (for troubleshooting; can stay off normally).\n"
            + "【中文】每个补丁点首次命中都打一行，且每次还原 Side / 修正敌意表都打日志（排查用，日常可关闭）。");

        try
        {
            new ChooseProfileSideRestorePatch().Enable();
            new BotOwnerCreateSideRestorePatch().Enable();
            new HostilityTuningPatch().Enable();
            ModulePatch.Summarise(PluginName);
            Logger.LogInfo(
                $"{PluginName} {PluginVersion} 已加载（Side 还原={EnableSideRestore.Value}，"
                + $"敌意调整={EnableHostilityTuning.Value}，跨营={CrossFactionBehaviour.Value}/{CrossFactionChance.Value}，"
                + $"同营={EnableSameFaction.Value}/{SameFactionChance.Value}）。");

            if (VerboseLog.Value)
            {
                InstallExceptionHooks();
            }
        }
        catch (Exception ex)
        {
            // 绝不把异常抛给 BepInEx 加载链：补丁失败只应影响本功能，不该让游戏起不来。
            Logger.LogError($"{PluginName} 补丁应用失败，功能未生效（游戏其余部分不受影响）：{ex}");
        }
    }

    /// <summary>
    /// 排查用异常钩子：只在 Verbose 开启时挂载。
    ///
    /// 崩溃栈停在 `DMD&lt;BotGroupHostility:.ctor&gt;` 时，仅凭日志无法判断是原生访问违例
    /// 还是托管异常跨 native→managed 边界 —— 这两者的处理方式完全不同。
    /// FirstChanceException 能抓到「曾经抛出但被吞掉」的异常，UnhandledException
    /// 能拿到最终逃逸出去的那个异常的类型与消息，是唯一能把两者区分开的证据。
    /// </summary>
    private static void InstallExceptionHooks()
    {
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                var ex = e.Exception;

                // FirstChance 会把 Unity 里所有「抛出后立刻被吞掉」的异常都送来，
                // 其中绝大多数与敌意判定无关。只记录与 BotGroupHostility 相关的，
                // 否则日志会被刷爆、真正有用的那几条被淹没。
                if (!IsHostilityRelated(ex))
                {
                    return;
                }

                Logger.LogWarning(
                    $"[exc/first] {ex.GetType().FullName}: {ex.Message}"
                    + $" | tid={Environment.CurrentManagedThreadId} | {Trim(ex.StackTrace)}");
            };

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                {
                    Logger.LogError(
                        $"[exc/unhandled] {ex.GetType().FullName}: {ex.Message}"
                        + $" | tid={Environment.CurrentManagedThreadId} | {Trim(ex.StackTrace)}");
                }
                else
                {
                    Logger.LogError($"[exc/unhandled] 非托管异常对象：{e.ExceptionObject}");
                }
            };

            Logger.LogInfo("[exc] 已挂载异常钩子（Verbose 开启）。");
        }
        catch (Exception ex)
        {
            Logger.LogError($"[exc] 挂载异常钩子失败（不影响运行）：{ex}");
        }
    }

    /// <summary>只关心敌意表构造链路上抛出的异常。</summary>
    private static bool IsHostilityRelated(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur.StackTrace is { } st
                && (st.Contains("BotGroupHostility", StringComparison.Ordinal)
                    || st.Contains("BotGroupInnerHostilityData", StringComparison.Ordinal)
                    || st.Contains("HostilityTuningPatch", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>栈只保留前几帧，避免日志被长栈刷爆。</summary>
    private static string Trim(string? stackTrace)
    {
        if (string.IsNullOrEmpty(stackTrace))
        {
            return "(无栈)";
        }

        var lines = stackTrace.Split('\n');
        var take = Math.Min(lines.Length, 6);
        return string.Join(" | ", lines.Take(take).Select(l => l.Trim()));
    }

    /// <summary>补丁点首次命中时无条件记录一行。</summary>
    internal static void AnnounceOnce(string site)
    {
        lock (AnnouncedSites)
        {
            if (!AnnouncedSites.Add(site))
            {
                return;
            }
        }

        Logger.LogInfo($"[site] {site} 首次命中，补丁确实被调用。");
    }
}
