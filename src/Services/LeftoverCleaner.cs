using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>一条残留的清理结果。</summary>
public enum CleanStatus
{
    /// <summary>已删掉（文件进了隔离区，注册表项进了备份）。</summary>
    Removed = 0,

    /// <summary>删掉了，但**没能备份**（体积超上限之类）—— 界面上要如实标出来。</summary>
    RemovedNoBackup = 1,

    /// <summary>权限不够，没删成（会被提权补刀再试一次）。</summary>
    NeedsAdmin = 2,

    /// <summary>真删不掉（文件被占用 / 只读卷 / 路径没了）。</summary>
    Failed = 3,

    /// <summary>安全闸拦下了（不该出现，出现了说明前面漏判了）。</summary>
    Blocked = 4,
}

/// <summary>一条残留的清理结果明细。</summary>
public sealed record CleanupItemResult(LeftoverItem Item, CleanStatus Status, string Note);

/// <summary>一轮清理的总结。</summary>
public sealed class CleanupReport
{
    public string QuarantineDir { get; init; } = "";
    public string RegistryBackup { get; init; } = "";
    public string LogFile { get; init; } = "";
    public bool QuarantineUsable { get; init; }
    public List<CleanupItemResult> Results { get; init; } = new();

    public int Count(CleanStatus s) => Results.Count(r => r.Status == s);
    public int RemovedTotal => Count(CleanStatus.Removed) + Count(CleanStatus.RemovedNoBackup);
    public bool AnyRemoved => RemovedTotal > 0;
}

/// <summary>
/// 残留清理器（卸载流程的最后一步）。
///
/// ⛔⛔ 三条设计铁律（每一条都是"绝对安全干净"这个承诺的一部分）：
///
///  ① **先备份，再删**。业界同类卸载工具均如此
///     （HiBit 注册表清理器的说明：<c>automatically stores all deleted registry items, on a
///     per session basis, and includes a Restore feature for each</c>）。所以：
///       · 注册表 → 序列化成**标准 <c>.reg</c> 文本**（双击就能导回来，不依赖本程序）；
///       · 文件   → **移动**到隔离区（同盘符的移动是改目录项，几乎不花时间、不多占空间）。
///
///  ② **删除动作自己写，⛔ 绝不 shell out 到 <c>reg.exe</c> / <c>del</c>**。
///     除了没法拼出可靠的引号转义，"调系统的删除命令"本身就是这类工具出事故的主要来源。
///     本机开发环境里 <c>reg.exe</c> 还被安全策略硬拦（不可绕过），所以自己遍历
///     <c>Microsoft.Win32.Registry</c> 也是唯一可测的路。
///
///  ③ **两道闸，且复扫报实**。动手前把 <see cref="LeftoverResolver"/> 的禁碰名单**再判一次**
///     （界面上勾了什么都不算数）；动手后**当场复扫**，报告里写的是"实际删掉了什么"，
///     不是"我们打算删什么"。
///
/// ⚠️ 权限：<c>HKCU</c> 和用户目录普通权限就够；<c>HKLM</c> 与 <c>Program Files</c> 需要管理员。
///    做法是**先不提权跑一遍**，把失败的收起来，只有真有失败时才弹一次 UAC 补刀
///    （见 <see cref="ApplyManifestElevatedAsync"/>）—— 绝大多数情况一次 UAC 都不用多弹。
///
/// ⚠️ 隔离区放 <c>%LOCALAPPDATA%\ClassSoftwareHub\quarantine\</c>，⛔ **不进 <c>cache\</c>**：
///    <c>cache\</c> 由 <see cref="CacheHome.Clean"/> 按"保留最近 N 个版本"自动回收，
///    把隔离区放进去就等于过几天偷偷把用户的后悔药删了。
/// </summary>
public static partial class LeftoverCleaner
{
    /// <summary>隔离区根目录（永不自动清理，只有用户在设置页里显式清才会走）。</summary>
    public static string QuarantineRoot => Path.Combine(SettingsStore.Dir, "quarantine");

    /// <summary>跨盘符时"复制+删除"能接受的体积上限。超过就只删不备份，并在汇报里标明。</summary>
    private const long CrossVolumeBackupLimit = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// 递归枚举统一口径：跳过重解析点 / 隐藏 / 系统条目。
    /// ⚠️ 默认 <c>SearchOption.AllDirectories</c> 不跳过 ReparsePoint，会顺着 junction
    ///    跟到目录外改属性、复制或统计（见代码审计报告第 1 节复核说明）；
    ///    实测递归删除本身不跟随，故此处只收紧枚举，不改删除逻辑。
    /// </summary>
    private static readonly EnumerationOptions DeepEnum = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
    };

    // ══════════════════════════════════════════════════════════════════════════
    //  主流程
    // ══════════════════════════════════════════════════════════════════════════


    private sealed class ManifestEntry
    {
        public int Kind { get; set; }
        public string Path { get; set; } = "";
        public string ValueName { get; set; } = "";
        public string Probe { get; set; } = "";
    }

    private sealed class ManifestResult
    {
        public string Path { get; set; } = "";
        public string ValueName { get; set; } = "";
        public bool Ok { get; set; }
        public string Note { get; set; } = "";
    }

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true };

    // ══════════════════════════════════════════════════════════════════════════
    //  复扫与汇报
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 清完之后当场看一遍还剩什么。
    /// ⛔ 这一步不能省 —— 汇报里必须写"实际结果"，不是"我们以为的结果"。
    ///    （文件被别的进程占用而删不掉是常态，不单查出来用户根本不知道。）
    /// </summary>
    private static void Verify(IReadOnlyList<LeftoverItem> items)
    {
        foreach (var item in items)
        {
            try
            {
                item.StillThere = item.Kind == FootprintKind.Path
                    ? File.Exists(item.Path) || Directory.Exists(item.Path)
                    : RegistryStillThere(item);
            }
            catch (Exception ex)
            {
                AppLog.Info("cleanup", $"复扫残留项失败｜路径={item.DisplayPath}｜原因={ex.GetType().Name}｜处置=按仍存在处理");
                item.StillThere = true;   // 查不清就算它还在，宁可保守
            }
        }
    }

    private static bool RegistryStillThere(LeftoverItem item)
    {
        if (!RegistryPath.TryParse(item.Path, out var hive, out var subPath)) return true;

        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
        if (item.Kind == FootprintKind.RegistryKey)
        {
            using var k = root.OpenSubKey(subPath, writable: false);
            return k is not null;
        }

        using var key = root.OpenSubKey(subPath, writable: false);
        return key is not null && Array.IndexOf(key.GetValueNames(), item.ValueName) >= 0;
    }

    /// <summary>写一份人看得懂的清理记录（放进隔离区，和注册表备份摆一起）。</summary>
    private static string WriteHumanLog(string dir, string appName, List<CleanupItemResult> results,
                                        string backupFile, bool quarantineOk)
    {
        if (dir.Length == 0) return "";

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"ClassSoftwareHub · 卸载残留清理记录");
            sb.AppendLine($"软件：{appName}");
            sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"结果：已移除 {results.Count(r => r.Status is CleanStatus.Removed or CleanStatus.RemovedNoBackup)} 项 · " +
                          $"失败 {results.Count(r => r.Status == CleanStatus.Failed)} 项 · " +
                          $"跳过 {results.Count(r => r.Status == CleanStatus.Blocked)} 项");
            sb.AppendLine();

            if (quarantineOk)
            {
                sb.AppendLine("── 还原方式 ──");
                if (backupFile.Length > 0)
                    sb.AppendLine("· 注册表：双击同目录下的 registry-backup.reg 导入即可。");
                sb.AppendLine("· 文件：已原样移至本目录的 files\\ 下，剪切回原位置即可。");
                sb.AppendLine("        （各项原位置见下方清单的「位置」列）");
                sb.AppendLine();
            }

            sb.AppendLine("── 明细 ──");
            foreach (var r in results)
                sb.AppendLine($"[{Tag(r.Status)}] {r.Item.DisplayPath}    — {r.Note}");

            sb.AppendLine();
            sb.AppendLine("⚠️ 本目录不参与自动清理。确认一切正常后，可手动删除整个目录。");

            var file = Path.Combine(dir, "清理记录.txt");
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
            return file;
        }
        catch (Exception ex)
        {
            AppLog.Exception("cleanup", ex, "写清理记录");
            return "";
        }
    }

    /// <summary>
    /// 写一份**机器可读**的清单（<c>manifest.json</c>），供「隔离区」界面读取。
    ///
    /// 为什么除了「清理记录.txt」还要这个：那份中文记录是写给人看的，程序要想列出
    /// "隔离区里都清过什么"就得去解析它 —— 措辞一改解析就废。所以另出一份结构化的，界面只认这一份。
    /// ⚠️ 读不到（旧记录没有这个文件）就只显示目录名与体积，⛔ 不假装知道详情。
    /// </summary>
    private static void WriteManifest(string dir, string appName, List<CleanupItemResult> results, bool quarantineOk)
    {
        if (dir.Length == 0 || !quarantineOk) return;

        try
        {
            var payload = new
            {
                app = appName,
                time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                removed = results.Count(r => r.Status is CleanStatus.Removed or CleanStatus.RemovedNoBackup),
                failed = results.Count(r => r.Status == CleanStatus.Failed),
                blocked = results.Count(r => r.Status == CleanStatus.Blocked),
                items = results.Select(r => new
                {
                    status = r.Status.ToString(),
                    kind = r.Item.Kind.ToString(),
                    path = r.Item.DisplayPath,
                    note = r.Note,
                }).ToList(),
            };

            var json = System.Text.Json.JsonSerializer.Serialize(payload,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

            File.WriteAllText(Path.Combine(dir, "manifest.json"), json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            // 清单写不出来不算致命：界面读不到就退回"只显示目录名与体积"
            AppLog.Exception("cleanup", ex, "写隔离区清单");
        }
    }

    private static string Tag(CleanStatus s) => s switch
    {
        CleanStatus.Removed => "已移除",
        CleanStatus.RemovedNoBackup => "已移除(未备份)",
        CleanStatus.NeedsAdmin => "权限不足",
        CleanStatus.Failed => "失败",
        _ => "已跳过",
    };

    private static string Trim(string s) => s.Length > 120 ? s[..120] + "…" : s;
}
