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
    public const string PluginVersion = "2.3.1";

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
            "1. Core Fix",
            "EnableSideRestore",
            false,
            "Legacy compatibility fallback: restores PMC Info.Side from Savage to Bear / Usec.\n"
            + "Official 5.0x-dev builds since 2026-12-10 already include PmcBotSidePatch, so keep this false to avoid overlapping; \n"
            + "only enable it for older builds without the Side fix (4.1.6 / builds without the official patch).\n"
            + "Otherwise layers 2 and 3 will not work, because target Side=Savage falls back to Warn.");

        EnableHostilityTuning = Config.Bind(
            "1. Core Fix",
            "EnableHostilityTuning",
            true,
            "Enables cross-faction hostility, same-faction hostility and relationship fixes.\n"
            + "When disabled, only the server's original hostility table is used.");

        CrossFactionBehaviour = Config.Bind(
            "2. Cross-Faction Hostility (USEC <-> BEAR)",
            "Behaviour",
            "AlwaysEnemies",
            new ConfigDescription(
                "How USEC and BEAR treat each other.\n"
                + "RespectBackend = use the server's original value, no override;\n"
                + "Chanced = roll against Chance below;\n"
                + "AlwaysEnemies = always hostile, fight on sight (most intense).",
                new AcceptableValueList<string>("RespectBackend", "Chanced", "AlwaysEnemies")));

        CrossFactionChance = Config.Bind(
            "2. Cross-Faction Hostility (USEC <-> BEAR)",
            "Chance",
            -1,
            new ConfigDescription(
                "Cross-faction hostility probability (percent) when Behaviour = Chanced.\n"
                + "-1 = no override, use server value (Customs/Woods 25, Lighthouse 35, Interchange/Streets 15, Labyrinth 75);\n"
                + "0 = never attack each other; 100 = always attack each other.\n"
                + "Ignored when Behaviour is AlwaysEnemies or RespectBackend.",
                new AcceptableValueRange<int>(-1, 100)));

        EnableSameFaction = Config.Bind(
            "3. Same-Faction Hostility (USEC <-> USEC / BEAR <-> BEAR)",
            "EnableSameFaction",
            true,
            "Lets PMCs of the same faction but in different squads attack each other.\n"
            + "Vanilla treats same-faction PMCs as friendly forever; enabling this makes them roll against the chance below.\n"
            + "Members of the same squad are not affected.");

        SameFactionChance = Config.Bind(
            "3. Same-Faction Hostility (USEC <-> USEC / BEAR <-> BEAR)",
            "SameFactionChance",
            100,
            new ConfigDescription(
                "Same-faction hostility probability (percent), independent of the cross-faction chance.\n"
                + "-1 = no override (vanilla: same-faction never fights each other);\n"
                + "0 = never attack; 100 = always attack.\n"
                + "For vanilla feel set -1 or disable the toggle above.",
                new AcceptableValueRange<int>(-1, 100)));

        RemovePmcFromNeutral = Config.Bind(
            "4. Relationship Fixes",
            "RemovePmcFromNeutral",
            true,
            "Removes opposing PMCs from the Neutral list.\n"
            + "Neutral takes priority over probability; staying in Neutral means they never fight.");

        RemovePmcFromAlwaysFriends = Config.Bind(
            "4. Relationship Fixes",
            "RemovePmcFromAlwaysFriends",
            true,
            "Removes opposing PMCs from the AlwaysFriends list.\n"
            + "AlwaysFriends has the highest priority; leaving them there makes any fight impossible.");

        KeepZryachiyFriendly = Config.Bind(
            "4. Relationship Fixes",
            "KeepZryachiyFriendly",
            true,
            "Keeps PMCs friendly with the Zryachiy group (bossZryachiy / followerZryachiy / related event roles).\n"
            + "When disabled those roles are also removed from the friendly list and PMCs will fight the Lighthouse guards.");

        VerboseLog = Config.Bind(
            "5. Diagnostics",
            "Verbose",
            false,
            "Log each patch site on first hit, and every Side restore / hostility table change (for troubleshooting; can stay off normally).");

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
