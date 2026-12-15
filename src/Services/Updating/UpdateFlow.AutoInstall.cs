using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services.Updating;

public static partial class UpdateFlow
{
    // ── 自动更新的两处接续（自上游 1.2.4 移植）──────────────────────────────
    // ① 下载完自动装：装完由安装包拉起新版本，这一趟用户没主动点过任何东西，
    //    所以新实例只进托盘，不把窗口顶到前台（见 ConsumeTrayRelaunchFlag）。
    // ② 下次启动时装：在显示主界面之前装掉，装完自动重开。

    private static string TrayRelaunchFlag => Path.Combine(UpdateService.UpdatesDir, "relaunch-to-tray.flag");

    private static void WriteTrayRelaunchFlag()
    {
        try
        {
            Directory.CreateDirectory(UpdateService.UpdatesDir);
            File.WriteAllText(TrayRelaunchFlag, "1");
        }
        catch (Exception ex)
        {
            // 写不进去只是"重开后窗口会正常显示"，不影响安装本身，不拦。
            Core.AppLog.Warn("update", $"写「重开进托盘」标记失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 吃一次「重开进托盘」标记：读到即删，返回 true 表示这一趟是自动更新后的重启。
    /// 只认一次 —— 用户手动再开应用时必须是正常界面。
    /// </summary>
    public static bool ConsumeTrayRelaunchFlag()
    {
        try
        {
            if (!File.Exists(TrayRelaunchFlag)) return false;
            File.Delete(TrayRelaunchFlag);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 启动时安装待装包（设置里选了「下次启动时安装」）。返回 true = 已安排安装并退出应用。
    ///
    /// <para>
    /// ⚠️⚠️ 必须在显示主界面之前调用，且**先清掉存档再装**：安装失败（包损坏、被杀软拦）时，
    /// 存档要是还在，下次启动又会退一次 —— 应用从此打不开。清了之后最多失败一次，
    /// 用户照常进主界面，退出码提示由 <see cref="UpdateService.ConsumeInstallOutcome"/> 给出。
    /// </para>
    /// <para>
    /// ⚠️ 与上游不同：拉起安装器之前先走本地增强的 MD5/SHA256 复核链路
    ///    （<see cref="VerifyPendingPackageAsync"/>）—— 复核失败会弹窗并清掉待装标记，
    ///    应用照常进入主界面，绝不执行未通过校验的安装包。
    /// </para>
    /// </summary>
    public static async Task<bool> TryInstallOnNextLaunchAsync()
    {
        var s = App.Settings.Current;
        if (UpdateInstallModes.Parse(s.UpdateInstallMode) != UpdateInstallModes.OnNextLaunch) return false;

        var path = s.UpdatePendingPath ?? "";
        if (path.Length == 0) return false;

        // 存档指向的版本就是当前版本 —— 说明已经装过了，清掉别重复装。
        if (s.UpdatePendingTag == ShellConfig.VersionPrefix + ShellConfig.ShellVersion)
        {
            s.UpdatePendingPath = "";
            s.UpdatePendingTag = "";
            s.UpdatePendingMd5 = "";
            s.UpdatePendingSha256 = "";
            App.Settings.Save();
            return false;
        }

        if (!File.Exists(path))
        {
            Core.AppLog.Warn("update", $"启动时安装：待装包已不在（{path}），清掉存档照常进入");
            s.UpdatePendingPath = "";
            s.UpdatePendingTag = "";
            s.UpdatePendingMd5 = "";
            s.UpdatePendingSha256 = "";
            App.Settings.Save();
            return false;
        }

        Core.AppLog.Begin("update", $"启动时安装待装更新（无窗口）· {path}");

        // 先清存档：安装失败也不会在下次启动时再退一次。
        s.UpdatePendingPath = "";
        s.UpdatePendingTag = "";
        s.UpdatePendingMd5 = "";
        s.UpdatePendingSha256 = "";
        App.Settings.Save();

        // 本地增强：执行前按记录的校验值复核一遍（目录约束 + MD5/SHA256 比对）。
        // 复核链路里会弹窗提示 —— 但启动早期还没有主窗口/宿主，弹不出来是正常路径，
        // 提示已写入日志，应用照常进入主界面。
        // 失败时该方法已把坏包删掉并清空待装标记，绝不执行未通过校验的安装包。
        if (!await VerifyPendingPackageAsync(path)) return false;

        // 这一趟是用户自己开的应用，装完要看到界面，所以**不**写「进托盘」标记。
        if (!await TryStartInstallerAsync(path)) return false;

        ExitAppNow();

        // 这条路在启动早期跑，此时还没有主窗口，生命周期 Shutdown 要等回到消息循环才生效；
        // 而安装器 3 秒后就会检查 AppMutex，应用没退安装就被静默取消。
        // 应用刚启动、没有未保存的状态，日志也是同步写的，直接结束进程是安全的。
        Environment.Exit(0);
        return true;
    }

    /// <summary>
    /// 用本地已有的安装包覆盖安装（设置页「本地安装包 → 覆盖安装」）。
    /// 「本地保留最近 N 个安装包」的意义就在这儿：想重装 / 装回旧版时不必再下一遍。
    ///
    /// ⚠️⚠️ 顺序与在线更新完全一致：<see cref="UpdateService.RunInstaller"/> 只是"安排"
    ///    （它自己会先等约 3 秒），随后必须**立刻真的退出应用** —— Inno 一启动就查 AppMutex，
    ///    应用还在跑的话安装会被静默取消、用户端只表现为"版本没变"。
    /// </summary>
    public static async Task InstallLocalAsync(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath)) return;

        if (!await TryStartInstallerAsync(installerPath)) return;

        await Task.Delay(400);       // 让 cmd 来得及把延迟启动安排下去，再走
        ExitAppNow();
    }

    /// <summary>
    /// 真正把应用退掉，给随后的安装程序腾位置。
    ///
    /// ⚠️⚠️ 必须走 <see cref="MainWindow.ExitApp"/>（它会先置 <c>_exitRequested</c>）。
    ///    直接调 <c>Application.Current.Exit()</c> 会被 MainWindow 里 AppWindow.Closing 的托盘逻辑
    ///    拦成"用户点了 ×" → <c>SW_HIDE</c> 躲进托盘，**进程不退** → 安装程序查到 AppMutex 占用 →
    ///    静默模式自动取消 → 安装失败且无任何提示。
    ///    Avalonia 侧同样是"必须走 MainWindow.ExitApp()"这条路，见上面注释。
    /// </summary>
    private static void ExitAppNow()
    {
        if (App.MainWindow is { } win)
        {
            win.ExitApp();
            return;
        }

        // 主窗口已经没了（理论上到不了这儿）：退而求其次
        // ⚠️ 移植：原版 Application.Current.Exit() → Avalonia 桌面生命周期 Shutdown()
        try
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
            else
                Environment.Exit(0);
        }
        catch { Environment.Exit(0); }
    }

    private static void RunOnUi(Action action)
    {
        // ⚠️ 移植：原版 App.MainWindow?.DispatcherQueue + TryEnqueue(() => action())，
        //    队列取不到（主窗没了）时直接跑。Avalonia 用 Dispatcher.UIThread.Post 投递到 UI 线程。
        if (App.MainWindow is null) { action(); return; }
        Dispatcher.UIThread.Post(action);
    }

    /// <summary>需要返回值的版本（如登记任务要拿回 DownloadTask）：在 UI 线程同步执行并取结果。</summary>
    private static T RunOnUiGet<T>(Func<T> func)
    {
        if (App.MainWindow is null || Dispatcher.UIThread.CheckAccess()) return func();
        return Dispatcher.UIThread.Invoke(func);
    }

    /// <summary>
    /// 本地同名安装包复用：MD5（发布方提供了就必过）→ SHA256（同）→ 都没有就**不复用**。
    /// 任何一项对不上：删掉本地文件、返回 null 走正常下载。返回 null 也涵盖「本地没有包」。
    /// </summary>
    private static async Task<DownloadedPackage?> TryReuseLocalAsync(
        UpdatePackage package, string path,
        Action<string>? status, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(package.Name) || !File.Exists(path)) return null;
            status?.Invoke("发现本地已有该版本的安装包，正在校验…");

            var expectedMd5 = await UpdateService.ResolveMd5Async(package, ct);
            var wantSha = (package.Sha256 ?? "").Length > 0;
            var (md5, sha) = await UpdateService.HashFileAsync(path, wantSha, ct);

            if (expectedMd5.Length > 0 && !string.Equals(expectedMd5, md5, StringComparison.OrdinalIgnoreCase))
            {
                DeleteQuiet(path);
                return null;
            }
            if (wantSha && !string.Equals(package.Sha256, sha, StringComparison.OrdinalIgnoreCase))
            {
                DeleteQuiet(path);
                return null;
            }
            if (expectedMd5.Length == 0 && !wantSha)
            {
                // 该发布一个校验值都没给：本地包再"看起来对"也无从校验 → 交给下载路径，
                // 那边会直接抛 MissingChecksumException（见 UpdateService.DownloadAndVerifyAsync），
                // 界面据此提示"该发布未提供校验值"，不会白下大文件。
                //
                // ⚠️ 这里**绝不能删本地包**：
                //    ① 接口缺 size 时 GitHubReleaseSource 给的是 0 → 拿 size 比较会把用户
                //       留着回滚 / 离线覆盖安装的包删掉，再重下几百 MB；
                //    ② 既然压根不打算用它，删它一点好处都没有。
                return null;
            }
            return new DownloadedPackage(path, md5, sha, true, "本地安装包校验通过，未重新下载");
        }
        catch
        {
            // 本地包读不了 / 网络取校验值失败等：一律退回正常下载，不在复用这条路上添堵
            return null;
        }
    }

    private static void DeleteQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 删不掉就让下载流程覆盖它 */ }
    }

    /// <summary>
    /// 把「待装更新」补进任务列表。
    /// <para>
    /// 包是**上一次会话**下好的（<c>UpdatePendingPath</c> 存在设置里），重启后任务列表是空的 ——
    /// 用户在「任务进行」页看不到它，只能去首页横幅点安装。这里按需补一条已完成的更新任务卡片，
    /// 与「后台下载完成」那条完全同构（同一个 TrackUpdate + CompleteExternal 套路）。
    /// </para>
    /// <para>⚠️ 幂等：已存在同 tag / 同路径的更新任务就直接返回，别重复加卡片。</para>
    /// </summary>
    public static void EnsurePendingTaskVisible()
    {
        var s = App.Settings.Current;
        var path = s.UpdatePendingPath ?? "";
        if (path.Length == 0 || !File.Exists(path)) return;

        var tag = s.UpdatePendingTag ?? "";

        foreach (var t in DownloadManager.Current.Tasks)
            if (t.IsUpdate && (tag.Length == 0 ? t.Path == path : t.UpdateTag == tag)) return;

        var size = SizeOfFile(path);
        var task = DownloadManager.Current.TrackUpdate(
            $"ClassSoftwareHub {(tag.Length > 0 ? tag : "新版本")}", tag, UpdateTaskNote(), "");
        DownloadManager.Current.CompleteExternal(task, path, size);
    }

    /// <summary>更新任务卡片上的说明文案（与后台下载那条保持一致）。</summary>
    private static string UpdateTaskNote() => "应用更新包　·　可在此直接安装，无需手动查找安装包";

    /// <summary>文件大小（拿不到就 0，卡片上少显示一个数字而已）。</summary>
    private static long SizeOfFile(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }
}
