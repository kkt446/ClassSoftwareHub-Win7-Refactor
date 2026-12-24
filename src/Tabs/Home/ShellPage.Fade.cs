using System;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Platform;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class ShellPage : PageBase
{
    /// <summary>切页淡入用的按帧计时器（重入时作废上一次）。</summary>
    private DispatcherTimer? _contentFade;

    /// <summary>正在淡入的那一页（用于识别"同一次导航被重复触发"，见 <see cref="FadeInContent"/>）。</summary>
    private Type? _fadePage;

    /// <summary>
    /// 页面切换的淡入 —— 2026-10-04（用户第 17 轮「有些地方没有动画，适当加一点」）。
    ///
    /// <para>
    /// <c>fa:Frame</c> 切页是**瞬间换掉**的，没有任何过渡：从列表点进详情、或点左侧导航换页，
    /// 观感很硬。这里给内容区做一次 170ms 淡入。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 用按帧计时器而不是 Avalonia 的 Transitions：跟本仓库其它窗口动画
    ///    （<c>FlyoutFade</c> / 侧边栏抓手淡入 / 滑动）保持同一套写法，节奏好统一调。
    /// </para>
    ///
    /// <para>
    /// ⚠️ **只动 Opacity，不做位移**：教室里那批老机器（无 DWM 合成）上逐帧位移会明显掉帧，
    ///    而透明度变化是最廉价的一种，60fps 也扛得住。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 2026-10-06 用户反馈「打开任意页面，加载动画会显示两遍」。实测（Release 版逐帧打点）：
    ///    ① FluentAvalonia 2.4.1 的 NavigationView 对**展开分组里的子项**（如「内置工具 → 图片取色」）
    ///       会把 <c>ItemInvoked</c> 派发**两次**（间隔 6~60ms、tag 完全相同），于是切页执行两遍，
    ///       这里被调两次 —— 老代码每次都把 <c>Opacity</c> 拉回 0 重头开始，用户就看到淡入播两遍。
    ///       判据：同一页 + 上一次淡入还在跑 → 认定为同一次导航的重复触发，保持正在播放的那一次。
    ///    ② <c>Navigated</c> 是在 <c>Navigate()</c> 里同步触发的，此刻 UI 线程仍在构建新页控件树
    ///       （重页 0.8~1.6 秒），16ms 的 <see cref="DispatcherTimer"/> 排不上队；若此刻就把秒表跑起来，
    ///       等计时器终于 tick 时早已超过 170ms，动画会「一步跳到 1」（既不淡入、又先白屏一大截）。
    ///       改成**第一帧才开始计时**，动画才真的播得完。
    /// </para>
    /// </summary>
    private void FadeInContent()
    {
        try
        {
            var page = ContentFrame.CurrentSourcePageType;
            if (_contentFade is not null && page is not null && page == _fadePage)
                return;                         // 同一次导航的重复触发 → 不重启动画

            _contentFade?.Stop();
            _contentFade = null;
            _fadePage = page;

            ContentFrame.Opacity = 0;

            var sw = new System.Diagnostics.Stopwatch();      // ⚠️ 故意不在这里 Start —— 见方法注释 ②
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += (_, _) =>
            {
                if (!sw.IsRunning) sw.Start();                // 第一帧才起表，动画才播得满 170ms
                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / 170.0, 0, 1);
                ContentFrame.Opacity = 1 - Math.Pow(1 - t, 3);      // ease-out cubic
                if (t < 1) return;
                ContentFrame.Opacity = 1;
                timer.Stop();
                _contentFade = null;
            };
            _contentFade = timer;
            timer.Start();
        }
        catch
        {
            // 动画出岔子不值得影响导航：直接显示出来
            try { ContentFrame.Opacity = 1; } catch (Exception __ex) { AppLog.Catch("ui", "ShellPage.Fade", __ex, LogLevel.Debug); }
        }
    }

}
