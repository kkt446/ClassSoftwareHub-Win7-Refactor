using System;
using ClassSoftwareHub.Desktop.Platform;
using Microsoft.Win32;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Core;

public static partial class SystemInfo
{
    // ── 操作系统版本：10.0.26100.4188（64 位） ─────────────────
    private static string OsVersionText()
    {
        try
        {
            // CurrentMajorVersionNumber / CurrentMinorVersionNumber 是 **Win10 才有的注册表键**，
            //    Win7 上读不到；主/次版本改用 OsInfo.Raw（RtlGetVersion，真实内核 6.1.7601），
            //    build/UBR 仍走注册表。
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var raw = OsInfo.SimulateWin7 ? new Version(6, 1, 7601) : OsInfo.Version;
            var build = k?.GetValue("CurrentBuildNumber") as string ?? "";
            var ubr = k?.GetValue("UBR")?.ToString() ?? "";
            var version = $"{raw.Major}.{raw.Minor}.{build}";
            if (ubr.Length > 0) version += "." + ubr;
            var bits = Environment.Is64BitOperatingSystem ? "64 位" : "32 位";
            return $"{version}（{bits}）";
        }
        catch { return ""; }
    }

    // ── 安装日期 ─────────────────────────────────────────────
    private static string InstallDateText()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (k?.GetValue("InstallDate") is int secs && secs > 0)
                return DateTimeOffset.FromUnixTimeSeconds(secs).ToLocalTime().ToString("yyyy-MM-dd");
            if (k?.GetValue("InstallTime") is long ft && ft > 0)
                return DateTime.FromFileTime(ft).ToString("yyyy-MM-dd");
        }
        catch (Exception __ex) { AppLog.Catch("core", "SystemInfo.OS", __ex, LogLevel.Debug); }
        return "";
    }

}
