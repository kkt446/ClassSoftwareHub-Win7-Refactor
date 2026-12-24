using System;
using System.IO;
using System.Runtime.InteropServices;
using ClassSoftwareHub.Desktop.Platform;
using Microsoft.Win32;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Core;

public static partial class SystemInfo
{
    // ── 虚拟内存 / 分页文件 ───────────────────────────────────
    // Windows 口径：虚拟内存总量 = 物理内存 + 分页文件（＝提交上限 CommitLimit）。
    private static string PageFileText()
    {
        try
        {
            if (!NativeMethodsEx.GetPerformanceInfo(out var pi, (uint)Marshal.SizeOf<NativeMethodsEx.PERFORMANCE_INFORMATION>())) return "";
            var page = (long)pi.PageSize;
            if (page <= 0) return "";

            var limitBytes = (long)pi.CommitLimit * page;                  // 虚拟内存总量
            var pageFileBytes = ((long)pi.CommitLimit - (long)pi.PhysicalTotal) * page;   // 分页文件大小

            var parts = new List<string> { $"共 {Size(limitBytes)}" };
            parts.Add(pageFileBytes > 0 ? $"分页文件 {Size(pageFileBytes)}" : "分页文件 未启用");
            return string.Join(" · ", parts);
        }
        catch { return ""; }
    }

    // ── 虚拟化是否开启 ────────────────────────────────────────
    // 注意：Hyper-V / VBS 跑起来后，固件层的虚拟化位会被监控程序挡住
    // （此时 IsProcessorFeaturePresent(PF_VIRT_FIRMWARE_ENABLED) 与 WMI 的
    //  VirtualizationFirmwareEnabled 都会报 false，但机器实际是开着的，
    //  任务管理器也会显示「已启用」）→ 所以要再把「监控程序在跑」当作已启用。
    private static string VirtualizationText()
    {
        try
        {
            if (NativeMethodsEx.IsProcessorFeaturePresent(21)) return "已启用";                     // PF_VIRT_FIRMWARE_ENABLED
            if (VbsEnabled() || HypervisorServicePresent()) return "已启用（Hyper-V 运行中）";
            return "未启用";
        }
        catch { return ""; }
    }

    private static bool VbsEnabled()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard");
            if (k is null) return false;
            if (k.GetValue("EnableVirtualizationBasedSecurity") is int v && v == 1) return true;

            using var s = k.OpenSubKey(@"Scenarios\HypervisorEnforcedCodeIntegrity");
            return s?.GetValue("Enabled") is int e && e == 1;
        }
        catch { return false; }
    }

    /// <summary>Hyper-V 监控程序在跑时，VMBus / 虚拟化平台驱动是存在的。</summary>
    private static bool HypervisorServicePresent()
    {
        try
        {
            foreach (var name in new[] { "VMBus", "vmbusr", "HvHost" })
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
                if (k is not null) return true;
            }
        }
        catch (Exception __ex) { AppLog.Catch("core", "SystemInfo.Tail", __ex, LogLevel.Debug); }
        return false;
    }

    // ── DirectX 版本 ─────────────────────────────────────────
    private static string DirectXText()
    {
        try
        {
            var dir = Environment.SystemDirectory;
            if (File.Exists(Path.Combine(dir, "d3d12.dll")) || File.Exists(Path.Combine(dir, "d3d12core.dll")))
                return "DirectX 12";
            if (File.Exists(Path.Combine(dir, "d3d11.dll")))
                return "DirectX 11";

            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
            var v = (k?.GetValue("Version") as string)?.Trim();
            return Blank(v) ? "" : "DirectX " + v;
        }
        catch { return ""; }
    }

    // ── 数值格式化 ────────────────────────────────────────────
    private static string Mb(long mb) => mb >= 1024 ? (mb / 1024d).ToString("0.#") + " GB" : mb + " MB";

    private static string Size(long bytes)
    {
        const double gb = 1024d * 1024d * 1024d;
        var g = bytes / gb;
        return g >= 1000 ? (g / 1024d).ToString("0.##") + " TB" : g.ToString("0.#") + " GB";
    }
}
