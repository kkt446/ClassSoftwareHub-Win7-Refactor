using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Views;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    public sealed partial class SidebarResumePanel : Window
    {
        // ── 信号（列表内容没变就不重建，避免每帧刷新把按下的行抽走）────────────

        private static string HistorySig(string head, List<CardHistoryItem> items, int rows)
        {
            var sb = new StringBuilder(head);
            sb.Append('\u001f').Append(rows);
            for (var i = 0; i < rows; i++)
            {
                var it = items[i];
                if (it == null) { sb.Append('\u001d'); continue; }
                sb.Append('\u001d').Append(it.FilePath ?? "").Append('\u001f').Append(it.Slide)
                  .Append('\u001f').Append(ResolveHistoryLabel(it)).Append('\u001f').Append(it.IsLatest ? '1' : '0');
            }
            return sb.ToString();
        }

        private static string FilesSig(string filter, int page, int pages, bool showFilter,
                                       List<string> subjects, List<CardFileGroups.FileGroup> groups)
        {
            var sb = new StringBuilder();
            sb.Append(filter ?? "").Append('\u001f').Append(page).Append('\u001f').Append(pages)
              .Append('\u001f').Append(showFilter ? '1' : '0');
            for (var i = 0; i < subjects.Count; i++) sb.Append('\u001e').Append(subjects[i]);
            for (var g = 0; g < groups.Count; g++)
            {
                var grp = groups[g];
                if (grp == null) continue;
                sb.Append('\u001d').Append(grp.Subject ?? "");
                for (var i = 0; i < grp.Items.Count; i++)
                {
                    var f = grp.Items[i];
                    if (f == null) { sb.Append('\u001c'); continue; }
                    sb.Append('\u001c').Append(f.Key ?? "").Append('\u001f').Append(f.DisplayName ?? "")
                      .Append('\u001f').Append(f.Detail ?? "").Append('\u001f').Append(f.IsCurrent ? '1' : '0')
                      .Append('\u001f').Append(f.SameName != null ? f.SameName.Count : 0)
                      .Append('\u001f').Append(f.FolderHint ?? "");
                }
            }
            return sb.ToString();
        }

        private static string SameNameSig(string head, CardFileItem same, int rows)
        {
            var sb = new StringBuilder(head);
            sb.Append('\u001f').Append(same.FilePath ?? "").Append('\u001f').Append(rows);
            for (var i = 0; i < rows; i++)
            {
                var c = same.SameName[i];
                if (c == null) { sb.Append('\u001d'); continue; }
                sb.Append('\u001d').Append(c.FilePath ?? "").Append('\u001f').Append(c.FolderHint ?? "")
                  .Append('\u001f').Append(c.Detail ?? "").Append('\u001f').Append(c.Slide);
            }
            return sb.ToString();
        }

        private static string ResolveHistoryLabel(CardHistoryItem? item)
        {
            if (item == null) return "";
            if (!string.IsNullOrEmpty(item.Label)) return item.Label;
            if (item.Labels != null)
            {
                for (var i = 0; i < item.Labels.Length; i++)
                    if (!string.IsNullOrEmpty(item.Labels[i])) return item.Labels[i];
            }
            return "";
        }

        // ══════════════════════════════════════════════════════════════════
        //  面板状态 / 数据辅助
        // ══════════════════════════════════════════════════════════════════

        private void ResetPanels()
        {
            _panel = PanelMode.None;
            _panelFile = null;
            _panelFileKey = "";
            _historyFromFiles = false;
            _sameNameKey = "";
            _fileFilter = "";
            _filePage = 0;
            _historySig = "";
            _filesSig = "";
            _sameNameSig = "";
        }

        private void NormalizePanels(CardState st)
        {
            if (st.ReadyOnly && _panel != PanelMode.None)
            {
                ResetPanels();
                return;
            }

            if (_panel == PanelMode.SameName)
            {
                // 正在问「哪一份？」的那一行如果变了（另一份被删掉、已经不用问了），收回课件库。
                var t = FindFile(st, _sameNameKey);
                if (t == null || t.SameName == null || t.SameName.Count < 2)
                {
                    _panel = PanelMode.Files;
                    _sameNameKey = "";
                }
            }

            if (_panel == PanelMode.Files)
            {
                ClampFileView(st);
            }
            else if (_panel == PanelMode.History)
            {
                if (_historyFromFiles)
                {
                    // 台账刷新会造一批新的 CardFileItem；按 key 取最新那份，候选/历史不落后。
                    var f = FindFile(st, _panelFileKey);
                    if (f != null) _panelFile = f;
                }
                else if (HistoryTotal(st) == 0)
                {
                    _panel = PanelMode.None;
                    _panelFile = null;
                    _panelFileKey = "";
                    _historyFromFiles = false;
                }
            }
        }

        private void ClampFileView(CardState st)
        {
            var files = st.Files;
            if (files == null)
            {
                _fileFilter = "";
                _filePage = 0;
                return;
            }
            if (_fileFilter.Length > 0)
            {
                var subjects = CardFileGroups.Subjects(files);
                if (!subjects.Contains(_fileFilter)) _fileFilter = "";
            }
            var all = CardFileGroups.Filter(files, _fileFilter);
            _filePage = CardFileGroups.ClampPage(_filePage, all.Count, CardFileList.MaxFiles);
        }

        private static CardFileItem? FindFile(CardState? st, string? key)
        {
            if (st?.Files == null || string.IsNullOrEmpty(key)) return null;
            for (var i = 0; i < st.Files.Count; i++)
            {
                var f = st.Files[i];
                if (f != null && string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)) return f;
            }
            return null;
        }

        private static int HistoryTotal(CardState? st)
        {
            if (st == null) return 0;
            if (st.HistoryTotal > 0) return st.HistoryTotal;
            return st.History != null ? st.History.Count : 0;
        }

        /// <summary>当前课件属于哪一科（与旧卡 NativeOverlayCard.PillSubject 同一套判定）。</summary>
        private static string PillSubject(CardState? st)
        {
            if (st == null) return "";
            var files = st.Files;
            if (files != null)
            {
                for (var i = 0; i < files.Count; i++)
                {
                    var f = files[i];
                    if (f == null || !f.IsCurrent) continue;
                    var subject = (f.Subject ?? "").Trim();
                    // 「未标注科目」不是真科目，别拿它染色；但别放弃，往 Context 里找。
                    if (string.Equals(subject, CardFileGroups.Unmarked, StringComparison.Ordinal)) break;
                    if (subject.Length > 0) return subject;
                }
            }
            var ctx = (st.Context ?? "").Trim();
            var cut = ctx.IndexOf(" · ", StringComparison.Ordinal);
            if (cut > 0) return ctx.Substring(0, cut).Trim();
            if (ctx.Length > 0 && CardFileList.LooksLikeSubject(ctx)) return ctx;
            return "";
        }

        private static string RemainTextFor(CardState st)
        {
            if (st.Finished) return "上次已讲完";
            if (!st.Showing && st.Previous > 0) return "上次停在这一页";
            if (st.RemainingPages > 0)
                return "还剩 " + st.RemainingPages.ToString(CultureInfo.InvariantCulture)
                       + " 页 · 约 " + st.RemainingMinutes.ToString(CultureInfo.InvariantCulture) + " 分钟";
            if (st.Showing && st.SlideCount > 0) return "已经讲到最后一页";
            if (!string.IsNullOrEmpty(st.BlockedNotice)) return "权限不一致·读不到页码";
            return st.SuiteOnly ? "正在识别课件…" : "等待放映";
        }

        private void ApplySubjectPill(string subject)
        {
            try
            {
                SubjectText.Foreground = ThemeBrush.Get(this, "AccentTextFillColorPrimaryBrush");
                SubjectPill.Background = ThemeBrush.Get(this, "SubtleFillColorSecondaryBrush");
                int r, g, b;
                if (_look.PillAccentFor(subject, out r, out g, out b))
                {
                    // 用科目色的淡底做强调，文字仍用主题强调色 —— 深色底上也读得清。
                    SubjectPill.Background = new SolidColorBrush(Color.FromArgb(0x33, (byte)r, (byte)g, (byte)b));
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "SidebarResumePanel.Panels", __ex, LogLevel.Debug); }
        }
    }
}
