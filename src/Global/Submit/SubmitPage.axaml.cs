using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 提交软件（原生版，不再用 WebView2）。
/// 提交流程跟网页版一致：POST 到自建 Worker（带服务端令牌）→ 仓库 submissions/ 草稿 → 审核 Issue → 合并上架。
/// 入口按顺序回退、记住上次成功的入口（<see cref="Services.SubmitEndpoint"/>，与 OSS 直传签名共用一份）；
/// 连不上时内容存本机，可重试 / 下载 JSON / 复制 / 去 GitHub 提 PR。
/// 软件包与图标支持**直传站点 OSS**（<see cref="Services.OssUpload"/>，与网页版同一套协议）。
/// </summary>
public sealed partial class SubmitPage : PageBase
{
    /// <summary>站点仓库的 submissions 目录（兜底走 GitHub 新建文件页）。</summary>
    private const string RepoNewFileUrl = "https://github.com/c1201y/ClassSoftwareHub/new/main/submissions";
    /// <summary>合法校验值位数：32=MD5 / 40=SHA-1 / 56=SHA-224 / 64=SHA-256 / 96=SHA-384 / 128=SHA-512</summary>
    private static readonly int[] HashLengths = { 32, 40, 56, 64, 96, 128 };

    private static readonly HttpClient Http = Core.OfficialApi.Create();

    private static string DraftFile => System.IO.Path.Combine(Core.AppPaths.DataDir, "submit-draft.json");

    private sealed class DownloadDraft
    {
        public string Platform = "";
        public string Size = "";
        public string Note = "";
        public string Url = "";
        public string Hash = "";

        /// <summary>用户在「下载方式」里显式选的 kind；空串＝自动识别，提交时不写这个字段。
        /// （2026-10-18 自上游 1.2.0 移植）</summary>
        public string Kind = "";
    }

    /// <summary>
    /// 「下载方式」下拉的选项 —— 与网页端提交页 SubmitPage.vue 的 downloadKindItems **同一套**，
    /// 顺序也一样：第 0 项是「自动识别」（不写 kind，交给详情页按链接推断），其余对应
    /// Data/DownloadLinkKind.cs 里的 DownloadKind。
    /// ⛔ 两边选项必须一致，否则同一份提交数据在网页端与桌面端会长得不一样。
    /// </summary>
    private static readonly (string Label, string Kind)[] DownloadKinds =
    {
        ("自动识别（按链接判断）", ""),
        ("官网直链 / 直接下载", "file"),
        ("网页跳转", "netdisk"),
        ("应用商店", "store"),
    };

    /// <summary>
    /// 一稿最多几条下载项 —— 与网页端 <c>SubmitPage.vue</c> 的 <c>MAX_DOWNLOADS = 5</c> 一致。
    /// 这是提交数据的约定（服务端与审核都按这个口径），桌面端不能比网页端更宽松。
    /// </summary>
    private const int MaxDownloads = 5;

    /// <summary>kind 值 → 下拉索引；空串（自动）返回 -1，让占位文案显示出来（与网页端一致）。</summary>
    private static int KindIndexOf(string kind)
    {
        if (kind.Length == 0) return -1;
        for (var i = 1; i < DownloadKinds.Length; i++)
            if (DownloadKinds[i].Kind == kind) return i;
        return -1;
    }

    private readonly List<DownloadDraft> _downloads = new();
    private readonly List<Border> _cards = new();
    private readonly List<TextBlock> _titles = new();
    private bool _busy;
    /// <summary>连不上时留存的那份 payload（兜底面板用）。</summary>
    private Dictionary<string, object?>? _pending;

    public SubmitPage()
    {
        InitializeComponent();

        foreach (var category in App.Content.Categories)
            CategoryCombo.Items.Add(new ComboBoxItem { Content = category.Name, Tag = category.Key });
        CategoryCombo.SelectedIndex = -1;

        BuildPlatformChecks();
        AddDownload();
        RefreshDraftButton();
    }

    /// <summary>内容还没同步下来时用的平台兜底清单（与 软件数据/platforms.json 顶层 key/顺序一致）。</summary>
    private static readonly (string Key, string Name)[] DefaultPlatforms =
    {
        ("windows", "Windows"),
        ("macos", "macOS"),
        ("linux", "Linux"),
        ("android", "Android"),
        ("ios", "iOS"),
        ("web", "网页版"),
    };

    /// <summary>
    /// 适用系统复选框：平台清单取自 <see cref="Core.ContentStore.Platforms"/>（= 软件数据/platforms.json）。
    /// 数据到位后以文件为准 —— 文件里新增平台会自动多出一个框，不用改这里。
    /// </summary>
    private void BuildPlatformChecks()
    {
        var platforms = App.Content.Platforms.Count > 0
            ? App.Content.Platforms.Select(p => (p.Key, p.Name)).ToList()
            : DefaultPlatforms.Select(p => (p.Key, p.Name)).ToList();

        PlatformChecks.Children.Clear();
        foreach (var (key, name) in platforms)
            PlatformChecks.Children.Add(new CheckBox { Content = name, Tag = key, MinWidth = 0 });
    }

    /// <summary>当前勾选的平台 key（保持复选框顺序，便于和网页端产出一致）。</summary>
    private List<string> SelectedPlatforms()
        => PlatformChecks.Children
            .OfType<CheckBox>()
            .Where(c => c.IsChecked == true)
            .Select(c => c.Tag as string ?? "")
            .Where(k => k.Length > 0)
            .ToList();


    /// <summary>
    /// 生成一个字段（标签 + 输入框 + 可选说明）。
    /// ⚠️ 原版用 WinUI TextBox 的 Header / PlaceholderText / Description 三个属性；
    ///    Avalonia 的 TextBox 都没有（占位文字叫 Watermark）→ 改成竖排 StackPanel 结构，
    ///    标签在上、输入框居中、说明在下，外观与 WinUI 一致。
    /// </summary>
    private Control Field(string header, string placeholder, string? description, Action<string>? onText)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock { Text = header, FontSize = 12.5, Opacity = 0.8 });

        var box = new TextBox { Watermark = placeholder };
        if (onText is not null) box.TextChanged += (_, _) => onText(box.Text ?? "");
        stack.Children.Add(box);

        if (!string.IsNullOrEmpty(description))
            stack.Children.Add(new TextBlock { Text = description, FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });

        return stack;
    }

    private IBrush Res(string key) => Services.ThemeBrush.Get(this, key);

    // ══════════ 上传到本站（OSS 直传，与网页版同一套协议） ══════════
    //
    // 链路：向 /api/oss-sign 要一条一次性预签名 PUT 地址 → 客户端直传 OSS（进度就是这一步的）
    //       → 回填对象键。软件包落 upload/ 前缀、下载时走票据闸门；图标落 icon/ 前缀、公开只读。
    // 为什么要它：投稿人不必自己准备网盘或 GitHub Releases，站点代管文件本体。

    /// <summary>图标：选本地图片 → 本地压到 128 px → 上传 → 回填公开只读地址。</summary>
    private async void IconUpload_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await PickFileAsync("选择图标图片",
            new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico" });
        if (picked is null) return;

        long size = 0;
        try { size = new FileInfo(picked).Length; } catch { /* 拿不到大小就照常往下走 */ }
        if (size > Services.OssUpload.IconInputMaxBytes)
        {
            IconUploadHint.IsVisible = true;
            IconUploadHint.Text = $"这张图有 {HumanSize(size)}，请换一张小一些的"
                                  + $"（上限 {HumanSize(Services.OssUpload.IconInputMaxBytes)}）。";
            return;
        }

        // 缩不了（不是图片 / 编解码器不认 / 压完更大）就用原文件 —— 压缩只是优化，不是门槛
        var shrunken = await Services.IconResize.ShrinkToTempAsync(picked);
        try
        {
            await UploadToSiteAsync(shrunken ?? picked, Services.OssPurpose.Icon,
                IconUploadButton, null, IconUploadHint, url => IconBox.Text = url);
        }
        finally
        {
            if (shrunken is not null)
            {
                try { File.Delete(shrunken); } catch { /* 删不掉就留给系统清临时目录 */ }
            }
        }
    }

    /// <summary>把文件传到站点 OSS，并把进度、结果、失败原因都写到给定的控件上。</summary>
    private async Task UploadToSiteAsync(
        string filePath,
        Services.OssPurpose purpose,
        Button button,
        ProgressBar? bar,
        TextBlock hint,
        Action<string> onDone)
    {
        button.IsEnabled = false;
        if (bar is not null)
        {
            bar.Value = 0;
            bar.IsVisible = true;
        }
        hint.IsVisible = true;
        hint.Text = "正在上传…";

        try
        {
            var progress = new Progress<Services.UploadProgress>(p =>
            {
                if (bar is not null) bar.Value = p.Fraction;
                hint.Text = $"正在上传 {HumanSize(p.Sent)} / {HumanSize(p.Total)}（{p.Fraction * 100:0}%）";
            });

            var result = await Services.OssUpload.UploadAsync(filePath, purpose, progress);
            onDone(result.Url);
            hint.Text = result.OrphanMinutes > 0
                ? $"已上传，请在 {result.OrphanMinutes} 分钟内完成提交，否则会被自动清理。"
                : "已上传。";
        }
        catch (Services.OssUploadException ex)
        {
            hint.Text = DescribeUploadError(ex);
        }
        catch (Exception ex)
        {
            hint.Text = "上传失败：" + ex.Message;
        }
        finally
        {
            if (bar is not null) bar.IsVisible = false;
            button.IsEnabled = true;
        }
    }

    /// <summary>上传失败的本地化说法（服务端的英文/XML 原始报错不适合直接甩给用户）。</summary>
    private static string DescribeUploadError(Services.OssUploadException ex) => ex.Code switch
    {
        Services.OssUploadErrorCode.TooLarge =>
            $"文件超过上限（{HumanSize(Services.OssUpload.MaxBytes)}），请改填官网或 GitHub Releases 直链。",
        Services.OssUploadErrorCode.SignFailed => "站点没有接受这次上传：" + ex.Message,
        Services.OssUploadErrorCode.Unreachable => "连不上提交服务，请检查网络后重试。",
        Services.OssUploadErrorCode.Network => "传输中断，请检查网络后重试。",
        Services.OssUploadErrorCode.Aborted => "已取消上传。",
        _ => "站点拒绝了这次上传：" + ex.Message,
    };

    private static string HumanSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1073741824.0:0.##} GB",
        >= 1L << 20 => $"{bytes / 1048576.0:0.#} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0.#} KB",
        _ => bytes + " B",
    };

    /// <summary>弹系统选文件框（要跟当前窗口关联起来）。</summary>
    private async Task<string?> PickFileAsync(string title, IReadOnlyList<string> patterns)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;

        var filter = patterns.Count == 1 && patterns[0] == "*"
            ? new List<FilePickerFileType> { FilePickerFileTypes.All }
            : new List<FilePickerFileType>
            {
                new FilePickerFileType("文件") { Patterns = patterns },
            };

        // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选文件会静默失败）
        var r = await FilePickerCompat.PickFilesAsync(top, title, allowMultiple: false, filter);
        if (r.Error is not null)
        {
            ImportErrorBar.IsOpen = true;
            ImportErrorBar.Message = r.Error;
            return null;
        }
        return r.Files.Count > 0 ? r.Files[0] : null;
    }


    /// <summary>整段重建下载项（一键读取 / 恢复草稿都用它）。</summary>
    private void SetDownloads(List<(string Platform, string Note, string Size, string Url, string Hash)> items)
    {
        _downloads.Clear();
        _cards.Clear();
        _titles.Clear();
        DownloadsHost.Children.Clear();

        foreach (var item in items)
        {
            AddDownload();
            var draft = _downloads[^1];
            draft.Platform = item.Platform;
            draft.Note = item.Note;
            draft.Size = item.Size;
            draft.Url = item.Url;
            draft.Hash = item.Hash;
            FillCard(_cards[^1], draft);
        }
        if (_downloads.Count == 0) AddDownload();
        _lastDownloadUrls = string.Join("\n", _downloads.Select(item => item.Url.Trim()));
    }

    // ══════════ 组装 payload ══════════
    private static string NormalizeHash(string raw)
    {
        var text = (raw ?? "").Trim();
        text = Regex.Replace(text, @"^(md5|sha-?1|sha-?224|sha-?256|sha-?384|sha-?512)\s*[:=]?\s*", "",
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "^0x", "", RegexOptions.IgnoreCase);
        return Regex.Replace(text, @"[\s:]", "");
    }

    private static bool IsHashLike(string value)
        => Regex.IsMatch(value, "^[0-9a-fA-F]+$") && HashLengths.Contains(value.Length);


    // ══════════ 兜底：下载 / 复制 / 去 GitHub ══════════
    private static (string Name, string Text)? BuildSubmissionFile(Dictionary<string, object?>? data)
    {
        if (data is null) return null;
        var id = data.TryGetValue("id", out var value) ? value?.ToString() ?? "submission" : "submission";
        if (id.Trim().Length == 0) id = "submission";
        id = id.Trim();

        var now = DateTime.Now;
        var time = now.ToString("yyyy-MM-dd HH:mm:ss");
        var body = new Dictionary<string, object?>(data)
        {
            ["_提交时间"] = time,
            ["_原始ID冲突"] = App.Content.Apps.Any(app => app.Id == id) ? true : null,
        };

        var fileName = $"{id}-{now:yyyyMMdd-HHmmss}.json";
        return (fileName, JsonSerializer.Serialize(body, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// 保存提交文件。
    /// ⚠️ 原版是 WinRT 的 FileSavePicker + WinRT.Interop.InitializeWithWindow；
    ///    Avalonia 一律走 <c>TopLevel.StorageProvider.SaveFilePickerAsync</c>（无需窗口句柄初始化）。
    /// </summary>
    private async void DownloadSubmission_Click(object? sender, RoutedEventArgs e)
    {
        var file = BuildSubmissionFile(_pending ?? LoadDraft());
        if (file is null) { Toast.Text = "无可导出的内容"; return; }
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) { Toast.Text = "保存失败：找不到窗口"; return; }

            var target = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = file.Value.Name,
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new FilePickerFileType("JSON") { Patterns = new List<string> { "*.json" } },
                },
            });
            if (target is null) return;

            await using (var stream = await target.OpenWriteAsync())
            await using (var writer = new System.IO.StreamWriter(stream, new UTF8Encoding(false)))
            {
                await writer.WriteAsync(file.Value.Text);
            }
            Toast.Text = "提交文件已保存：" + (target.TryGetLocalPath() ?? target.Name);
        }
        catch (Exception ex)
        {
            Toast.Text = "保存失败：" + ex.Message;
        }
    }

    private async void CopySubmission_Click(object? sender, RoutedEventArgs e)
    {
        var file = BuildSubmissionFile(_pending ?? LoadDraft());
        if (file is null) { Toast.Text = "无可复制的内容"; return; }
        try
        {
            // ⚠️ WinRT DataPackage + Clipboard.SetContent → Avalonia TopLevel.Clipboard.SetTextAsync。
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) { Toast.Text = "复制失败：剪贴板不可用"; return; }
            await clipboard.SetTextAsync(file.Value.Text);
            Toast.Text = "已复制提交 JSON";
        }
        catch (Exception ex)
        {
            Toast.Text = "复制失败：" + ex.Message;
        }
    }

    private async void OpenGithubSubmit_Click(object? sender, RoutedEventArgs e)
    {
        var file = BuildSubmissionFile(_pending ?? LoadDraft());
        var url = file is null
            ? RepoNewFileUrl
            : $"{RepoNewFileUrl}?filename={Uri.EscapeDataString(file.Value.Name)}";
        try
        {
            // ⚠️ WinRT Launcher.LaunchUriAsync → Avalonia TopLevel.Launcher.LaunchUriAsync。
            var top = TopLevel.GetTopLevel(this);
            if (top is not null) await top.Launcher.LaunchUriAsync(new Uri(url));
        }
        catch (Exception ex) { Toast.Text = "无法打开浏览器：" + ex.Message; }
    }
}
