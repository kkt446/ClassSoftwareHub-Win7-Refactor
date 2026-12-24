using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// 应用对象。对应 WinUI 原版的 <c>App.xaml.cs</c>。
///
/// ⚠️ 时序差异（WinUI → Avalonia，必须理清）：
///   · WinUI：<c>App</c> 构造函数里先 <c>InitializeComponent()</c>，然后
///     <c>OnLaunched</c> 里 <c>Settings.Load()</c> 并 <c>new MainWindow()</c>。
///   · Avalonia：生命周期是「构造函数 → <see cref="Initialize"/>（载入 XAML）→
///     <see cref="OnFrameworkInitializationCompleted"/>（这时才能建窗口）」。
///     所以：**单实例判定仍旧放在构造函数里**（与 WinUI 完全同刻，能立刻抢互斥体）；
///     <c>Settings.Load()</c> 与主窗口创建挪到 <see cref="OnFrameworkInitializationCompleted"/>。
///     互斥体名 / 事件名必须一字不差，否则和安装包的 AppMutex 对不上，升级时会提示"程序正在运行"。
/// </summary>
public partial class App : Application
{
    /// <summary>主窗口。对应原版 <c>App.MainWindow</c>。</summary>
    public static MainWindow? MainWindow { get; private set; }

    /// <summary>
    /// 「应用正在退出」的全局标记（对齐上游 dv1.1.0-insider1.7）。
    ///
    /// ⛔ 为什么必须有：工具浮窗（<c>ToolPaletteWindow</c>）和 Q 群反馈窗（<c>QqFeedbackGuideWindow</c>）
    ///    都把窗口关闭拦下来当"收起来"用（<c>args.Cancel = true</c>），这是它们自己的正常语义。
    ///    但 Avalonia 的 <c>desktop.Shutdown()</c> 与 WinUI 的 <c>Application.Exit()</c> 一样是**逐个关窗**的，
    ///    碰到被取消的就中止整条退出流程 —— 结果：只要这两个窗里任意一个开着，托盘菜单「退出」就会变成
    ///    「主窗关了、托盘图标摘了、**进程却一直赖在任务管理器里**」。
    ///    退出流程一开始就把它置 true，那两个窗口的 Closing 看到它就放行，不再拦。
    /// </summary>
    public static bool IsExiting { get; set; }

    /// <summary>
    /// 全应用**共享**的 WebView2 运行时服务（自上游移植）。
    /// ⛔ 必须是同一个实例：同一个 UserDataFolder 建两个环境，WebView2 会互相打架。
    /// 主窗口的网页浮层、工具宿主页都从这里取环境。
    /// </summary>
    public static Services.WebViewRuntimeService WebRuntime { get; } = new();

    /// <summary>
    /// 主窗口是否**至少显示过一次**（首次 Activated 时置位）。
    ///
    /// 为什么要单独记：退出那一刻窗口往往已经被关掉，<c>IsVisible</c> 必然为 false，
    /// 会把「用户正常用完主动关闭」误判成「界面压根没出来」。只有「曾经显示过」才是判据，
    /// 启动看门狗也靠它决定该不该兜底显示。
    /// </summary>
    internal static bool MainShownOnce { get; private set; }

    /// <summary>由 MainWindow 的首次 Activated 调用。</summary>
    internal static void NoteMainShown() => MainShownOnce = true;

    /// <summary>设置存储。对应原版 <c>App.Settings</c>（<c>SettingsStore</c> 静态实例）。</summary>
    public static SettingsStore Settings { get; } = new();

    /// <summary>
    /// 服务容器（组合根产物）。在 <see cref="OnFrameworkInitializationCompleted"/> 里、
    /// <c>Settings.Load()</c> 之后构建一次。当前只登记单例、尚无消费方 —— 消费随阶段 2
    /// 拆 ViewModel 时引入（<c>App.Container.GetRequiredService&lt;ISettingsStore&gt;()</c>）。
    /// 在此之前它必须已就绪，且其中的 ISettingsStore 与本静态 Settings 指向**同一个实例**。
    /// 属性叫 <c>Container</c> 而非惯用的 <c>Services</c>：App 类内部大量用 <c>Services.</c>
    /// 做命名空间限定，同名静态属性会把它遮蔽掉（编译不过）。
    /// </summary>
    public static System.IServiceProvider Container { get; private set; } = null!;

    /// <summary>软件内容（原生界面用）。启动时 Load 一次，内含容错解析与问题清单。</summary>
    public static Core.ContentStore Content { get; } = new();

    /// <summary>埋点。⚠️ 具体实现由服务层提供（原版是 <c>ITelemetryService</c>）。</summary>
    public static ITelemetryService Telemetry { get; internal set; } =
        new NoopTelemetryService(Settings);

    public App()
    {
        // ═══════════════════════════════════════════════════════════════════════
        //  提权助手模式（2026-10-18 自上游 1.2.0 移植）
        //
        //  「应用卸载」清残留 / 「系统修复」执行命令都需要管理员权限，做法是：
        //  普通权限先跑一遍，只有**提权部分**才用 runas 起一个本程序的助手进程，
        //  助手按传入的清单干完活、写结果文件、立刻退出。
        //
        //  ⛔ 必须放在**最前面**，在 InitializeComponent / 单实例 / 主窗口之前：
        //     这是另一个进程，不建界面、不碰互斥体、不往托盘里塞图标。
        //     放后面的话，它会因为单实例判定去"叫醒"那个非提权实例、或者弹出主窗口，
        //     用户看到的只是一个莫名其妙的窗口闪一下。
        // ═══════════════════════════════════════════════════════════════════════
        var argv = Environment.GetCommandLineArgs();
        for (var i = 0; i < argv.Length - 1; i++)
        {
            // 卸载残留清理的提权补刀
            if (argv[i].Equals(Services.LeftoverCleaner.ApplySwitch, StringComparison.OrdinalIgnoreCase))
            {
                // 自上游 2026-12-11 security hardening 移植（2026-12-19）：先验清单签名与时效，
                // 不通过直接退出，不进 ApplyElevated（防普通进程在 UAC 前把清单换掉）。
                if (!Core.ElevationGuard.Verify(argv[i + 1], out var cleanupWhy))
                {
                    Core.AppLog.Warning("elevate", "拒绝未签名清单：" + cleanupWhy);
                    Environment.Exit(0);
                    return;
                }
                Services.LeftoverCleaner.ApplyManifestElevated(argv[i + 1]);
                Environment.Exit(0);
                return;
            }

            // 系统修复的提权执行
            if (argv[i].Equals(Services.SystemRepair.AdminSwitch, StringComparison.OrdinalIgnoreCase))
            {
                if (!Core.ElevationGuard.Verify(argv[i + 1], out var repairWhy))
                {
                    Core.AppLog.Warning("elevate", "拒绝未签名清单：" + repairWhy);
                    Environment.Exit(0);
                    return;
                }
                Services.SystemRepair.RunElevated(argv[i + 1]);
                Environment.Exit(0);
                return;
            }
        }

        // ── 开机启动项的提权助手（与上面同一个套路） ──
        //  「所有用户」级的启动项，启用状态位在 HKLM 下，普通权限写不动。
        //  ⛔ 同样必须在**最前面**接管：不建界面、不碰互斥体、不往托盘塞图标，干完就走。
        for (var i = 0; i < argv.Length - 1; i++)
        {
            if (!argv[i].Equals(Services.StartupItems.AdminSwitch, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!Core.ElevationGuard.Verify(argv[i + 1], out var startupWhy))
            {
                Core.AppLog.Warning("elevate", "拒绝未签名清单：" + startupWhy);
                Environment.Exit(0);
                return;
            }
            Services.StartupItems.ApplyElevated(argv[i + 1]);
            Environment.Exit(0);
            return;
        }

        // ── 虚拟内存（分页文件）的提权助手（自上游 dv1.2.0-insider1.8 移植） ──
        //  PagingFiles 在 HKLM 下，普通权限写不动；助手按清单写 REG_MULTI_SZ、重读校验、写回结果。
        for (var i = 0; i < argv.Length - 1; i++)
        {
            if (!argv[i].Equals(Services.PageFileService.AdminSwitch, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!Core.ElevationGuard.Verify(argv[i + 1], out var pageFileWhy))
            {
                Core.AppLog.Warning("elevate", "拒绝未签名清单：" + pageFileWhy);
                Environment.Exit(0);
                return;
            }
            Services.PageFileService.ApplyElevated(argv[i + 1]);
            Environment.Exit(0);
            return;
        }

        // ── 残留清理链路的无人值守体检（诊断用） ──
        // 见 Services/LeftoverDoctor.cs 顶部的说明。⛔ 同样必须在最前面接管：
        // 它要跑完就退出，不建窗口、不碰互斥体。
        for (var i = 0; i < argv.Length - 1; i++)
        {
            var isFull = argv[i].Equals(Services.LeftoverDoctor.FullSwitch, StringComparison.OrdinalIgnoreCase);
            var isScan = argv[i].Equals(Services.LeftoverDoctor.ScanSwitch, StringComparison.OrdinalIgnoreCase);
            if (!isFull && !isScan) continue;

            // ⛔⛔ 必须包一层 `Task.Run`：这里是构造函数的**启动线程**，
            //    直接 .GetAwaiter().GetResult() 等一个内部有 await 的方法，
            //    续体会被排回没人泵的消息队列 ⇒ 当场死锁。丢进线程池跑就没这个问题。
            var code = Task.Run(() => Services.LeftoverDoctor.RunAsync(argv[i + 1], isScan))
                           .GetAwaiter().GetResult();

            Environment.Exit(code);
            return;
        }

        // 离屏诊断（--resource-check）只借 Avalonia 加载 App.axaml 的资源字典，不开窗口。
        // ⛔ 必须在下面的单实例互斥体**之前**返回：否则这个短命进程会去"叫醒"正式实例，
        //    或者因为抢不到互斥体直接退出，自检结果根本打不出来。
        if (Program.OffscreenDiagnostic) return;

        // ⚠️ Avalonia 的全局 UI 线程异常事件挂在 Dispatcher 上（Application 本身没有），
        //    见 OnUnhandledException 的移植说明。这里在构造里就挂上，尽早生效。
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;

        // ⛔ 另外三个全局钩子（对齐上游的打点采纳）：
        //   只挂 UI 线程的 UnhandledException 有个巨大盲区 —— **非 UI 线程崩了连 crash.log 都不留**，
        //   而"应用突然自己消失了"恰恰是最需要日志的那类问题。
        //   三个各有各的盲区：AppDomain = 非 UI 线程的终止级异常；UnobservedTask = 后台 Task 静默失败；
        //   ProcessExit = 正常终止的终局标记（反过来说，"最后一行不是它"就说明上次是被杀/崩的）。
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        // 让每条异常日志自动带上"当时在哪一页、窗口多大"（Core 层不引用 Pages 层，所以用委托注入）
        Core.AppLog.ContextProvider = CurrentScene;

        // 单实例。这个命名的互斥体同时也是安装程序 [Setup] AppMutex 用的名字 —— 装/升级时 Inno 靠它
        // 判断"应用还在跑"，所以进程活着期间必须一直持有，不能释放。
        var mutex = new Mutex(initiallyOwned: true, Core.ShellConfig.MutexName, out var isFirstInstance);

        if (isFirstInstance)
        {
            _instanceMutex = mutex;
            TryCreateActivateSignal();
            return;
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  已经有一个实例在跑 —— 来的是"用户又点了一次图标"
        //
        //  ⛔ 这条路径先后写错过两版，必须记下来：
        //
        //     第一版：一句 Environment.Exit(0)。界面、提示、日志全无。
        //     第二版：敲一下"叫醒"事件，然后**看互斥体还在不在**决定退不退。
        //             看似合理，实则致命 —— 互斥体只证明"对方进程活着"，
        //             **完全不证明"对方看得见界面"**。
        //
        //             实机日志里那个 PID=4040 就是这种僵尸：启动后
        //             活了一整天、常驻内存只剩 4MB、主窗口从头到尾没露过面。它把之后
        //             **每一次**双击都吃掉了，每次都静默退出 3 秒 ——
        //             用户看到的就是「控制台几秒就没了 / 双击没反应 / 界面不出来」，
        //             而真相是：当晚那 8 次启动，界面一次都没有被真正启动过。
        //
        //  现在改成：以「对方有没有一个看得见的主窗口」为唯一判据。
        //     看得见 → 正常唤醒，本实例退出（绝大多数情况，和以前一样）。
        //     看不见 → 判定僵尸，结束它、由本实例接管启动。用户双击就一定能用上程序。
        // ═══════════════════════════════════════════════════════════════════════
        mutex.Dispose();

        // 这次启动如果是**被链接唤起的**（浏览器 / 文档里点了 csh://…，需求 1:18），
        // 先把链接留给正在跑的那个实例 —— ⚠️ 必须在敲事件**之前**写，否则对方醒来时信箱还是空的。
        try
        {
            if (Services.AppLinks.ExtractFromCommandLine() is { Length: > 0 } incoming)
            {
                Services.AppLinks.Queue(incoming);
                _startupLinkHandedOff = true;   // 已交给对方，本进程不再处理这条链接
                Core.AppLog.Info("links", "链接转交｜目标=运行中实例｜链接=" + incoming);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "转交链接｜目标=运行中实例", ex);
        }

        // 右键菜单（自上游 dv1.2.4 移植，B3）：应用已经在跑时，把「要打开的文件」交给现有实例，
        // 别让参数白丢 —— 否则右键打开 zip / md / 图片只会把主窗口叫出来，目标被静默丢掉。
        // ⚠️ 同样必须在敲事件之前写：对方醒来时信箱得已经就位。
        try
        {
            if (CaptureShellTargetFromCommandLine() is { } pending)
            {
                Services.ShellTargetQueue.Write(pending.Kind, pending.Path);
                Core.AppLog.Info("shell", $"右键目标转交｜目标=运行中实例｜{pending.Kind} {pending.Path}");
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("shell", "转交右键目标｜目标=运行中实例", ex);
        }

        var shouldExit = ResolveSingleInstanceConflict();
        Core.AppLog.Debug("links", $"单实例判定完成｜shouldExit={shouldExit}｜exitReason={_exitReason}");
        if (shouldExit)
        {
#if CSH_CONSOLE
            // Environment.Exit 不执行 finally，收尾代码会被整个跳过 ——
            // 退出原因必须在这里显式说出来，并且停住窗口，否则控制台跟着一起消失，死无对证。
            Platform.DiagConsole.NoteExit(_exitReason);
            Platform.DiagConsole.Pause();
#endif
            Environment.Exit(0);
            return;
        }

        // 僵尸已经清掉了 —— 踏踏实实重新抢一次互斥体（等它真正释放出来再拿）。
        for (var i = 0; i < 50; i++)
        {
            var m = new Mutex(initiallyOwned: true, Core.ShellConfig.MutexName, out var first);
            if (first)
            {
                _instanceMutex = m;
                break;
            }
            m.Dispose();
            Thread.Sleep(100);
        }

        // ⛔ 5 秒都没抢到 ⇒ 另一个实例在这期间抢先启动了。绝不能继续往下走：
        //    没有互斥体护体，两个实例会同时建托盘、同时监听热键、共用同一份设置文件。
        if (_instanceMutex is null)
        {
            _exitReason = "检测到另一个 ClassSoftwareHub 实例正在启动，本程序将退出。"
                        + "如果没有看到窗口，请稍后重新运行，或在任务管理器中结束 ClassSoftwareHub.exe 后再试。";
            Core.AppLog.Warning("single", "互斥体重抢失败｜尝试=50 次／5 秒｜处置=按已有实例处理并退出");
            Platform.PortLog.Step("单实例: 重抢互斥体失败，退出");

#if CSH_CONSOLE
            Platform.DiagConsole.NoteExit(_exitReason);
            Platform.DiagConsole.Pause();
#endif
            Environment.Exit(0);
            return;
        }

        TryCreateActivateSignal();
    }

    private static Mutex? _instanceMutex;

    /// <summary>第一个实例监听用的"叫醒"事件。</summary>
    private static EventWaitHandle? _activateSignal;

    /// <summary>
    /// 本次启动带进来的应用链接（<c>csh://…</c>，需求 1:18）。
    /// <para>
    /// 由 <see cref="Services.AppLinks.ExtractFromCommandLine"/> 在启动时填好，
    /// 等主窗口画出第一帧（<c>MainWindow.OnFirstActivated</c>）才取走执行 ——
    /// 早了 Shell 里的 Frame 还没就绪，<c>NavigateTo</c> 会落到首页。
    /// </para>
    /// </summary>
    private static string? _startupLink;

    /// <summary>
    /// 本次启动的链接已经**转交给运行中实例**。
    ///
    /// <para>
    /// ⚠️ 2026-12-11（实测 bug）：单实例冲突时，本进程先把链接写进队列转交，
    /// 但随后 <c>ResolveSingleInstanceConflict()</c> 可能判定"对方是僵尸、本进程接管"，
    /// 于是不退出、继续启动流程，并且再次调用 <c>ExtractFromCommandLine()</c> 把**同一个链接**
    /// 填进 <see cref="_startupLink"/> —— 结果本进程自己也处理了一遍链接，
    /// 而队列文件留在原地直到 30 秒后过期。用户看到的是"点链接后界面没跳/跳错"。
    /// 这个标记让"已转交"的链接即便本进程接管也不会再被处理一次。
    /// </para>
    /// </summary>
    private static bool _startupLinkHandedOff;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        InitializeDesktopLifetime();



}
    }
