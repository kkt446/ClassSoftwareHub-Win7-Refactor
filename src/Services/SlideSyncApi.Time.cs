using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using ClassSoftwareHub.Desktop.SlideSync;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services
{
    public sealed partial class SlideSyncApi : IDisposable
    {
        private static string? TimetableText(JsonElement node)
        {
            return node.ValueKind switch
            {
                JsonValueKind.String => node.GetString(),
                JsonValueKind.Object or JsonValueKind.Array => node.GetRawText(),
                _ => null,
            };
        }

        private static string NormalizeWeeks(string? weeks)
        {
            var value = (weeks ?? "all").Trim().ToLowerInvariant();
            return value == "odd" || value == "even" ? value : "all";
        }

        private static bool TryTime(string? text, out TimeSpan time)
        {
            time = default;
            var value = (text ?? "").Trim();
            if (value.Length == 0) return false;

            return TimeSpan.TryParseExact(value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out time)
                   || TimeSpan.TryParseExact(value, @"hh\:mm", CultureInfo.InvariantCulture, out time)
                   || TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out time);
        }

        private static string FormatTime(TimeSpan time) => time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

        private static int WeekdayOf(DateTime date) => ((int)date.DayOfWeek + 6) % 7 + 1;

        private static string WeekdayName(int weekday) => weekday switch
        {
            1 => "周一",
            2 => "周二",
            3 => "周三",
            4 => "周四",
            5 => "周五",
            6 => "周六",
            _ => "周日",
        };

        private static string? IsoDateTime(DateTime? value) => value?.ToString(
            "yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        private static string SourceFileName(string? source)
        {
            var value = (source ?? "").Trim();
            if (value.Length == 0) return "";
            try { return Path.GetFileName(value); }
            catch { return ""; }
        }

        private static string? SourceUpdatedAt(string? source)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(source) && File.Exists(source))
                    return IsoDateTime(File.GetLastWriteTime(source));
            }
            catch (Exception __ex) { AppLog.Catch("ppt svc", "SlideSyncApi.Time", __ex, LogLevel.Debug); }
            return null;
        }

        private static string LiveFileName(string? file)
        {
            var value = file ?? "";
            if (value.Length == 0) return "";
            try
            {
                return SeewoBridge.IsSeewoKey(value)
                    ? SeewoBridge.DisplayName(value)
                    : Path.GetFileName(value);
            }
            catch { return ""; }
        }

    }
}
