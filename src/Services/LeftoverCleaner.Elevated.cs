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
/// LeftoverCleaner 的**提权助手**：生成清单、二次提权执行、校验清单条目和提权后的路径清理。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class LeftoverCleaner
{
    // ══════════════════════════════════════════════════════════════════════════
    //  提权补刀
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>提权助手模式的命令行开关。⛔ 改这里要同步改 <c>App.xaml.cs</c> 里的判定。</summary>
    public const string ApplySwitch = "--apply-leftovers";

    /// <summary>
    /// 把还需要管理员权限的条目写成清单，提权再跑一次自己。
    /// ⚠️ 提权是**按需**的：普通权限就能搞定的条目根本不会走到这儿，所以多数时候不弹 UAC。
    /// </summary>
    private static async Task<List<CleanupItemResult>> ApplyManifestElevatedAsync(
        string dir, List<LeftoverItem> items, CancellationToken ct)
    {
        var results = new List<CleanupItemResult>();
        if (items.Count == 0) return results;

        var manifest = Path.Combine(dir, "admin-tasks.json");
        var outcomeFile = manifest + ".result";

        try
        {
            var payload = items.Select(i => new ManifestEntry
            {
                Kind = (int)i.Kind,
                Path = i.Path,
                ValueName = i.ValueName,
                Probe = i.Probe,
            }).ToList();

            // 原子写：先写同目录临时文件并以独占句柄刷盘，再原子替换目标，
            // 使提权助手只会读到完整清单（旧或新），不会读到半截 JSON；
            // 写入期间 FileShare.None 也缩小"写完 → 点 UAC 是"之间被同用户进程覆写的窗口。
            // ⚠️ 原子写不能杜绝 TOCTOU，助手侧仍须对每一项做全量重校验（见 ApplyManifestElevated）。
            var tmp = manifest + ".tmp";
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, ManifestJson));
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(bytes, 0, bytes.Length, ct);
                await fs.FlushAsync(ct);
            }
            File.Move(tmp, manifest, overwrite: true);

            // 签名 + 10 分钟时效（2026-12-19 对齐上游 security hardening）。必须放在原子替换**之后**：
            // 签名算的是最终文件的字节 + 绝对路径，先签再 Move 会对不上。
            ElevationGuard.Sign(manifest);

            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                AppLog.Warning("cleanup", "提权补做未执行｜原因=无法获取本程序路径");
                return items.Select(i => new CleanupItemResult(i, CleanStatus.Failed, "无法提权")).ToList();
            }

            AppLog.Info("cleanup", $"提权补做开始｜待处理={items.Count} 项｜命令={exe} {ApplySwitch}");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"\"{ApplySwitch}\" \"{manifest}\"",
                UseShellExecute = true,
                Verb = "runas",            // 会弹一次 UAC
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var p = await Task.Run(() => Process.Start(psi), ct);
            if (p is null)
                return items.Select(i => new CleanupItemResult(i, CleanStatus.Failed, "提权进程没起来")).ToList();

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                try { await p.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    AppLog.Warning("cleanup", "提权补做超时｜阈值=3 分钟｜处置=放弃剩余项目");
                }
            }

            // 读回结果
            if (!File.Exists(outcomeFile))
            {
                AppLog.Warning("cleanup", "提权补做无结果｜原因=未生成结果文件（用户可能取消了 UAC）");
                return items.Select(i => new CleanupItemResult(i, CleanStatus.Failed, "提权未完成")).ToList();
            }

            var text = await File.ReadAllTextAsync(outcomeFile, ct);
            var done = JsonSerializer.Deserialize<List<ManifestResult>>(text, ManifestJson)
                       ?? new List<ManifestResult>();

            foreach (var item in items)
            {
                var hit = done.FirstOrDefault(d =>
                    d.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase) &&
                    d.ValueName.Equals(item.ValueName, StringComparison.OrdinalIgnoreCase));

                results.Add(hit is null
                    ? new CleanupItemResult(item, CleanStatus.Failed, "提权后仍未处理")
                    : new CleanupItemResult(item,
                        hit.Ok ? CleanStatus.Removed : CleanStatus.Failed,
                        hit.Ok ? Trim(hit.Note) : Trim(hit.Note)));
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 上点了"否"
            AppLog.Info("cleanup", "提权补做已取消｜触发=用户取消 UAC");
            results.AddRange(items.Select(i => new CleanupItemResult(i, CleanStatus.Failed, "已取消管理员授权")));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Exception("cleanup", ex, "提权补做");
            results.AddRange(items.Select(i => new CleanupItemResult(i, CleanStatus.Failed, Trim(ex.Message))));
        }

        return results;
    }

    /// <summary>
    /// 提权助手：读清单，照着删，把结果写回去。由 <c>App</c> 在启动最前面调用，
    /// 跑完直接 <c>Environment.Exit</c>，⛔ 不进 WinUI 的正常流程。
    /// </summary>
    public static void ApplyManifestElevated(string manifestPath)
    {
        // ⛔⛔ 只认自家隔离区里的清单。
        //    提权助手能删任意「不在禁碰名单里」的路径 —— 如果清单路径不限，
        //    任何普通进程都可以写一份「删 C:\Users\某人\Documents」的清单，
        //    再借本程序弹 UAC 执行，等于把管理权限做成了公用工具。
        //    这条检查必须在读文件之前：连「往任意路径旁边写 .result」都不做。
        if (!LeftoverResolver.IsInsideOrEqual(manifestPath, QuarantineRoot)
            || !string.Equals(Path.GetFileName(manifestPath), "admin-tasks.json",
                              StringComparison.OrdinalIgnoreCase))
        {
            AppLog.Warning("cleanup", $"提权清单被拒绝｜原因=清单不在隔离区目录内｜清单={manifestPath}");
            return;
        }

        // 第二道闸：签名 + 10 分钟时效（2026-12-19 对齐上游 security hardening）。
        // ⚠️ App.axaml.cs 的提权入口也各有一条同样的 Verify（由 lead 接线）；这里再验一次是纵深防御。
        if (!ElevationGuard.Verify(manifestPath, out var sigReason))
        {
            AppLog.Warning("cleanup", $"提权清单被拒绝｜原因={sigReason}｜清单={manifestPath}");
            return;
        }

        var outcome = new List<ManifestResult>();

        try
        {
            AppLog.Info("cleanup", $"提权助手启动｜清单={manifestPath}");

            var text = File.ReadAllText(manifestPath);
            var entries = JsonSerializer.Deserialize<List<ManifestEntry>>(text, ManifestJson)
                          ?? new List<ManifestEntry>();

            // 内容白名单：条目数设上限，避免清单被换成超长数组拖垮提权进程。
            if (entries.Count > MaxManifestEntries)
            {
                AppLog.Warning("cleanup", $"提权清单被拒绝｜原因=条目数超限｜数量={entries.Count}");
                entries.Clear();
            }

            foreach (var e in entries)
            {
                // ⛔⛔ 清单落在用户可写目录，来源不可信（TOCTOU）。助手以管理员身份
                //    执行前必须对每一项**全量重校验**：内容白名单（合法 Kind / 字段形态）、
                //    绝对路径、禁碰名单复核；不复用普通进程那一轮的任何判断。
                if (!ValidateManifestEntry(e, out var reason))
                {
                    AppLog.Warning("cleanup", $"提权清单项被拒绝｜原因={reason}｜路径={e?.Path}");
                    outcome.Add(new ManifestResult
                    {
                        Path = e?.Path ?? "", ValueName = e?.ValueName ?? "",
                        Ok = false, Note = "清单项校验未通过：" + reason,
                    });
                    continue;
                }

                var item = new LeftoverItem(new FootprintNode(
                    (FootprintKind)e.Kind, e.Probe, e.Path,
                    Path.GetFileName(e.Path.TrimEnd('\\')), e.ValueName));

                try
                {
                    var r = item.Kind == FootprintKind.Path
                        ? CleanPathElevated(item)
                        : CleanRegistry(item);

                    outcome.Add(new ManifestResult
                    {
                        Path = e.Path,
                        ValueName = e.ValueName,
                        Ok = r.Status is CleanStatus.Removed or CleanStatus.RemovedNoBackup,
                        Note = r.Note,
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Exception("cleanup", ex, $"提权清理项｜路径={e.Path}");
                    outcome.Add(new ManifestResult
                    {
                        Path = e.Path, ValueName = e.ValueName, Ok = false, Note = Trim(ex.Message),
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Exception("cleanup", ex, "提权助手执行");
        }
        finally
        {
            try
            {
                File.WriteAllText(manifestPath + ".result",
                    JsonSerializer.Serialize(outcome, ManifestJson));
            }
            catch (Exception ex)
            {
                AppLog.Exception("cleanup", ex, "提权助手写结果文件");
            }
        }
    }

    /// <summary>
    /// 提权模式下的文件删除。⚠️ 提权进程**不往隔离区搬** —— 因为隔离区在用户的
    /// <c>%LOCALAPPDATA%</c> 下，管理员进程搬过去的目录属主会变成 Administrators，
    /// 反而让用户自己以后删不掉。备份的事在非提权那一轮已经做过了（能备份的都备份了）。
    /// </summary>
    private static CleanupItemResult CleanPathElevated(LeftoverItem item)
    {
        if (LeftoverResolver.IsForbiddenPathPublic(item.Path))
            return new CleanupItemResult(item, CleanStatus.Blocked, "受保护的位置");

        var isDir = Directory.Exists(item.Path);
        if (!isDir && !File.Exists(item.Path))
            return new CleanupItemResult(item, CleanStatus.Removed, "已经没有权限障碍了（对手已删）");

        ForceDelete(item.Path, isDir);
        return new CleanupItemResult(item, CleanStatus.Removed, "管理员权限下已删除");
    }

    /// <summary>提权清单条目数上限（内容白名单的一部分）。</summary>
    private const int MaxManifestEntries = 512;

    /// <summary>
    /// 提权清单的内容白名单 + 全量重校验。清单位于用户可写目录，存在被同用户进程
    /// 覆写（TOCTOU）的风险；助手以管理员身份执行前必须对每一项独立复核，
    /// 只放行合法且不在禁碰名单里的条目。
    /// </summary>
    private static bool ValidateManifestEntry(ManifestEntry? e, out string reason)
    {
        reason = "";
        if (e is null) { reason = "空条目"; return false; }

        // ① Kind 白名单：只接受本程序会产生的三类，杜绝任意整数被强转成枚举。
        if (e.Kind != (int)FootprintKind.Path &&
            e.Kind != (int)FootprintKind.RegistryKey &&
            e.Kind != (int)FootprintKind.RegistryValue)
        { reason = "条目类型不受支持"; return false; }

        if (string.IsNullOrWhiteSpace(e.Path)) { reason = "路径为空"; return false; }

        // ② 字段形态：不允许控制字符与异常长度，避免借清单传入畸形路径 / 注入内容。
        if (!SafeManifestText(e.Path) || !SafeManifestText(e.Probe) || !SafeManifestText(e.ValueName))
        { reason = "字段含非法字符或过长"; return false; }

        // ③ 路径类：绝对路径 + 禁碰名单（与界面勾选无关的独立复核）。
        if (e.Kind == (int)FootprintKind.Path)
        {
            if (!Path.IsPathRooted(e.Path)) { reason = "相对路径"; return false; }
            if (LeftoverResolver.IsForbiddenPathPublic(e.Path)) { reason = "路径受保护"; return false; }
            return true;
        }

        // ④ 注册表类：路径可解析 + 禁碰名单（删整条键 / 删值分别判）。
        if (!RegistryPath.TryParse(e.Path, out _, out _))
        { reason = "注册表路径无法解析"; return false; }

        var forbidden = e.Kind == (int)FootprintKind.RegistryKey
            ? LeftoverResolver.IsForbiddenKeyPublic(e.Probe, e.Path)
            : LeftoverResolver.IsForbiddenRegistryPublic(e.Probe, e.Path, e.ValueName);
        if (forbidden) { reason = "注册表位置受保护"; return false; }

        return true;
    }

    /// <summary>清单字段是否合规：非空、长度有界、不含控制字符。</summary>
    private static bool SafeManifestText(string? s)
    {
        if (s == null || s.Length == 0) return true;
        if (s.Length > 4096) return false;
        foreach (var c in s)
            if (c < 0x20) return false;   // 控制字符（含 NUL / 换行 / 回车）
        return true;
    }
}
