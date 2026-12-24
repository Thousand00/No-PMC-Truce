using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Reflection.Patching;

namespace NoPmcTruce;

/// <summary>
/// 在 <c>BotGroupHostility</c> 构造前修正服务端下发的敌意表。
///
/// 切入口：<c>BotGroupHostility(BotsGroup, BotOwner, Il2CppReferenceArray&lt;AdditionalHostilitySettings&gt;, BotsController)</c>。
/// 客户端 5.0 每个 BotsGroup 创建时都会 new 一个 BotGroupHostility，并把 backend 下发的整张 AHS
/// 交给它，由它把 AlwaysFriends / Neutral / ChancedEnemies / 各行为字段灌进 BotGroupInnerHostilityData。
///
/// 只改 pmcBEAR 与 pmcUSEC 两条目里「指向另一个 PMC 阵营」的部分，其余角色一律不动。
///
/// 2.1.2 起改为「克隆后替换」：绝不在原地修改服务端下发的那份共享表。
/// 旧实现在共享对象上直接换掉 AlwaysEnemies / Neutral / AlwaysFriends / ChancedEnemies 的底层数组，
/// 而此前构造好的 BotGroupInnerHostilityData 可能仍持有旧数组的原生指针 —— 旧数组被 GC 回收后
/// 原生侧再读就是 use-after-free，表现为原生构造器体内抛出、托管栈上却没有我们的帧。
/// 现在整表深拷贝一份，原表完全不动，既消除该风险，也让并发读者永远看到一致快照。
/// </summary>
internal sealed class HostilityTuningPatch : ModulePatch
{
    /// <summary>Zryachiy 系角色：默认保持与 PMC 友好（灯塔守卫）。</summary>
    private static readonly WildSpawnType[] ZryachiyRoles =
    {
        WildSpawnType.bossZryachiy,
        WildSpawnType.followerZryachiy,
        WildSpawnType.peacefullZryachiyEvent,
        WildSpawnType.ravangeZryachiyEvent,
    };

    private static int _appliedCount;

    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Constructor(
            typeof(BotGroupHostility),
            new[]
            {
                typeof(BotsGroup),
                typeof(BotOwner),
                typeof(Il2CppReferenceArray<AdditionalHostilitySettings>),
                typeof(BotsController),
            });
    }

    [PatchPrefix]
    private static void Prefix(
        BotOwner initialBot,
        ref Il2CppReferenceArray<AdditionalHostilitySettings>? backendAdditionalHostilitySettings)
    {
        try
        {
            if (!Plugin.EnableHostilityTuning.Value)
            {
                return;
            }

            Plugin.AnnounceOnce("BotGroupHostility.ctor");

            if (backendAdditionalHostilitySettings is null)
            {
                var leaderRole = initialBot?.Profile?.Info?.Settings?.Role;
                if (leaderRole is not (WildSpawnType.pmcBEAR or WildSpawnType.pmcUSEC))
                {
                    return;
                }

                // 低等级中心区 sandbox 等服务端不下发敌意表的地图：为 PMC 组构造内置兜底表，
                // 再交给下面的现有流程（Apply / 钉表 / 替换）。
                backendAdditionalHostilitySettings = BuildPmcFallbackTable();
                Plugin.Logger.LogInfo(
                    $"[hostility] 服务端敌意表为空（leader={leaderRole}），使用内置 PMC 兜底表（pmcBEAR + pmcUSEC）。");
            }

            // 每次构造都克隆一份新表：原表不动，构造器之间也不共享可变状态。
            // 这里刻意不做「源表指针 → 克隆表」的缓存 —— 指针可能在原表释放后被复用，
            // 命中过期克隆的代价远高于重新克隆一次的开销。
            var replacement = CloneTable(backendAdditionalHostilitySettings);

            var report = Apply(replacement);

            if (report.Touched > 0)
            {
                _appliedCount++;
                Plugin.Logger.LogInfo(
                    $"[hostility] 敌意表已修正（第 {_appliedCount} 次应用，PMC 条目 {report.Touched} 条，克隆=True）："
                    + $"跨营模式={Plugin.CrossFactionBehaviour.Value}，"
                    + $"中性移除 {report.NeutralRemoved}，友好移除 {report.FriendsRemoved}，"
                    + $"跨营敌对加入 {report.EnemiesAdded}，跨营概率改写 {report.ChanceChanged}，"
                    + $"同营概率改写 {report.SameChanceChanged}。");
            }
            else if (Plugin.VerboseLog.Value)
            {
                Plugin.Logger.LogInfo("[hostility] 表中没有 PMC 条目，本次无需改动（仍使用克隆表）。");
            }

            // 把克隆表交回原版构造器：原表一个字节都没动。
            // 同时把它钉在静态列表里，避免 Prefix 返回后克隆表被 GC 回收、
            // 而构造器只留了它的原生指针。
            lock (RetainedClones)
            {
                if (RetainedClones.Count >= RetainedClonesLimit)
                {
                    Plugin.Logger.LogWarning(
                        $"[hostility] 已钉住 {RetainedClones.Count} 份克隆表，超过上限，清空重来（正常对局不会发生）。");
                    RetainedClones.Clear();
                }

                RetainedClones.Add(replacement);
            }

            backendAdditionalHostilitySettings = replacement;
        }
        catch (Exception ex)
        {
            // 敌意调整是增强项，失败绝不能影响 bot 正常生成。
            Plugin.Logger.LogError($"[hostility] 修正敌意表时出错（已忽略，沿用原表）：{ex}");
        }
    }

    /// <summary>
    /// 服务端未下发 <c>AdditionalHostilitySettings</c> 时的 PMC 兜底表。
    /// 行为字段与 sandbox_high / bigmap 的 PMC 条目一致；敌意数组留空，由后续 Apply 按配置填充。
    /// </summary>
    private static Il2CppReferenceArray<AdditionalHostilitySettings> BuildPmcFallbackTable()
    {
        var table = new Il2CppReferenceArray<AdditionalHostilitySettings>(2);
        table[0] = CreatePmcFallbackEntry(WildSpawnType.pmcBEAR);
        table[1] = CreatePmcFallbackEntry(WildSpawnType.pmcUSEC);
        return table;
    }

    private static AdditionalHostilitySettings CreatePmcFallbackEntry(WildSpawnType role)
    {
        return new AdditionalHostilitySettings
        {
            BotRole = role,
            SavagePlayerBehaviour = EWarnBehaviour.Warn,
            BearPlayerBehaviour = EWarnBehaviour.ChancedEnemies,
            BearEnemyChance = 100,
            UsecPlayerBehaviour = EWarnBehaviour.ChancedEnemies,
            UsecEnemyChance = 100,
        };
    }

    private static bool _verified;

    /// <summary>
    /// 已交给原版构造器的全部克隆表。
    ///
    /// 克隆表是纯托管对象：若无人持有，Prefix 返回后它随时可能被 GC 回收，
    /// 而原版构造器可能只保存了它的原生指针 —— 那会制造出一个我们自己引入的
    /// use-after-free。这里把每一份克隆表都钉住，保证构造器持有的任何一份都不会被回收。
    /// 单份克隆表只有几百字节，一局内 BotsGroup 数量有限，整体开销可忽略。
    /// </summary>
    private static readonly List<Il2CppReferenceArray<AdditionalHostilitySettings>> RetainedClones = new();

    /// <summary>钉住克隆表的上限；正常对局远达不到，达到后清空并记一条日志。</summary>
    private const int RetainedClonesLimit = 4096;

    /// <summary>
    /// 一次性自检：确认原版构造器真的吃到了我们的克隆表。
    ///
    /// Harmony 的 <c>ref</c> 前缀参数在 IL2CPP interop 上存在兼容性差异 —— 若替换静默失效，
    /// 原版构造器仍会用原表，第二层就白做了。这里在构造完成后回读内层结构：
    /// AlwaysEnemies 模式要求 <c>_EnemiesByBackendHostility</c> 里出现对方阵营。
    /// </summary>
    [PatchPostfix]
    private static void Postfix(BotGroupHostility __instance, BotOwner initialBot)
    {
        if (_verified || !Plugin.EnableHostilityTuning.Value)
        {
            return;
        }

        try
        {
            var inner = __instance._InnerHostilityData_k__BackingField;
            if (inner is null)
            {
                return;
            }

            var role = initialBot?.Profile?.Info?.Settings?.Role;
            if (role is not (WildSpawnType.pmcBEAR or WildSpawnType.pmcUSEC))
            {
                return;
            }

            var opponent = role == WildSpawnType.pmcBEAR
                ? WildSpawnType.pmcUSEC
                : WildSpawnType.pmcBEAR;

            var enemies = inner._EnemiesByBackendHostility_k__BackingField;
            var friends = inner._AlwaysFriendsByBackendHostility_k__BackingField;

            var inEnemies = enemies is not null && enemies.Contains(opponent);
            var inFriends = friends is not null && friends.Contains(opponent);

            // 取到值之后再置位：否则中途抛异常会白白用掉唯一一次自检机会。
            _verified = true;

            Plugin.Logger.LogInfo(
                $"[verify] 克隆表已送达原版构造器（leader={role}）："
                + $"对方 {opponent} 在 Enemies={inEnemies}，在 Friends={inFriends}。"
                + (Plugin.CrossFactionBehaviour.Value == "AlwaysEnemies" && !inEnemies
                    ? " ⚠ 期望在 Enemies 里却没有 —— ref 替换可能未生效，第二层实际没起作用。"
                    : " （注：此值只说明敌意表被原版构造器接收，不等于局内一定会交火。）"));
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[verify] 自检失败（不影响运行）：{ex}");
        }
    }

    /// <summary>
    /// 整表深拷贝：新数组 + 新条目 + 新子数组 + 新 ChancedEnemy 元素。
    /// 原表与其中的任何对象都不会被后续修改触及。
    /// </summary>
    private static Il2CppReferenceArray<AdditionalHostilitySettings> CloneTable(
        Il2CppReferenceArray<AdditionalHostilitySettings> source)
    {
        var clone = new Il2CppReferenceArray<AdditionalHostilitySettings>(source.Length);

        for (var i = 0; i < source.Length; i++)
        {
            AdditionalHostilitySettings? entry;
            try
            {
                entry = source[i];
            }
            catch (Exception)
            {
                continue; // 个别元素为空指针时不中断整表克隆。
            }

            if (entry is null)
            {
                continue;
            }

            var copy = new AdditionalHostilitySettings
            {
                BotRole = entry.BotRole,
                AlwaysEnemies = CloneStruct(entry.AlwaysEnemies),
                Warn = CloneStruct(entry.Warn),
                Neutral = CloneStruct(entry.Neutral),
                AlwaysFriends = CloneStruct(entry.AlwaysFriends),
                ChancedEnemies = CloneChanced(entry.ChancedEnemies),
                SavagePlayerBehaviour = entry.SavagePlayerBehaviour,
                SavageEnemyChance = entry.SavageEnemyChance,
                BearPlayerBehaviour = entry.BearPlayerBehaviour,
                BearEnemyChance = entry.BearEnemyChance,
                UsecPlayerBehaviour = entry.UsecPlayerBehaviour,
                UsecEnemyChance = entry.UsecEnemyChance,
            };

            clone[i] = copy;
        }

        return clone;
    }

    private static Il2CppStructArray<WildSpawnType>? CloneStruct(Il2CppStructArray<WildSpawnType>? source)
    {
        if (source is null)
        {
            return null;
        }

        var copy = new Il2CppStructArray<WildSpawnType>(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            copy[i] = source[i];
        }

        return copy;
    }

    private static Il2CppReferenceArray<AdditionalHostilitySettings.ChancedEnemy>? CloneChanced(
        Il2CppReferenceArray<AdditionalHostilitySettings.ChancedEnemy>? source)
    {
        if (source is null)
        {
            return null;
        }

        var copy = new Il2CppReferenceArray<AdditionalHostilitySettings.ChancedEnemy>(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            var item = source[i];
            if (item is null)
            {
                continue;
            }

            copy[i] = new AdditionalHostilitySettings.ChancedEnemy
            {
                Role = item.Role,
                EnemyChance = item.EnemyChance,
            };
        }

        return copy;
    }

    private static Report Apply(Il2CppReferenceArray<AdditionalHostilitySettings> table)
    {
        var report = new Report();

        var mode = Plugin.CrossFactionBehaviour.Value;
        var chance = Plugin.CrossFactionChance.Value;

        for (var i = 0; i < table.Length; i++)
        {
            AdditionalHostilitySettings? entry;
            try
            {
                entry = table[i];
            }
            catch (Exception)
            {
                continue; // 个别元素为空指针时不中断整表处理。
            }

            if (entry is null)
            {
                continue;
            }

            var ownerRole = entry.BotRole;
            if (ownerRole != WildSpawnType.pmcBEAR && ownerRole != WildSpawnType.pmcUSEC)
            {
                continue; // 只处理 PMC 自己的条目。
            }

            report.Touched++;

            // 对方阵营（该条目应该敌对的那个 PMC 类型）。
            var opponent = ownerRole == WildSpawnType.pmcBEAR
                ? WildSpawnType.pmcUSEC
                : WildSpawnType.pmcBEAR;

            // --- 1) 从 Neutral 里移除对方 ---
            if (Plugin.RemovePmcFromNeutral.Value)
            {
                report.NeutralRemoved += RemoveRole(entry, isNeutral: true, opponent);
            }

            // --- 2) 从 AlwaysFriends 里移除对方（Zryachiy 系按配置保留）---
            if (Plugin.RemovePmcFromAlwaysFriends.Value)
            {
                report.FriendsRemoved += RemoveRole(entry, isNeutral: false, opponent);
            }

            // --- 3) 设置跨营行为 ---
            switch (mode)
            {
                case "AlwaysEnemies":
                    report.EnemiesAdded += EnsureInAlwaysEnemies(entry, opponent);
                    report.ChanceChanged += SetChance(entry, opponent, 100);
                    break;

                case "Chanced":
                    EnsureNotInAlwaysEnemies(entry, opponent);
                    if (chance >= 0)
                    {
                        report.ChanceChanged += SetChance(entry, opponent, chance);
                    }

                    break;

                default:
                    // RespectBackend：只做上面的关系清理，不碰行为与概率。
                    break;
            }

            // --- 4) 同营敌意：让同阵营、不同小队的 PMC 之间也可能开战 ---
            // 原版数据里 pmcBEAR 条目根本没有指向 pmcBEAR 自己的 ChancedEnemies 项，
            // 所以查不到 → 不掷骰 → 永远不打。这里补上「指向自己阵营」的那一条。
            if (Plugin.EnableSameFaction.Value && Plugin.SameFactionChance.Value >= 0)
            {
                report.SameChanceChanged += SetChance(entry, ownerRole, Plugin.SameFactionChance.Value);
            }
        }

        return report;
    }

    // ---------- 具体写操作（全部作用于克隆表，不碰原表）----------

    /// <summary>把某个角色从 Neutral 或 AlwaysFriends 数组里去掉；保留 Zryachiy 系（可配置）。</summary>
    private static int RemoveRole(
        AdditionalHostilitySettings entry,
        bool isNeutral,
        WildSpawnType target)
    {
        var source = isNeutral ? entry.Neutral : entry.AlwaysFriends;
        if (source is null || source.Length == 0)
        {
            return 0;
        }

        var keepZryachiy = Plugin.KeepZryachiyFriendly.Value;
        var kept = new List<WildSpawnType>(source.Length);
        var removed = 0;

        for (var i = 0; i < source.Length; i++)
        {
            var role = source[i];

            if (role == target && !(keepZryachiy && IsZryachiy(role)))
            {
                removed++;
                continue;
            }

            kept.Add(role);
        }

        if (removed == 0)
        {
            return 0;
        }

        if (isNeutral)
        {
            entry.Neutral = Rebuild(source, kept);
        }
        else
        {
            entry.AlwaysFriends = Rebuild(source, kept);
        }

        return removed;
    }

    /// <summary>确保对方在 AlwaysEnemies 里；返回新增数量。</summary>
    private static int EnsureInAlwaysEnemies(
        AdditionalHostilitySettings entry,
        WildSpawnType opponent)
    {
        var src = entry.AlwaysEnemies;
        if (src is not null)
        {
            for (var i = 0; i < src.Length; i++)
            {
                if (src[i] == opponent)
                {
                    return 0; // 已在里面。
                }
            }
        }

        var oldLen = src?.Length ?? 0;
        var expanded = new Il2CppStructArray<WildSpawnType>(oldLen + 1);
        for (var i = 0; i < oldLen; i++)
        {
            expanded[i] = src![i];
        }

        expanded[oldLen] = opponent;
        entry.AlwaysEnemies = expanded;
        return 1;
    }

    /// <summary>确保对方不在 AlwaysEnemies 里（Chanced 模式要让它走概率分支）。</summary>
    private static void EnsureNotInAlwaysEnemies(
        AdditionalHostilitySettings entry,
        WildSpawnType opponent)
    {
        var src = entry.AlwaysEnemies;
        if (src is null || src.Length == 0)
        {
            return;
        }

        var kept = new List<WildSpawnType>(src.Length);
        var removed = false;
        for (var i = 0; i < src.Length; i++)
        {
            if (src[i] == opponent)
            {
                removed = true;
                continue;
            }

            kept.Add(src[i]);
        }

        if (!removed)
        {
            return;
        }

        entry.AlwaysEnemies = Rebuild(src, kept);
    }

    /// <summary>修改 ChancedEnemies 里指向对方的概率；缺少该条目时补建一条。返回改写数量。</summary>
    private static int SetChance(
        AdditionalHostilitySettings entry,
        WildSpawnType opponent,
        int wanted)
    {
        var chanced = entry.ChancedEnemies;
        var changed = 0;

        if (chanced is not null)
        {
            for (var j = 0; j < chanced.Length; j++)
            {
                var item = chanced[j];
                if (item is null || item.Role != opponent)
                {
                    continue;
                }

                if (item.EnemyChance == wanted)
                {
                    continue;
                }

                item.EnemyChance = wanted;
                changed++;
            }

            if (changed > 0)
            {
                return changed;
            }

            // 已存在但没有改动需求 → 无需补建。
            for (var j = 0; j < chanced.Length; j++)
            {
                if (chanced[j] is not null && chanced[j].Role == opponent)
                {
                    return 0;
                }
            }
        }

        // 表里没有指向对方的概率条目 → 补一条。
        var newItem = new AdditionalHostilitySettings.ChancedEnemy
        {
            Role = opponent,
            EnemyChance = wanted,
        };

        var oldLen = chanced?.Length ?? 0;
        var expanded = new Il2CppReferenceArray<AdditionalHostilitySettings.ChancedEnemy>(oldLen + 1);
        for (var j = 0; j < oldLen; j++)
        {
            expanded[j] = chanced![j];
        }

        expanded[oldLen] = newItem;
        entry.ChancedEnemies = expanded;
        return 1;
    }

    /// <summary>按保留列表重建同类型数组。</summary>
    private static Il2CppStructArray<WildSpawnType> Rebuild(
        Il2CppStructArray<WildSpawnType> source,
        List<WildSpawnType> kept)
    {
        var rebuilt = new Il2CppStructArray<WildSpawnType>(kept.Count);
        for (var i = 0; i < kept.Count; i++)
        {
            rebuilt[i] = kept[i];
        }

        _ = source;
        return rebuilt;
    }

    private static bool IsZryachiy(WildSpawnType role)
    {
        for (var i = 0; i < ZryachiyRoles.Length; i++)
        {
            if (ZryachiyRoles[i] == role)
            {
                return true;
            }
        }

        return false;
    }

    private struct Report
    {
        internal int Touched;
        internal int NeutralRemoved;
        internal int FriendsRemoved;
        internal int EnemiesAdded;
        internal int ChanceChanged;
        internal int SameChanceChanged;
    }
}
