using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// ShellPage 的**导航项角标**：New / Beta 角标表、有效期计算、角标挂载与下载任务徽标。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class ShellPage
{
    // ══════════════════════════════════════════════════════════════
    //  导航项右侧的 New / Beta 角标（2026-11-04，自上游 dv1.2.0-insider1.10 移植）
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 导航项右侧的文字角标：tag →（文字，是否用警告色）。
    ///
    /// <para>
    /// 目的：每次更新用户不知道加了什么，靠这个让新入口自己冒出来。三种状态的含义
    /// （2026-11-03 Nick 定的口径）：
    /// <list type="bullet">
    ///   <item><b>New</b>（绿色）＝ 这个版本刚加，用户第一次见；</item>
    ///   <item><b>Beta</b>（黄色）＝ 功能**已经确定要做**，只是还在打磨；</item>
    ///   <item><b>实验性功能</b>（页面标题旁的胶囊，<c>Controls/ExperimentalBadge</c>）＝
    ///         连要不要做都没定，随时可能拿掉 —— 和 Beta 不是一回事，别混用。</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// ⚠️ 不再需要"每次发版手动改这张表"：角标**只在本版本装好后的 15 天内出现**
    /// （<see cref="BadgeLifetimeDays"/>），过期自动消失，不用谁去删行（2026-11-04 Nick 定）。
    /// 换了版本会重新起算，所以新版里的新功能仍然会被提示一轮。
    /// 表里留着的行 = 这个功能还在"新 / Beta"的语义里，只是平时不显示；功能转正时再删。
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, (string Text, bool Warning)> NavBadges =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ghostfile"] = ("New", false),
            ["dictionary"] = ("New", false),
            ["docs"] = ("New", false),
            ["ppttouch"] = ("Beta", true),
        };

    /// <summary>
    /// 导航角标挂多久（天）：**本版本第一次运行**起算。改这个数就行。
    /// <para>
    /// 15 天是 Nick 2026-11-04 定的口径 —— 装完头两周足够注意到，再长就变装饰。
    /// </para>
    /// </summary>
    private const int BadgeLifetimeDays = 15;

    /// <summary>本版本还在角标有效期内（构造时算一次，一次运行中不会变）。</summary>
    private bool _badgesFresh;

    /// <summary>
    /// 角标还能不能挂。顺带承担"本版本第一次运行"的打点：版本号跟存档里记的不一样就重新计时。
    /// <para>
    /// ⚠️ 记的是**首次运行**时间，不是安装时间 —— 装完隔几天才打开的情况更常见，按运行时间算才准。
    /// ⚠️ 存档读不出来 / 时间解析失败时返回 true（照常显示）：宁可多提示一次，
    ///    也别因为一个坏字段把功能提示整个吞掉。
    /// </para>
    /// </summary>
    private static bool BadgesAreFresh()
    {
        try
        {
            var settings = App.Settings.Current;
            var version = ShellConfig.ShellVersion;

            if (!string.Equals(settings.BadgeSinceVersion, version, StringComparison.Ordinal))
            {
                settings.BadgeSinceVersion = version;
                settings.BadgeSinceUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                App.Settings.Save();
                AppLog.Step("shell", $"导航角标：新版本 {version} 首次运行，{BadgeLifetimeDays} 天计时从这里开始");
                return true;
            }

            if (!DateTime.TryParse(settings.BadgeSinceUtc, CultureInfo.InvariantCulture,
                                   DateTimeStyles.RoundtripKind, out var since))
                return true;

            // 时钟被往回拨时 age 是负的，仍算"新鲜"（显示），不折腾用户
            var age = DateTime.UtcNow - since.ToUniversalTime();
            var fresh = age < TimeSpan.FromDays(BadgeLifetimeDays);

            AppLog.Step("shell", fresh
                ? $"导航角标：本版本第 {age.TotalDays:0.#} 天，还有 {(BadgeLifetimeDays - age.TotalDays):0.#} 天到期"
                : $"导航角标：本版本已过 {age.TotalDays:0.#} 天，到期不再显示");

            return fresh;
        }
        catch (Exception ex)
        {
            AppLog.Warn("shell", "导航角标计时读取失败（照常显示）：" + ex.Message);
            return true;
        }
    }

    /// <summary>
    /// 导航项原本的文字。角标是把 <see cref="NavigationViewItem.Content"/> 换成「文字 + 角标」的组合，
    /// 换完就取不到原文了；而主题切换时要重造一次（颜色是代码设的具体值，不会自己跟着变），
    /// 所以第一次换之前把原文记下来。
    /// </summary>
    private readonly Dictionary<NavigationViewItem, string> _navLabels = new();

    /// <summary>把 <see cref="NavBadges"/> 挂到对应的导航项上。必须在导航项都建好之后调用。</summary>
    private void ApplyNavBadges()
    {
        try
        {
            foreach (var item in EnumerateNavItems(Nav.MenuItems))
            {
                if (item.Tag is not string tag) continue;

                // 记下原文（第一次进来时 Content 还是 XAML 里写的字符串）
                if (!_navLabels.ContainsKey(item) && item.Content is string label)
                    _navLabels[item] = label;

                if (!_navLabels.TryGetValue(item, out var text)) continue;

                // _badgesFresh = false（装好超过 15 天）时就当表是空的：一次也不挂，文字原样还原
                if (_badgesFresh && NavBadges.TryGetValue(tag, out var badge))
                {
                    // ⚠️ NavigationViewItem 默认 HorizontalContentAlignment = Left，
                    //    不改成 Stretch 的话内容不会被撑开，上面 Grid 的 * 列等于没设。
                    item.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
                    item.Content = ComposeLabel(text, badge.Text, badge.Warning);

                    // 内容换成组合元素后，列表项自己念不出名字了，
                    // 显式把名字挂回列表项上（Avalonia 的 AutomationProperties 与 WinUI 同名）。
                    AutomationProperties.SetName(item, text);
                }
                else if (item.Content is not string)
                {
                    // 从表里删掉这一行 = 角标自动摘掉，文字原样还原
                    item.Content = text;
                }
            }
        }
        catch (Exception ex)
        {
            // 角标画不出来不值得影响导航
            AppLog.Catch("shell", "挂导航角标", ex, LogLevel.Debug);
        }
    }

    /// <summary>
    /// 文字和角标并排。用 <see cref="Grid"/> 而不是水平 <see cref="StackPanel"/>：
    /// 面板展开宽度 296（<c>OpenPaneLength</c>，2026-11-04 从 252 加宽 —— 252 下
    /// 「PowerPoint 触控优化」作为子项还多一层缩进，加个 Beta 就撑爆，实测会截成「PowerPoint 触控…」），
    /// 再长就让 Grid 的 <c>*</c> 列先省略文字，角标永远完整。
    ///
    /// <para>
    /// 角标右对齐到内容区右边缘，所以列与列之间看着有空白 —— 这是刻意的：
    /// 一列角标对齐成一条竖线，比各自紧贴文字更好扫读。
    /// ⚠️ 移植差异：WinUI 用 <c>Grid.ColumnSpacing = 8</c> 拉开两列，Avalonia 的 Grid **没有** ColumnSpacing，
    /// 改成给角标本身留左边距（8），观感一致。
    /// </para>
    /// </summary>
    private Control ComposeLabel(string text, string badgeText, bool warning)
    {
        var label = new TextBlock
        {
            Text = text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            // 字体不显式设：让它继承导航项自己的字体，跟其它项保持一致
        };

        var badge = MakeTextBadge(badgeText, warning);

        // 文字列用 *（占满剩余宽度、能省略），角标列 Auto（永远完整）。
        // ⚠️ 两列都 Auto 时水平布局**不会**约束文字 —— 文本原样画出去被裁掉，角标一起被挤出可视区。
        var grid = new Grid
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(label);
        grid.Children.Add(badge);

        AutomationProperties.SetName(grid, text);

        Grid.SetColumn(label, 0);
        Grid.SetColumn(badge, 1);

        return grid;
    }

    /// <summary>
    /// 文字角标：<see cref="Border"/> + <see cref="TextBlock"/> 两个原生基础控件的组合。
    ///
    /// <para>
    /// ⛔ 不用 <see cref="InfoBadge"/>：它原生只认数字和图标，要塞文字得整个替换 ControlTemplate ——
    /// 那就是"自己画一个控件"，跟"能原生就原生"这条铁律正相反（2026-11-04 Nick 定）。
    /// </para>
    ///
    /// <para>
    /// 2026-11-04 第二次调：Nick 对着 WinUI Gallery 的「Experimental」标签说我们这版
    /// "第三方味道很浓"。差在四处，全部往系统那边靠：
    /// <list type="bullet">
    ///   <item><b>字重</b>：SemiBold → Normal。小字加粗是网页 tag 的做法，系统标签一律常规字重；</item>
    ///   <item><b>内边距</b>：6,1 → 7,1。垂直只留 1 像素容易被压扁，水平给够才不显得挤；</item>
    ///   <item><b>底色</b>：自己算的"语义色 + 15% 透明" → 系统 <c>SystemFillColor*Background</c> 的**实色**
    ///         （深色下 Success 是 #393D1B、Caution 是 #433519）—— InfoBar 的严重性底色就是这对资源。
    ///         叠透明度会跟着窗口背景跑，Mica / 亚克力上发灰，这就是"第三方味"的来源；</item>
    ///   <item><b>圆角</b>：4，跟 InfoBar / 卡片同一档，⛔ 不要做成胶囊。</item>
    /// </list>
    /// 颜色仍取系统语义色（Success / Caution），深浅主题各自适配。
    /// </para>
    ///
    /// ⚠️ 移植说明：WinUI 的 <c>ThemeResource</c> 取法 → 本仓库一律走 <see cref="Services.ThemeBrush.Get"/>
    /// （它按元素所在那棵树取色；XAML 里才用 DynamicResource）。返回的就是 Brush，直接赋给 Border。
    /// </summary>
    private Border MakeTextBadge(string text, bool warning)
    {
        var fg = Services.ThemeBrush.Get(this,
            warning ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush");

        // 底色用系统那对**调好的实色**（Success/Caution Background），⛔ 不是"语义色压透明度"。
        // 叠透明度会跟着窗口背景走，Mica / 亚克力上发灰发脏 —— 这正是"第三方味"的来源（2026-11-04）。
        // InfoBar 的严重性底色用的也是同一对资源。
        var bg = Services.ThemeBrush.Get(this,
            warning ? "SystemFillColorCautionBackgroundBrush" : "SystemFillColorSuccessBackgroundBrush");

        return new Border
        {
            Background = bg,
            // 4 = InfoBar / 卡片同一档圆角，跟系统控件对齐（3 会更像网页 chip）
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 1, 7, 1),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            // 左边 8 = 原版 Grid.ColumnSpacing（Avalonia 没有这一项）；
            // 右边 2 = 离导航项右边缘留一档，别真的顶到边
            Margin = new Thickness(8, 0, 2, 0),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeight.Normal,
                Foreground = fg,
            },
        };
    }

    /// <summary>连子项一起往下走（实验性功能、课堂工具、系统工具这三组下面都是有子项的）。</summary>
    private static IEnumerable<NavigationViewItem> EnumerateNavItems(IList<object> items)
    {
        foreach (var raw in items)
        {
            if (raw is not NavigationViewItem item) continue;

            yield return item;

            foreach (var child in EnumerateNavItems(item.MenuItems)) yield return child;
        }
    }

    /// <summary>「任务进行」上的 InfoBadge = 正在下载的任务数；一个都没有就把徽标整个摘掉。</summary>
    private void UpdateDownloadBadge()
    {
        try
        {
            var active = Services.DownloadManager.Current.ActiveCount;
            DownloadsBadge.Value = active;
            DownloadsBadge.IsVisible = active > 0;
        }
        catch
        {
            // 徽标画不出来不值得影响导航
        }
    }
}
