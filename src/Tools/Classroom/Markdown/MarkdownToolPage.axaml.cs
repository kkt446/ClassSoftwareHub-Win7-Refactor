using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// Markdown 写作页：左编辑、右呈现，导出纯文本 / HTML / PDF
/// （自上游 dv1.2.3-insider1.1 起，insider1.2 扩到工具条 + 查找替换 + 三种视图 + 沉浸模式）。
///
/// <para>
/// 侧边栏打开的独立窗口是主入口，主界面里的页面版本共用这一套布局。
/// </para>
///
/// <para>
/// ⚠️ 与上游的差异（WinUI → Avalonia，见 PORTING.md 4.x）：
/// <list type="bullet">
/// <item>
/// <c>RichEditBox</c> → <see cref="TextBox"/>。上游用它做「纯文本写作面」，
/// Avalonia 的 TextBox 本来就是纯文本，语义正好对上。
/// 但**没有** RichEdit 那套逐行字符着色能力 —— 上游的语法高亮（<c>PaintRange</c>）依赖它，
/// 这里不做编辑区着色，改为等宽字体 + 右侧预览呈现。⛔ 不要试图用 TextBox 模拟，会把撤销栈搅坏。
/// </item>
/// <item><c>CommandBar</c> / <c>AppBarButton</c> → 普通按钮 + <c>MenuFlyout</c>（FA 没有 CommandBar）。</item>
/// <item>PDF 导出依赖 WebView2 的打印能力；Win7 上没装运行时则引导改用 HTML 导出。</item>
/// <item>WinRT 选择器 → <see cref="FilePickerCompat"/> / <c>IStorageProvider</c>。</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class MarkdownToolPage : PageBase
{
    private enum ViewMode
    {
        Split,
        EditOnly,
        PreviewOnly,
    }

    private const string DefaultFontFamily = "微软雅黑";
    private const double DefaultFontSize = 15;
    private const double SplitterWidth = 14;
    private const double MinPaneWidth = 220;

    // ── 编辑区字体 / 字号（自上游 dv1.2.4 移植，上游 :53-59）──────────
    //
    // 上游清单：微软雅黑 / 等线 / 宋体 / 楷体 / 仿宋 / Segoe UI / Georgia /
    //           Times New Roman / Cascadia Mono / Consolas（10 款）。
    // Win7 取舍（⛔ 与上游的差异，注释照约定说明）：
    //   · 「等线」（DengXian）是 Office 2016 起随装的字体，教室 Win7 裸机没有 → 换成
    //     「楷体」（KaiTi，Win7 自带 simkai.ttf），正楷在投影上的可读性也更好；
    //   · 「Segoe UI Variable」上游清单没有但同类新系统字体在 Win7 一律不存在，
    //     「Segoe UI」Win7 自带（segoeui.ttf）保留；
    //   · 「Cascadia Mono」随 Windows Terminal 分发，Win7 没有 → 删，等宽需求由
    //     Consolas（Win7 自带）承担，另补「新宋体」作窄字宽备选；
    //   · 「HarmonyOS Sans SC」是本版全站内嵌字体（三字重，见 Program.cs 的
    //     FontManagerOptions），上游清单里没有 —— 补进来并作为默认项。
    private static readonly string[] EditorFonts =
    {
        "HarmonyOS Sans SC", "微软雅黑", "宋体", "新宋体", "楷体", "仿宋",
        "Segoe UI", "Georgia", "Times New Roman", "Consolas",
    };

    /// <summary>字号 8 档（照上游）。口径是像素，与预览正文同一把尺。</summary>
    private static readonly double[] EditorSizes = { 12, 13, 14, 15, 16, 18, 20, 24 };

    private string _fontFamily = DefaultFontFamily;
    private double _fontSize = DefaultFontSize;
    private bool _typographyReady;

    private string? _filePath;
    private bool _dirty;
    private bool _suppressDirty;
    private string? _renderedText;
    private ViewMode _viewMode = ViewMode.Split;

    private string _savedText = "";
    private double _splitRatio = 0.5;
    private bool _splitDragging;

    private DispatcherTimer? _renderTimer;
    private DispatcherTimer? _noticeTimer;

    /// <summary>右键菜单带过来的文件，页面导航后自动打开。</summary>
    public static string? PendingImport { get; set; }

    public bool HasUnsavedChanges => _dirty;

    public string DocumentName => string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileName(_filePath);

    /// <summary>文件名或未保存状态变化时通知外层窗口刷新标题。</summary>
    public event Action? DocumentStateChanged;

    private string? BaseDirectory => string.IsNullOrEmpty(_filePath) ? null : Path.GetDirectoryName(_filePath);

    /// <summary>编辑区当前文本。<c>TextBox.Text</c> 为空时按空串处理（它可能是 null）。</summary>
    private string EditorText => EditorBox?.Text ?? "";

    public MarkdownToolPage() : this(false) { }

    /// <param name="embedded">放进独立窗口时为 true：窗口标题栏已经写着工具名，页面里不再重复。</param>
    public MarkdownToolPage(bool embedded)
    {
        InitializeComponent();

        if (embedded)
        {
            PageTitle.IsVisible = false;
            PageRoot.Margin = new Thickness(12, 4, 12, 10);
        }

        // 编辑区字体 / 字号从设置恢复（照上游 :117-118 语义：字段缺失或非法时保持默认）
        try
        {
            var settings = App.Settings.Current;
            if (!string.IsNullOrWhiteSpace(settings.MarkdownEditorFontFamily))
                _fontFamily = settings.MarkdownEditorFontFamily;
            if (settings.MarkdownEditorFontSize >= 8)
                _fontSize = settings.MarkdownEditorFontSize;
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "读取编辑器字体设置", ex, Core.LogLevel.Debug);
        }

        InitTypography();
        ApplyViewMode();
        UpdateChrome();

        // 打开即有光标在闪
        Loaded += (_, _) => EditorBox?.Focus();
    }

    public override void OnNavigatedTo(object? parameter)
    {
        base.OnNavigatedTo(parameter);

        if (PendingImport is not { Length: > 0 } path) return;

        PendingImport = null;
        _ = OpenFileAsync(path);
    }

    public override void OnNavigatedFrom()
    {
        _renderTimer?.Stop();
        _noticeTimer?.Stop();
        base.OnNavigatedFrom();
    }

    // ══════════ 编辑区字体 / 字号 ══════════
    //（自上游 dv1.2.4 移植，上游 :303-412 的语义；RichEdit 的字符格式在 Avalonia 没有
    //  对应物 —— TextBox 是纯文本控件，字体/字号只对整篇生效，语义上与「编辑区全篇同款」一致。）

    private void InitTypography()
    {
        _typographyReady = false;

        foreach (var font in EditorFonts) EditorFontBox.Items.Add(font);
        foreach (var size in EditorSizes) EditorSizeBox.Items.Add(size.ToString("0"));

        var fontIndex = Array.IndexOf(EditorFonts, _fontFamily);
        if (fontIndex < 0)
        {
            // 存档里记着列表外的字体也照原样显示，别悄悄换掉（照上游）
            EditorFontBox.Items.Add(_fontFamily);
            fontIndex = EditorFontBox.Items.Count - 1;
        }

        EditorFontBox.SelectedIndex = fontIndex;

        var sizeIndex = Array.IndexOf(EditorSizes, _fontSize);
        if (sizeIndex < 0)
        {
            // 设置里记的字号不在 8 档内 → 取最接近的一档（照上游）
            sizeIndex = 0;
            for (var i = 1; i < EditorSizes.Length; i++)
            {
                if (Math.Abs(EditorSizes[i] - _fontSize) < Math.Abs(EditorSizes[sizeIndex] - _fontSize))
                    sizeIndex = i;
            }

            _fontSize = EditorSizes[sizeIndex];
        }

        EditorSizeBox.SelectedIndex = sizeIndex;

        _typographyReady = true;
        ApplyTypography();
    }

    /// <summary>字体与字号对整篇编辑区生效；预览正文同尺跟随。</summary>
    private void ApplyTypography()
    {
        if (EditorBox is null) return;

        EditorBox.FontFamily = _fontFamily;
        EditorBox.FontSize = _fontSize;

        // 预览字号跟随编辑字号（上游 :729 对应本地 Render 里的 fontSize）
        Render(force: true);
    }

    private void EditorFont_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_typographyReady || EditorFontBox.SelectedItem is not string font) return;

        _fontFamily = font;
        ApplyTypography();
        SaveTypography();
    }

    private void EditorSize_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_typographyReady || EditorSizeBox.SelectedItem is not string label) return;
        if (!double.TryParse(label, out var size)) return;

        _fontSize = size;
        ApplyTypography();
        SaveTypography();
    }

    private void SaveTypography()
    {
        try
        {
            var settings = App.Settings.Current;
            if (settings.MarkdownEditorFontFamily == _fontFamily
                && Math.Abs(settings.MarkdownEditorFontSize - _fontSize) < 0.01)
                return;

            settings.MarkdownEditorFontFamily = _fontFamily;
            settings.MarkdownEditorFontSize = _fontSize;
            App.Settings.Save();
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "保存编辑器字体设置", ex, Core.LogLevel.Debug);
        }
    }

    // ══════════ 打开 / 保存 ══════════

    private async void Open_Click(object? sender, RoutedEventArgs e) => await PickOpenAsync();

    private async Task PickOpenAsync()
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            if (!await ConfirmDiscardAsync()) return;

            // 过滤交给对话框之后的自检：Win7 的 comdlg32 兜底对多扩展名过滤不稳定，
            // 这里把 null 过滤传下去，选完再按扩展名判一次（见 OpenFileAsync 的容错）。
            var r = await FilePickerCompat.PickFilesAsync(top, "打开 Markdown 文件", allowMultiple: false, null);

            if (r.Error is not null) { Flash("无法打开该文件，请重新选择。"); return; }
            if (r.Files.Count == 0) return;

            await OpenFileAsync(r.Files[0]);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "打开 Markdown 文件");
            Flash("无法打开该文件，请重新选择。");
        }
    }

    private async Task OpenFileAsync(string path)
    {
        try
        {
            var text = await File.ReadAllTextAsync(path);
            _filePath = path;
            SetEditorText(text);
            MarkClean();
            SetStatus(CountWords(text));
            Flash("已打开 " + Path.GetFileName(path));
            Render(force: true);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "读取 Markdown 文件");
            Flash("无法读取该文件，请确认它没有被其它程序占用。");
        }
    }

    /// <summary>
    /// 供独立窗口（<see cref="Views.MarkdownWindow"/>）调用：直接载入指定文件。
    /// 与拖放、打开按钮走的是同一条 <see cref="OpenFileAsync"/>，⛔ 别另写一份读取逻辑。
    /// </summary>
    public Task OpenDocumentAsync(string path) => OpenFileAsync(path);

    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void SaveAs_Click(object? sender, RoutedEventArgs e) => await SaveAsync(true);

    private async Task SaveAsync(bool forcePicker)
    {
        try
        {
            var text = EditorText;

            if (!forcePicker && !string.IsNullOrEmpty(_filePath))
            {
                await File.WriteAllTextAsync(_filePath!, text, new UTF8Encoding(false));
                MarkClean();
                Flash("已保存到 " + Path.GetFileName(_filePath!));
                return;
            }

            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = forcePicker ? "另存为" : "保存 Markdown 文件",
                SuggestedFileName = Path.GetFileNameWithoutExtension(DocumentName),
                DefaultExtension = "md",
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new FilePickerFileType("Markdown 文档") { Patterns = new[] { "*.md", "*.markdown" } },
                    new FilePickerFileType("文本文件") { Patterns = new[] { "*.txt" } },
                },
            });

            if (file is null) return;

            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                await writer.WriteAsync(text);

            _filePath = file.Path.LocalPath;
            MarkClean();
            Flash("已保存到 " + Path.GetFileName(_filePath));
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "保存 Markdown 文件");
            Flash("保存失败，请换一个位置再试。");
        }
    }

    /// <summary>有未保存改动时先问一句；返回 false 表示用户取消了。</summary>
    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!_dirty) return true;

        try
        {
            var dialog = new FluentAvalonia.UI.Controls.ContentDialog
            {
                Title = "尚未保存",
                Content = "当前文档还有未保存的修改，继续操作会丢失这些修改。",
                PrimaryButtonText = "放弃修改",
                CloseButtonText = "返回继续编辑",
                DefaultButton = FluentAvalonia.UI.Controls.ContentDialogButton.Close,
            };

            var result = await dialog.ShowAsync();
            return result == FluentAvalonia.UI.Controls.ContentDialogResult.Primary;
        }
        catch
        {
            // 弹不出对话框时保守地不丢内容
            return false;
        }
    }


    // ══════════ 沉浸模式 ══════════

    /// <summary>把当前内容带到全屏沉浸窗（自上游 dv1.2.4 移植，上游 :1357 语义）。</summary>
    private void Stage_Click(object? sender, RoutedEventArgs e)
    {
        var text = EditorText;
        if (text.Trim().Length == 0)
        {
            Flash("还没有内容。");
            return;
        }

        Views.MarkdownStageWindow.Show(text, BaseDirectory);
    }

    // ══════════ 新版编辑器（Typedown） ══════════

    /// <summary>
    /// 把当前内容带到 Typedown 网页编辑器窗口（自上游 dv1.2.3-insider1.4 移植，上游 :419 语义）。
    /// 旧编辑器保留不动 —— 网页版出问题时仍有一条退路。
    /// </summary>
    private void OpenTypedown_Click(object? sender, RoutedEventArgs e)
    {
        // 空内容也允许打开：Typedown 自己就是空白文档起点
        Views.TypedownWindow.Show(EditorText, _filePath);
    }

    /// <summary>
    /// 把当前内容带到 Markdown 工作台（自上游 dv1.2.3-insider1.4 移植，上游 :423 语义）：
    /// 原生 TextBox 编辑 + Markdig/WebView2 预览，两条编辑路线并存。
    /// </summary>
    private void OpenStudio_Click(object? sender, RoutedEventArgs e)
    {
        Views.MarkdownStudioWindow.Show(EditorText, _filePath);
    }

    // ══════════ 草稿状态 ══════════

    private void RefreshDirty()
    {
        _dirty = !string.Equals(EditorText, _savedText, StringComparison.Ordinal);
        UpdateChrome();
        DocumentStateChanged?.Invoke();
    }

    private void MarkClean()
    {
        _savedText = EditorText;
        _dirty = false;
        UpdateChrome();
        DocumentStateChanged?.Invoke();
    }

    private void UpdateChrome()
    {
        if (FileStatusText is null) return;

        // 未保存时文件名前面带一个标记（照上游：未保存显示 * ，窗口标题也跟着变）
        var name = DocumentName;
        FileStatusText.Text = _dirty ? $"● {name}" : name;

        SplitViewItem.IsChecked = _viewMode == ViewMode.Split;
        EditViewItem.IsChecked = _viewMode == ViewMode.EditOnly;
        PreviewViewItem.IsChecked = _viewMode == ViewMode.PreviewOnly;
    }

    private void SetStatus(string text)
    {
        if (StatusText is not null) StatusText.Text = text;
    }

    private static string CountWords(string text)
    {
        var lines = text.Length == 0 ? 0 : text.Split('\n').Length;
        return $"{lines} 行 · {text.Length} 字";
    }

    /// <summary>状态行临时显示一句结果，2.5 秒后回到文件名。</summary>
    private void Flash(string message)
    {
        if (FileStatusText is null) return;

        FileStatusText.Text = message;

        _noticeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _noticeTimer.Stop();
        _noticeTimer.Tick -= NoticeTick;
        _noticeTimer.Tick += NoticeTick;
        _noticeTimer.Start();
    }

    private void NoticeTick(object? sender, EventArgs e)
    {
        _noticeTimer?.Stop();
        UpdateChrome();
    }

}
