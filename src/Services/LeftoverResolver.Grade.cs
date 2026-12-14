using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ClassSoftwareHub.Desktop.Core;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// LeftoverResolver 的**残留判定与分级**：差集解析、证据强度分级、注册表值归属、名称匹配和理由记录。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class LeftoverResolver
{
    public static List<LeftoverItem> Resolve(FootprintSnapshot before, FootprintSnapshot after, InstalledApp app)
    {
        var sw = Stopwatch.StartNew();

        var profile = new AppProfile(app);
        var items = new List<LeftoverItem>();

        var truncated = before.Truncated || after.Truncated;

        foreach (var node in after.Nodes.Values)
        {
            if (IsForbidden(node)) continue;

            var isNew = !before.Has(node);

            var item = new LeftoverItem(node);
            Grade(item, profile, isNew, truncated);

            // 名字对不上、而且卸载前就在那儿的 ⇒ 别人的东西，扔掉
            if (item.Evidence == LeftoverEvidence.Weak && !isNew) continue;

            items.Add(item);
        }

        Measure(items);

        var sorted = items
            .OrderByDescending(i => (int)i.Evidence)
            .ThenBy(i => i.SortRank)
            .ThenBy(i => i.DisplayPath, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        sw.Stop();
        AppLog.Info("leftover",
            $"残留判定｜应用={app.Name}｜候选={sorted.Count}"
            + $"｜确定={sorted.Count(i => i.Evidence == LeftoverEvidence.Strong)}"
            + $"｜很可能={sorted.Count(i => i.Evidence == LeftoverEvidence.Medium)}"
            + $"｜不确定={sorted.Count(i => i.Evidence == LeftoverEvidence.Weak)}"
            + $"｜耗时={sw.ElapsedMilliseconds}ms");

        return sorted;
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  ① 归属比对
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 给一条残留打证据等级。
    /// ⚠️ 名字比对一律走 <see cref="InstalledApps.Normalize"/>（剥括号、去位数后缀、只留字母数字）
    ///    再比 —— 光看字面的话「ClassSoftwareHub Desktop」和目录名 <c>ClassSoftwareHub</c> 就对不上。
    ///    但⛔ 别拿 Normalize 的结果当**去重键**（它会把「(winget)」和「(winget-font)」合并，见那边的注释），
    ///    这里只是长度阈值以上的包含判断，不会误合并。
    /// </summary>
    private static void Grade(LeftoverItem item, AppProfile profile, bool isNew, bool truncated)
    {
        // ── 注册表值：看**内容**指向哪，比看名字准得多 ──
        if (item.Kind == FootprintKind.RegistryValue)
        {
            GradeRegistryValue(item, profile, isNew, truncated);
            return;
        }

        var leaf = LeafName(item);

        // ── 位置优先：就在这个软件的安装目录里/下，不用猜名字 ──
        if (profile.Location.Length > 0 && IsInsideOrEqual(item.Path, profile.Location))
        {
            Set(item, LeftoverEvidence.Strong, "位置位于该软件的安装目录之内");
            return;
        }

        var n = InstalledApps.Normalize(leaf);

        // 去掉扩展名再来一次：「LeftoverLab.exe」应当和软件名 `LeftoverLab` 算**一致**，
        // 而不是"包含"。少了这一步，路径登记 / 程序关联那一类残留永远只能拿到"很可能"
        // —— 那太松了，它们的名字其实完全吻合。
        var nStem = InstalledApps.Normalize(Path.GetFileNameWithoutExtension(leaf));

        // ── 强证据：名字**完全一致** ──
        //  ⛔⛔ 只认"完全一致"，不认"包含"。宽松的包含判据会把名字相似的用户目录
        //     （如 `%USERPROFILE%\ClassSoftwareHub-Mobile`）误判成残留。
        if (Exact(n, profile.NameKey, 4) || Exact(nStem, profile.NameKey, 4))
        {
            Set(item, LeftoverEvidence.Strong, "名称与软件名一致");
            return;
        }

        // ── 目录名 / 程序名**完全一致** ──
        //  ⛔⛔ FolderKey 是安装目录末段，短名或通用词（Tencent / Games / Software…）
        //     会把大量不相干的同名目录误判为残留，故门槛提到 ≥6 且先过通用词黑名单。
        var folderUsable = UsableFolderKey(profile.FolderKey);
        if ((folderUsable && (Exact(n, profile.FolderKey, 6) || Exact(nStem, profile.FolderKey, 6))) ||
            Exact(n, profile.ExeKey, 3) || Exact(nStem, profile.ExeKey, 3))
        {
            Set(item, LeftoverEvidence.Strong, "名称与程序目录名一致");
            return;
        }

        // ── 关联键：名字看不出归属，但它的**默认值**会写明指向谁 ──
        //    文件关联（`.扩展名`）和 ProgID 这两类键，键名本身一点归属信息都没有：
        //    `.labtest` 这个词里根本没有 `LeftoverLab` 的影子，光比名字永远是"名字对不上"
        //    ⇒ 这类残留会**整类漏掉**。
        //    但它们有个共同点 —— 默认值写着自己指向谁（`.labtest` ▸ 默认值 = `LeftoverLab.Document`）。
        //    ⛔ 只认"归一化后**完全等于**软件名"，所以 `.txt` ▸ `txtfile` 这种系统关联
        //       绝不会被误判成任何软件的残留。
        if (item.Kind == FootprintKind.RegistryKey && IsAssociationProbe(item.Probe))
        {
            var target = TryReadDefaultValue(item.Path);
            if (target.Length > 0)
            {
                if (profile.Location.Length > 0 &&
                    target.Contains(profile.Location, StringComparison.OrdinalIgnoreCase))
                {
                    Set(item, LeftoverEvidence.Strong, "关联目标为该软件的安装目录");
                    return;
                }

                foreach (var part in TargetNameParts(target))
                {
                    if (Exact(part, profile.NameKey, 4) || Exact(part, profile.ExeKey, 3))
                    {
                        Set(item, LeftoverEvidence.Strong, "关联目标为该软件");
                        return;
                    }
                }
            }
        }

        // ── 中证据（摆出来，但**不勾**）：只是"像"，要人自己看一眼 ──
        if (Contains(n, profile.NameKey, 0.4, 4) || Contains(nStem, profile.NameKey, 0.4, 4) ||
            (folderUsable &&
             (Contains(n, profile.FolderKey, 0.5, 4) || Contains(nStem, profile.FolderKey, 0.5, 4))))
        {
            Set(item, LeftoverEvidence.Medium, "名称与软件名相似");
            return;
        }

        foreach (var token in profile.Tokens)
        {
            if (Contains(n, token, 0.5, 5) || Contains(nStem, token, 0.5, 5))
            {
                Set(item, LeftoverEvidence.Medium, $"名称含「{token}」");
                return;
            }
        }

        // 走到这儿就是"名字对不上"。分两种：
        //   · 卸载**过程中新出现**的 → 确实跟这次卸载有关，摆出来但默认不勾；
        //   · 卸载前就有的 → 楼上已经扔掉了（见 Resolve），走不到这儿。
        Set(item, LeftoverEvidence.Weak,
            isNew ? "卸载过程中新增，名称不符" : "名称不符");

        // 快照被截断过 ⇒ 差集那一半不可靠，这时候新出现的东西**一律降级不勾**
        if (truncated) item.Selected = false;
    }

    /// <summary>
    /// 注册表值的归属。值名一般是「软件名」或「一堆路径」，值**内容**才是决定性的：
    ///   · <c>Run</c> 里那条 = 一条命令行，里面会出现软件自己的 exe 路径；
    ///   · <c>SharedDLLs</c> 里那条：**值名**就是 DLL 路径（这类键的特性）；
    ///   · 其它（如 <c>FileExts</c> 下的 ProgID）值名往往就是关联名。
    /// </summary>
    private static void GradeRegistryValue(LeftoverItem item, AppProfile profile, bool isNew, bool truncated)
    {
        // ① 「共享组件登记」：值名是完整文件路径 —— 能直接判位置
        if (item.Probe.StartsWith("共享组件", StringComparison.Ordinal))
        {
            if (profile.Location.Length > 0 && IsInsideOrEqual(item.ValueName, profile.Location))
            {
                Set(item, LeftoverEvidence.Strong, "登记的组件位于该软件的安装目录之内");
                return;
            }

            var dllName = Path.GetFileName(item.ValueName);
            var dllKey = InstalledApps.Normalize(dllName);
            var dllStem = InstalledApps.Normalize(Path.GetFileNameWithoutExtension(dllName));

            if (Exact(dllKey, profile.NameKey, 4) || Exact(dllStem, profile.NameKey, 4) ||
                Exact(dllKey, profile.ExeKey, 3) || Exact(dllStem, profile.ExeKey, 3))
            {
                Set(item, LeftoverEvidence.Strong, "登记的组件名与该程序一致");
                return;
            }
        }

        // ② 读值的内容，看里面有没有指向这个软件
        var data = TryReadValueData(item);
        if (data.Length > 0)
        {
            if (profile.Location.Length > 0 &&
                data.Contains(profile.Location, StringComparison.OrdinalIgnoreCase))
            {
                Set(item, LeftoverEvidence.Strong, "该值内容指向此软件的安装目录");
                return;
            }

            // 归一化之后**完全相等**才算 —— 这里同样是"宁严勿宽"：
            // 从一条命令行里抠出来的文件名，只有跟软件名一模一样才敢自动勾。
            var dataStem = InstalledApps.Normalize(
                Path.GetFileNameWithoutExtension(data.Trim().Trim('"').Trim()));
            if (Exact(dataStem, profile.NameKey, 4) || Exact(dataStem, profile.ExeKey, 3))
            {
                Set(item, LeftoverEvidence.Strong, "该值内容指向此软件");
                return;
            }
        }

        // ③ 退回名字比对
        var n = InstalledApps.Normalize(item.ValueName);
        var nStem = InstalledApps.Normalize(Path.GetFileNameWithoutExtension(item.ValueName));

        if (Exact(n, profile.NameKey, 4) || Exact(nStem, profile.NameKey, 4) ||
            Exact(n, profile.ExeKey, 3) || Exact(nStem, profile.ExeKey, 3))
        {
            Set(item, LeftoverEvidence.Strong, "名称与软件名一致");
            return;
        }

        if (Contains(n, profile.NameKey, 0.4, 4) || Contains(nStem, profile.NameKey, 0.4, 4))
        {
            Set(item, LeftoverEvidence.Medium, "值名称与软件名相似");
            return;
        }

        foreach (var token in profile.Tokens)
        {
            if (Contains(n, token, 0.5, 5) || Contains(nStem, token, 0.5, 5))
            {
                Set(item, LeftoverEvidence.Medium, $"名称含「{token}」");
                return;
            }
        }

        Set(item, LeftoverEvidence.Weak, isNew ? "卸载过程中新增，名称不符" : "名称不符");
        if (truncated) item.Selected = false;
    }

    private static string TryReadValueData(LeftoverItem item)
    {
        try
        {
            if (!RegistryPath.TryParse(item.Path, out var hive, out var subPath)) return "";
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = root.OpenSubKey(subPath, writable: false);
            return key?.GetValue(item.ValueName) as string ?? "";
        }
        catch (Exception ex)
        {
            AppLog.Info("leftover", $"读注册表值失败｜项={item.Path} ▸ {item.ValueName}｜原因={ex.GetType().Name}");
            return "";
        }
    }

    /// <summary>
    /// 读一个注册表**键**的默认值（<c>GetValue("")</c>）。
    /// ⚠️ 为什么非读不可：<c>Depth:1</c> 的关联类体检点只把**一级子键**收进快照，
    ///    不列值 —— 所以 `.labtest` 这条记录的默认值在任何一份快照里都不存在，
    ///    只能现场去读一次。
    /// </summary>
    private static string TryReadDefaultValue(string path)
    {
        try
        {
            if (!RegistryPath.TryParse(path, out var hive, out var subPath)) return "";
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = root.OpenSubKey(subPath, writable: false);
            return key?.GetValue("") as string ?? "";
        }
        catch (Exception ex)
        {
            AppLog.Info("leftover", $"读注册表默认值失败｜项={path}｜原因={ex.GetType().Name}");
            return "";
        }
    }

    /// <summary>探针是不是"关联类"体检点（键名是 ProgID / 扩展名，归属只能看默认值）。</summary>
    private static bool IsAssociationProbe(string probe)
        => probe.StartsWith("文件夹联", StringComparison.Ordinal)
        || probe.StartsWith("程序关联", StringComparison.Ordinal)
        || probe.StartsWith("路径登记", StringComparison.Ordinal);

    /// <summary>
    /// 从一个"关联目标"里抠出候选名字。
    ///   · ProgID 形态（<c>LeftoverLab.Document</c>）：整串 + 点前那一段（<c>LeftoverLab</c>）；
    ///   · 命令行形态（含路径/空格）：整串抠文件名之后的名字。
    /// ⚠️ 两种形态必须分开 —— 对命令行做"按点拆"会把它拆得面目全非。
    /// </summary>
    private static IEnumerable<string> TargetNameParts(string target)
    {
        var t = target.Trim().Trim('"').Trim();
        if (t.Length == 0) yield break;

        if (t.Contains('\\') || t.Contains('/') || t.Contains(' '))
        {
            yield return InstalledApps.Normalize(Path.GetFileNameWithoutExtension(t));
            yield break;
        }

        yield return InstalledApps.Normalize(t);

        var dot = t.IndexOf('.');
        if (dot > 0) yield return InstalledApps.Normalize(t[..dot]);
    }

    /// <summary>
    /// 名字**完全一致**才算吻合（归一化之后相等）。
    /// ⚠️ <paramref name="require"/> 是长度下限：三个字符以下的名字（「QQ」「vs」）判准了也说明不了什么。
    /// </summary>
    private static bool Exact(string candidate, string key, int require)
        => candidate.Length >= require && key.Length >= require &&
           candidate.Equals(key, StringComparison.Ordinal);

    /// <summary>通用目录名黑名单：安装目录末段命中这些词时不足以判定残留归属。</summary>
    private static readonly HashSet<string> GenericFolderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tencent", "google", "microsoft", "games", "software", "softwares", "tools",
        "common", "data", "program", "programs", "programfiles", "apps", "cache",
        "config", "desktop", "documents", "download", "downloads", "temp", "tmp",
        "users", "public", "shared", "system", "systems", "install", "setup",
        "update", "updates", "library", "libraries", "resources", "assets",
        "media", "commonfiles", "windowsapps", "my documents", "新建文件夹",
    };

    /// <summary>安装目录末段可否作为归属依据：长度 ≥6 且不是通用词。</summary>
    private static bool UsableFolderKey(string key)
        => key.Length >= 6 && !GenericFolderKeys.Contains(key);

    /// <summary>
    /// 名字"**像**"（一方包含另一方，且被包含的那截占容器 <paramref name="ratio"/> 以上）。
    /// ⛔ 这一档只用于 <see cref="LeftoverEvidence.Medium"/>（摆出来给人看、**默认不勾**），
    ///    绝不可以拿去自动勾选 —— 名字像不等于就是它。
    /// </summary>
    private static bool Contains(string candidate, string key, double ratio, int require)
    {
        if (candidate.Length < require || key.Length < require) return false;
        if (candidate.Equals(key, StringComparison.Ordinal)) return true;

        if (candidate.Contains(key, StringComparison.Ordinal))
            return key.Length >= candidate.Length * ratio;

        if (key.Contains(candidate, StringComparison.Ordinal))
            return candidate.Length >= key.Length * ratio;

        return false;
    }

    private static string LeafName(LeftoverItem item)
    {
        if (item.Kind == FootprintKind.RegistryKey)
        {
            var i = item.Path.LastIndexOf('\\');
            return i >= 0 ? item.Path[(i + 1)..] : item.Path;
        }

        try
        {
            var leaf = Path.GetFileName(item.Path);
            return leaf.Length > 0 ? leaf : item.Path;
        }
        catch
        {
            return item.Name;
        }
    }

    /// <summary>
    /// 打档并且**决定默认勾不勾**。
    /// ⛔⛔ 批次 A 硬要求：此处所有证据等级均由「位置 / 目录名」等推测得出，一律
    ///    **只显示、不预勾选**，由用户逐项确认后再动手，彻底消除"默认勾选宽目录"
    ///    引发的不可逆数据丢失（见代码审计报告第 1 节第 37 行）。
    /// </summary>
    private static void Set(LeftoverItem item, LeftoverEvidence level, string reason)
    {
        item.Evidence = level;
        item.Reason = reason;
        item.Selected = false;
    }
}
