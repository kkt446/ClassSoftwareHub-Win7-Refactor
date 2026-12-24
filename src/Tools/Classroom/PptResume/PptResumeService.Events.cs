using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.SlideSync;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class PptResumeService
{
    // ── 引擎事件 ─────────────────────────────────────────────────────────

    private void OnEngineState(CardState state)
    {
        try
        {
            var now = DateTime.Now;
            var playing = state.Showing;
            var file = "";
            var slide = state.Current;
            var total = state.SlideCount;

            if (playing)
            {
                file = _engine?.LastFilePath ?? "";
                if (file.Length == 0) file = _live.File;
            }

            var subject = "";
            if (file.Length > 0) subject = ResolveSubject(file, now);

            var status = DescribeState(state, playing);
            if (state.BlockedNotice.Length > 0) status = state.BlockedNotice;

            lock (_gate)
            {
                _live = new PptLiveState
                {
                    Playing = playing,
                    File = playing ? file : "",
                    Slide = playing ? slide : 0,
                    Total = playing ? total : 0,
                    Subject = playing ? subject : "",
                    Status = status,
                };
                _liveAt = now;

                if (state.Status.Length > 0 && state.Status != _lastMessage)
                {
                    _lastMessage = state.Status;
                    _messageAt = now;
                }

                if (playing && file.Length > 0 && slide > 0)
                    SaveProgressLocked(file, subject, slide, total);
            }

            _lastState = state;

            if (_panelJumpAt != DateTime.MinValue)
            {
                if ((DateTime.UtcNow - _panelJumpAt).TotalSeconds > 20)
                {
                    _panelJumpAt = DateTime.MinValue;
                }
                else if (!string.IsNullOrEmpty(state.Status) && state.Status != "正在跳转…")
                {
                    _panelJumpAt = DateTime.MinValue;
                    _panel?.ShowStatus(state.Status);
                }
            }

            if (state.Status != _lastStatus)
            {
                _lastStatus = state.Status;
                _card?.ShowStatus(state.Status);
            }
            _card?.Apply(state);

            RaiseChanged();
        }
        catch (Exception ex)
        {
            AppLog.Catch("ppt-resume", "处理续播引擎状态", ex, LogLevel.Debug);
        }
    }

    private string DescribeState(CardState state, bool playing)
    {
        if (playing) return "正在放映。";
        if (state.DeckOpen) return "课件已打开，当前没有在放映。";

        try
        {
            if (PptBridge.SuiteIsRunning())
            {
                var name = PptBridge.SuiteName();
                return (name.Length > 0 ? name : "演示软件") + "已打开，当前没有在放映。";
            }
        }
        catch (Exception __ex) { AppLog.Catch("ppt", "PptResumeService.Events", __ex, LogLevel.Debug); }

        return "尚未检测到正在放映的课件。";
    }

    /// <summary>
    /// 这份课件属于哪个科目：① 之前记过就沿用；② 课表里正在上（或前后 45 分钟）的课；
    /// ③ 文件名里带了课表里的科目名（“第三单元_语文.pptx”也能认出来）。
    /// </summary>
    private string ResolveSubject(string file, DateTime now)
    {
        lock (_gate)
        {
            if (file.Length > 0 && _data.FileSubjects.TryGetValue(file, out var known) && known.Length > 0)
                return known;

            var lesson = CsesSchedule.FindLesson(_timetable, _data.SemesterStart, now);
            if (lesson is not null)
            {
                RememberFileSubjectLocked(file, lesson.Subject);
                return lesson.Subject;
            }

            var byName = MatchSubjectByNameLocked(file);
            if (byName.Length > 0)
            {
                RememberFileSubjectLocked(file, byName);
                return byName;
            }

            return "";
        }
    }

    private string MatchSubjectByNameLocked(string file)
    {
        if (_timetable is null || file.Length == 0) return "";

        var name = Path.GetFileNameWithoutExtension(SeewoBridge.DisplayName(file));
        if (name.Length == 0) return "";

        var best = "";
        foreach (var subject in _timetable.Subjects)
        {
            var candidate = (subject.Name ?? "").Trim();
            if (candidate.Length < 2) continue;      // 单字科目名太容易误命中
            if (candidate.Length <= best.Length) continue;
            if (name.IndexOf(candidate, StringComparison.OrdinalIgnoreCase) >= 0) best = candidate;
        }
        return best;
    }

    private void RememberFileSubjectLocked(string file, string subject)
    {
        if (file.Length == 0 || subject.Length == 0) return;
        if (_data.FileSubjects.TryGetValue(file, out var existing)
            && string.Equals(existing, subject, StringComparison.OrdinalIgnoreCase))
            return;

        _data.FileSubjects[file] = subject;
        PptResumeStore.Save(_data);
    }

    private void SaveProgressLocked(string file, string subject, int slide, int total)
    {
        if (subject.Length == 0 || file.Length == 0) return;

        if (!_data.Subjects.TryGetValue(subject, out var record))
        {
            record = new PptRecord();
            _data.Subjects[subject] = record;
        }

        if (string.Equals(record.File, file, StringComparison.OrdinalIgnoreCase)
            && record.Slide == slide && record.Total == total)
            return;

        record.File = file;
        record.Slide = slide;
        record.Total = total;
        record.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        _data.FileSubjects[file] = subject;
        PptResumeStore.Save(_data);
    }
}
