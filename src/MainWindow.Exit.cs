using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Pages;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop;

public sealed partial class MainWindow : Window
{
    /// <summary>
    /// 真的要退出应用（不是"收进托盘"）。
    ///
    /// ⚠️ public：<c>Services/Updating/UpdateFlow.ExitAppNow()</c> 走静默安装**必须**从
    ///    更新流程里调到它 —— 直接 <c>desktop.Shutdown()</c> 会被本窗的关闭逻辑当成"用户点了 ×"、
    ///    只把窗口藏起来，进程不退 → 安装程序查到 Mutex 占用 → 静默模式自动取消（这就是
    ///    「1.2 无法更新到 1.3」的根因）。
    /// </summary>
    public void ExitApp()
    {
        try { Services.VirtualKeyboard.VirtualKeyboardService.Stop(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        Core.AppLog.Info("exit", "退出流程开始｜触发=ExitApp()");
        _exitRequested = true;
        // 让工具浮窗 / Q 群反馈窗的 Closing 放行（它们默认是"关掉 = 收起来"）。
        // ⚠️ 实测：程序化的 Window.Close() 与 desktop.Shutdown() **都不保证**触发
        //    Avalonia 的 Closing（取决于关闭路径），所以真正保证退干净的是 FinishExit() 里的显式关窗；
        //    这个标记是防御性的 —— 万一某条路径让程序化关闭也走 Closing，它保证那两个窗不会被自己的 args.Cancel 拦下。
        App.IsExiting = true;
        try { _settings.Save(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        try { _sheetHost?.Dispose(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        _sheetHost = null;
        try { _tray?.Dispose(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        _tray = null;
        try { _trayTools?.Dispose(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        _trayTools = null;

        // 同上：全局快捷键必须显式注销，否则退出后那几个组合键仍被算作占用
        try { _hotkeys?.Dispose(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        _hotkeys = null;

        FinishExit();
    }

    /// <summary>
    /// 退出流程的后半段：摘钩子 → 关掉所有自家窗口 → <c>desktop.Shutdown()</c> → 1.5 秒硬退兜底。
    /// 两个入口共用：<see cref="ExitApp"/>（托盘「退出」/ 更新安装器要接管），
    /// 以及 <see cref="OnWindowClosed"/>（用户点了 × 且没开「关闭时收进托盘」）。
    /// </summary>
    private void FinishExit()
    {
        // 防重入：ExitApp 与 OnWindowClosed 两条路都可能走到这儿。
        if (_finishing) return;
        _finishing = true;

        // ① 先摘钩子 / 还原注册表（虚拟键盘）。必须在任何硬退兜底之前 —— 硬退会跳过清理，
        //    把"系统键盘不自动弹"这种脏状态留在用户机器上。

        // ② 显式关掉我们自己建的每一个窗口，再请应用退出。
        //    ⛔ 不能只依赖 desktop.Shutdown()，实测它会漏窗口：
        //       没关掉的窗口把消息循环撑住，结果就是「主界面没了、托盘图标也没了，
        //       进程却一直挂在任务管理器里」—— 正是用户反馈的"点了退出，任务管理器里还有残留"。
        Core.AppLog.Info("exit", "退出流程｜步骤=显式关闭全部自建窗口");
        try { Views.ToolPaletteWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        try { Views.QqFeedbackGuideWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        try { Views.ToolSidebarWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        try { Views.MessageWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }   // 桌面留言悬浮窗（可拖动、置顶，同样会撑住消息循环）
        try { Views.LogDetailWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
        try { Views.SubjectToolsWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }   // 学科工具独立窗口（1.3） // 日志详细视图（独立窗口，开发者排障用）
        try { Views.FileSearchWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }     // 文件快搜浮窗（1.4）
        try { PptResumeService.Current.Shutdown(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }          // 课件续页（卡片 + 面板 + 引擎）
        try { Views.QuickLookupWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }    // 查阅单词浮窗（1.8）
        try { Views.HashCheckWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }      // 哈希校验浮窗（1.8）
        try { Views.ImageColorWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }     // 图片取色浮窗（1.10）
        try { Views.PptMenuWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }        // PPT 触控长按菜单（1.10）
        try { Views.TypedownWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }       // Typedown 网页编辑器（自上游 insider1.4 移植）
        try { Views.MarkdownStudioWindow.CloseForExit(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); } // Markdown 工作台（自上游 insider1.4 移植）

        // 兜底扫一遍：其它自建窗口（贴纸 / 音量 / 截图 / 虚拟键盘…）一并收掉，
        // 谁家窗口忘了自己关，这里统一兜住。App.IsExiting 已经置位，拦关闭的窗口会放行。
        try
        {
            if (Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var w in desktop.Windows.ToList())
                {
                    try { w.Close(); } catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }
                }
            }
        }
        catch (Exception ex) { AppLog.Catch("app", "退出清理", ex, LogLevel.Debug); }

        Core.AppLog.Info("exit", "退出流程｜步骤=全部窗口已请求关闭");

        try
        {
            if (Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d2)
                d2.Shutdown();
            else
                Environment.Exit(0);
        }
        catch { Environment.Exit(0); }
        Core.AppLog.Info("exit", "退出流程｜步骤=Shutdown() 已返回｜判据=此后进程仍存在即消息循环未退出");

        // ③ 最后一道保险：desktop.Shutdown() 偶尔仍会让消息循环卡住不退。
        //    1.5 秒还没走就硬退 —— 走到这里该做的清理都已做完（设置已存、托盘已摘、键盘钩子已还原），硬退是安全的。
        new System.Threading.Thread(() =>
        {
            System.Threading.Thread.Sleep(1500);
            Core.AppLog.Info("exit", "退出流程｜步骤=强制退出兜底｜等待=1.5 秒｜说明=消息循环未退出");
            Environment.Exit(0);
        })
        { IsBackground = true, Name = "csh-exit-watchdog" }.Start();
    }
}
