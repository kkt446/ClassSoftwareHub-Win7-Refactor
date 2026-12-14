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

/// <summary>
/// LeftoverCleaner 的**清理主流程**：筛选待清理项、按隔离/删除策略处理文件与目录、移入隔离区、只读清理和权限修复。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class LeftoverCleaner
{
    /// <summary>
    /// 清一轮。只处理 <see cref="LeftoverItem.Selected"/> 为 true 的条目。
    /// ⚠️ 调用方负责让它跑在后台线程上（注册表遍历 + 文件移动都可能慢）。
    /// </summary>
    public static async Task<CleanupReport> CleanAsync(
        IReadOnlyList<LeftoverItem> items, string appName, CancellationToken ct = default)
    {
        var picked = items.Where(i => i.Selected).ToList();
        AppLog.Begin("cleanup", $"清理残留开始｜应用={appName}｜已选={picked.Count}/{items.Count} 项");

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var dir = Path.Combine(QuarantineRoot, stamp);

        var quarantineOk = true;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "files"));
        }
        catch (Exception ex)
        {
            quarantineOk = false;
            AppLog.Exception("cleanup", ex, "建立隔离区目录");
        }

        // ① 注册表备份 —— 必须在删之前，而且**一次写全**
        //    ⛔ 铁律：注册表删除不可逆，备份没写成就一律不删（与文件侧「备份失败不硬删」同口径）。
        //    WriteRegistryBackup 在无注册表项时返回空串属正常；有注册表项却拿到空串才算失败。
        var hasRegistryItems = picked.Any(i => i.Kind != FootprintKind.Path);
        var backup = "";
        var backupOk = false;
        try
        {
            backup = WriteRegistryBackup(dir, picked, appName);
            backupOk = !hasRegistryItems || backup.Length > 0;
        }
        catch (Exception ex)
        {
            AppLog.Exception("cleanup", ex, "写注册表备份");
            backupOk = !hasRegistryItems;
        }
        if (!backupOk)
            AppLog.Warning("cleanup", "注册表备份未写出｜处置=跳过本轮全部注册表删除（备份为不可逆删除的前提）");

        var results = new List<CleanupItemResult>();

        // ② 逐条动手
        var index = 0;
        foreach (var item in picked)
        {
            ct.ThrowIfCancellationRequested();
            index++;

            // ⛔ 备份失败 ⇒ 跳过该注册表删除，并如实标注，绝不谎报「已备份至 .reg」。
            if (item.Kind != FootprintKind.Path && !backupOk)
            {
                AppLog.Warning("cleanup", $"清理项被跳过｜原因=注册表备份失败｜项={item.DisplayPath}");
                results.Add(new CleanupItemResult(item, CleanStatus.Failed, "备份失败，未删除"));
                continue;
            }

            try
            {
                results.Add(item.Kind == FootprintKind.Path
                    ? CleanPath(item, dir, index, quarantineOk)
                    : CleanRegistry(item));
            }
            catch (OperationCanceledException) { throw; }
            catch (UnauthorizedAccessException ex)
            {
                AppLog.Info("cleanup", $"需要管理员权限｜路径={item.DisplayPath}"
                    + $"｜原因={ex.GetType().Name}: {ex.Message}｜处置=留待提权补做");
                results.Add(new CleanupItemResult(item, CleanStatus.NeedsAdmin, "需要管理员权限"));
            }
            catch (Exception ex)
            {
                AppLog.Exception("cleanup", ex, $"清理残留项｜路径={item.DisplayPath}");
                results.Add(new CleanupItemResult(item, CleanStatus.Failed, Trim(ex.Message)));
            }
        }

        // ③ 提权补刀（只在真有失败时）
        var pendingIndexes = Enumerable.Range(0, results.Count)
            .Where(i => results[i].Status == CleanStatus.NeedsAdmin)
            .ToList();

        if (pendingIndexes.Count > 0 && quarantineOk)
        {
            var pending = pendingIndexes.Select(i => results[i].Item).ToList();
            var retried = await ApplyManifestElevatedAsync(dir, pending, ct);

            // 用提权结果替换原结果（按位置回填，⛔ 别用 record 的相等性去 IndexOf —— 那是在比较整个对象）
            for (var n = 0; n < pendingIndexes.Count; n++)
                if (n < retried.Count) results[pendingIndexes[n]] = retried[n];
        }
        else if (pendingIndexes.Count > 0)
        {
            // 隔离区都建不起来 ⇒ 不提权硬删（备份是前提，这条不能破）
            foreach (var i in pendingIndexes)
                results[i] = results[i] with { Status = CleanStatus.Failed, Note = "需要管理员权限，但本轮无法备份" };
        }

        // ④ 复扫：实际剩下什么
        Verify(picked);

        var logFile = WriteHumanLog(dir, appName, results, backup, quarantineOk);

        // 另出一份**机器可读**的清单：「隔离区」界面要按记录列出"都清过什么"，
        // 去解析上面那份中文记录太脆（措辞一改解析就废）。
        WriteManifest(dir, appName, results, quarantineOk);

        var report = new CleanupReport
        {
            QuarantineDir = quarantineOk ? dir : "",
            RegistryBackup = backup,
            LogFile = logFile,
            QuarantineUsable = quarantineOk,
            Results = results,
        };

        AppLog.Info("cleanup",
            $"清理残留结束｜应用={appName}｜成功={report.RemovedTotal}"
            + $"（未备份={report.Count(CleanStatus.RemovedNoBackup)}）"
            + $"｜失败={report.Count(CleanStatus.Failed)}｜受保护跳过={report.Count(CleanStatus.Blocked)}"
            + (quarantineOk ? $"｜隔离区={dir}" : "｜隔离区=不可用（本轮无法还原）"));

        return report;
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  文件
    // ══════════════════════════════════════════════════════════════════════════

    private static CleanupItemResult CleanPath(LeftoverItem item, string dir, int index, bool quarantineOk)
    {
        // ⛔ 第二道闸：进场再判一次禁碰（界面勾过的也不能例外）
        if (LeftoverResolver.IsForbiddenPathPublic(item.Path))
        {
            AppLog.Warning("cleanup", $"清理项被拒绝｜原因=路径受保护｜路径={item.Path}");
            return new CleanupItemResult(item, CleanStatus.Blocked, "受保护的位置，已跳过");
        }

        var isDir = Directory.Exists(item.Path);
        var isFile = File.Exists(item.Path);
        if (!isDir && !isFile)
            return new CleanupItemResult(item, CleanStatus.Removed, "已经不在了");

        // ① 先试着**移动**到隔离区（同盘符 = 改目录项，瞬间完成且不占额外空间）
        if (quarantineOk)
        {
            var target = Path.Combine(dir, "files", $"{index:000}_{Sanitize(Path.GetFileName(item.Path.TrimEnd('\\')))}");
            var moved = TryMove(item.Path, target, isDir);
            if (moved == MoveOutcome.Moved)
                return new CleanupItemResult(item, CleanStatus.Removed, "已移入隔离区");
            if (moved == MoveOutcome.CrossVolumeTooBig)
            {
                ForceDelete(item.Path, isDir);
                return new CleanupItemResult(item, CleanStatus.RemovedNoBackup, "体积过大未备份，已直接删除");
            }
            if (moved == MoveOutcome.Failed)
            {
                // ⛔ 备份失败**不等于**可以强删。隔离区没拿到副本时，原目录是用户唯一的退路；
                //    以前这里会继续往下走 ForceDelete，等于"备份没成功就把原件也烧了"，
                //    跨盘复制失败（磁盘满 / 文件被占用 / 长路径）时就是不可逆的数据丢失。
                return new CleanupItemResult(item, CleanStatus.Failed, "未能移入隔离区，已保留原文件");
            }
        }

        ForceDelete(item.Path, isDir);
        return new CleanupItemResult(item,
            quarantineOk ? CleanStatus.Removed : CleanStatus.RemovedNoBackup,
            quarantineOk ? "已移除（未备份）" : "已移除（隔离区不可用）");
    }

    private enum MoveOutcome { Moved, Failed, CrossVolumeTooBig }

    private static MoveOutcome TryMove(string source, string target, bool isDir)
    {
        try
        {
            if (isDir) Directory.Move(source, target);
            else File.Move(source, target);
            return MoveOutcome.Moved;
        }
        catch (IOException)
        {
            // 跨盘符（IOException 的典型来源）→ 复制 + 删除。先量一下体积，太大就放弃备份。
            try
            {
                var size = isDir ? MeasureDir(source) : new FileInfo(source).Length;
                if (size > CrossVolumeBackupLimit)
                {
                    AppLog.Info("cleanup", $"备份跳过｜路径={source}｜体积={size / 1048576} MB｜原因=跨盘且超过备份上限｜处置=只删除不备份");
                    return MoveOutcome.CrossVolumeTooBig;
                }

                if (isDir) CopyDir(source, target);
                else File.Copy(source, target, overwrite: false);
            }
            catch (Exception ex)
            {
                AppLog.Info("cleanup", $"跨盘备份失败｜路径={source}｜原因={ex.GetType().Name}: {ex.Message}｜处置=保留原文件");

                // 复制到一半的残片留在隔离区没有意义，也会让"是否已备份"变得含糊。
                // ⚠️ 只在**复制本身失败**时清残片；下面的删除源失败不能走这里（那时源可能已被删掉一部分）。
                try
                {
                    if (isDir)
                    {
                        if (Directory.Exists(target)) Directory.Delete(target, true);
                    }
                    else if (File.Exists(target))
                    {
                        File.Delete(target);
                    }
                }
                catch (Exception cleanupEx)
                {
                    AppLog.Info("cleanup", $"清理备份残片失败｜路径={target}｜原因={cleanupEx.GetType().Name}: {cleanupEx.Message}");
                }

                return MoveOutcome.Failed;
            }

            // 副本已经完整落在隔离区。此后删源失败只是"原位置没清干净"，绝不能反过来删副本。
            try
            {
                ForceDelete(source, isDir);
                return MoveOutcome.Moved;
            }
            catch (Exception ex)
            {
                AppLog.Info("cleanup", $"隔离完成但源位置未删净｜路径={source}｜原因={ex.GetType().Name}: {ex.Message}");
                return MoveOutcome.Failed;
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw;   // 交给上一层记成 NeedsAdmin
        }
        catch (Exception ex)
        {
            AppLog.Info("cleanup", $"移入隔离区失败｜路径={source}｜原因={ex.GetType().Name}: {ex.Message}");
            return MoveOutcome.Failed;
        }
    }

    /// <summary>
    /// 强制删除。⚠️ 必须自己清只读属性 —— <c>Directory.Delete(path, true)</c> 碰到
    /// 只读文件会直接抛 <c>UnauthorizedAccessException</c>，于是被误判成"需要管理员"，
    /// 白弹一次 UAC。
    /// </summary>
    private static void ForceDelete(string path, bool isDir)
    {
        if (!isDir) { ClearReadOnly(path); File.Delete(path); return; }

        foreach (var f in Directory.EnumerateFiles(path, "*", DeepEnum))
            ClearReadOnly(f);

        foreach (var d in Directory.EnumerateDirectories(path, "*", DeepEnum))
        {
            try { File.SetAttributes(d, FileAttributes.Directory); }
            catch { /* 某些目录改不了属性，删的时候再报 */ }
        }

        Directory.Delete(path, recursive: true);
    }

    private static void ClearReadOnly(string file)
    {
        try
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }
        catch { /* 改不了属性就交给删除那一步报错 */ }
    }

    private static long MeasureDir(string dir)
    {
        long total = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*", DeepEnum))
        {
            try { total += new FileInfo(f).Length; }
            catch { /* 单个文件量不到就跳过 */ }
        }
        return total;
    }

    private static void CopyDir(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var d in Directory.EnumerateDirectories(source, "*", DeepEnum))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, d)));
        foreach (var f in Directory.EnumerateFiles(source, "*", DeepEnum))
            File.Copy(f, Path.Combine(target, Path.GetRelativePath(source, f)), overwrite: false);
    }

    private static string Sanitize(string name)
    {
        if (name.Length == 0) return "item";
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
        var s = sb.ToString();
        return s.Length > 60 ? s[..60] : s;
    }
}
