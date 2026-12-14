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
/// SubmitPage 的**从 GitHub 一键读取**：导入入口、填充表单、导入报告与字段回填。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SubmitPage
{
    // ══════════ 从 GitHub 一键读取 ══════════
    private readonly Dictionary<string, string> _lastFilled = new();
    private string _lastDownloadUrls = "";
    private bool _importing;

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        if (_importing) return;

        ImportErrorBar.IsOpen = false;
        ImportOkBar.IsOpen = false;
        ImportReport.IsVisible = false;

        if ((RepoBox.Text ?? "").Trim().Length == 0)
        {
            ImportErrorBar.Message = "仓库地址为必填项，例如 github.com/owner/repo。";
            ImportErrorBar.IsOpen = true;
            return;
        }

        _importing = true;
        ImportButton.IsEnabled = false;
        ImportButton.Content = "正在读取";

        try
        {
            var result = await Services.GithubImport.FetchAsync(RepoBox.Text ?? "", PrereleaseBox.IsChecked == true, 12);
            ApplyImport(result);
        }
        catch (Services.GithubImportException exception)
        {
            ImportErrorBar.Message = exception.Kind switch
            {
                Services.GithubImportErrorKind.Invalid => "无法识别该仓库地址，需使用 github.com/owner/repo 形式。",
                Services.GithubImportErrorKind.NotFound => "未找到该仓库（可能为私有仓库或地址有误）。",
                Services.GithubImportErrorKind.RateLimit => "GitHub 接口调用次数已达上限（未登录时每小时 60 次，按网络出口共享），可稍后重试。",
                _ => "读取失败：" + exception.Message,
            };
            ImportErrorBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            ImportErrorBar.Message = "读取失败：" + exception.Message;
            ImportErrorBar.IsOpen = true;
        }
        finally
        {
            _importing = false;
            ImportButton.IsEnabled = true;
            ImportButton.Content = "读取";
        }
    }

    private void ApplyImport(Services.GithubImportResult result)
    {
        var repo = result.Repo;
        var release = result.Release;
        var overwrite = OverwriteBox.IsChecked == true;

        var filled = new List<string>();
        var kept = new List<string>();
        var warnings = new List<string>();

        void Put(string label, string current, string value, Action<string> assign)
        {
            var next = (value ?? "").Trim();
            if (next.Length == 0) return;
            var shown = (current ?? "").Trim();
            if (shown == next)
            {
                _lastFilled[label] = next;
                kept.Add(label);
                return;
            }
            var editedByUser = shown.Length > 0
                               && (!_lastFilled.TryGetValue(label, out var last) || last != shown);
            if (editedByUser && !overwrite)
            {
                kept.Add(label);
                return;
            }
            assign(next);
            _lastFilled[label] = next;
            filled.Add(label);
        }

        // ── 软件 ID：由仓库名生成，跟站内已有软件撞车就自动加序号 ──
        var takenIds = App.Content.Apps.Select(app => app.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suggestedId = Services.GithubImport.RepoToId(repo.Repo);
        if (suggestedId.Length > 0 && takenIds.Contains(suggestedId))
        {
            var suffix = 2;
            while (takenIds.Contains($"{suggestedId}-{suffix}") && suffix < 100) suffix++;
            var corrected = $"{suggestedId}-{suffix}";
            warnings.Add($"站内已存在 id 为 {suggestedId} 的软件，已自动改为 {corrected}。");
            suggestedId = corrected;
        }
        Put("软件 ID", IdBox.Text ?? "", suggestedId, text => IdBox.Text = text);
        if ((IdBox.Text ?? "").Trim().Length > 0 && takenIds.Contains((IdBox.Text ?? "").Trim()))
            warnings.Add($"站内已存在 id 为 {(IdBox.Text ?? "").Trim()} 的软件，直接提交会产生冲突，建议更换。");

        // ── 文本字段 ──
        Put("软件名称", NameBox.Text ?? "", repo.Repo, text => NameBox.Text = text);
        Put("一句话简介", TaglineBox.Text ?? "", Services.GithubImport.ToTagline(repo.Description), text => TaglineBox.Text = text);
        Put("详细介绍", DescBox.Text ?? "", repo.Description, text => DescBox.Text = text);
        Put("版本号", VersionBox.Text ?? "", release?.TagName ?? "", text => VersionBox.Text = text);
        Put("系统限制", SystemBox.Text ?? "", result.System, text => SystemBox.Text = text);

        // 适用系统：GuessSystem 的输出形如 "Windows / macOS / Linux"，按分隔符拆开自动勾上，
        // 省得用户导入完还得自己再点一遍；识别不出任何平台就保持不动（留给用户手选）。
        var detectedPlatforms = result.System
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (detectedPlatforms.Count > 0)
        {
            foreach (var box in PlatformChecks.Children.OfType<CheckBox>())
            {
                if (box.Content is string platformName && detectedPlatforms.Contains(platformName))
                    box.IsChecked = true;
            }
        }
        Put("官网地址", WebsiteBox.Text ?? "", repo.Homepage, text => WebsiteBox.Text = text);
        Put("GitHub 仓库", GithubBox.Text ?? "", repo.HtmlUrl, text => GithubBox.Text = text);
        if (repo.Homepage.Contains("apps.microsoft.com"))
            Put("应用商店地址", StoreBox.Text ?? "", repo.Homepage, text => StoreBox.Text = text);
        // 用的是预发布版：写一条提示条，详情页会在下载区上方提示
        if (result.Facts.UsedPrerelease && release is not null)
            Put("提示条", NoticeBox.Text ?? "", $"当前提交的为预发布版本（{release.TagName}），稳定版需等待正式发布。", text => NoticeBox.Text = text);

        // ── 图标：接口拿不到软件图标，先用仓库所有者的头像顶上 ──
        var icon = (IconBox.Text ?? "").Trim();
        if (repo.OwnerAvatar.Length > 0 && icon != repo.OwnerAvatar
            && (icon.Length == 0 || _lastFilled.GetValueOrDefault("图标") == icon || overwrite))
        {
            IconBox.Text = repo.OwnerAvatar;
            _lastFilled["图标"] = repo.OwnerAvatar;
            filled.Add("图标");
            warnings.Add($"GitHub 接口无法获取软件图标，暂以仓库所有者（{repo.Owner}）的头像替代，需更换为官方图标。");
        }
        else if (icon.Length > 0)
        {
            kept.Add("图标");
        }

        // ── 下载项 ──
        var currentUrls = string.Join("\n", _downloads.Select(item => item.Url.Trim()).Where(url => url.Length > 0));
        var downloadsEditedByUser = currentUrls.Length > 0 && currentUrls != _lastDownloadUrls;
        var hashByUrl = new Dictionary<string, string>();
        foreach (var item in _downloads)
        {
            var url = item.Url.Trim();
            if (url.Length > 0 && item.Hash.Trim().Length > 0 && !hashByUrl.ContainsKey(url))
                hashByUrl[url] = item.Hash.Trim();
        }

        if (result.Downloads.Count > 0)
        {
            if (downloadsEditedByUser && !overwrite)
            {
                kept.Add("下载项");
                warnings.Add("下载项检测为手动填写，已保留原内容；如需使用读取到的链接，需勾选「覆盖已填写的内容」后重新读取。");
            }
            else
            {
                SetDownloads(result.Downloads.Select(item => (
                    Platform: item.Platform,
                    Note: item.Note,
                    Size: item.Size,
                    Url: item.Url,
                    Hash: hashByUrl.GetValueOrDefault(item.Url.Trim(), "")
                )).ToList());
                filled.Add($"下载项（{result.Downloads.Count}）");
            }
        }
        else if (!result.Facts.ReleaseFailed)
        {
            var url = release?.HtmlUrl ?? (repo.HtmlUrl + "/releases/latest");
            if (downloadsEditedByUser && !overwrite)
            {
                kept.Add("下载项");
            }
            else
            {
                SetDownloads(new List<(string, string, string, string, string)>
                {
                    ("最新版（网页）", "仓库无可直接下载的安装包，打开后为 Release 页面", "网页", url, ""),
                });
                filled.Add("下载项");
            }
        }

        // ── 需注意的地方 ──
        if (result.Facts.ReleaseFailed) warnings.Add("无法读取该仓库的版本信息（接口限流或网络异常），已填入仓库信息，版本号与安装包需手动补充。");
        if (result.Facts.NoRelease) warnings.Add("该仓库尚未发布任何 Release，版本号与安装包需手动填写。");
        if (result.Facts.NoAsset) warnings.Add("该 Release 中没有可下载的安装包（可能仅含源码包），需手动填写下载直链。");
        if (result.Facts.AssetSkipped > 0) warnings.Add($"已自动跳过 {result.Facts.AssetSkipped} 个非安装包文件（校验文件、调试符号、源码包等）。");
        if (result.Facts.Truncated) warnings.Add($"安装包数量较多，仅填入前 {result.Downloads.Count} 个。");
        if (result.Facts.UsedPrerelease && release is not null) warnings.Add($"当前使用预发布版本 {release.TagName}。");
        if (result.Facts.NewerPrereleaseTag.Length > 0) warnings.Add($"存在更新的预发布版 {result.Facts.NewerPrereleaseTag}。如需获取，需勾选「优先取最新预发布版」后重新读取。");
        if (repo.Archived) warnings.Add("该仓库已归档（不再维护），建议确认是否仍需收录。");

        // 地址栏统一成规范写法，方便核对
        RepoBox.Text = repo.HtmlUrl;

        var summary = $"已读取 {repo.FullName}：最新版本 {(release?.TagName.Length > 0 ? release.TagName : "—")}，"
                      + $"共 {result.Downloads.Count} 个安装包（来源：{result.Via}）"
                      + (repo.License.Length > 0 ? $"，许可证 {repo.License}" : "");
        ImportOkBar.Message = summary;
        ImportOkBar.IsOpen = true;

        BuildImportReport(filled, kept, warnings);
    }

    private void BuildImportReport(List<string> filled, List<string> kept, List<string> warnings)
    {
        ImportReportHost.Children.Clear();
        if (filled.Count == 0 && kept.Count == 0 && warnings.Count == 0)
        {
            ImportReport.IsVisible = false;
            return;
        }

        void Line(string label, string value, IBrush? color = null)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = label, FontSize = 13, Opacity = 0.65 });
            var text = new TextBlock { Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 0, 0) };   // 原版 ColumnSpacing=10
            if (color is not null) text.Foreground = color;
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            ImportReportHost.Children.Add(row);
        }

        if (filled.Count > 0) Line("已填", string.Join("、", filled));
        if (kept.Count > 0) Line("已保留", string.Join("、", kept));
        if (warnings.Count > 0)
        {
            Line("需注意", string.Join("\n", warnings.Select(text => "· " + text)),
                Res("SystemFillColorCautionBrush"));
        }
        ImportReport.IsVisible = true;
    }
}
