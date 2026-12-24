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

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// App 的**启动后生命周期与全局异常兜底**：OOBE 结束亮主窗、启动失败窗、唤醒监听、场景描述、域/任务/进程异常与 UI 未处理异常。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class App
{
    /// <summary>
    /// 初次配置结束（完成 / 关窗）后亮主窗口 —— 这是新装首启时主窗口的**唯一**显示时机。
    ///
    /// <para>
    /// ⚠️ 四件事缺一不可：把窗口交给桌面生命周期（等向导那一轮刻意没交）、
    /// <see cref="MainWindow.StartShell"/> 补做被推迟的首页初始化、<c>Show/Activate</c> 让窗口出现、
    /// <c>ArmStartupVisibleWatchdog</c> 补上启动时被跳过的那道兜底。
    /// </para>
    /// </summary>
    private static void EndOobeAndShowMainWindow()
    {
        Core.AppLog.Info("oobe", "初次配置结束｜动作=显示主窗口");

        var desktop = Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

        // 向导期间故意没建 Shell 首页（见 MainWindow 构造函数），露脸前先补上。
        try
        {
            MainWindow?.StartShell();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("oobe", ex, "向导结束后初始化 Shell 失败");
        }

        try
        {
            if (MainWindow is { } win)
            {
                if (desktop is not null) desktop.MainWindow = win;
                win.Show();
                win.Activate();
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("oobe", "激活主窗口", ex);
        }

        try
        {
            MainWindow?.ArmStartupVisibleWatchdog();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("oobe", "安装主窗口可见性兜底看门狗", ex);
        }
    }

    /// <summary>
    /// 主窗口构造失败时的兜底窗口 —— 把异常原样摊开给用户看。
    ///
    /// 为什么值得专门做一个：Win7 教室机上，用户既看不到界面、也未必找得到日志文件。
    /// 有了这个窗口，「把上面这段发给我」就变成一句可执行的话，而不是再猜一轮。
    /// </summary>
    private static Window BuildStartupFailureWindow(Exception ex)
    {
        var body = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Thickness(24),
            Text = "ClassSoftwareHub 启动失败\n\n"
                 + "主界面没能创建出来（这是程序自身的问题，不是操作失误）。\n"
                 + "下面这段是具体原因，请整段复制或截图发给我：\n\n"
                 + ex,
        };

        return new Window
        {
            Title = "ClassSoftwareHub · 启动失败",
            Width = 960,
            Height = 600,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new ScrollViewer { Content = body },
        };
    }

    /// <summary>
    /// 起一条后台线程守"叫醒"事件：用户又点了一次桌面图标 → 第二个实例 Set 这个事件 →
    /// 这里回到 UI 线程把主窗口叫出来（<see cref="MainWindow.ShowFromTray"/> 对"已可见"的窗口
    /// 也会重新激活并抢前台，所以"程序开着但被压在后面"时点图标同样有效）。
    ///
    /// ⚠️ <c>IsBackground = true</c>：这条线程绝不能拦住进程退出。
    /// ⚠️ 事件是 AutoReset 的 —— 第二次点击如果发生在处理途中，信号不会丢。
    /// ⚠️ 移植说明：原版用 <c>DispatcherQueue.TryEnqueue</c>，Avalonia 里是 <c>Dispatcher.UIThread.Post</c>。
    /// </summary>
    private static void StartActivateListener()
    {
        var signal = _activateSignal;
        if (signal is null) return;

        var listener = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!signal.WaitOne()) break;
                }
                catch
                {
                    break;
                }

                // 落一条日志：这条链路出问题时，日志是唯一能分辨"根本没收到"还是"收到了但窗口没出来"的依据
                Core.AppLog.Info("single", "唤醒事件到达｜处置=显示主窗口");

                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        // 初次配置还开着时，主窗口是**故意没显示**的 —— 叫醒它只会让主界面
                        // 从向导底下冒出来；把向导提到前面才是用户想要的（再点一次桌面图标）。
                        if (ShellDeferredForOobe)
                        {
                            Views.WelcomeWindow.BringToFront();
                            return;
                        }

                        if (MainWindow is null)
                        {
                            Core.AppLog.Info("single", "唤醒事件到达｜处置=忽略｜原因=主窗口尚未创建（见 startup 记录）");
                            return;
                        }

                        // 右键菜单（自上游 dv1.2.4 移植，B3）：只开对应的小窗口，
                        // **不把主界面叫到前台** —— 上游语义是「有右键目标就 return」，
                        // 别让主窗口盖住资源管理器。⚠️ 必须在 ShowFromTray 之前判。
                        try
                        {
                            if (Services.ShellTargetQueue.TryTake() is { } target)
                            {
                                Core.AppLog.Step("single", $"唤醒请求要打开：{target.Kind} {target.Path}");
                                HandleShellTarget(target.Kind, target.Path);
                                return;
                            }
                        }
                        catch (Exception ex)
                        {
                            Core.AppLog.Catch("shell", "处理唤醒带来的右键目标", ex);
                        }

                        MainWindow.ShowFromTray();

                        // 这次唤醒可能**带着链接**：用户在浏览器 / 文档里点了 csh:// 链接，
                        // 第二个进程把链接写进邮箱（Services/AppLinks）再敲这个事件（需求 1:18）。
                        // 取到就执行；取不到说明只是一次普通的"再点一下图标"，上面的 ShowFromTray 已经够了。
                        try
                        {
                            var link = Services.AppLinks.TryTakeQueued();
                            if (link is { Length: > 0 })
                            {
                                Core.AppLog.Step("single", "唤醒请求附带链接｜链接=" + link);
                                _ = MainWindow.HandleAppUriAsync(link);
                            }
                        }
                        catch (Exception ex)
                        {
                            Core.AppLog.Catch("links", "处理唤醒携带的链接", ex);
                        }
                    }
                    catch (Exception ex)
                    {
                        Core.AppLog.Catch("single", "显示主窗口（唤醒）", ex);
                    }
                });
            }
        })
        {
            IsBackground = true,
            Name = "csh-activate-listener",
        };

        listener.Start();
    }

    /// <summary>
    /// 「当时在哪一页、窗口多大」—— 崩溃 / 布局问题的第一现场。
    /// 挂到 <see cref="Core.AppLog.ContextProvider"/> 上之后，**每一条异常日志都会自动带上它**。
    /// ⚠️ 全程 try/catch：崩溃那一刻什么状态都有可能，取不到就当没有，绝不能再抛。
    /// </summary>
    private static string CurrentScene()
    {
        try
        {
            var s = "page=" + Pages.ShellPage.CurrentTag;
            if (MainWindow is { } win) s += $" window={win.ClientSize.Width:0}x{win.ClientSize.Height:0}";
            return s;
        }
        catch { return ""; }
    }

    /// <summary>
    /// 非 UI 线程上没人接的异常。CLR 从 .NET Core 起**没有"忽略并继续"这回事** ——
    /// 它一定会终止进程，所以这里做的是"临死前把现场留下来"，不是"救回来"。
    /// </summary>
    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        try
        {
            var tail = $"CLR 未处理异常｜进程即将终止={e.IsTerminating}";
            if (e.ExceptionObject is Exception ex) Core.AppLog.Exception("crash", ex, tail);
            else Core.AppLog.Error("crash", tail + "｜异常对象=" + e.ExceptionObject);
        }
        catch (Exception __ex) { AppLog.Catch("app", "应用生命周期", __ex, LogLevel.Debug); }
    }

    /// <summary>
    /// 后台 <see cref="Task"/> 里**没人 await** 的异常。CLR 默认既不崩也不报、直接丢掉 ——
    /// 那是最糟的一种"功能悄悄坏了"。所以：记一条，再 <c>SetObserved</c> 免得它升级成进程级。
    /// </summary>
    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try { Core.AppLog.Exception("crash", e.Exception, "后台任务未观察异常｜处置=标记已观察，不升级为进程级"); }
        catch (Exception __ex) { AppLog.Catch("app", "应用生命周期", __ex, LogLevel.Debug); }
        try { e.SetObserved(); } catch (Exception __ex) { AppLog.Catch("app", "应用生命周期", __ex, LogLevel.Debug); }
    }

    /// <summary>
    /// 进程走完了**正常终止**路径（区别于被 taskkill / 被杀软 / 被崩溃带走）。
    /// 它的真正价值是"缺席即证据"：会话目录里最后一行不是它 ⇒ 上次没走正常流程。
    ///
    /// ⚠️ 单实例那条"敲门后自退"的分支（<c>Environment.Exit(0)</c>）也会触发它 ——
    ///    用 <see cref="Services.LogHome.Established"/> 挡掉，否则用户每点一次图标就会
    ///    多出一个只写了一行的空会话目录。
    /// </summary>
    private static void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            if (!Services.LogHome.Established) return;

            // 先摘「活着」标记，再记日志：走到 ProcessExit 本身就足以证明不是崩溃/强杀，
            // 不能因为后面写日志失败而让下次启动误判成「上次横死」。
            Services.LogHome.MarkCleanExit();

            Core.AppLog.Info("exit", $"进程终止｜方式=正常｜退出码={Environment.ExitCode}");
        }
        catch (Exception __ex) { AppLog.Catch("app", "应用生命周期", __ex, LogLevel.Debug); }
        finally
        {
            // 日志走的是常驻句柄（见 AppLog），这里主动关掉，否则退出后日志目录仍被占用、
            // 用户看着「删不掉」会当成新问题。
            try { Core.AppLog.Shutdown(); } catch (Exception __ex) { AppLog.Catch("app", "应用生命周期", __ex, LogLevel.Debug); }
        }
    }

    /// <summary>
    /// 全局兜底。在原版里 <c>UnhandledException</c> 主要干两件事：写一份排障用的 crash.log、别让页面级异常把进程带走。
    ///
    /// ⚠️ 移植说明（Avalonia 没有 1:1 的等价物，这里是**尽力而为**）：
    ///    · Avalonia 的 <c>Application</c> 没有 WinUI 那种「XamlRoot 级、可 Handled」的全局异常事件；
    ///      对应机制是 <c>Dispatcher.UIThread.UnhandledException</c>（<see cref="DispatcherUnhandledExceptionEventArgs"/>），
    ///      它覆盖 UI 线程上未被捕获的异常，**能记日志、也能标记 <c>Handled</c> 让进程别死**。
    ///    · 原版对「布局循环」(LayoutCycleException) 单独网开一面（DEBUG 下照样炸以便定位）；
    ///      Avalonia 没有这个异常类型，故不做该特判 —— TODO(win7)：若将来 Avalonia 侧出现同类布局异常，再补判断。
    /// </summary>
    private void OnUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var ex = e.Exception;

        try
        {
            if (ex is not null) Telemetry.TrackException(ex, "xaml_unhandled");

            // 排障信息（当时停在哪一页 + 窗口多大）由 AppLog.ContextProvider 自动附上 ——
            // 「特定尺寸下才冒出来」这类问题，没有那两个数根本无从复现。
            if (ex is not null)
                Core.AppLog.Exception("crash", ex, "UI 线程未处理异常");
            else
                Core.AppLog.Error("crash", "UI 线程未处理异常｜异常对象=空｜处置=按已处理吞掉");
        }
        catch { /* 记录失败也不影响 */ }

        // 开发期不静默退出，异常直接炸出来方便定位（VS 里能断到现场）。
        // 发布版必须兜底：老师正在上课，任何一个页面级异常都不该让整个应用消失、界面状态全丢
        // —— 那比"这个功能坏了"严重得多。上面已经写进 crash.log 了，事后能查；这里只负责"别死"。
#if DEBUG
        e.Handled = false;
#else
        e.Handled = true;
        NotifyUiFailure(ex);
#endif
    }
}
