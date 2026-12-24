// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Services;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    // 从 ControlPanel.axaml.cs 抽出的历史行交互 + 设置页（2026-12-11）。
    //
    // 设置页里"学科课件文件夹"的科目名单读的是 ClassIsland 档案里的 Subject.Name，
    // 并把用户已填过的名字并进来 —— 课表里删掉的旧配置不能因此变成空白。
    public partial class ControlPanel
    {
    // ---- 历史行：点哪一行就跳到那一页 ----

    void OnHistoryRowPressed(object? sender, PointerPressedEventArgs e)
    {
        var row = (sender as Control)?.DataContext as PanelHistoryRow;
        if (row == null) return;
        int page = row.Slide;
        DetailPage.Text = PanelData.PageText(page);
        DetailLast.Text = PanelData.LastText(page);
        JumpButton.IsEnabled = true;   // 页码无效时由 RequestJump 给提示，不靠置灰装死
        RequestJump(row.FilePath, row.FilePath, page);
    }

    void OnRefreshClick(object? sender, RoutedEventArgs e)
        {
            Reload();
            Log("refreshed");
        }

        void OnRowPressed(object? sender, PointerPressedEventArgs e)
        {
            if (sender is not Border border || border.Tag is not PanelRow row) return;
            if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
            if (ReferenceEquals(row, selectedRow)) return;
            Select(row);
            e.Handled = true;
        }

        void OnOpenFolderClick(object? sender, RoutedEventArgs e)
        {
            if (selectedRow == null)
            {
                ShowHint("先在左边选一份课件");
                return;
            }
            string path = selectedRow.Item.FilePath ?? "";
            string name = selectedRow.Name;
            // Item.Folder 是左栏给老师看的省略路径（"…\高一\课件"），不能当真实目录用：
            // Directory.Exists 永远 false，点「打开文件夹」只会得到一句“文件夹不在了”。
            string folder = RealFolderOf(path);
            if (folder.Length == 0)
            {
                ShowHint(SeewoBridge.IsSeewoKey(path)
                    ? "希沃课件没有本机文件夹，台账里只有课件名"
                    : "这份课件没有可打开的文件夹：" + name);
                return;
            }
            if (!Directory.Exists(folder))
            {
                Log("open folder missing: " + folder);
                ShowHint("找不到这份课件的文件夹，可能已被移动：" + folder);
                return;
            }
            var handler = openFolder;
            if (handler == null)
            {
                ShowHint("打开文件夹的通道没接上（后台服务还没就绪），关掉面板重开试试");
                return;
            }
            try
            {
                // 真机上 app.log 就靠这一行定位：panel: open folder <目录>
                Log("open folder " + folder);
                ShowHint("正在打开文件夹…");
                handler(folder);
            }
            catch (Exception ex)
            {
                Log("open folder failed: " + ex.Message);
                ShowHint("打开文件夹失败：" + ex.Message);
            }
        }

        /// <summary>课件文件真正所在的目录；希沃伪键/只有文件名的旧记录没有目录，返回空串。</summary>
        static string RealFolderOf(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return "";
            if (SeewoBridge.IsSeewoKey(filePath)) return "";
            try
            {
                string? dir = Path.GetDirectoryName(filePath);
                if (string.IsNullOrWhiteSpace(dir)) return "";
                return Path.GetFullPath(dir);
            }
            catch { return ""; }
        }

        /// <summary>
        /// 跳页的统一入口：右栏「立即跳转」和历史行点击都走这里，校验与提示只写一份。
        /// page &lt;= 0 表示这一条记录没记下停在哪一页，只提示不跳。
        /// 希沃伪键不在面板拦下：交给引擎按 SeewoBridge.GotoSlide 走（见 SessionEngine.DoJump）。
        /// </summary>
        void RequestJump(string path, string name, int page)
        {
            if (page <= 0)
            {
                ShowHint("这条记录没记下停在哪一页，只能点「打开文件夹」自己找");
                return;
            }
            if (string.IsNullOrWhiteSpace(path))
            {
                ShowHint("这条记录没留下课件路径：" + name);
                return;
            }
            var handler = JumpRequested;
            if (handler == null)
            {
                // 离线/服务还没起来时必须说话：以前这里直接 return，点了等于没点。
                ShowHint("没接上跳页链路（后台服务还没就绪），关掉面板重开试试");
                return;
            }
            if (!SeewoBridge.IsSeewoKey(path) && !File.Exists(path))
            {
                // 课件被移走/删掉了：引擎拿到一个不存在的路径只会静默失败，老师会以为是面板坏了。
                ShowHint("找不到这份课件的文件（" + name + "），可能已被移动");
                return;
            }
            try
            {
                // 真机上 app.log 就靠这一行定位：panel: jump -> <文件> 第 N 页
                Log("jump -> " + path + " 第 " + page.ToString(CultureInfo.InvariantCulture) + " 页");
                // 别说“已请求”：服务/引擎答不答应由它们回报（ControlPanel.ShowStatus），
                // 未上课时引擎不存在，先报成功等于骗老师（2026-10-31 真机反馈）。
                ShowHint("正在跳转…");
                handler(path, page);
            }
            catch (Exception ex)
            {
                // 服务自己会兜底，但面板不能假设这一点：跳页出问题也要有话说，更不能让异常冒到 UI 线程。
                Log("jump failed: " + ex.Message);
                ShowHint("跳页失败：" + ex.Message);
            }
        }

        void OnJumpClick(object? sender, RoutedEventArgs e)
        {
            if (selectedRow == null)
            {
                ShowHint("先在左边选一份课件");
                return;
            }
            RequestJump(selectedRow.Item.FilePath ?? "", selectedRow.Name, selectedPage);
        }

        void OnPanelKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.F && (e.KeyModifiers & KeyModifiers.Control) == KeyModifiers.Control)
            {
                // Ctrl+F 永远落到课件库的搜索框：在设置/课表页按也要能直接搜课件。
                if (Tabs.SelectedIndex != 0) Tabs.SelectedIndex = 0;
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
        }

        // ---- 设置页：学科课件文件夹 ------------------------------------------------

        /// <summary>
        /// 课表里的科目名单，给每行的下拉用。读的是 ClassIsland 档案里的 Subject.Name，
        /// 另外把用户已经填过的名字也并进来——课表里删掉的旧配置不能因此变成空白。
        /// 写法照抄 Views\SettingsPages\SlideSyncSettingsPage.xaml.cs 的 RefreshSubjects。
        /// </summary>
        void RefreshSubjects()
        {
            var fromTimetable = new List<string>();
            bool loaded = false;
            var subjects = service?.SubjectNames();
            if (subjects != null)
            {
                loaded = subjects.Count > 0;
                foreach (var raw in subjects)
                {
                    var name = raw?.Trim();
                    if (!string.IsNullOrEmpty(name) && !fromTimetable.Contains(name))
                    {
                        fromTimetable.Add(name);
                    }
                }
            }

            // 已配置、但课表里已经没有的科目也要能显示出来；不 Trim，ComboBox 按字符串精确匹配选中项。
            var all = new List<string>(fromTimetable);
            foreach (var folder in settings.SubjectFolders)
            {
                var name = folder?.Subject;
                if (!string.IsNullOrWhiteSpace(name) && !all.Contains(name))
                {
                    all.Add(name);
                }
            }
            // 2026-10-25 用户第 9 条：配色表里已经填过的科目也要进下拉，否则那一行显示成空行。
            foreach (var color in settings.SubjectColors)
            {
                var name = color?.Subject;
                if (!string.IsNullOrWhiteSpace(name) && !all.Contains(name))
                {
                    all.Add(name);
                }
            }

            bool useDropdown = loaded && fromTimetable.Count > 0;

            // 只增不删：清空 Options 的瞬间 ComboBox 会把 SelectedItem 置空，等于把旧配置写没。
            foreach (var name in all)
            {
                if (!SubjectOptions.Contains(name)) SubjectOptions.Add(name);
            }

            ApplySubjectInput(useDropdown);
        }

        /// <summary>
        /// 调 RefreshSubjects 的兜底：面板可能在没有宿主的进程里构造（离线验收），
        /// IAppHost/IProfileService 所在程序集加载失败时退回手填框，窗口不能崩。
        /// </summary>
        void RefreshSubjectsSafe()
        {
            try { RefreshSubjects(); }
            catch { ApplySubjectInput(false); }
        }

        void ApplySubjectInput(bool useDropdown)
        {
            foreach (var folder in settings.SubjectFolders)
            {
                if (folder == null) continue;
                folder.Options = SubjectOptions;
                folder.UseDropdown = useDropdown;
            }
            // 2026-10-25 用户第 9 条：科目配色表那一列同样挂共享的下拉选项。
            foreach (var color in settings.SubjectColors)
            {
                if (color == null) continue;
                color.Options = SubjectOptions;
                color.UseDropdown = useDropdown;
            }
        }

        /// <summary>路径列的“选择…”：用 Avalonia 的 StorageProvider，面板不需要宿主的文件选择器。</summary>
        async void OnPickSubjectFolder(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is not Button b || b.Tag is not SubjectFolder folder) return;
                var top = TopLevel.GetTopLevel(this);
                if (top == null) return;

                var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "选择这个科目的课件文件夹",
                    AllowMultiple = false
                });

                // 对话框是异步的：等它回来的时候，这一行可能被删了、窗口也可能已经关了。
                // 往一个已经不在列表里的对象写路径，只会写进一条谁也不看的配置。
                if (closed || !settings.SubjectFolders.Contains(folder)) return;
                if (picked == null || picked.Count <= 0) return;

                var path = picked[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path)) folder.Folder = path!;
            }
            catch (Exception ex)
            {
                // 平台不支持文件夹选择器、或取路径失败时不动原值，也不能把窗口带崩。
                Log("pick subject folder failed: " + ex.Message);
            }
        }

        /// <summary>学科文件夹表：加一行。</summary>
        void OnAddSubjectFolder(object? sender, RoutedEventArgs e)
        {
            try
            {
                settings.SubjectFolders.Add(new SubjectFolder());
                RefreshSubjectsSafe();
            }
            catch (Exception __ex) { AppLog.Catch("ui", "课件续页设置面板", __ex, LogLevel.Debug); }
        }

        /// <summary>学科文件夹表：删掉这一行（按钮的 Tag 里带着那一行）。</summary>
        void OnRemoveSubjectFolder(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button b && b.Tag is SubjectFolder folder)
                {
                    settings.SubjectFolders.Remove(folder);
                    // 2026-12-08 修：删完必须重建列表，否则界面上那一行还在 ——
                    // 用户看到的就是「点了删除没反应」（用户报「设置页按钮大多不生效」）。
                    RefreshSubjectsSafe();
                }
            }
            catch (Exception __ex) { AppLog.Catch("ui", "课件续页设置面板", __ex, LogLevel.Debug); }
        }

        /// <summary>科目配色表：加一行（用户 2026-10-25 第 9 条）。</summary>
        void OnAddSubjectColor(object? sender, RoutedEventArgs e)
        {
            try
            {
                settings.SubjectColors.Add(new SubjectColor());
                // 顺手把课表里的科目再对一遍：新行的下拉不能是空的（理由同 OnAddSubjectFolder）。
                RefreshSubjectsSafe();
            }
            catch (Exception __ex) { AppLog.Catch("ui", "课件续页设置面板", __ex, LogLevel.Debug); }
        }

        /// <summary>科目配色表：删掉这一行（按钮的 Tag 里带着那一行）。删掉的科目就用主题强调色。</summary>
        void OnRemoveSubjectColor(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button b && b.Tag is SubjectColor color)
                {
                    settings.SubjectColors.Remove(color);
                    // 2026-12-08 修：同 OnRemoveSubjectFolder —— 删完不重建，界面上那行还留着，
                    // 用户以为按钮没生效。
                    RefreshSubjectsSafe();
                }
            }
            catch (Exception __ex) { AppLog.Catch("ui", "课件续页设置面板", __ex, LogLevel.Debug); }
        }

        /// <summary>科目配色表：一键恢复内置预设色（清空后由 SyncSettings 重灌默认表）。</summary>
        void OnResetSubjectColors(object? sender, RoutedEventArgs e)
        {
            try
            {
                settings.SubjectColors.Clear();
                settings.SeedDefaultSubjectColors();
                RefreshSubjectsSafe();
            }
            catch (Exception __ex) { AppLog.Catch("ui", "课件续页设置面板", __ex, LogLevel.Debug); }
        }

        /// <summary>预览卡片：服务在就用它把卡片叫出来（和设置页的按钮同一条链路）。</summary>
        void OnPreviewClick(object? sender, RoutedEventArgs e)
        {
            try { service?.ShowCardNow(); }
            catch (Exception ex) { Log("preview failed: " + ex.Message); }
        }

        async void OnCopyApiTokenClick(object? sender, RoutedEventArgs e)
        {
            try
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is null)
                {
                    ShowHint("剪贴板不可用，请手动复制令牌");
                    return;
                }
                await clipboard.SetTextAsync(settings.ApiToken ?? "");
                ShowHint("API 令牌已复制");
            }
            catch (Exception ex)
            {
                Log("copy api token failed: " + ex.Message);
                ShowHint("复制失败：" + ex.Message);
            }
        }
    }
}
