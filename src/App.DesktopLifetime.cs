using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Services;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop;

public partial class App
{
    private void InitializeDesktopLifetime()
    {
        // 初次配置（OOBE）到底该不该弹，**必须在 Load 之前**取这个事实。
        // ⛔ 不要改成 Load 之后再 File.Exists：Load 里的数据整备（新用户补侧边栏模块等）会 Save，
        //    一 Save 文件就存在了，"这是新装"这个事实当场丢失，OOBE 永远弹不出来。
        var hadSettingsFile = System.IO.File.Exists(Settings.FilePath);

        // 对应原版 OnLaunched：先读设置，再建主窗口。
        Settings.Load();

        // 组合根：把上面 Load 好的实例登记进容器（必须在 Load 之后、任何建窗口/早退之前）。
        // 当前只登记不被消费 —— 消费随阶段 2 拆 ViewModel 引入，行为零变化。
        Container = Bootstrap.CompositionRoot.Build(Settings);

        // 调试预览：--oobe-preview 强制预览一次向导，不写 OobeState、不应用设置。
        // ⚠️ 原版只在 DEBUG 构建里有；移植版 Release 也留着（不写任何设置，跑完即退）。
        var previewOobe = Environment.GetCommandLineArgs().Any(a =>
            a.Equals("--oobe-preview", StringComparison.OrdinalIgnoreCase));

        // 两种要弹：① 新装（存档本来就不存在）；② 上次配到一半没走完（Pending）。
        // 升级上来的老用户存档在、但这个字段是 Unknown → 不弹，也不写盘（免得白改一次用户文件）。
        if (previewOobe)
        {
            _oobePending = true;
        }
        else if (!hadSettingsFile || Settings.Current.OobeState == Services.OobeStates.Pending)
        {
            Settings.Current.OobeState = Services.OobeStates.Pending;
            Settings.Save();                 // 立刻落盘：之后就算被强杀，下次仍认得出"没走完"
            _oobePending = true;
        }

        // 设置里选了「下次启动时安装」：在创建任何界面之前把待装包装掉（自上游 1.2.4 移植）。
        // 返回 true = 已安排安装并结束进程，后面不用再建窗口。
        // ⛔ 首次运行的引导流程里不做 —— 那会儿还没有"下次启动"这回事。
        //
        // ⛔⛔ 必须包一层 Task.Run，与上面 LeftoverDoctor 那条同一个理由（见 143-145 行）：
        //    这里是框架生命周期回调，跑在**还没有消息泵的启动线程**上；直接同步等一个内部
        //    有 await 的方法，续体会被排回没人泵的队列 ⇒ 当场死锁（表现为黑窗口、日志停在
        //    "构造函数"之后再无下文）。而且下面 VerifyPendingPackageAsync 要给 100 MB+ 的
        //    安装包算 MD5/SHA256，在机械盘教室机上光这一步就够卡住启动好几秒。
        //    丢进线程池跑，等待期间 UI 线程是空闲的，不会自锁。
        if (!_oobePending
            && Task.Run(() => Services.Updating.UpdateFlow.TryInstallOnNextLaunchAsync())
                   .GetAwaiter().GetResult())
        {
            return;
        }

        // 数据目录分区（自上游 dv1.1.3 会话化体系）：
        //   ① LegacyCleanup 收掉旧结构遗留在根上的死文件（旧素材副本 / 旧日志 / 调试 dump）；
        //   ② LogHome 把上一版「按模块平铺的 logs\*.log」归档成 _legacy-{日期}，再定下本次运行的会话目录
        //      （logs\{启动时间}\，见 AppLog.Dir）；
        //   ③ CacheHome.Ensure 定下本次运作用的版本缓存目录（cache\{版本}-{…}\）。
        // 尽早跑 —— 后面任何模块一写日志就落进本次会话目录了。
        try
        {
            Services.LegacyCleanup.Run();
            Services.LogHome.MigrateLegacy();
            Services.LogHome.Ensure();
            Services.CacheHome.Ensure();
            // ⚠️ 原版这里还调 EmbeddedAssets.MigrateLegacyCache()（把旧版堆在**数据根目录**的
            //    图片/图标搬进 cache\）。自上游 dv1.1.3 起这套搬迁已并进 LegacyCleanup.Run()：
            //    旧素材直接收掉即可（下一次用到会重新解包进 cache\{版本}\），不必再搬。
        }
        catch { /* 迁移失败不影响启动，文件留在原地 */ }

        // 设备标识预热：Win10+ 要激活一次 WinRT 工厂（会加载 combase，毫秒级），
        // Win7 只读注册表与卷序列号。放后台线程，别顶到首帧；
        // 预热失败也不要紧 —— 首次发请求时惰性再算一次。
        _ = System.Threading.Tasks.Task.Run(Shared.Backend.DeviceIdentity.WarmUp);

        // 共享层的联网后端要建"带鉴权"的客户端；两个仓库的鉴权类名不同，由这里一行装进来。
        Shared.SharedHost.AuthWrapper =
            static inner => new Services.License.ClientAuthHandler { InnerHandler = inner };

        // 共享层的后台轮询（教室喊话）收到消息要回 UI 线程才能建窗口。
        // Avalonia 的 Dispatcher.UIThread 在 Application 初始化后始终可用，Post 本身线程安全。
        Shared.SharedHost.UiPost = static action => Avalonia.Threading.Dispatcher.UIThread.Post(action);

        // 共享层要读的那几项设置：它不认识 App（两侧是不同的类），由这里装一个"每次现取"的取数委托。
        // ⚠️ 必须现取，不能在这里算一份快照存进闭包 —— 用户改了设置要立刻生效，重启才生效就是 bug。
        Shared.SharedConfig.Provider = static () =>
        {
            var s = Settings.Current;
            return new Shared.SharedSettings
            {
                AnnounceEnabled = s.AnnounceEnabled,
                AnnounceIntervalSec = s.AnnounceIntervalSec,
                AnnounceQuietMode = s.AnnounceQuietMode,
                AnnounceSpeakText = s.AnnounceSpeakText,
                DownloadFolder = s.DownloadFolder,
                GithubDownloadRoute = s.GithubDownloadRoute,
                InstallerKeepCount = s.InstallerKeepCount,
                UpdatePendingPath = s.UpdatePendingPath ?? "",
            };
        };

        // 崩溃转储的启动状态在这里才落盘，不在 Program.Main 的 CrashDump.Init 里 ——
        // 本方法只有「确认是第一实例」才会走到，提前写会把会话目录建在第二实例的路径上。
        // 详见 CrashDump.Init 的注释。
        Platform.CrashDump.LogStartupStatus();

        // 异常日志的"现场"描述：当时在哪一页（Core 层不反依赖 Pages 层，走委托注入）。
        Core.AppLog.ContextProvider = () =>
        {
            try
            {
                return "页 " + Pages.ShellPage.CurrentTag;
            }
            catch { return ""; }
        };
        // UI 线程卡死看门狗：现场「偶尔无响应、等一会儿自己好了」不抛异常，现有三个全局
        // 异常钩子一个字都抓不到。这里在后台线程反向探活 UI 线程的排队延迟，
        // 超过阈值就把「卡了多久 + 当时在哪一页 + GC/线程池读数」写进日志。
        // ⚠️ 必须排在 ContextProvider 装配之后 —— 它靠它记录卡在哪一页。
        Platform.HangWatchdog.Start();
        Platform.HangWatchdog.RunSelfTestIfRequested(Environment.GetCommandLineArgs());

        Telemetry = new NoopTelemetryService(Settings);
        Telemetry.Track("app_launch", new Dictionary<string, object?>
        {
            ["shellVersion"] = Core.ShellConfig.ShellVersion,
            // ⛔ 不用 Environment.OSVersion 判版本（见 OsInfo），这里只是埋点，取真实内核版本更准
            ["osBuild"] = Platform.OsInfo.Version.Build
        });

        // TLS 口径留痕：Win7 上「检查更新/投稿永远网络错误」最常见的原因就是系统默认协议没开 TLS 1.2。
        // 全工程出网客户端都走 Core.HttpTls（显式指定协议），这里把实际配置写进日志，方便对账。
        Core.AppLog.Info("net", "出网 TLS｜" + Core.HttpTls.Describe()
            + "｜系统分支=" + (Platform.OsInfo.IsWindows7 ? "Win7" : "Win10+"));

        // Win7 系统 DPI 缩放补齐：Avalonia 11.2.8 在 Win7 上不会读系统 DPI，
        // RenderScaling 永远 1.0，导致界面字号/尺寸与系统不一致（文字看着发虚）。
        // 必须在第一扇窗口创建之前挂好，这里正好是位置。
        Platform.Win7Dpi.Install();

        // 弹出层（下拉菜单等）在深色模式下会露白边 —— 在无 DWM 合成的机器上，
        // 弹窗窗口没有逐像素透明度，圆角之外那圈露出的是窗口自己的白底。
        // 修复必须在任何弹窗出现之前挂好（设置页那个主题下拉框首帧就要用到）。
        Platform.PopupSurfaceFix.Install();
        Platform.PopupSurfaceFix.LogDecision();

        // 本次启动是否要把主窗口的显示/外壳初始化推迟到初次配置结束（下面桌面生命周期里定）。
        var deferForOobe = false;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // ⚠️ 软件 gamma 调光是**系统级**状态（改的是显卡输出查找表，不属于本进程）——
            //    程序退出时必须还原，否则用户关掉程序之后屏幕还一直暗着，只能重启才恢复。
            desktop.Exit += (_, _) =>
            {
                try { Services.BrightnessService.RestoreGamma(); } catch (Exception __ex) { AppLog.Catch("app", "桌面生命周期", __ex, LogLevel.Debug); }

                // 停止卡死看门狗：Dispatcher 关掉之后再 Post 只会一直抛异常空转，
                // 而且退出阶段本来就有正常等待（关窗、释放 WebView2），不该报成卡死。
                try { Platform.HangWatchdog.Stop(); } catch (Exception __ex) { AppLog.Catch("app", "桌面生命周期", __ex, LogLevel.Debug); }

                // 停止置顶守卫：摘掉 WinEvent 钩子与定时器，别让退出阶段还在改窗口层级。
                try { Services.TopmostGuard.Stop(); } catch (Exception __ex) { AppLog.Catch("app", "桌面生命周期", __ex, LogLevel.Debug); }
            };

            // 侧边栏「未钉住时点别处收起」的触摸路径：触摸走 WM_POINTER，不会置 VK_LBUTTON，
            // 只能靠进程内每个窗口的按下通知（见 ToolSidebarWindow.TrackWindowForOutsideClick）。
            // 必须在主窗口创建之前挂好，否则第一扇窗口就漏了。
            try
            {
                Window.WindowOpenedEvent.AddClassHandler<Window>(
                    (w, _) => Views.ToolSidebarWindow.TrackWindowForOutsideClick(w));
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("sidebar", "注册窗口鼠标按下钩子", ex, Core.LogLevel.Debug);
            }

            // 置顶守卫（2026-12-06 上游 dv1.2.3-insider1.5 移植）：
            // 启动时按设置上电；每扇侧边栏窗口打开就登记、关闭就摘掉。
            // 上游把 Track/Untrack 挂在 ToolSidebarWindow 构造里；本仓库该文件不归本次改动碰，
            // 这里走与上面 TrackWindowForOutsideClick 相同的类处理器路子等价接线。
            // 主窗口不登记：本仓库主窗口固定不置顶（2026-12-05），与上游「守卫只管侧边栏」一致。
            try
            {
                Services.TopmostGuard.Apply(Settings.Current.TopmostGuardMode);

                Window.WindowOpenedEvent.AddClassHandler<Views.ToolSidebarWindow>(
                    (w, _) =>
                    {
                        try
                        {
                            var hwnd = Platform.Backdrop.TryGetHwnd(w);
                            if (hwnd != IntPtr.Zero) Services.TopmostGuard.Track(hwnd);
                        }
                        catch (Exception ex)
                        {
                            Core.AppLog.Catch("topmost-guard", "登记侧边栏窗口", ex, Core.LogLevel.Debug);
                        }
                    });
                Window.WindowOpenedEvent.AddClassHandler<Views.ToolSidebarWindow>(
                    (w, _) => w.Closed += (_, _) =>
                    {
                        try { Services.TopmostGuard.Untrack(Platform.Backdrop.TryGetHwnd(w)); } catch (Exception __ex) { AppLog.Catch("app", "桌面生命周期", __ex, LogLevel.Debug); }
                    });
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("topmost-guard", "初始化置顶守卫", ex, Core.LogLevel.Debug);
            }

            // 本次启动是不是"故意不露脸"（开机最小化 / 只开工具浮窗）。放这么前是因为它同时决定
            // 初次配置要不要弹、主窗口要不要立刻显示。
            // 「下载完成后自动安装」重启回来的这一趟也算（自上游 1.2.4 移植）：
            // 标记只认一次，用户手动再开应用时恢复正常。
            RelaunchToTray = Services.Updating.UpdateFlow.ConsumeTrayRelaunchFlag();

            var startupHidesWindow = RelaunchToTray
                || Environment.GetCommandLineArgs().Any(a =>
                    a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("--palette", StringComparison.OrdinalIgnoreCase));

            // ⛔ 初次配置（自上游 dv1.2.0-insider1.8 移植）：主窗口**只建不显示**，等 OOBE 走完再亮出来。
            //    顺序是「先配置、再出主界面」，不是以前那样两扇窗同时出现。
            //    ⚠️ 建窗不能省：托盘、csh:// 协议注册、右键钩子、后台巡检全挂在 MainWindow 身上。
            deferForOobe = _oobePending && !startupHidesWindow;
            ShellDeferredForOobe = deferForOobe;
            Platform.PortLog.Step("App: 开始构造主窗口");
            // 提前触发构建身份判定：启动日志里留一行「官方 / 社区」，排障时不用猜用户装的是哪个包
            var swStartup = System.Diagnostics.Stopwatch.StartNew();
            _ = Core.BuildIdentity.BuildId;
            Platform.PortLog.Step($"启动计时: BuildIdentity 完成 = {swStartup.ElapsedMilliseconds} ms");
            try
            {
                swStartup.Restart();
                MainWindow = new MainWindow();
                Platform.PortLog.Step($"启动计时: new MainWindow() 完成 = {swStartup.ElapsedMilliseconds} ms");

                // ⚠️ 等向导的那一轮**先别交给 Avalonia**：框架在 OnFrameworkInitializationCompleted
                //    返回后会把这个窗口直接 Show 出来，向导就被压在主界面底下了。
                //    向导收尾时（EndOobeAndShowMainWindow）再交给框架并 Show。
                if (!deferForOobe) desktop.MainWindow = MainWindow;

            // 开发/自测：--vkbd-test 直接摊开自绘虚拟键盘（核对透明度/圆角/键帽用）
        if (Environment.GetCommandLineArgs().Any(a => a.Equals("--vkbd-test", StringComparison.OrdinalIgnoreCase)))
            Views.VirtualKeyboardWindow.Toggle();

        // 开发/自测：--panel-test 直接打开「课件续页」面板页（截图核对样式用）
            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--panel-test", StringComparison.OrdinalIgnoreCase)))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    try { MainWindow?.Shell.NavigateToTool(typeof(Pages.Tools.PptResumePage)); }
                    catch (Exception ex) { Core.AppLog.Catch("panel", "自测打开面板页", ex, Core.LogLevel.Debug); }
                }, Avalonia.Threading.DispatcherPriority.Background);
            }

                Platform.PortLog.Step("App: 主窗口对象构造完成（接下来交给 Avalonia 显示）");
            }
            catch (Exception ex)
            {
                // ⚠️⚠️ 这条路径从前是**完全静默**的，而且它恰好能解释「侧边栏有、主界面不出来」：
                //     · 侧边栏是在 MainWindow 构造函数的**前段**（InitTray）挂上去的，所以它还活着；
                //     · 主窗口构造若在中后段抛异常，整个窗口对象就废了，永远不会显示；
                //     · Release 下 Dispatcher 会把 UI 线程异常标记为 Handled —— 进程继续跑，
                //       界面却永远不出来，用户只能看到一个孤零零的侧边栏。
                //     所以这里必须留下铁证，并且给用户一个**能读到原因**的窗口。
                Platform.PortLog.Fail("App: 主窗口构造失败（界面永远不会出来）", ex);

                try
                {
                    Directory.CreateDirectory(SettingsStore.Dir);
                    File.AppendAllText(Path.Combine(SettingsStore.Dir, "crash.log"),
                        $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [MainWindow ctor] {ex}\n\n");
                }
                catch (Exception __ex) { AppLog.Catch("app", "桌面生命周期", __ex, LogLevel.Debug); }

                MainWindow = null;
                desktop.MainWindow = BuildStartupFailureWindow(ex);

                // 主窗口未建出时不再弹出向导 —— 用户需要看到的是失败原因。
                deferForOobe = false;
                ShellDeferredForOobe = false;
                _oobePending = false;
            }
        }

        // 更新日志（自上游 dv1.2.5-insider1.1 移植，2026-12-19）：升级后首次真正打开主界面时自动弹。
        // 全新安装 / 首次配置不弹，只记下当前版本，免得新装也报「本次更新」；
        // 静默 / 自动更新后的托盘启动先不弹，等用户唤回主界面（MainWindow.ShowFromTray）时再补。
        try
        {
            var changelogPending = hadSettingsFile
                && !_oobePending
                && !string.Equals(Settings.Current.LastChangelogVersion, Core.ShellConfig.ShellVersion, StringComparison.Ordinal);

            if (!hadSettingsFile || _oobePending)
            {
                Settings.Current.LastChangelogVersion = Core.ShellConfig.ShellVersion;
                Settings.Save();
            }
            else if (changelogPending && MainWindow is not null)
            {
                MainWindow.PendingChangelog = true;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("changelog", "记录更新日志已读版本", ex, Core.LogLevel.Debug);
        }
        // 应用链接（csh://，需求 1:18）：
        //  ① 把协议指向当前 exe（已指对就只读一下，不写注册表）；
        //  ② 记住本次启动带的链接，等首帧之后由 MainWindow 执行。
        // ⚠️ 放在主窗口之后：注册要取 exe 路径，很快，但不该占首帧的时间。
        try
        {
            Services.AppLinks.RegisterProtocol();
            // ⚠️ 已在单实例冲突时转交给运行中实例的链接，本进程不再处理（见 _startupLinkHandedOff）。
            _startupLink = _startupLinkHandedOff ? null : Services.AppLinks.ExtractFromCommandLine();
            if (_startupLink is { Length: > 0 }) Core.AppLog.Info("links", "启动参数含链接｜链接=" + _startupLink);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "初始化应用链接（协议注册＋启动参数解析）", ex);
        }

        // 资源管理器右键菜单带过来的文件（自上游 dv1.2.3-insider1.1 移植）。
        // Services/ShellMenu 注册的是 `csh.exe --qr "%1"` 这类命令，这里负责接住：
        // ⚠️ 必须在主窗口之后、退出链路挂好之前调度 —— 这些入口都是"开一扇独立窗就干完活"，
        //    不应该把主界面拉出来。用 DispatcherTimer.RunOnce 推到首帧之后，
        //    免得窗口在建主界面的过程中抢焦点。
        ScheduleShellMenuEntry();

        // 让注册表里的右键菜单项与设置保持一致（升级后 exe 换了路径也要重写）。
        // ⚠️ 放到首帧之后：读写注册表虽快，但不该占启动那几百毫秒的预算。
        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                var wanted = Settings.Current.ShellMenuEnabled;

                // 开关关着但注册表里还有旧版本留下的项 → 清掉（升级场景）
                if (!wanted)
                {
                    if (Services.ShellMenu.IsAppliedToCurrentExe()) Services.ShellMenu.Remove();
                    return;
                }

                if (!Services.ShellMenu.IsAppliedToCurrentExe()) Services.ShellMenu.Apply(true);
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("shell", "同步资源管理器右键菜单", ex);
            }
        }, TimeSpan.FromSeconds(3));

        // 起一条后台线程守"叫醒"事件：用户又点了一次桌面图标 → 第二个实例 Set 这个事件 →
        // 这里回到 UI 线程把主窗口叫出来（ShowFromTray 对"已可见"的窗口也会重新激活并抢前台）。
        StartActivateListener();

        // 看门狗：正常情况下 Avalonia 会把 MainWindow 显示出来。万一某个环境上它没显示
        // （用户看到的就是「进程活着、侧边栏有、主界面不出来」），这里兜一次，保证界面能出现。
        // 只对「从未显示过」的窗口动手 —— 所以 --minimized / --palette 那种故意收起来的场景
        // 不会被误拉出来（那两种情况在首次 Activated 里就置位过了）。
        // ⚠️ 等初次配置的那一轮不装：主窗口本就该没显示，装了会把它当场亮出来、压住向导
        //    （自上游 dv1.2.0-insider1.8）。
        if (!deferForOobe)
        {
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    if (MainShownOnce) return;
                    if (MainWindow is not { } win) return;

                    Platform.PortLog.Step("看门狗: 启动 6 秒后主窗口仍未显示过 → 强制 Show() 兜底");
                    win.Show();
                    win.Activate();
                }
                catch (Exception ex)
                {
                    Platform.PortLog.Fail("看门狗强制显示主窗口失败", ex);
                }
            }, TimeSpan.FromSeconds(6));
        }

        // 两个实验性功能的到点巡检。⚠️ 都靠本进程内的定时器 —— 本程序没在跑就不会查杀
        //    （设计约定：不往系统里装计划任务）。
        //    「白板专杀」与「程序专杀」各跑各的定时器、各存各的配置，刻意不合并（白板要求独立）。
        Data.EasiNoteGuard.Start();
        Data.ProcessGuard.Start();

        // 自动关机（实验性功能，自上游 dv1.1.3 移植）：总开关默认关，巡检开着也无副作用
        // —— Enabled=false 时 Tick 第一眼就 return（见 Data.AutoShutdown）。
        Data.AutoShutdown.Start();

        // PowerPoint 触控优化（需求 2，2026-11-01；自上游 dv1.2.0-insider1.9 移植）。
        // Start 内部看开关，默认关 —— 它装的是全局鼠标钩子 + 补真实点击，
        // 只在用户主动打开后才会上电。
        try
        {
            Services.PptTouch.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("ppttouch", ex, "启动轻点翻页");
        }

        // 日志 / 缓存的保留期巡检（自上游 dv1.1.3 移植）：日志留最近 N 天、缓存留最近 N 个版本；
        // 当前正在用的会话目录 / 版本目录永远不删（见 LogHome.Clean / CacheHome.Clean）。
        Services.CacheHome.Start();
        Services.LogHome.Start();

        // 虚拟键盘（实验性功能）：总开关单一，关着时 Start() 第一句就 return。
        Services.VirtualKeyboard.VirtualKeyboardService.Start();

        // 虚拟键盘（实验性功能）：总开关是单一的 —— 关着的时候 Start() 第一句就 return，
        // 触摸钩子、UIA 探测、注册表接管一个都不会上电（见 VirtualKeyboardService）。

        // 更新安装包自动清理：updates 目录只留最近 N 个（默认 3），更早的删掉。
        // 走后台线程，不沾首帧；新版本装完后的第一次启动正好把旧包收掉。
        Services.Updating.InstallerCleanup.Start();

        // 文件快搜的索引（insider1.4）：晚 5 秒再碰磁盘，避免与首帧、内容包抢 I/O。
        // 已有缓存时这 5 秒后几乎是空跑；缓存过期才真的全盘遍历（旧索引在重建完成前仍可用）。
        try
        {
            Services.FileSearchService.Current.EnsureStarted(delayMs: 5000);
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("file-search", ex, "启动文件索引");
        }

        // 课件续页（2026-10-31）：后台 STA 线程每隔两秒问一下正在放映的 PPT 停在第几页，
        // 按科目记下来。没有 PPT 在跑时只是一句进程检查，开销可以忽略。
        //
        // 2026-12-08：加总开关。以前这里是无条件启动的 —— 只要 CSH 开着，
        // worker 线程 / 窗口钩子 / 希沃 MCP 轮询 / 本机 API(47822) 就一直在跑，
        // 用户没有任何办法关掉（老师报的「课件续页插件无法关闭」）。
        // 现在设置里关掉就整块不启动；改设置时由设置页直接调 EnsureStarted/Shutdown 热生效。
        try
        {
            if (Services.PptResumeService.Current.IsEnabledBySettings)
                Services.PptResumeService.Current.EnsureStarted();
            else
                Core.AppLog.Info("ppt-resume", "课件续页已关闭｜跳过启动（设置里可重新开启）");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("ppt-resume", ex, "启动课件续页服务");
        }

        // 在线心跳：与喊话开关无关。后台要知道「这台机器开着客户端」，而喊话出厂默认关，
        // 靠它统计在线会把绝大多数设备漏掉。每分钟一次 GET /api/ping，只带设备码。
        try
        {
            Shared.Backend.PresenceHeartbeat.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("presence", ex, "启动在线心跳");
        }

        // 「内置工具 → 教室喊话」主动打开后才真正上电 —— 不替所有用户默认后台轮询。
        try
        {
            Services.AnnounceService.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("announce", ex, "启动喊话轮询");
        }

        // 教室喊话的局域网通道（发现 + 收件）。同样看开关，默认关。
        try
        {
            Services.AnnounceLanService.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("announce-lan", ex, "启动局域网通道");
        }

        // 初次配置放最后弹：前面这些起完，用户关掉 OOBE 时主界面是"随时可用"的状态，
        // 不会出现"配置完了、主界面还在初始化"的空档（自上游 dv1.2.0-insider1.8）。
        if (deferForOobe)
        {
            if (previewOobe) Views.WelcomeWindow.ShowPreview(EndOobeAndShowMainWindow);
            else Views.WelcomeWindow.ShowForFirstRun(EndOobeAndShowMainWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
