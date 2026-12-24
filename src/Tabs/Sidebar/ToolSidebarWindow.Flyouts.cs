using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// <see cref="ToolSidebarWindow"/> 的**弹出菜单**：安全选项（锁定/切换用户/注销）、
/// PPT 触控开关、以及通用确认框。
///
/// <para>
/// 从 4480 行主文件拆出的第五块（2026-12-11）。这些飞窗都挂在侧边栏按钮上，
/// 且**同时只允许一个存在**（<c>_flyout</c> 字段）：再点别的按钮会先关旧的，
/// 否则两个 Popup 会叠在一起、外点关闭也失效。
/// </para>
/// <para>
/// ⚠️ 注销/关机这类操作走 <c>ShowConfirmFlyout</c> 二次确认，别改成直接执行 ——
/// 侧边栏是贴在屏幕边上的常驻控件，误触概率远高于普通按钮。
/// </para>
public sealed partial class ToolSidebarWindow
{
    // ── 安全选项菜单（系统快捷三件套，自上游 dv1.1.3 移植）──────────────────────

    /// <summary>
    /// 「安全选项」弹出的小菜单：锁定 / 切换用户 / 注销。
    /// Ctrl+Alt+Del 的蓝色界面属系统安全桌面，普通程序调不起来 —— 这里给的是它上面的操作本身。
    /// </summary>
    private void ShowSecurityFlyout(Button anchor)
    {
        try
        {
            HideSecurityFlyout();
            HideConfirmFlyout();

            var panel = new StackPanel { Width = 216, Spacing = 1 };
            panel.Children.Add(new TextBlock
            {
                Text = "安全选项",
                FontSize = 12,
                Opacity = 0.7,
                Margin = new Thickness(12, 8, 12, 6),
            });

            void Item(string glyph, string text, Action act)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                row.Children.Add(new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 16,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                });
                row.Children.Add(new TextBlock
                {
                    Text = text,
                    FontSize = 14,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                });

                // 看着像系统菜单项：透明底、无边框、内容靠左
                var item = new Button
                {
                    Content = row,
                    MinHeight = 40,
                    Padding = new Thickness(12, 6, 12, 6),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                };
                item.Click += (_, _) =>
                {
                    HideSecurityFlyout();
                    try { act(); }
                    catch (Exception ex) { Core.AppLog.Catch("sidebar", "执行安全选项", ex, Core.LogLevel.Debug); }
                };
                panel.Children.Add(item);
            }

            // 锁定 / 切换用户：按下去就干，没什么可问的
            Item("\uE72E", "锁定电脑", () => TeachingActions.Begin("lock"));
            Item("\uE748", "切换用户", () => TeachingActions.Begin("switchuser"));
            // 注销：会把所有程序关掉、没保存的内容会丢 → 跟「关全部」一样先问一句
            Item("\uE7E8", "注销…", () => BeginLogout(anchor));

            var flyout = new Flyout
            {
                Placement = ConfirmPlacement(),
                Content = panel,
            };
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_securityFlyout, flyout)) _securityFlyout = null;

                // 菜单收掉 = 用户没在继续操作 → 恢复自动收起。
                // 例外：点「注销」会**紧接着**弹确认面板（那时 _confirmFlyout 已经挂上了），
                //    这种情况不能解除压制，否则确认面板当场被收起来的边条一起带走。
                if (_confirmFlyout is null) SuppressAutoCollapse = false;
            };

            SuppressAutoCollapse = true;                // 菜单挂着的时候边条不许自己收
            _securityFlyout = flyout;
            flyout.ShowAt(anchor);
            Log("安全选项｜结果=菜单已弹出");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "安全选项菜单弹出", ex, Core.LogLevel.Debug);
            SuppressAutoCollapse = false;
        }
    }

    private void HideSecurityFlyout()
    {
        try
        {
            var f = _securityFlyout;
            _securityFlyout = null;
            f?.Hide();
        }
        catch { /* 收不掉就算了，下一个会顶掉它 */ }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  「PPT 触控」菜单（自上游 dv1.2.1 移植）
    //
    //  跟着「安全选项」同一个做法：Kind 仍是 Action，只在点击那一下按 id 分派到
    //  弹菜单（见 Tool_Click）。菜单里两个开关，状态**一律现读**（见 RefreshPptTouch），
    //  与「PPT 触控优化」页共用同一份配置：在页面上改过再回来点这颗键，
    //  菜单里显示的就是改过之后的状态。
    //
    //  ⚠️ 为什么要有这颗键：这功能改的是全局输入行为（放映时轻点翻页、长按弹菜单），
    //     真在课堂上出岔子时，老师得能在**不离开放映、不开设置页**的前提下立刻关掉。
    // ═══════════════════════════════════════════════════════════════════════

    private void ShowPptTouchFlyout(Button anchor)
    {
        try
        {
            HidePptTouchFlyout();
            HideSecurityFlyout();
            HideConfirmFlyout();

            var panel = new StackPanel { Width = 248, Spacing = 1 };

            void Header(string text) => panel.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 12,
                Opacity = 0.7,
                Margin = new Thickness(12, 8, 12, 6),
            });

            // 一行开关：左边两行字（名称 + 说明），右边开关。
            // ⚠️ Avalonia 的 ToggleSwitch 与 WinUI 的默认内边距不同，
            //    放进 248 宽的菜单里要显式压掉左右留白，否则文字被挤没了。
            void SwitchRow(string title, string note, bool initial, Func<bool, bool> apply)
            {
                var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = title, FontSize = 14 });
                text.Children.Add(new TextBlock
                {
                    Text = note,
                    FontSize = 11,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap,
                });

                var toggle = new ToggleSwitch
                {
                    IsChecked = initial,
                    MinWidth = 0,
                    OnContent = "",
                    OffContent = "",
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                };

                // 铺初值会触发一次 Checked/Unchecked（回声），铺完再放行；
                // 拨动后按**实际结果**回写 —— 失败时把真状态还回来，界面不能显示假状态。
                var ready = false;
                toggle.IsCheckedChanged += (_, _) =>
                {
                    if (!ready) return;

                    var want = toggle.IsChecked == true;
                    var actual = apply(want);
                    if (actual == want) return;

                    ready = false;
                    toggle.IsChecked = actual;
                    ready = true;
                };
                ready = true;

                // ⚠️ Avalonia 的 Grid 没有 ColumnSpacing（WinUI 的写法），
                //    这里用右列的左边距代替。
                var row = new Grid { Margin = new Thickness(12, 4, 12, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(text, 0);
                Grid.SetColumn(toggle, 1);
                toggle.Margin = new Thickness(12, 0, 0, 0);
                row.Children.Add(text);
                row.Children.Add(toggle);
                panel.Children.Add(row);
            }

            Header("PowerPoint 触控");

            var cfg = PptTouchConfig.Load();
            SwitchRow("触控手势", "放映时轻点翻页、上下滑换页", cfg.Enabled, SetPptTouchGesture);
            SwitchRow("长按菜单", "长按弹出本程序菜单，替代系统右键菜单", cfg.CustomMenu, SetPptTouchMenu);

            var flyout = new Flyout
            {
                Placement = ConfirmPlacement(),
                Content = panel,
            };
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_pptFlyout, flyout)) _pptFlyout = null;

                // 菜单收掉 = 用户不再操作了 → 恢复自动收起，并补收一次边条
                Dispatcher.UIThread.Post(() =>
                {
                    if (_confirmFlyout is not null) return;     // 后面还跟着确认面板 → 由它收尾
                    SuppressAutoCollapse = false;
                    CollapseAfterPopupsClosed();
                });
            };

            SuppressAutoCollapse = true;                // 菜单挂着的时候边条不许自己收
            _pptFlyout = flyout;
            flyout.ShowAt(anchor);
            AppLog.Debug("sidebar", "PPT 触控｜菜单已弹出");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "弹出 PPT 触控菜单", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>拨动「触控手势」总开关，返回**实际生效**的状态（失败时与传入值不同）。</summary>
    private static bool SetPptTouchGesture(bool on)
    {
        try
        {
            return PptTouchConfig.Update(c => c.Enabled = on).Enabled;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换 PPT 触控手势", ex, Core.LogLevel.Debug);
            return PptTouchConfig.Load().Enabled;
        }
    }

    /// <summary>拨动「长按菜单」，返回**实际生效**的状态。</summary>
    private static bool SetPptTouchMenu(bool on)
    {
        try
        {
            return PptTouchConfig.Update(c => c.CustomMenu = on).CustomMenu;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换 PPT 长按菜单", ex, Core.LogLevel.Debug);
            return PptTouchConfig.Load().CustomMenu;
        }
    }

    private void HidePptTouchFlyout()
    {
        try
        {
            var f = _pptFlyout;
            _pptFlyout = null;
            f?.Hide();
        }
        catch { /* 收不掉就算了，下一个会顶掉它 */ }
    }

    /// <summary>「注销」两段式：先弹确认面板（会关掉所有程序），用户点了才真注销。</summary>
    private void BeginLogout(Button anchor)
    {
        var hint = TeachingActions.Begin("logout");
        if (string.IsNullOrEmpty(hint)) return;

        SuppressAutoCollapse = true;
        var lines = hint.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var title = lines.Length > 0 ? lines[0].Trim() : hint;
        var body = lines.Length > 1 ? lines[1].Trim() : null;

        ShowConfirmFlyout(anchor, title, body, "确定注销",
            () => TeachingActions.ConfirmPending("logout"), dangerStyle: true);
    }

    private void ShowConfirmFlyout(Button? anchor, string title, string? body, string okText, Action onConfirm,                                   Action? onClosed = null, bool dangerStyle = true)
    {
        try
        {
            HideConfirmFlyout();

            var panel = new Grid { Width = 300 };
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var text = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 12) };
            text.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(body))
            {
                text.Children.Add(new TextBlock
                {
                    Text = body,
                    FontSize = 12,
                    Opacity = 0.78,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            Grid.SetRow(text, 0);
            panel.Children.Add(text);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            };

            // 纯提示（非危险动作）不给「取消」——那会和「知道了」语义重复
            if (dangerStyle)
            {
                var cancel = new Button { Content = "取消", FontSize = 13, MinWidth = 76, Padding = new Thickness(0, 6, 0, 6) };
                cancel.Click += (_, _) => HideConfirmFlyout();
                buttons.Children.Add(cancel);
            }

            var danger = new Button { Content = okText, FontSize = 13, MinWidth = 88, Padding = new Thickness(0, 6, 0, 6) };
            if (dangerStyle)
            {
                // 红底危险键：这条资源链上按钮的刷子全改红，否则一 hover/按下就变回主题灰
                var red = new SolidColorBrush(Color.FromArgb(255, 0xC4, 0x2B, 0x1C));
                var redHover = new SolidColorBrush(Color.FromArgb(255, 0xD1, 0x43, 0x35));
                var redPressed = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0x22, 0x16));
                var white = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
                var clear = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                danger.Resources["ButtonBackground"] = red;
                danger.Resources["ButtonBackgroundPointerOver"] = redHover;
                danger.Resources["ButtonBackgroundPressed"] = redPressed;
                danger.Resources["ButtonBackgroundDisabled"] = redPressed;
                danger.Resources["ButtonForeground"] = white;
                danger.Resources["ButtonForegroundPointerOver"] = white;
                danger.Resources["ButtonForegroundPressed"] = white;
                danger.Resources["ButtonBorderBrush"] = clear;
                danger.Resources["ButtonBorderBrushPointerOver"] = clear;
                danger.Resources["ButtonBorderBrushPressed"] = clear;
            }
            buttons.Children.Add(danger);

            Grid.SetRow(buttons, 1);
            panel.Children.Add(buttons);

            var flyout = new Flyout
            {
                Placement = ConfirmPlacement(),
                Content = panel,
            };
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_confirmFlyout, flyout)) _confirmFlyout = null;
                SuppressAutoCollapse = false;            // 面板没了 → 恢复自动收起
                try { onClosed?.Invoke(); } catch (Exception ex) { Core.AppLog.Catch("sidebar", "确认面板收尾", ex, Core.LogLevel.Debug); }
            };
            danger.Click += (_, _) =>
            {
                // 顺序要紧：先把"确认"做完（onConfirm 会把 confirmed 立起来），再收面板。
                //    反过来的话，Closed 里的收尾会误当成"用户取消了"而去抢焦点。
                try { onConfirm(); } catch (Exception ex) { Core.AppLog.Catch("sidebar", "执行确认面板动作", ex, Core.LogLevel.Debug); }
                flyout.Hide();
            };

            _confirmFlyout = flyout;

            var target = (Control?)anchor ?? Root;
            flyout.ShowAt(target);
            Log($"确认面板｜结果=原生 Flyout 已弹出｜标题={title}｜锚点={(target as Control)?.Name}｜方位={flyout.Placement}");

            // 兜底：20 秒还没人理就自己收（原生 Flyout 不退的话会一直挂着挡点击）
            _ = System.Threading.Tasks.Task.Delay(20000).ContinueWith(_ =>
            {
                try
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ReferenceEquals(_confirmFlyout, flyout)) HideConfirmFlyout();
                    });
                }
                catch (Exception __ex) { AppLog.Catch("ui", "侧栏浮窗", __ex, LogLevel.Debug); }
            });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "确认面板弹出", ex, Core.LogLevel.Debug);
            SuppressAutoCollapse = false;            // 面板没弹出来 → 别把"禁止收起"这个旗一直立着
        }
    }

    private void HideConfirmFlyout()
    {
        try
        {
            var f = _confirmFlyout;
            _confirmFlyout = null;
            f?.Hide();
        }
        catch (Exception __ex) { AppLog.Catch("ui", "侧栏浮窗", __ex, LogLevel.Debug); }
    }

    /// <summary>边条贴哪条边 → Flyout 往哪边弹（贴左往右弹，依此类推）。
    /// 收起态那条离屏幕边缘留了 <see cref="CollapsedGapDip"/> 的空隙，所以"贴边"的
    ///    判据不能再用写死的 8px —— 得把空隙（按当前缩放换算）加进去，否则认不出这条边。</summary>
    private PlacementMode ConfirmPlacement()
    {
        try
        {
            if (CurrentRect is { } r)
            {
                var work = WorkAreaRect();
                var tol = 8 + (int)Math.Round(CollapsedGapDip * Scale());
                if (r.X <= work.X + tol) return PlacementMode.Right;
                if (r.X + r.Width >= work.X + work.Width - tol) return PlacementMode.Left;
                if (r.Y <= work.Y + tol) return PlacementMode.Bottom;
                if (r.Y + r.Height >= work.Y + work.Height - tol) return PlacementMode.Top;
            }
        }
        catch (Exception __ex) { AppLog.Catch("ui", "侧栏浮窗", __ex, LogLevel.Debug); }
        return PlacementMode.Right;
    }
}
