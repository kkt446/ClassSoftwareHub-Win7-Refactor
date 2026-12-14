using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Media;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui;

/// <summary>
/// ControlPanel 的**台账管理与设置导入导出**：管理模式、全选、删除选中、确认倒计时、设置 JSON 导入导出。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class ControlPanel
{
        // ---- 管理模式：管理 / 全选 / 删除选中 / 完成 ----

    void OnManageClick(object? sender, RoutedEventArgs e)
    {
        SetManageMode(true);
    }

    void OnManageDoneClick(object? sender, RoutedEventArgs e)
    {
        SetManageMode(false);
    }

    void SetManageMode(bool on)
    {
        manageMode = on;
        if (!on)
        {
            // 退出管理态时清掉勾选，避免下次进来还留着上次的选中项
            foreach (var row in AllRows()) row.IsPicked = false;
            DisarmDelete();
        }
        SelectAllCheck.IsChecked = false;
        SelectAllCheck.IsVisible = on;
        ManageTitle.Text = on ? "勾选课件" : "课件库";
        ManageButton.IsVisible = !on;
        ManageDoneButton.IsVisible = on;
        DeleteButton.IsVisible = on;
        foreach (var row in AllRows()) row.ManageMode = on;
        UpdateDeleteButton();
    }

    IEnumerable<PanelRow> AllRows()
    {
        foreach (var group in groups)
        {
            if (group.Rows == null) continue;
            foreach (var row in group.Rows) if (row != null) yield return row;
        }
    }

    List<PanelRow> PickedRows()
    {
        var list = new List<PanelRow>();
        foreach (var row in AllRows()) if (row.IsPicked) list.Add(row);
        return list;
    }

    void UpdateDeleteButton()
    {
        int n = PickedRows().Count;
        DeleteButton.IsEnabled = n > 0;
        DeleteButton.Content = deleteArmed ? "确认删除 " + n + " 份" : "删除选中";
    }

    void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        bool want = SelectAllCheck.IsChecked == true;
        foreach (var row in AllRows()) row.IsPicked = want;
        UpdateDeleteButton();
    }

    void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        var picked = PickedRows();
        if (picked.Count == 0) return;

        // 两步确认：第一次点变成「确认删除 N 份」，十秒内不点就自己复位，免得手滑。
        if (!deleteArmed)
        {
            deleteArmed = true;
            UpdateDeleteButton();
            ShowHint("再点一次「确认删除」就真删了，删的是台账记录，课件文件不动");
            if (deleteArmTimer == null)
            {
                deleteArmTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                deleteArmTimer.Tick += (_, __) => DisarmDelete();
            }
            deleteArmTimer.Stop();
            deleteArmTimer.Start();
            return;
        }

        var keys = new List<string>();
        foreach (var row in picked)
        {
            string path = row.Item?.FilePath ?? "";
            if (path.Length > 0) keys.Add(path);
        }
        int removed = 0;
        try
        {
            removed = ledger.RemoveMany(keys);
        }
        catch (Exception ex)
        {
            Log("panel delete failed: " + ex.Message);
            ShowHint("删除失败：" + ex.Message);
            DisarmDelete();
            return;
        }
        DisarmDelete();
        SetManageMode(false);
        Rebuild();
        ClearSelection();
        UpdateStatus(0);
        ShowHint("已删除 " + removed + " 条记录");
    }

    void DisarmDelete()
    {
        deleteArmed = false;
        if (deleteArmTimer != null) deleteArmTimer.Stop();
        UpdateDeleteButton();
    }

    // ---- 配置导入 / 导出（只含设置，不含台账） ----

    async void OnExportSettingsClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string json = SettingsTransfer.ToJson(settings);
            if (string.IsNullOrEmpty(json))
            {
                ShowHint("设置导出失败：序列化结果为空");
                return;
            }
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider == null)
            {
                // 2026-12-08：文件对话框拿不到时不再「点了没反应」。
                // 退回固定目录（设置目录）落一份，并把完整路径写到提示行 ——
                // 老师至少能拿到文件，而不是以为按钮坏了。
                // 用户报「设置页按钮大多不生效」，导出/导入两个按钮正是这种情况。
                Log("export: top=" + (top is null ? "null" : top.GetType().Name) + " provider=null");
                var fallback = SettingsTransfer.SuggestedFileName(DateTime.Now);
                // DataFolder 由服务在启动时写进来（台账目录）；万一还没写，退回用户目录下的固定位置。
                var dir2 = string.IsNullOrWhiteSpace(settings.DataFolder)
                    ? System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "ClassSoftwareHub", "slidesync")
                    : settings.DataFolder;
                var path2 = System.IO.Path.Combine(dir2, fallback);
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path2)!);
                    File.WriteAllText(path2, json, new UTF8Encoding(false));
                    ShowHint("文件对话框不可用，已导出到 " + path2);
                }
                catch (Exception ex2)
                {
                    ShowHint("导出失败：" + ex2.Message);
                }
                return;
            }
            var file = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "导出课件续页设置",
                SuggestedFileName = SettingsTransfer.SuggestedFileName(DateTime.Now),
                DefaultExtension = "json",
                FileTypeChoices = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType("JSON 文件") { Patterns = new[] { "*.json" } },
                },
            });
            string? path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            File.WriteAllText(path, json, new UTF8Encoding(false));
            ShowHint("设置已导出到 " + path);
        }
        catch (Exception ex)
        {
            Log("panel export settings failed: " + ex.Message);
            ShowHint("导出失败：" + ex.Message);
        }
    }

    async void OnImportSettingsClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider == null)
            {
                ShowHint("导入失败：拿不到文件对话框");
                return;
            }
            var files = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "导入课件续页设置",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType("JSON 文件") { Patterns = new[] { "*.json" } },
                },
            });
            if (files == null || files.Count == 0) return;
            string? path = files[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            string text = File.ReadAllText(path, new UTF8Encoding(false));
            string? error = SettingsTransfer.Apply(settings, text);
            if (!string.IsNullOrEmpty(error))
            {
                ShowHint("导入失败：" + error);
                return;
            }
            Reload();
            ShowHint("设置已导入，卡片已按新设置刷新");
        }
        catch (Exception ex)
        {
            Log("panel import settings failed: " + ex.Message);
            ShowHint("导入失败：" + ex.Message);
        }
    }
}
