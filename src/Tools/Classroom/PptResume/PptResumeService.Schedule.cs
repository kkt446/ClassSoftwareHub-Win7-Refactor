using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// PptResumeService 的**课表与节次查询**：当前/下一节课、进行中课程判定、周次与时间解析。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class PptResumeService
{
    public PptLesson? CurrentLesson(DateTime? now = null)
    {
        EnsureStarted();
        lock (_gate)
        {
            return CsesSchedule.FindLesson(_timetable, _data.SemesterStart, now ?? DateTime.Now);
        }
    }

    /// <summary>严格当前课：start ≤ now &lt; end，不带任何前后宽限。</summary>
    public PptScheduledLesson? CurrentOngoingLesson(DateTime? now = null)
    {
        EnsureStarted();
        lock (_gate)
        {
            return FindOngoingLessonLocked(now ?? DateTime.Now);
        }
    }

    /// <summary>下一节严格未来的课（start &gt; now），最多向后查两周以覆盖单双周。</summary>
    public PptScheduledLesson? NextLesson(DateTime? now = null)
    {
        EnsureStarted();
        lock (_gate)
        {
            return FindNextLessonLocked(now ?? DateTime.Now);
        }
    }

    private PptScheduledLesson? FindOngoingLessonLocked(DateTime now)
    {
        var table = _timetable;
        if (table is null) return null;

        var weekday = WeekdayOf(now);
        var parity = CsesSchedule.WeekParity(_data.SemesterStart, now);
        foreach (var schedule in table.Schedules)
        {
            if (schedule.EnableDay != weekday) continue;
            if (!ScheduleApplies(schedule, parity)) continue;

            foreach (var item in schedule.Classes)
            {
                var lesson = CreateScheduledLesson(schedule, item, now.Date, true);
                if (lesson is not null && now >= lesson.StartAt && now < lesson.EndAt)
                    return lesson;
            }
        }

        return null;
    }

    private PptScheduledLesson? FindNextLessonLocked(DateTime now)
    {
        var table = _timetable;
        if (table is null) return null;

        PptScheduledLesson? best = null;
        for (var offset = 0; offset < 14; offset++)
        {
            var date = now.Date.AddDays(offset);
            var weekday = WeekdayOf(date);
            var parity = CsesSchedule.WeekParity(_data.SemesterStart, date);

            foreach (var schedule in table.Schedules)
            {
                if (schedule.EnableDay != weekday) continue;
                if (!ScheduleApplies(schedule, parity)) continue;

                foreach (var item in schedule.Classes)
                {
                    var lesson = CreateScheduledLesson(schedule, item, date, false);
                    if (lesson is null || lesson.StartAt <= now) continue;
                    if (best is null || lesson.StartAt < best.StartAt) best = lesson;
                }
            }
        }

        return best;
    }

    private static PptScheduledLesson? CreateScheduledLesson(
        CsesDaySchedule schedule, CsesClass item, DateTime date, bool ongoing)
    {
        var subject = (item.Subject ?? "").Trim();
        if (subject.Length == 0) return null;
        if (!TryTime(item.StartTime, out var start) || !TryTime(item.EndTime, out var end)) return null;
        if (end <= start) return null;

        return new PptScheduledLesson
        {
            Subject = subject,
            Date = date,
            Weekday = schedule.EnableDay,
            Weeks = NormalizeWeeks(schedule.Weeks),
            Start = start,
            End = end,
            Ongoing = ongoing,
        };
    }

    private static bool ScheduleApplies(CsesDaySchedule schedule, string? parity)
    {
        var weeks = NormalizeWeeks(schedule.Weeks);
        return weeks == "all" || parity is null || weeks == parity;
    }

    private static string NormalizeWeeks(string? weeks)
    {
        var value = (weeks ?? "all").Trim().ToLowerInvariant();
        return value == "odd" || value == "even" ? value : "all";
    }

    private static int WeekdayOf(DateTime date) => ((int)date.DayOfWeek + 6) % 7 + 1;

    private static bool TryTime(string? text, out TimeSpan time)
    {
        time = default;
        var value = (text ?? "").Trim();
        if (value.Length == 0) return false;

        return TimeSpan.TryParseExact(value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out time)
               || TimeSpan.TryParseExact(value, @"hh\:mm", CultureInfo.InvariantCulture, out time)
               || TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out time);
    }
}
