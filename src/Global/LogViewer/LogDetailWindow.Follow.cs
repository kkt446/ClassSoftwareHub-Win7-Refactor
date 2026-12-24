using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class LogDetailWindow : Window
{
    // ── 静默跟随 ─────────────────────────────────────────────────────────

    private void StartFollow()
    {
        StopFollow();

        _followTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FollowMs) };
        _followTimer.Tick += (_, _) => FollowTick();
        _followTimer.Start();
    }

    private void StopFollow()
    {
        try { _followTimer?.Stop(); } catch (Exception __ex) { AppLog.Catch("ui", "LogDetailWindow.Follow", __ex, LogLevel.Debug); }
        _followTimer = null;
    }

    /// <summary>
    /// 只在「本次运行」且「停在末尾」时静默跟随（跟主页面同一套规矩）。
    /// ⛔⛔ 基准长度用自己记的 <see cref="_loadedSize"/>，别用 <c>LogFile.Size</c>
    /// （那是扫描时的快照、永不更新 ⇒ 条件恒真 ⇒ 每 2 秒重读一次 ⇒ 画面一直抖）；
    /// 有新增时只**追加**，不重建整表。这两条就是"一直抖却没新内容"的解药。
    /// </summary>
    private void FollowTick()
    {
        try
        {
            // ⚠️ "是否停在末尾"每轮重新算（理由同主页面：短内容不触发滚动事件、
            //    ScrollToEnd 之后布局没跟上会拿旧 offset 误判）。
            // ⛔ Viewport.Height==0 = 还没布局完 ⇒ "装得下"那条会误判为真，窗口一开就滚到末尾。
            if (ListScroll is { Viewport.Height: > 0 } sv)
            {
                _atBottom = (sv.Extent.Height > 0 && sv.Extent.Height <= sv.Viewport.Height + 1)
                            || sv.Extent.Height - sv.Viewport.Height - sv.Offset.Y < NearBottomPx;
            }

            if (_suppress || !_atBottom) return;
            if (SessionBox.SelectedItem is not LogSession { IsCurrent: true }) return;
            if (FileBox.SelectedItem is not LogFile cur) return;

            long size = 0;
            try { size = new FileInfo(cur.Path).Length; } catch { return; }

            if (size == _loadedSize) return;   // 没长 ⇒ 什么都不做

            // 变短（被清空 / 换了文件）或续接不上（读取上限截断、文件被重写）⇒ 整套重来
            if (size < _loadedSize || !AppendNew(cur, size)) LoadCurrent();

            ScrollToEnd();
        }
        catch (Exception __ex) { AppLog.Catch("ui", "LogDetailWindow.Follow", __ex, LogLevel.Debug); }
    }

    /// <summary>增量续读：只把新多出来的那几行解析出来追加进列表。
    /// 返回 false = 新内容和旧的对不上，调用方要整套重读。</summary>
    private bool AppendNew(LogFile f, long size)
    {
        var (text, truncated) = LogReader.ReadTail(f.Path, LogReader.DetailMaxBytes, LogReader.DetailMaxLines);
        if (truncated) return false;

        // 序号接着老条目往下编（前缀那段的序号是重编的，比对只看 Raw）
        var fresh = LogReader.Parse(text, Path.GetFileNameWithoutExtension(f.Name), _all.Count + 1);
        if (!LogReader.IsExtensionOf(_all, fresh)) return false;

        var levels = _chips.FilterLevels;
        var kw = FilterBox.Text ?? "";

        for (var i = _all.Count; i < fresh.Count; i++)
        {
            var e = fresh[i];
            _all.Add(e);
            // 新增行单独过一遍筛选 —— 与整表用的是同一个 Filter，口径不会漂
            if (LogReader.Filter(new[] { e }, levels, kw).Count > 0) _view.Add(e);
        }

        _loadedSize = size;
        RefreshStats();
        return true;
    }
}
