using System;
using System.Collections.Generic;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.SlideSync;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class PptResumeService
{
    // ── 状态 / 通知 ──────────────────────────────────────────────────────

    private void SetMessageLocked(string message)
    {
        _lastMessage = message ?? "";
        _messageAt = DateTime.Now;
    }

    private void SetMessage(string message)
    {
        lock (_gate) SetMessageLocked(message);
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { Changed?.Invoke(); } catch (Exception __ex) { AppLog.Catch("ppt", "PptResumeService.Status", __ex, LogLevel.Debug); }
            });
        }
        catch (Exception __ex) { AppLog.Catch("ppt", "PptResumeService.Status", __ex, LogLevel.Debug); }
    }

    private bool IsInTimetableLocked(string subject)
    {
        if (_timetable is null) return false;
        return _timetable.Subjects.Any(s =>
            string.Equals((s.Name ?? "").Trim(), subject, StringComparison.OrdinalIgnoreCase));
    }

    private static string DisplayNameOf(string file)
    {
        return SeewoBridge.IsSeewoKey(file)
            ? SeewoBridge.DisplayName(file)
            : Path.GetFileName(file);
    }

    private LessonTag ReadLessonTag()
    {
        var tag = new LessonTag();
        var now = DateTime.Now;
        tag.Weekday = ((int)now.DayOfWeek + 6) % 7 + 1;

        lock (_gate)
        {
            var lesson = CsesSchedule.FindLesson(_timetable, _data.SemesterStart, now);
            if (lesson is not null) tag.Subject = lesson.Subject;
        }

        return tag;
    }
}
