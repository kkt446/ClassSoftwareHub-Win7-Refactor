using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Views;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    public sealed partial class SidebarResumePanel : Window
    {

        // ══════════════════════════════════════════════════════════════════
        //  交互
        // ══════════════════════════════════════════════════════════════════

        private void Root_Tapped(object? sender, TappedEventArgs e)
        {
            try
            {
                // 紧凑窄条：点任意处 = 展开（内部切回 compact=false + 触发 ExpandRequested），绝不跳页。
                if (_compact)
                {
                    ExpandFromCompact();
                    return;
                }

                // 按钮自己会处理 Click，别让整卡点击再叠一次。
                if (IsInsideButton(e.Source as Visual)) return;
                if (_panel != PanelMode.None) return;

                var st = _state;
                if (st == null) return;

                if (st.ReadyOnly)
                {
                    // 预备态整张卡都是「打开并接着讲」（齿轮/收起/按钮已排除），不受 ClickToJump 限制。
                    if (st.ReadyFile.Length > 0 && st.ReadySlide > 0)
                    {
                        var open = OpenDeckRequested;
                        if (open != null) open(st.ReadyFile, st.ReadySlide);
                    }
                    return;
                }

                if (!_look.ClickToJump) return;                    // 关掉整卡点击跳页（显式按钮仍可点）
                if (!string.IsNullOrWhiteSpace(st.BlockedNotice)) return;
                if (st.Showing || st.SuiteOnly) return;            // 放映中/等课件时只有显式按钮能跳
                if (!_look.ShowJumpLine || st.Previous <= 0) return;

                var jump = JumpRequested;
                if (jump != null) jump();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡点击", ex, LogLevel.Debug);
            }
        }

        private void ExpandFromCompact()
        {
            if (!_compact) return;
            _compact = false;
            Render();
            var h = ExpandRequested;
            if (h == null) return;
            try { h(); }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡展开回调", ex, LogLevel.Debug); }
        }

        private static bool IsInsideButton(Visual? v)
        {
            var cur = v;
            var guard = 0;
            while (cur != null && guard++ < 64)
            {
                if (cur is Button) return true;
                cur = cur.GetVisualParent();
            }
            return false;
        }

        private void Primary_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var st = _state;
                if (st == null) return;

                if (!string.IsNullOrWhiteSpace(st.BlockedNotice))
                {
                    var sw = SwitchToSuiteRequested;
                    if (sw != null) sw();
                    return;
                }

                if (!_look.ShowJumpLine || st.Previous <= 0) return;
                // 显式按钮不受 ClickToJump 限制（该开关只管整卡点击）。
                var jump = JumpRequested;
                if (jump != null) jump();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡主按钮", ex, LogLevel.Debug);
            }
        }

        private void Ready_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var st = _state;
                if (st == null || !st.ReadyOnly) return;
                if (st.ReadyFile.Length == 0 || st.ReadySlide <= 0) return;
                var open = OpenDeckRequested;
                if (open != null) open(st.ReadyFile, st.ReadySlide);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡打开并接着讲", ex, LogLevel.Debug);
            }
        }

        private void Gear_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (!_showPanelButton) return;
                var h = PanelRequested;
                if (h != null) h();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡打开控制面板", ex, LogLevel.Debug);
            }
        }

        private void Close_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var h = CloseRequested;
                if (h != null)
                {
                    try { h(); }
                    catch (Exception ex)
                    {
                        AppLog.Catch("ui", "侧栏续页卡收起回调", ex, LogLevel.Debug);
                        HidePanel();
                    }
                }
                else
                {
                    HidePanel();
                }
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡收起", ex, LogLevel.Debug);
            }
        }

        private void History_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_state == null) return;
                _panel = PanelMode.History;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                _sameNameKey = "";
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡打开历史", ex, LogLevel.Debug); }
        }

        private void Files_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                _panel = PanelMode.Files;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                _sameNameKey = "";
                _fileFilter = "";   // 每次从「课件库」入口进来都从「全部 / 第 1 页」开始
                _filePage = 0;
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡打开课件库", ex, LogLevel.Debug); }
        }

        private void HistoryBack_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_panel != PanelMode.History) return;
                if (_historyFromFiles)
                {
                    // 从课件库点进来的：返回回课件库，筛选/页码原样保留。
                    _panel = PanelMode.Files;
                    _panelFile = null;
                    _panelFileKey = "";
                    _historyFromFiles = false;
                }
                else
                {
                    _panel = PanelMode.None;
                    _panelFile = null;
                    _panelFileKey = "";
                }
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡历史返回", ex, LogLevel.Debug); }
        }

        private void FileBack_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_panel != PanelMode.Files) return;
                _panel = PanelMode.None;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡课件库返回", ex, LogLevel.Debug); }
        }

        private void SameNameBack_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_panel != PanelMode.SameName) return;
                _panel = PanelMode.Files;
                _sameNameKey = "";
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡同名候选返回", ex, LogLevel.Debug); }
        }

        private void PagePrev_Click(object? sender, RoutedEventArgs e) => TurnFilePage(-1);

        private void PageNext_Click(object? sender, RoutedEventArgs e) => TurnFilePage(+1);

        private void TurnFilePage(int delta)
        {
            try
            {
                var st = _state;
                if (st?.Files == null) return;
                var all = CardFileGroups.Filter(st.Files, _fileFilter);
                const int size = CardFileList.MaxFiles;
                var page = CardFileGroups.ClampPage(_filePage + delta, all.Count, size);
                if (page == _filePage) return;
                _filePage = page;
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡翻页", ex, LogLevel.Debug); }
        }

        private void OnFilterChipClicked(string key)
        {
            try
            {
                if (string.Equals(key, _fileFilter, StringComparison.Ordinal)) return;
                _fileFilter = key ?? "";
                _filePage = 0;   // 换筛选回第一页，否则可能停在对方没有的页码上
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡筛选", ex, LogLevel.Debug); }
        }

        private void OnFileItemClicked(string key)
        {
            try
            {
                var st = _state;
                if (st == null) return;
                var f = FindFile(st, key);
                if (f == null) return;

                // 同名且内容可能不同的多份文件：先问「哪一份？」，不替老师猜。
                if (f.SameName != null && f.SameName.Count > 1)
                {
                    _sameNameKey = key;
                    _panel = PanelMode.SameName;
                    _panelFile = null;
                    _panelFileKey = "";
                    _historyFromFiles = false;
                    Render();
                    return;
                }

                // 否则打开这份课件自己的历史；返回时回课件库（筛选/页码不动）。
                _panel = PanelMode.History;
                _panelFile = f;
                _panelFileKey = f.Key ?? "";
                _historyFromFiles = true;
                _sameNameKey = "";
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡打开课件历史", ex, LogLevel.Debug); }
        }

        private void OnHistoryItemClicked(CardHistoryItem item)
        {
            try
            {
                if (item == null) return;
                var path = item.FilePath ?? "";
                var slide = item.Slide;
                if (slide <= 0) return;

                // 先收面板再发事件（和旧卡一致）：避免面板还开着、卡片正文已经换了的一帧。
                _panel = PanelMode.None;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                _sameNameKey = "";
                Render();

                var jump = HistoryJumpRequested;
                if (jump != null) jump(path, slide);
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡历史跳转", ex, LogLevel.Debug); }
        }

        private void OnSameNameItemClicked(CardSameNameItem cand)
        {
            try
            {
                if (cand == null) return;
                var path = cand.FilePath ?? "";
                var slide = cand.Slide;
                if (path.Length == 0 || slide <= 0) return;

                ResetPanels();
                Render();

                var jump = HistoryJumpRequested;
                if (jump != null) jump(path, slide);
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡同名候选跳转", ex, LogLevel.Debug); }
        }
    }
}
