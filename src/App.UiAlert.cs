using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop;

public partial class App : Application
{
    private static readonly object AlertGate = new();
    private static int _uiAlertsShown;
    private static long _lastUiAlertAt;

    /// <summary>
    /// 发布版「不崩」不等于「静默」。
    ///
    /// <para>
    /// 以前 Release 下 UI 异常一律 <c>Handled=true</c> 且不提示：老师看到的是「按钮点了没反应 /
    /// 页面一直转圈」，日志在 <c>%LOCALAPPDATA%</c> 深处，没人会去翻。这里补一次可见提示，
    /// 但仍限流（20 秒一次、每次运行最多 3 次）—— 连环异常弹一屏对话框同样上不了课。
    /// </para>
    /// </summary>
    private static void NotifyUiFailure(Exception? ex)
    {
        lock (AlertGate)
        {
            var now = Environment.TickCount64;
            if (_uiAlertsShown >= 3 || now - _lastUiAlertAt < 20_000) return;
            _uiAlertsShown++;
            _lastUiAlertAt = now;
        }

        var message = "刚才的操作出错了，但程序会继续运行。\n\n"
                      + (string.IsNullOrWhiteSpace(ex?.Message) ? "未知错误" : ex!.Message)
                      + "\n\n详细信息已写入日志（设置 → 日志）。";

        try
        {
            // 给弹窗指定主窗口为 owner：无 owner 的 MessageBox 可能落到主窗口后面，老师看不到。
            // 句柄取不到时回落到 IntPtr.Zero（MB_SETFOREGROUND 仍会把它提到前台）。
            IntPtr owner = IntPtr.Zero;
            try
            {
                owner = MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            }
            catch (Exception __ex) { AppLog.Catch("app", "App.UiAlert", __ex, LogLevel.Debug); }
            MessageBoxW(owner, message, "ClassSoftwareHub",
                MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
        }
        catch { /* 提示失败也不能再抛 */ }
    }
}
