using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services.Updating;

public sealed partial class UpdateService
{
    // ── "这条线路最近发过坏包"的记账（进程内，不落盘）──
    //
    // 为什么要有：坏包是**节点侧**的问题（自建节点的 spool 把大包写坏，
    // 字节数一样、内容块顺序错乱），同一条线路重下第二遍几乎必然还是坏包 ——
    // 一个包 60+ MB，白下一遍纯属浪费流量和时间。
    // 所以校验不过的那条线路，本次进程内**排到候选队尾**（不是删掉：别的都挂了它还能兜底）。
    //
    // ⚠️ 只按**主机名**记，不按完整 URL：坏的是那台机器，不是那一个文件。
    // ⚠️ 不落盘 + 有 TTL（重启或半小时后自动忘掉）：节点修好了不该被永久拉黑。

    private static readonly ConcurrentDictionary<string, DateTime> _badRouteUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan BadRouteTtl = TimeSpan.FromMinutes(30);

    /// <summary>日志里说"哪条线路"时用主机名 —— 完整 URL 太长，还带着签名参数。</summary>
    private static string HostOf(string url)
    {
        try { return new Uri(url).Host; }
        catch { return url.Length > 48 ? url[..48] + "…" : url; }
    }

    private static bool IsRecentlyBad(string url) =>
        _badRouteUntil.TryGetValue(HostOf(url), out var until) && DateTime.Now < until;

    private static void MarkRecentlyBad(string url) =>
        _badRouteUntil[HostOf(url)] = DateTime.Now.Add(BadRouteTtl);

    // ── 装 ────────────────────────────────────────────────────

    /// <summary>
    /// 静默执行安装包（Inno Setup 参数；.msi 走 msiexec）。
    /// Inno 按同一 AppId 识别已安装版本并原地升级，保留用户已选安装目录。
    ///
    /// ⚠️ 对 .exe（Inno）必须延迟启动，不能直接启动：
    ///    Inno 启动即检查 .iss 的 <c>AppMutex</c>（即本应用的单实例 Mutex），
    ///    检测到应用仍在运行时，提示框会被 /SUPPRESSMSGBOXES 自动按「取消」处理，
    ///    安装静默失败且无任何提示。
    ///    因此借 cmd 的 ping 延迟约 3 秒，为调用方退出应用留出窗口；
    ///    调用方随后应立即退出（见 UpdateFlow.RunAsync / InstallPendingNowAsync）。
    ///
    /// ⚠️ 安装结束后退出码写入 <see cref="InstallOutcomePath"/>：
    ///    安装失败时应用即将退出，若无记录，用户将无感知地停留在旧版本；
    ///    下次启动由 <see cref="ConsumeInstallOutcome"/> 读取并提示。
    ///    .msi 同样经由本路径，保证延迟启动与退出码记录行为一致。
    ///
    /// 不支持的扩展名抛 <see cref="NotSupportedException"/>：
    ///    直接 Process.Start 非 PE 文件时调用本身不抛异常，
    ///    应用会照常退出且未安装任何内容。
    /// </summary>
    public static void RunInstaller(string installerPath, bool quiet = false)
    {
        if (string.IsNullOrWhiteSpace(installerPath))
            throw new ArgumentException("安装包路径为空。", nameof(installerPath));

        // ⛔⛔ 这里是**把路径拼进 cmd 命令行**的唯一出口，而调用方不止「刚下载完」一条：
        //      InstallLocalAsync / InstallPendingFromTaskPageAsync 会把 UpdatePendingPath、
        //      task.Path 直接送进来，这两个值来自设置存档与任务对象 —— 也就是说
        //      **updates\ 目录里被人放一个名字带 % 或 ! 的文件**就能改写命令行。
        //      下载路径那边有 IsSafeAssetName + EnsureInsideUpdatesDir 双闸，安装路径这边却一道都没有；
        //      换条入口就绕过了。所以校验必须放在这里（出口），而不是只放在下载处。
        EnsureInsideUpdatesDir(installerPath);

        var fileName = Path.GetFileName(installerPath);
        if (!global::ClassSoftwareHub.Shared.Updating.ReleaseTagRules.IsSafeAssetName(fileName))
            throw new InvalidOperationException(
                $"安装包文件名含不安全字符，已拒绝执行：{fileName}");

        var ext = Path.GetExtension(installerPath).ToLowerInvariant();

        // 记下"要装哪个包、包在不在" —— 应用**紧接着就会退出**，日志到此为止，
        // 安装程序自己的行为不归我们管。所以这行是"点了更新之后什么都没发生"的唯一线索。
        var sizeText = "";
        try
        {
            sizeText = File.Exists(installerPath)
                ? $"（{AppLog.Size(new FileInfo(installerPath).Length)}）"
                : "（⚠ 文件不存在，安装必然失败）";
        }
        catch (Exception __ex) { AppLog.Catch("net", "UpdateService.Install", __ex, LogLevel.Debug); }
        AppLog.Info("update", $"拉起安装程序｜程序={installerPath}{sizeText}");

        // Inno Setup 静默参数：/SP- 不显示"准备安装"提示，/CLOSEAPPLICATIONS 自动关掉占用的应用。
        // ⚠️ 桌面快捷方式（desktopicon 任务）**不再强制勾选**：升级时尊重用户当前的选择 ——
        //    桌面上还留着旧图标就保留它；用户之前删过就显式取消勾选，不再重建。
        //    （手动重跑安装包走交互式「附加任务」页时，.iss 的 InitializeWizard 会按同一逻辑预填。）
        // ⛔⛔ 两种情况都必须**显式表态**，不能「不存在就不传参数」：
        //    静默安装不带任务参数时用的是**默认勾选集**，而 desktopicon 在 .iss 里默认是勾上的
        //    ⇒ 用户把桌面图标删了，更新一次又被装回来。这里用 /MERGETASKS（合并语义）：
        //    将来 .iss 加新任务时不会被顶掉；`!` 前缀表示取消勾选。
        var desktopLnk = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "ClassSoftwareHub.lnk");
        var tasksArg = File.Exists(desktopLnk)
            ? " /MERGETASKS=\"desktopicon\""
            : " /MERGETASKS=\"!desktopicon\"";
        var innoArgs =
            (quiet ? "/SP- /VERYSILENT" : "/SP- /SILENT")
            + " /NORESTART /CLOSEAPPLICATIONS /SUPPRESSMSGBOXES" + tasksArg;

        if (ext == ".msi")
        {
            // ⚠️ /norestart 在「安装成功、等待重启」时返回 3010 / 1641，二者是成功语义，
            //    由 ConsumeInstallOutcome 归一化，避免上层按「非 0 = 失败」误报并诱导反复重装。
            LaunchThroughCmd(installerPath, $"msiexec /i \"{installerPath}\" /qb /norestart");
            return;
        }

        if (ext != ".exe")
            throw new NotSupportedException($"不支持的安装包类型「{ext}」，已取消安装。");

        LaunchThroughCmd(installerPath, $"\"{installerPath}\" {innoArgs}");
    }

    /// <summary>
    /// 经 cmd 启动安装器：先延迟约 3 秒供应用退出，安装结束后将退出码写入结果文件。
    ///
    /// ⚠️ 必须以 <c>/V:ON</c> 启用延迟变量扩展，才能在安装器退出后取到其退出码
    ///    （<c>%errorlevel%</c> 在整行解析时即被展开，取到的是 ping 的退出码，无意义）。
    ///    路径含 <c>!</c> 时延迟扩展会破坏路径，此时退回不记录退出码；
    ///    读取方将 null 视为无记录，不产生误报。
    /// </summary>
    private static void LaunchThroughCmd(string installerPath, string commandLine)
    {
        // ⚠️ 延迟用 ping 而非 timeout：timeout 在无控制台（CreateNoWindow=true）时
        //    报"输入重定向不受支持"并立即退出，起不到等待作用。
        //    ping -n 4 即 3 次间隔，约 3 秒。
        const string delay = "ping -n 4 127.0.0.1 >nul";

        Directory.CreateDirectory(UpdatesDir);
        var outcome = InstallOutcomePath;
        try { File.Delete(outcome); } catch { /* 上一次的残留，盖不掉也无妨 */ }

        var canRecord = installerPath.IndexOf('!') < 0 && outcome.IndexOf('!') < 0;
        var arguments = canRecord
            ? $"/V:ON /c {delay} & {commandLine} & echo !errorlevel! >\"{outcome}\""
            : $"/c {delay} & {commandLine}";

        var psi = new ProcessStartInfo("cmd.exe")
        {
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            // 仅启动 cmd 进程即返回（调用方随后必须立即退出应用）；
            // 退出码由 cmd 在安装器结束后写入文件，本进程不等待。
            Process.Start(psi)?.Dispose();
            AppLog.Info("update", "安装程序已排队｜延时=约 3 秒｜目的=等待应用退出并释放文件占用");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"启动安装程序失败：{ex.Message}", ex);
        }
    }

    /// <summary>上一次静默安装的退出码落在这儿（由 <see cref="LaunchThroughCmd"/> 写）。在 updates 目录里。</summary>
    public static string InstallOutcomePath => Path.Combine(UpdatesDir, "install-outcome.txt");

    /// <summary>最近一次安装结果是否为「成功但需重启」（MSI 退出码 3010 / 1641）。供上层读取以提示重启。</summary>
    public static bool RebootRequired { get; private set; }

    /// <summary>
    /// 读走并删掉上一次安装的退出码记录。
    /// <c>null</c> = 没有记录（老版本装的 / 文件还没写完 / 已经被读过 / 内容不可解析）；
    /// <c>0</c> = 安装器报成功；<b>非 0 = 装失败了</b>，而当时应用已经退出，需要补一句提示。
    /// ⚠️ 3010 / 1641 是「安装成功、等待重启」，按 0 处理并置 <see cref="RebootRequired"/>，
    ///    否则上层按「非 0 = 失败」会误报「上次更新可能没有成功」并诱导用户反复重装。
    /// </summary>
    public static int? ConsumeInstallOutcome()
    {
        try
        {
            var path = InstallOutcomePath;
            if (!File.Exists(path)) return null;

            var text = File.ReadAllText(path).Trim();
            try { File.Delete(path); } catch { /* 删不掉的话下次再读一次，不会死循环 */ }
            if (!int.TryParse(text, out var code)) return null;

            if (code is 3010 or 1641)
            {
                RebootRequired = true;
                AppLog.Info("update", $"上次安装｜结果=成功但需重启｜原始退出码={code}｜处置=重启后完成安装");
                return 0;
            }

            RebootRequired = false;
            return code;
        }
        catch
        {
            // 读取失败视为无记录：宁可漏报，不可误报
            return null;
        }
    }

    /// <summary>更新包的落地目录：%LOCALAPPDATA%\ClassSoftwareHub\updates</summary>
    public static string UpdatesDir => Path.Combine(AppPaths.DataDir, "updates");
}
