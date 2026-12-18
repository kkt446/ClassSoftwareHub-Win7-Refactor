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
/// SubmitPage 的**本机草稿**：保存、读取、清除、恢复草稿以及文本框收集。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SubmitPage
{
    // ══════════ 本机草稿（提交失败后不丢内容） ══════════
    private static void SaveDraft(Dictionary<string, object?> payload)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Core.AppPaths.DataDir);
            System.IO.File.WriteAllText(DraftFile, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 写不进去就算了 */ }
    }

    private static Dictionary<string, object?>? LoadDraft()
    {
        try
        {
            if (!System.IO.File.Exists(DraftFile)) return null;
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(System.IO.File.ReadAllText(DraftFile));
        }
        catch { return null; }
    }

    private static void ClearDraft()
    {
        try { if (System.IO.File.Exists(DraftFile)) System.IO.File.Delete(DraftFile); }
        catch { /* 忽略 */ }
    }

    private void RefreshDraftButton()
        => RestoreDraftButton.IsVisible = LoadDraft() is not null;

    private void RestoreDraft_Click(object? sender, RoutedEventArgs e)
    {
        var draft = LoadDraft();
        if (draft is null) { RefreshDraftButton(); return; }

        string Text(string key) => draft.TryGetValue(key, out var value) && value is not null ? value.ToString() ?? "" : "";

        IdBox.Text = Text("id");
        NameBox.Text = Text("name");
        IconBox.Text = Text("icon");
        TaglineBox.Text = Text("tagline");
        DescBox.Text = Text("description");
        ContactBox.Text = Text("_联系方式");
        VersionBox.Text = Text("version");
        SizeBox.Text = Text("size");
        SystemBox.Text = Text("system");

        // 适用系统：草稿里存的是 platforms 数组。老草稿没有这个字段 → 保持全不勾，
        // 与「没填过」等价（用户恢复草稿后会看到全是空的，得自己补勾）。
        if (draft.TryGetValue("platforms", out var platsValue) && platsValue is JsonElement plats
            && plats.ValueKind == JsonValueKind.Array)
        {
            var keys = plats.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString() ?? "")
                .ToHashSet();

            foreach (var box in PlatformChecks.Children.OfType<CheckBox>())
                box.IsChecked = keys.Contains(box.Tag as string ?? "");
        }

        WebsiteBox.Text = Text("website");
        GithubBox.Text = Text("github");
        NoticeBox.Text = Text("notice");
        StoreBox.Text = Text("store");
        SortBox.Text = Text("sort");

        var categoryKey = Text("category");
        for (var i = 0; i < CategoryCombo.Items.Count; i++)
            if (CategoryCombo.Items[i] is ComboBoxItem item && (item.Tag as string) == categoryKey)
                CategoryCombo.SelectedIndex = i;

        // 下载项整段重建
        _downloads.Clear();
        _cards.Clear();
        _titles.Clear();
        DownloadsHost.Children.Clear();

        if (draft.TryGetValue("downloads", out var value) && value is JsonElement downloads && downloads.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in downloads.EnumerateArray())
            {
                AddDownload();
                var item = _downloads[^1];
                item.Platform = JsonText(element, "platform");
                item.Size = JsonText(element, "size");
                item.Note = JsonText(element, "note");
                item.Url = JsonText(element, "url");
                item.Hash = JsonText(element, "hash");
                FillCard(_cards[^1], item);
            }
        }
        if (_downloads.Count == 0) AddDownload();

        FallbackPanel.IsVisible = false;
        _pending = null;
        ShowResult(true, "已恢复", "上次未提交成功的内容已填回表单，检查后可再次提交。");
    }

    private static string JsonText(JsonElement element, string key)
        => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    /// <summary>
    /// 把下载项的值写回界面（恢复草稿用）。
    /// ⚠️ 原版在 StackPanel 的直接子项 / Grid 行里找 TextBox；Avalonia 里每个字段是「标签 + TextBox」的
    ///    竖排 StackPanel，所以改成沿可视子树**按顺序**收集 TextBox（顺序与字段声明一致）。
    /// </summary>
    private static void FillCard(Border card, DownloadDraft draft)
    {
        if (card.Child is not Visual root) return;
        var values = new[] { draft.Platform, draft.Size, draft.Note, draft.Url, draft.Hash };
        var boxes = CollectTextBoxes(root).ToList();
        for (var i = 0; i < boxes.Count && i < values.Length; i++) boxes[i].Text = values[i];

        // 本站上传回填的 `oss://` 键是服务端生成的，锁住别让人改坏（第 4 个框是「下载直链」）
        if (boxes.Count > 3)
            boxes[3].IsReadOnly = draft.Url.Trim().StartsWith("oss://", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<TextBox> CollectTextBoxes(Visual visual)
    {
        if (visual is TextBox box)
        {
            yield return box;
            yield break;
        }
        foreach (var child in visual.GetVisualChildren())
            foreach (var item in CollectTextBoxes(child))
                yield return item;
    }
}
