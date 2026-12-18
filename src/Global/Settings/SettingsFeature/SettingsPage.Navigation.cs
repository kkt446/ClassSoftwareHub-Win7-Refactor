using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Views;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services.Updating;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// SettingsPage 的**导航栏自定义**：勾选面板即改即生效、重置/保存导航项、NavSwitch 状态写回。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SettingsPage
{
    // ── 侧边栏导航自定义（2026-11-04，自上游 dv1.2.0-insider1.10 移植）───────────

    /// <summary>
    /// 勾选哪些页面单独放在导航栏上。
    ///
    /// <para>
    /// 勾/取消**立即生效**（不是点「完成」才生效）：对话框是模态的，导航栏就在它后面，
    /// 改一项当场能看见结果，比"改完点完成再回头找变化"直观。
    /// </para>
    ///
    /// <para>
    /// ⛔ 这里是唯一的写入点 —— 状态与判定都在 <see cref="NavLayout"/>，别在这儿另算一套。
    /// </para>
    ///
    /// <para>⚠️ 移植说明：原版 `Grid.ColumnSpacing` / `FontWeights.SemiBold` / 右侧 16 的滚动条留白，
    /// 在 Avalonia 里分别是「用 Grid 的列宽 + 子元素 Margin」「FontWeight.SemiBold」「Margin 右侧 16」。</para>
    /// </summary>
    private async void CustomizeNav_Click(object? sender, RoutedEventArgs e)
    {
        try { await CustomizeNav_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("settings", "调整导航栏项目", ex); }
    }

    private async Task CustomizeNav_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var switches = new List<(NavPlaceable Item, ToggleSwitch Switch)>();

        // 右侧那 16 是留给滚动条的：不预留时「开 / 关」会被滚动条压住
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 16, 0) };

        body.Children.Add(new TextBlock
        {
            Text = "勾选的页面单独放在导航栏上，取消勾选的收进所属分组。首页、软件下载、Hub AI、"
                 + "侧边布局、函数图像固定显示；实验性功能的页面始终留在分组内。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7,
        });

        foreach (var group in new[] { ToolGroup.Classroom, ToolGroup.System })
        {
            body.Children.Add(new TextBlock
            {
                Text = group == ToolGroup.System ? "系统工具" : "课堂工具",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 6, 0, 0),
            });

            var list = new StackPanel { Spacing = 2 };

            foreach (var item in NavLayout.All.Where(x => x.Group == group))
            {
                // ⚠️ 先设好初值再挂事件 —— 否则构造期那一次赋值会当成用户操作写进设置
                var toggle = new ToggleSwitch
                {
                    IsChecked = NavLayout.IsTopLevel(item.Tag),
                    Tag = item.Tag,
                    MinWidth = 0,
                    OnContent = "开",
                    OffContent = "关",
                };
                toggle.IsCheckedChanged += NavSwitch_Toggled;

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = item.Name,
                    FontSize = 13.5,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 12, 0),
                };
                row.Children.Add(label);

                Grid.SetColumn(toggle, 1);
                row.Children.Add(toggle);

                list.Children.Add(row);
                switches.Add((item, toggle));
            }

            body.Children.Add(list);
        }

        // 组内没有任何可搬动项时给一句说明，免得用户以为对话框坏了
        if (switches.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "当前没有可以调整的项目。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            Title = "导航栏项目",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 420,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            },
            PrimaryButtonText = "完成",
            DefaultButton = ContentDialogButton.Primary,
        };

        var top = TopLevel.GetTopLevel(this);
        if (top is null) await dialog.ShowAsync();
        else await dialog.ShowAsync(top);
    }

    private void NavSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: string tag } sw) return;

        try
        {
            NavLayout.SetTopLevel(tag, sw.IsChecked == true);
            App.Settings.Save();

            // 立即重建导航（不重启、不重开窗口）
            App.MainWindow?.Shell.ReloadNavLayout();
        }
        catch (Exception ex)
        {
            Core.AppLog.Fail("settings", ex, "调整导航栏项目");
        }
    }
}
