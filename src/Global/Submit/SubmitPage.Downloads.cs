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
/// SubmitPage 的**下载项编辑**：添加/删除下载项、平台勾选、重编号与按钮状态。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SubmitPage
{
    // ══════════ 下载项 ══════════
    private void AddDownload_Click(object? sender, RoutedEventArgs e) => AddDownload();

    private void AddDownload()
    {
        // 与网页端 MAX_DOWNLOADS（= 5）同一口径：这是提交数据的约定，超限的投稿服务端不收
        if (_downloads.Count >= MaxDownloads) return;

        var draft = new DownloadDraft();
        _downloads.Add(draft);

        var stack = new StackPanel { Spacing = 12 };

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var remove = new Button { Content = "删除", Padding = new Thickness(10, 0, 10, 0), FontSize = 13 };
        remove.Click += (_, _) => RemoveDownload(draft);
        Grid.SetColumn(remove, 1);
        // 原版 Grid.ColumnSpacing=10 → 第 1 列加 10 左 Margin
        remove.Margin = new Thickness(10, 0, 0, 0);
        head.Children.Add(title);
        head.Children.Add(remove);
        stack.Children.Add(head);

        stack.Children.Add(Field("平台（如 Windows x64 安装版）", "Windows x64 安装版", null, value => draft.Platform = value));

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(Field("体积", "如 1.6 MB", null, value => draft.Size = value));
        var note = Field("备注", "如 便携版 / 需要管理员权限", null, value => draft.Note = value);
        Grid.SetColumn(note, 1);
        note.Margin = new Thickness(14, 0, 0, 0);   // 原版 Grid.ColumnSpacing=14
        row.Children.Add(note);
        stack.Children.Add(row);

        // 直链一行：输入框占满，上传按钮贴在它右侧（排法照「从 GitHub 读取」那一行）。
        // ⚠️ 2026-10-10（对齐上游 dv1.1.1）：上传走站点 OSS 直传，投稿人不必自己准备网盘。
        var urlLabel = new TextBlock { Text = "下载直链 *", FontSize = 12.5, Opacity = 0.8 };
        var urlBox = new TextBox { Watermark = "https://…/setup.exe" };
        urlBox.TextChanged += (_, _) => draft.Url = urlBox.Text ?? "";

        var urlBar = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 1,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        // 说明行是这一行的独立兄弟（不塞进输入框的说明位），否则按钮的底边对齐会被顶下去
        var urlHint = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            Text = "没有自己的网盘就点右侧按钮，把文件传到本站存储；上传成功后这行会锁住。",
        };

        // 下载方式（对应网页端提交页同一个下拉；2026-10-18 自上游 1.2.0 移植）：
        // 决定详情页那颗按钮写「下载」还是「前往网盘 / 前往官网 / 打开商店」。
        // 默认 -1 ＝不选 ＝自动识别，提交时不写 kind 字段。
        // ⚠️ 在这里就建好（比直链那一行早），是因为上传成功后要立刻把它拨到「文件直链」。
        var kindCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "自动识别（按链接判断）",
        };
        foreach (var (label, _) in DownloadKinds)
            kindCombo.Items.Add(new ComboBoxItem { Content = label });
        kindCombo.SelectedIndex = KindIndexOf(draft.Kind);
        kindCombo.SelectionChanged += (_, _) =>
        {
            var i = kindCombo.SelectedIndex;
            draft.Kind = i >= 0 && i < DownloadKinds.Length ? DownloadKinds[i].Kind : "";
        };

        // ⚠️ Avalonia 11.2 的 Grid 没有 ColumnSpacing → 靠按钮左 Margin 拉开 10
        var urlGrid = new Grid();
        urlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var uploadButton = new Button { Content = "上传", MinWidth = 90, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 0, 0) };
        Grid.SetColumn(uploadButton, 1);
        uploadButton.Click += async (_, _) =>
        {
            var picked = await PickFileAsync("选择要上传到本站的文件", new[] { "*" });
            if (picked is null) return;

            await UploadToSiteAsync(picked, Services.OssPurpose.File, uploadButton, urlBar, urlHint, url =>
            {
                draft.Url = url;
                urlBox.Text = url;
                // 键是服务端生成的，手改一个字符就失效 ⇒ 锁住（跟网页版一样）
                urlBox.IsReadOnly = true;
                // 必须显式标「文件直链」：`oss://` 键推断不出类型，停在「自动识别」会被
                //    当成网页跳转，详情页点一下就把人带走。
                //    网页端同一处也是这么做的（SubmitPage.vue：kindIndex = 1）。
                draft.Kind = "file";
                kindCombo.SelectedIndex = 1;
            });
        };
        urlGrid.Children.Add(urlBox);
        urlGrid.Children.Add(uploadButton);

        var urlBlock = new StackPanel { Spacing = 4 };
        urlBlock.Children.Add(urlLabel);
        urlBlock.Children.Add(urlGrid);
        urlBlock.Children.Add(urlBar);
        urlBlock.Children.Add(urlHint);
        stack.Children.Add(urlBlock);

        stack.Children.Add(Field("校验值（选填，用于防篡改）", "纯十六进制，算法按位数自动识别", null, value => draft.Hash = value));

        var kindLabel = new TextBlock { Text = "下载方式（选填）", FontSize = 12.5, Opacity = 0.8 };
        var kindHint = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            Text = "不确定就保持「自动识别」：详情页会按链接判断该直接下载、前往官网还是打开商店。",
        };

        var kindBlock = new StackPanel { Spacing = 4 };
        kindBlock.Children.Add(kindLabel);
        kindBlock.Children.Add(kindCombo);
        kindBlock.Children.Add(kindHint);
        stack.Children.Add(kindBlock);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            BorderThickness = new Thickness(1),
            BorderBrush = Res("CardStrokeColorDefaultBrush"),
            Background = Res("CardBackgroundFillColorDefaultBrush"),
            Child = stack,
        };

        _cards.Add(card);
        _titles.Add(title);
        DownloadsHost.Children.Add(card);
        RenumberDownloads();
        SyncAddButton();
    }

    private void RemoveDownload(DownloadDraft draft)
    {
        if (_downloads.Count <= 1) return;   // 至少留一项（跟网页版一致）
        var index = _downloads.IndexOf(draft);
        if (index < 0) return;
        _downloads.RemoveAt(index);
        DownloadsHost.Children.Remove(_cards[index]);
        _cards.RemoveAt(index);
        _titles.RemoveAt(index);
        RenumberDownloads();
        SyncAddButton();
    }

    private void RenumberDownloads()
    {
        for (var i = 0; i < _titles.Count; i++) _titles[i].Text = $"下载项 {i + 1}";
    }

    /// <summary>下载项到上限就把「添加」按钮灰掉（跟网页端同一表现，别让人点了没反应）。</summary>
    private void SyncAddButton() => AddDownloadButton.IsEnabled = _downloads.Count < MaxDownloads;
}
