using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class LogViewerPage : PageBase
{
    // ── 静默跟随（取代原来的"自动刷新"开关） ────────────────

    /// <summary>
    /// ⚠️ 移植：原版是 <c>DispatcherQueue.CreateTimer()</c>；
    ///    Avalonia 直接 <c>new DispatcherTimer()</c>（在 UI 线程上创建即为 UI 定时器）。
    /// </summary>
    private void StartFollow()
    {
        StopFollow();

        _followTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FollowMs) };
        _followTimer.Tick += (_, _) => FollowTick();
        _followTimer.Start();
    }

    private void StopFollow()
    {
        try { _followTimer?.Stop(); } catch (Exception __ex) { AppLog.Catch("ui", "LogViewerPage.Follow", __ex, LogLevel.Debug); }
        _followTimer = null;
    }

    /// <summary>
    /// 静默跟随：**只跟"本次运行"那个会话**，且**只在你停在末尾时**才动手。
    ///   · 历史会话的文件已经不会再长了，不跟；
    ///   · 你正往上翻 = 在读，**一个字都不动**。
    /// ⚠️ 刻意**不重扫会话列表**：会话目录在本次运行期间是固定的（只有清理器会删旧的），
    ///    每 2 秒全盘统计一遍纯属浪费。
    ///
    /// ⛔⛔ 两条铁律：
    ///   ① **基准长度必须是自己记的 <see cref="_loadedSize"/>**。用 <c>LogFile.Size</c>
    ///      （扫描时的快照、永不更新）当基准，条件恒为真 ⇒ 每 2 秒重读一次；
    ///   ② **有新增时只追加，不重建**（<see cref="AppendNew"/>）。整表重建 = 清空再填满，
    ///      每 2 秒来一次就是肉眼可见的闪烁。
    /// </summary>
    private void FollowTick()
    {
        try
        {
            // ⚠️ "是否停在末尾"每轮**重新算一遍**，别只依赖 ScrollChanged：
            //    内容短于视口时根本不会触发滚动事件，那样就永远跟不上了。
            // ⛔ ViewportHeight==0 = 还没布局完，此时 ExtentHeight 也是 0，
            //    "装得下"那条会**误判为真** ⇒ 打开页面就自己滚到末尾。
            if (ListScroll is { Viewport.Height: > 0 } sv)
            {
                _atBottom = (sv.Extent.Height > 0 && sv.Extent.Height <= sv.Viewport.Height + 1)
                            || sv.Extent.Height - sv.Viewport.Height - sv.Offset.Y < NearBottomPx;
            }

            if (_suppress) return;
            if (!_atBottom) return;
            if (SessionBox.SelectedItem is not LogSession { IsCurrent: true }) return;
            if (FileBox.SelectedItem is not LogFile cur) return;

            long size = 0;
            try { size = new FileInfo(cur.Path).Length; } catch { return; }

            if (size == _loadedSize) return;   // 没长 ⇒ 什么都不做（绝大多数 tick 都走这条）

            // 变短（被清空 / 换了文件）或续接不上（读取上限截断、文件被重写）⇒ 只能整套重来
            if (size < _loadedSize || !AppendNew(cur, size)) LoadCurrent();

            ScrollToEnd();
        }
        catch { /* 跟随出问题就安静跳过，等下一个 tick */ }
    }

    /// <summary>
    /// 增量续读：只把文件里**新多出来的那几行**解析出来追加进列表。
    /// 返回 false = 新内容和旧的对不上，调用方要整套重读。
    ///
    /// <para>
    /// ⛔ 2026-12-09（性能）：原来这里调 <see cref="LogReader.ReadTail"/>，
    /// 把整个 512 KB 尾巴**重读并全量重解析**一遍，而跟随模式每 2 秒跑一次 ——
    /// 日志页开着时等于每 2 秒一次的 512 KB 磁盘读 + 最多 2000 条重新解析。
    /// 现在改成从 <c>_loadedSize</c> 这个**已消费偏移**开始，只读新追加的那一段。
    /// （<c>_loadedSize</c> 本来就在记账，只是原来没拿它当读偏移用。）
    /// 首轮全量加载仍走 <see cref="LoadCurrent"/>，那里是 ReadTail。
    /// </para>
    /// </summary>
    private bool AppendNew(LogFile f, long size)
    {
        var (text, newOffset, reset) =
            LogReader.ReadFrom(f.Path, _loadedSize, LogReader.ListMaxBytes);

        // 文件变短（被清空 / 换文件）：交给调用方整套重读
        if (reset) return false;

        // 这一段没有新内容（writer 还没写完一整行）：什么都不用做，但要保留偏移
        if (text.Length == 0)
        {
            _loadedSize = newOffset;
            return true;
        }

        // 序号接着老条目往下编：增量里解析出来的条目只需要 Raw 参与比对，不看序号
        var fresh = LogReader.Parse(text, Path.GetFileNameWithoutExtension(f.Name), _all.Count + 1);

        // 增量只有几行时，IsExtensionOf 的对账意义不大（它本来是用来判"整份尾巴是不是老列表的延续"）；
        // 但只要解析出了条目，就直接追加 —— 真正的"文件被换掉"由上面的 reset 判据兜住。
        var levels = _chips.FilterLevels;
        var kw = FilterBox.Text ?? "";

        foreach (var e in fresh)
        {
            _all.Add(e);
            // 新增行单独过一遍筛选 —— 和整表用的是同一个 Filter，口径不会漂
            if (LogReader.Filter(new[] { e }, levels, kw).Count > 0) _view.Add(e);
        }

        _loadedSize = newOffset;
        RefreshStats(f);
        return true;
    }
}
