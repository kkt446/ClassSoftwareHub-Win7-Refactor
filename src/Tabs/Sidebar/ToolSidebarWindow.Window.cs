using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// ToolSidebarWindow 的**窗口实例行为**：窗口配置、呈现与隐藏、面板画刷、缩放变化、触摸计时、收起和常驻开关。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class ToolSidebarWindow
{
    private void Configure()
    {
        try
        {
            Title = "工具侧边栏";
            ShowInTaskbar = false;          // 不进任务栏、不进 Alt+Tab（SystemDecorations=None 已去掉标题栏/边框）
            Topmost = false;                // 置顶层由 ApplyTopmostSetting 按用户选的三种策略管理
            CanResize = false;

            // 退出追踪：上游原版挂在 AppWindow.Closing 上；本仓库无 AppWindow，挂 Avalonia 窗口的 Closing。
            Closing += (_, _) => Core.AppLog.Info("window", $"窗口关闭请求｜窗口=工具侧边栏｜贴边={_edge}");

            // 亚克力底（模糊背后的画面）；机器不支持的话会自动退回纯色，不会崩。
            // 材质要等窗口真显示出来再上（Present 里走 Backdrop.Apply），构造期拿不到 HWND。
            // Apply 必须排在 ApplyPanelBrush **前面**：面板底色是按 ActualThemeVariant 取的，
            //    先取色后设主题的话，取到的是还没传播的默认浅色（白面板），而文字/图标资源
            //    却按深色渲染 → 白底白字。
            ThemeCompat.Apply(Root, external: true);                        // 桌面悬浮件：跟「外部组件外观」（分体关着时跟主界面）
            ApplyPanelBrush();
            BuildToolButtons();                             // 按「侧边布局」的模块清单生成工具按钮
            BuildGridButtons();                             // 同一份清单，给「展开样式 = 图标网格」那套用
            SyncStyleViews();                               // 两套展开样式 / 两套收起样式先摆好

            // 触屏滑动翻页：按在格子上也能滑出去。
            // 必须 handledEventsToo=true：格子的 PointerReleased 会被 Button 标 handled。
            // 挂在 **Root** 上而不是 ToolGrid 上：Win7 触屏上格子的指针捕获可能中途丢，
            //    丢了以后事件按命中目标冒泡，手指滑到格缝/分页行时就到不了 ToolGrid 了。
            //    按下的位置另做一次"必须落在网格里"的判定（见 ToolGrid_PointerPressed）。
            Root.AddHandler(InputElement.PointerPressedEvent,
                new EventHandler<PointerPressedEventArgs>(ToolGrid_PointerPressed),
                RoutingStrategies.Bubble, true);
            Root.AddHandler(InputElement.PointerMovedEvent,
                new EventHandler<PointerEventArgs>(ToolGrid_PointerMoved),
                RoutingStrategies.Bubble, true);
            Root.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>(ToolGrid_PointerReleasedTunnel),
                RoutingStrategies.Tunnel, true);
            Root.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>(ToolGrid_PointerReleased),
                RoutingStrategies.Bubble, true);
            Root.PointerMoved += (_, _) => Touch();
            Root.PointerPressed += (_, _) => Touch();

            Deactivated += (_, _) =>
            {
                // 常驻时：失焦也不收（鼠标点去别处、切到别的窗口都保持展开）
                if (_expanded && !_pressed && !App.Settings.Current.SidebarPinned && !SuppressAutoCollapse)
                    Collapse();
            };

            // 换显示器 / 改分辨率 / 改缩放：窗口尺寸 Avalonia 会按 DIP 自己跟，
            // 但贴边位置和那个**独立原生窗口**做的隐形热区是拿 Scale() 换算物理像素的，
            // 不会自己跟 —— 不重算就会停在旧位置/旧大小。
            ScalingChanged += (_, _) => OnScalingChanged();
            Root.ActualThemeVariantChanged += (_, _) =>
            {
                ApplyPanelBrush();
                UpdatePinVisual();                         // 常驻块的图标颜色也跟主题（钉住=主题色，松开=默认前景）
                // 收起条的悬停色、网格分页点的圆点色都是**按当时的深浅色算出来写死**的，
                // 换主题不会自己跟着变 —— 这里重刷一遍（分页点只在真的显示着网格面板时才重建）。
                _hover = false;
                UpdateCollapsedLook();
                if (UseGridStyle && GridPanel.IsVisible) RenderGridPageNow();
                // 窗口那圈边的颜色也是跟着深浅色走的，换主题得重画一次
                try
                {
                    WindowChrome.RemoveBorder(Backdrop.TryGetHwnd(this), rounded: true,
                                              dark: Root.ActualThemeVariant == ThemeVariant.Dark);
                }
                catch (Exception __ex) { AppLog.Catch("ui", "侧栏窗口", __ex, LogLevel.Debug); }
            };

            ApplyEdgeLayout();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "初始化工具侧栏", ex, Core.LogLevel.Debug);
        }
    }

    private void Present()
    {
        try
        {
            ApplyEdgeLayout();
            ApplySize();

            var hwnd = Backdrop.TryGetHwnd(this);

            if (!_shownOnce)
            {
                _shownOnce = true;
                // 显示前先把窗口底色定成成品色 —— 否则 Show() 那一帧是"不透明的默认白"，
                // 每次弹出都白闪一下。
                PrimeOpaqueBackdrop();
                Show();

                // Configure 里那次主题/取色发生在窗口还没显示时 —— RequestedThemeVariant 刚设上，
                //    ActualThemeVariant 未必传播到位，面板可能按默认浅色画成白的，而文字/图标资源
                //    却按深色渲染（白底白字）。现在窗口已进视觉树，重设主题会真正触发
                //    ActualThemeVariantChanged → 整套配色（面板、钉住图标、窗口边）跟着重刷；
                //    再 Dispatcher 补一拍，兜住"变体传播要等一轮布局"的情况。
                ThemeCompat.Apply(Root, external: true);
                ApplyPanelBrush();
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ThemeCompat.Apply(Root, external: true);
                    ApplyPanelBrush();
                    PrimeOpaqueBackdrop();
                }, Avalonia.Threading.DispatcherPriority.Loaded);
            }
            else
            {
                // 之前被「隐藏」或收起过 → 得显式再显示出来，否则窗口一直藏着
                PrimeOpaqueBackdrop();      // 每次重新显形都要，不然同样会白闪
                NativeMethods.ShowWindow(hwnd, SW_SHOW);
                NativeMethods.SetForegroundWindow(hwnd);
            }

            _visible = true;
            Collapse(animate: false);                      // 每次出现都从收起状态开始（不挡画面）

            BringToFront();

            MoveToEdge();
            // 外观要等窗口真显示出来之后再收尾（构造期改窗口样式会让窗口显示不出来）
            WindowChrome.RemoveBorder(hwnd, rounded: true, dark: Root.ActualThemeVariant == ThemeVariant.Dark);
            // 别让任务管理器把侧边栏单列成一条「应用」（ShowInTaskbar=false 只管任务栏/Alt+Tab）
            WindowChrome.MarkToolWindow(hwnd);
            // 亚克力底（Win7 → Aero 毛玻璃 → 纯色兜底），也是显示之后才能上。
            // alphaCorners: Win10 上 GPU 渲染同样带 WS_EX_NOREDIRECTIONBITMAP，DWM 无视
            //    SetWindowRgn —— 这和 Win11 是同一个坑，圆角一律改由内容 alpha 抠。
            BackdropTheme.Apply(this, null, "acrylic", alphaCorners: true);

            // 圆角：Win8+（DWM 合成 → 内容 alpha 抠角）不再走区域裁剪 ——
            //    SetWindowRgn 本来就被 DWM 无视，而它挂在 Resized 上会在展开/收起改尺寸的那一帧
            //    白做一次全窗重设/重画，动画起步会顿一下。只在 Win7 / 无 DWM 时保留区域裁剪。
            if (!BackdropTheme.SupportsAlphaCorners)
            {
                try { _corners ??= RoundedCorners.Attach(this, RoundedCorners.DefaultCornerRadiusDip, force: true); } catch (Exception __ex) { AppLog.Catch("ui", "侧栏窗口", __ex, LogLevel.Debug); }
                _corners?.Refresh();
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "显示工具侧栏", ex, Core.LogLevel.Debug);
        }
    }

    private void HideSelf()
    {
        if (!_visible) return;
        _visible = false;
        StopSlide();                                      // 已隐藏，停止滑入计时器对窗口的移动
        HideHitPad();                                     // 整条都藏了，热区更不能留着挡点击

        // 音量浮窗（主音量 + 合成器）跟着一起收
        VolumeFlyoutGroup.CloseAll();

        try { NativeMethods.ShowWindow(Backdrop.TryGetHwnd(this), SW_HIDE); } catch (Exception __ex) { AppLog.Catch("ui", "侧栏窗口", __ex, LogLevel.Debug); }
    }

    /// <summary>亚克力上面再压一层很淡的色：深色主题压深、浅色主题压白，保证字看得清。
    /// 色值跟 FlyoutChrome.ApplyMaterial 逐字一致，改就一起改。</summary>
    private void ApplyPanelBrush()
    {
        // 全不透明强制色，与 FlyoutChrome.ApplyMaterial 逐字一致：
        //    深色黑面板 #202020、浅色白面板 #FCFCFC；毛玻璃再灰也透不上来。
        var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
        Panel.Background = new SolidColorBrush(dark
            ? Color.FromRgb(0x20, 0x20, 0x20)
            : Color.FromRgb(0xFC, 0xFC, 0xFC));
    }

    /// <summary>
    /// 每次显形**之前**把窗口自己的底色定成成品色。
    ///
    /// <para>
    /// <c>Show()</c> / <c>ShowWindow(SW_SHOW)</c> 只是让 Win32 窗口可见，
    /// 视效树的第一帧要等下一轮渲染 —— 中间那一帧窗口是**不透明但空白**的，
    /// 系统给的默认底色是**白的**。侧边栏弹出/收起非常频繁，所以这个白闪特别显眼。
    /// 显形前把底色设成成品色，闪的就变成"成品色 → 成品色"，看不出来了。
    /// </para>
    ///
    /// <para>
    /// 只在**没有模糊支持**的环境做（<see cref="OsInfo.SupportsAcrylicBlur"/> 为假）：
    ///    能透视时窗口本来就能透出桌面、不会白闪，这时设成不透明反而会盖掉亚克力。
    /// 色值跟 <see cref="Views.FlyoutChrome"/> 里那套**逐字一致**，改就一起改。
    /// </para>
    /// </summary>
    private void PrimeOpaqueBackdrop()
    {
        if (OsInfo.SupportsAcrylicBlur) return;

        try
        {
            var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
            Background = new SolidColorBrush(dark
                ? Color.FromRgb(0x20, 0x20, 0x20)
                : Color.FromRgb(0xF3, 0xF3, 0xF3));
        }
        catch
        {
            // 设不上就算了：顶多还是白闪一下，不影响功能
        }
    }

    private void OnScalingChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (Hwnd() == IntPtr.Zero) return;

                StopSlide();                     // 缩放变了：滑入的旧坐标全作废，下面按新缩放重新落位
                ApplySize();
                MoveToEdge();                    // 末尾会 UpdateHitPad；展开态热区自己收走
                ApplyCornerRadius();             // 圆角上限跟收起条厚度走（dip 不变，兜一次）
                ResetPanelOpacity();             // 变身中途切缩放：别把面板留在半透明
                InvalidateVisual();              // 让整窗按新缩放重画一遍，别停在旧像素/旧形状

                Log($"缩放变化重排｜贴边={_edge}｜缩放={Scale():0.##}｜展开={_expanded}");
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("sidebar", "缩放变化后重排", ex, Core.LogLevel.Debug);
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void Touch()
    {
        if (!_expanded || _pressed) return;
        if (App.Settings.Current.SidebarPinned) return;    // 常驻：不启动自动收起计时
        _idle.Stop();
        _idle.Start();
    }

    private void Collapse_Click(object? sender, RoutedEventArgs e) => Collapse();

    /// <summary>常驻开关：钉住 = 展开后不自动收起（手动「收起」还是能收）。</summary>
    private void Pin_Click(object? sender, RoutedEventArgs e)
    {
        var pinned = !App.Settings.Current.SidebarPinned;
        App.Settings.Current.SidebarPinned = pinned;
        App.Settings.Save();

        _idle.Stop();                       // 先把已经排队的自动收起取消掉
        UpdatePinVisual();
        Touch();                            // 松开时重新起计时；钉住时 Touch 自己会跳过
        if (pinned) StopOutsideWatch();      // 钉住 = 点别处也不收
        else if (_expanded) StartOutsideWatch();
        Log($"常驻模式｜状态={(pinned ? "开" : "关")}");
    }
}
