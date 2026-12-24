using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Views;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    public sealed partial class SidebarResumePanel : Window
    {
        // ══════════════════════════════════════════════════════════════════
        //  渲染
        // ══════════════════════════════════════════════════════════════════

        private void Render()
        {
            try { RenderCore(); }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "渲染侧栏续页卡", ex, LogLevel.Debug);
                return;
            }
            if (_visible) Reposition();
        }

        private void RenderCore()
        {
            var st = _state ?? new CardState();
            var ready = st.ReadyOnly;

            CompactHost.IsVisible = _compact;
            FullHost.IsVisible = !_compact;

            // 预备态与面板不共存（引擎切到预备态时旧面板立即让位）。
            if (ready && _panel != PanelMode.None) ResetPanels();
            var panel = ready ? PanelMode.None : _panel;

            CardView.IsVisible = !_compact && panel == PanelMode.None && !ready;
            ReadyView.IsVisible = !_compact && panel == PanelMode.None && ready;
            HistoryView.IsVisible = !_compact && panel == PanelMode.History;
            FileView.IsVisible = !_compact && panel == PanelMode.Files;
            SameNameView.IsVisible = !_compact && panel == PanelMode.SameName;

            HeaderRow.IsVisible = !_compact;
            TitleText.IsVisible = _look.ShowFileName && panel == PanelMode.None;
            GearButton.IsVisible = _showPanelButton;
            CloseButton.IsVisible = true;

            var total = st.SlideCount;
            var page = ready ? st.ReadySlide : (st.Showing ? st.Current : st.Previous);
            var progress = 0.0;
            if (!ready && total > 0 && page > 0)
                progress = Math.Clamp(page * 100.0 / total, 0.0, 100.0);

            if (_compact)
            {
                CompactPageText.Text = CompactPageLabel(st, ready, page, total);
                CompactBar.Value = progress;
                return;
            }

            if (panel == PanelMode.None)
            {
                TitleText.Text = ready
                    ? (st.FileName.Length > 0 ? st.FileName : "课件续页")
                    : (st.FileName.Length > 0 ? st.FileName : (st.Showing ? "正在放映" : "课件续页"));
            }

            if (panel == PanelMode.History) { RenderHistoryPanel(st); return; }
            if (panel == PanelMode.Files) { RenderFilesPanel(st); return; }
            if (panel == PanelMode.SameName) { RenderSameNamePanel(st); return; }

            if (ready) { RenderReady(st); return; }
            RenderCard(st, page, total, progress);
        }

        private static string CompactPageLabel(CardState st, bool ready, int page, int total)
        {
            if (ready) return st.ReadySlide > 0 ? st.ReadySlide.ToString(CultureInfo.InvariantCulture) : "—";
            if (total > 0)
            {
                var p = page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "—";
                return p + "/" + total.ToString(CultureInfo.InvariantCulture);
            }
            return page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "—";
        }

        private void RenderCard(CardState st, int page, int total, double progress)
        {
            PageText.Text = page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "—";
            TotalText.Text = total > 0 ? "共 " + total.ToString(CultureInfo.InvariantCulture) + " 页" : "页数未知";
            TotalText.IsVisible = _look.ShowSlideCount;
            RemainText.Text = RemainTextFor(st);
            Progress.Value = progress;

            // 科目 / 课节
            var subject = PillSubject(st);
            var ctx = (st.Context ?? "").Trim();
            var ctxRest = ctx;
            if (subject.Length > 0 && ctx.StartsWith(subject, StringComparison.Ordinal))
                ctxRest = ctx.Substring(subject.Length).TrimStart(' ', '·', '-', '—', '：', ':', '/').Trim();

            if (!_look.ShowContext)
            {
                ContextRow.IsVisible = false;
            }
            else
            {
                var showPill = subject.Length > 0;
                SubjectPill.IsVisible = showPill;
                if (showPill)
                {
                    SubjectText.Text = subject;
                    ApplySubjectPill(subject);
                }
                ContextText.Text = ctxRest;
                ContextText.IsVisible = ctxRest.Length > 0;
                ContextRow.IsVisible = showPill || ctxRest.Length > 0;
            }

            // 主按钮
            var blocked = !string.IsNullOrWhiteSpace(st.BlockedNotice);
            if (blocked)
            {
                JumpButton.Content = "切换到课件窗口";
                JumpButton.IsEnabled = true;
            }
            else if (_look.ShowJumpLine && st.Previous > 0)
            {
                JumpButton.Content = st.Finished
                    ? "从头开始"
                    : "从第 " + st.Previous.ToString(CultureInfo.InvariantCulture) + " 页接着讲";
                JumpButton.IsEnabled = true;
            }
            else
            {
                JumpButton.Content = st.SuiteOnly ? "正在识别课件…" : (st.Showing ? "还没讲到下一页" : "还没有上次的进度");
                JumpButton.IsEnabled = false;
            }

            // 提示 / 状态 / RemapNote / BlockedNotice
            var notice = (st.BlockedNotice ?? "").Trim();
            if (notice.Length == 0) notice = (st.RemapNote ?? "").Trim();
            NoticeText.Text = notice;
            NoticeText.IsVisible = notice.Length > 0;

            var hint = (st.Hint ?? "").Trim();
            if (hint.Length > 0 && string.Equals(hint, notice, StringComparison.Ordinal)) hint = "";
            HintText.Text = hint;
            HintText.IsVisible = _look.ShowStatusLine && hint.Length > 0;

            var statusLine = (_statusText ?? "").Trim();
            StatusText.Text = statusLine;
            StatusText.IsVisible = _look.ShowStatusLine && statusLine.Length > 0;

            // 底部入口
            var histTotal = HistoryTotal(st);
            var hasHist = histTotal > 0 || (st.History != null && st.History.Count > 0);
            HistoryButton.IsVisible = hasHist;
            HistoryButton.Content = histTotal > 0
                ? "历史记录 · " + histTotal.ToString(CultureInfo.InvariantCulture) + " 次 ›"
                : "历史记录 ›";
        }

        private void RenderReady(CardState st)
        {
            ReadyPageText.Text = "上次停在第 " + st.ReadySlide.ToString(CultureInfo.InvariantCulture) + " 页";
            var rem = st.ReadyRemaining;
            ReadyRemainText.Text = rem > 0 ? "还有 " + rem.ToString(CultureInfo.InvariantCulture) + " 页没讲" : "";
            ReadyRemainText.IsVisible = rem > 0;
            ReadyButton.IsEnabled = st.ReadyFile.Length > 0 && st.ReadySlide > 0;

            var statusLine = (_statusText ?? "").Trim();
            ReadyStatusText.Text = statusLine;
            ReadyStatusText.IsVisible = statusLine.Length > 0;
        }

        private void RenderHistoryPanel(CardState st)
        {
            List<CardHistoryItem> items;
            int total;
            string head;
            if (_historyFromFiles && _panelFile != null)
            {
                items = _panelFile.History ?? new List<CardHistoryItem>();
                total = _panelFile.Total > 0 ? _panelFile.Total : items.Count;
                head = !string.IsNullOrEmpty(_panelFile.DisplayName)
                    ? _panelFile.DisplayName
                    : (total > 0 ? "本课件历史 · " + total.ToString(CultureInfo.InvariantCulture) + " 次" : "本课件历史");
            }
            else
            {
                items = st.History ?? new List<CardHistoryItem>();
                total = HistoryTotal(st);
                head = total > 0 ? "本课件历史 · " + total.ToString(CultureInfo.InvariantCulture) + " 次" : "本课件历史";
            }
            HistoryHead.Text = head;

            var rows = Math.Min(items.Count, MaxHistoryRows);
            var sig = HistorySig(head, items, rows);
            if (!string.Equals(sig, _historySig, StringComparison.Ordinal))
            {
                _historySig = sig;
                HistoryList.Children.Clear();
                for (var i = 0; i < rows; i++)
                {
                    var item = items[i];
                    if (item == null) continue;
                    var label = ResolveHistoryLabel(item);
                    var btn = new Button();
                    btn.Classes.Add("row");
                    btn.Padding = new Thickness(8, 5);
                    btn.IsEnabled = item.Slide > 0;
                    var tb = new TextBlock
                    {
                        Text = label,
                        FontSize = 11.5,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = ThemeBrush.Get(this, item.IsLatest ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                    };
                    btn.Content = tb;
                    if (label.Length > 0) ToolTip.SetTip(btn, label);
                    var captured = item;
                    btn.Click += (_, _) => OnHistoryItemClicked(captured);
                    HistoryList.Children.Add(btn);
                }
            }
            HistoryEmpty.IsVisible = rows == 0;
        }

        private void RenderFilesPanel(CardState st)
        {
            var files = st.Files ?? new List<CardFileItem>();
            ClampFileView(st);

            var subjects = CardFileGroups.Subjects(files);
            var showFilter = subjects.Count >= 2;
            FilterBar.IsVisible = showFilter;

            var filtered = CardFileGroups.Filter(files, _fileFilter);
            const int pageSize = CardFileList.MaxFiles;
            var pages = CardFileGroups.PageCount(filtered.Count, pageSize);
            _filePage = CardFileGroups.ClampPage(_filePage, filtered.Count, pageSize);
            var pageGroups = CardFileGroups.Page(filtered, _filePage, pageSize);
            var rows = CardFileGroups.CountItems(pageGroups);

            var sig = FilesSig(_fileFilter, _filePage, pages, showFilter, subjects, pageGroups);
            if (!string.Equals(sig, _filesSig, StringComparison.Ordinal))
            {
                _filesSig = sig;

                FilterBar.Children.Clear();
                if (showFilter)
                {
                    var keys = new List<string> { "" };
                    keys.AddRange(subjects);
                    for (var i = 0; i < keys.Count; i++)
                    {
                        var key = keys[i];
                        var chip = new Button();
                        chip.Classes.Add("chip");
                        if (string.Equals(key, _fileFilter, StringComparison.Ordinal)) chip.Classes.Add("on");
                        chip.Content = key.Length == 0 ? "全部" : key;
                        chip.Margin = new Thickness(0, 0, 4, 4);
                        ToolTip.SetTip(chip, key.Length == 0 ? "全部科目" : key);
                        chip.Click += (_, _) => OnFilterChipClicked(key);
                        FilterBar.Children.Add(chip);
                    }
                }

                FileList.Children.Clear();
                for (var gi = 0; gi < pageGroups.Count; gi++)
                {
                    var grp = pageGroups[gi];
                    if (grp == null) continue;
                    var groupHead = new TextBlock
                    {
                        Text = grp.Subject,
                        FontSize = 10.5,
                        Margin = new Thickness(8, 6, 8, 2),
                        Foreground = ThemeBrush.Get(this, "TextFillColorTertiaryBrush"),
                    };
                    FileList.Children.Add(groupHead);

                    for (var k = 0; k < grp.Items.Count; k++)
                    {
                        var f = grp.Items[k];
                        if (f == null) continue;
                        var capturedKey = f.Key ?? "";
                        var row = BuildFileRow(f);
                        row.Click += (_, _) => OnFileItemClicked(capturedKey);
                        FileList.Children.Add(row);
                    }
                }
            }

            FileEmpty.IsVisible = rows == 0;
            FileEmpty.Text = _fileFilter.Length > 0 ? "这个科目还没有记录" : "还没有记录";

            PagerRow.IsVisible = pages > 1;
            if (pages > 1)
            {
                PageLabel.Text = (_filePage + 1).ToString(CultureInfo.InvariantCulture) + "/" + pages.ToString(CultureInfo.InvariantCulture);
                PagePrevButton.IsEnabled = _filePage > 0;
                PageNextButton.IsEnabled = _filePage < pages - 1;
            }
        }

        private Button BuildFileRow(CardFileItem f)
        {
            var accentText = ThemeBrush.Get(this, "AccentTextFillColorPrimaryBrush");
            var primary = ThemeBrush.Get(this, "TextFillColorPrimaryBrush");
            var secondary = ThemeBrush.Get(this, "TextFillColorSecondaryBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (f.IsCurrent)
            {
                var bar = new Border
                {
                    Width = 3,
                    Height = 20,
                    CornerRadius = new CornerRadius(2),
                    Background = accentText,
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                grid.Children.Add(bar);
            }

            var name = new TextBlock
            {
                Text = f.DisplayName ?? "",
                FontSize = 12.5,
                FontWeight = f.IsCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = f.IsCurrent ? accentText : primary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);

            var detail = new TextBlock
            {
                Text = f.Detail ?? "",
                FontSize = 10.5,
                Margin = new Thickness(8, 0, 0, 0),
                Foreground = secondary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(detail, 2);
            grid.Children.Add(detail);

            var btn = new Button();
            btn.Classes.Add("row");
            btn.Content = grid;
            var full = (f.DisplayName ?? "") + (string.IsNullOrEmpty(f.FolderHint) ? "" : "  ·  " + f.FolderHint) + (string.IsNullOrEmpty(f.Detail) ? "" : "  ·  " + f.Detail);
            if (full.Length > 0) ToolTip.SetTip(btn, full);
            return btn;
        }

        private void RenderSameNamePanel(CardState st)
        {
            var same = FindFile(st, _sameNameKey);
            if (same == null || same.SameName == null || same.SameName.Count < 2)
            {
                SameNameHead.Text = "哪一份？";
                SameNameList.Children.Clear();
                _sameNameSig = "";
                return;
            }

            var head = "哪一份？（同名 " + same.SameName.Count.ToString(CultureInfo.InvariantCulture) + " 份）";
            SameNameHead.Text = head;

            var rows = Math.Min(same.SameName.Count, CardFileList.MaxSameName);
            var sig = SameNameSig(head, same, rows);
            if (!string.Equals(sig, _sameNameSig, StringComparison.Ordinal))
            {
                _sameNameSig = sig;
                SameNameList.Children.Clear();
                var accentText = ThemeBrush.Get(this, "AccentTextFillColorPrimaryBrush");
                var primary = ThemeBrush.Get(this, "TextFillColorPrimaryBrush");
                var secondary = ThemeBrush.Get(this, "TextFillColorSecondaryBrush");

                for (var i = 0; i < rows; i++)
                {
                    var cand = same.SameName[i];
                    if (cand == null) continue;
                    var isDefault = string.Equals(cand.FilePath, same.FilePath, StringComparison.OrdinalIgnoreCase);

                    var stack = new StackPanel { Spacing = 1 };
                    var folder = new TextBlock
                    {
                        Text = cand.FolderHint ?? "",
                        FontSize = 12.5,
                        FontWeight = isDefault ? FontWeight.SemiBold : FontWeight.Normal,
                        Foreground = isDefault ? accentText : primary,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    stack.Children.Add(folder);
                    var detail = new TextBlock
                    {
                        Text = cand.Detail ?? "",
                        FontSize = 10.5,
                        Foreground = secondary,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    stack.Children.Add(detail);

                    var btn = new Button();
                    btn.Classes.Add("row");
                    btn.Padding = new Thickness(8, 6);
                    btn.Content = stack;
                    btn.IsEnabled = cand.Slide > 0 && (cand.FilePath ?? "").Length > 0;
                    var tip = (cand.FolderHint ?? "") + (string.IsNullOrEmpty(cand.Detail) ? "" : "  ·  " + cand.Detail);
                    if (tip.Length > 0) ToolTip.SetTip(btn, tip);
                    var captured = cand;
                    btn.Click += (_, _) => OnSameNameItemClicked(captured);
                    SameNameList.Children.Add(btn);
                }
            }
        }
    }
}
