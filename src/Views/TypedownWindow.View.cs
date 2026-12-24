using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class TypedownWindow : Window
{
    // ── 视图模式（都由编辑器前端实现，宿主只发设置） ────────────

    private bool _sourceMode;
    private bool _focusMode;
    private bool _typewriterMode;
    private bool _fullScreen;

    private void View_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(FormatToggle("源码模式", _sourceMode, v => { _sourceMode = v; _bridge?.Send("SettingsChanged", new { sourceCode = v }); }));
        menu.Items.Add(FormatToggle("专注模式", _focusMode, v => { _focusMode = v; _bridge?.Send("SettingsChanged", new { focusMode = v }); }));
        menu.Items.Add(FormatToggle("打字机模式", _typewriterMode, v => { _typewriterMode = v; _bridge?.Send("SettingsChanged", new { typewriter = v }); }));
        menu.Items.Add(new Avalonia.Controls.Separator());
        menu.Items.Add(FormatToggle("全屏", _fullScreen, v => { _fullScreen = v; ApplyFullScreen(v); }));
        menu.Placement = PlacementMode.Bottom;
        menu.ShowAt(ViewButton);
    }

    /// <summary>带勾选态的菜单项：本地用 Avalonia MenuItem，勾选态画在标题前（Avalonia 无 ToggleMenuFlyoutItem 的渲染等价物，PORTING.md 有记录）。</summary>
    private static MenuItem FormatToggle(string text, bool isOn, Action<bool> onChange)
    {
        var item = new MenuItem { Header = (isOn ? "✓ " : "　 ") + text };
        item.Click += (_, _) =>
        {
            var next = !isOn;
            item.Header = (next ? "✓ " : "　 ") + text;
            onChange(next);
        };
        return item;
    }

    private void ApplyFullScreen(bool on)
    {
        try { WindowState = on ? WindowState.FullScreen : WindowState.Normal; }
        catch (Exception ex) { AppLog.Warn("markdown", "切换全屏失败：" + ex.Message); }
    }

    private void More_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var saveAs = new MenuItem { Header = "另存为" };
        saveAs.Click += (_, _) => _ = SaveAsync(true);
        menu.Items.Add(saveAs);
        var copy = new MenuItem { Header = "复制纯文本" };
        copy.Click += (_, _) => CopyPlain_Click(sender, e);
        menu.Items.Add(copy);
        menu.Items.Add(new Avalonia.Controls.Separator());
        var expText = new MenuItem { Header = "导出文本" };
        expText.Click += (_, _) => ExportText_Click(sender, e);
        menu.Items.Add(expText);
        var expHtml = new MenuItem { Header = "导出 HTML" };
        expHtml.Click += (_, _) => ExportHtml_Click(sender, e);
        // 与上游「导出 PDF」同位（本机降级为 HTML，提示见 ExportPdf_Click）。
        var expPdf = new MenuItem { Header = "导出 PDF（本机为 HTML）" };
        expPdf.Click += (_, _) => ExportPdf_Click(sender, e);
        menu.Items.Add(expPdf);
        menu.Items.Add(expHtml);
        menu.Items.Add(new Avalonia.Controls.Separator());
        var openExt = new MenuItem { Header = "用默认程序打开" };
        openExt.Click += (_, _) => OpenExternal_Click(sender, e);
        menu.Items.Add(openExt);
        menu.Placement = PlacementMode.Bottom;
        menu.ShowAt(MoreButton);
    }

}
