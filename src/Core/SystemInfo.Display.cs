using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using ClassSoftwareHub.Desktop.Platform;
using Microsoft.Win32;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Core;

public static partial class SystemInfo
{
    // ── 触摸：最大触控点数 ────────────────────────────────────
    private static string TouchText()
    {
        try
        {
            var n = NativeMethods.GetSystemMetrics(NativeMethodsEx.SM_MAXIMUMTOUCHES);   // SM_MAXIMUMTOUCHES
            return n > 0 ? $"{n} 点触控" : "不支持触控";
        }
        catch { return ""; }
    }

    // ── 显卡：适配器名（多显卡用 ｜ 分开） ─────────────────────
    private static string GpuText()
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return "";
            var names = new List<string>();
            foreach (var sub in cls.GetSubKeyNames().Where(n => n.All(char.IsDigit)).OrderBy(n => n))
            {
                using var k = cls.OpenSubKey(sub);
                var d = (k?.GetValue("DriverDesc") as string)?.Trim();
                if (!Blank(d) && !names.Contains(d!)) names.Add(d!);
            }
            var real = names.Where(n => !IsVirtualAdapter(n)).ToList();
            return string.Join(" ｜ ", (real.Count > 0 ? real : names).Take(2));
        }
        catch { return ""; }
    }

    private static bool IsVirtualAdapter(string name) =>
        name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Mirror", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Remote", StringComparison.OrdinalIgnoreCase);

    // ── 显存：显示适配器子键里的 qwMemorySize / MemorySize ─────
    private static string VramText()
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return "";
            long best = 0;
            foreach (var sub in cls.GetSubKeyNames().Where(n => n.All(char.IsDigit)))
            {
                using var k = cls.OpenSubKey(sub);
                if (k is null) continue;

                long v = k.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => l,
                    int i => (uint)i,
                    _ => 0,
                };
                if (v <= 0 && k.GetValue("HardwareInformation.MemorySize") is byte[] b && b.Length >= 4)
                    v = BitConverter.ToUInt32(b, 0);

                if (v > best) best = v;
            }
            return best > 0 ? Size(best) : "";
        }
        catch { return ""; }
    }

    // ── 显示器：厂家 + 型号 + 分辨率 + 刷新率 ──────────────────
    private static string MonitorText()
    {
        try
        {
            var name = MonitorModel();

            var devName = PrimaryDisplayName();
            var dm = new NativeMethodsEx.DEVMODE { dmSize = (ushort)Marshal.SizeOf<NativeMethodsEx.DEVMODE>() };
            if (devName.Length == 0 || !NativeMethodsEx.EnumDisplaySettings(devName, -1, ref dm))
                return name;

            var parts = new List<string>();
            if (name.Length > 0) parts.Add(name);
            if (dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0) parts.Add($"{dm.dmPelsWidth} × {dm.dmPelsHeight}");
            if (dm.dmDisplayFrequency > 1) parts.Add(dm.dmDisplayFrequency + " Hz");
            return string.Join(" · ", parts);
        }
        catch { return ""; }
    }

    private static string PrimaryDisplayName()
    {
        var dd = new NativeMethodsEx.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethodsEx.DISPLAY_DEVICE>() };
        for (uint i = 0; NativeMethodsEx.EnumDisplayDevices(null, i, ref dd, 0); i++)
        {
            const int attachedToDesktop = 0x00000001, primaryDevice = 0x00000004;
            if ((dd.StateFlags & attachedToDesktop) != 0 && (dd.StateFlags & primaryDevice) != 0)
                return dd.DeviceName ?? "";
            dd = new NativeMethodsEx.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethodsEx.DISPLAY_DEVICE>() };
        }
        return @"\\.\DISPLAY1";
    }

    /// <summary>从注册表里第一个有效 EDID 拿「厂家简称 + 型号」。</summary>
    private static string MonitorModel()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY");
            if (root is null) return "";
            foreach (var mfg in root.GetSubKeyNames())
            {
                using var mk = root.OpenSubKey(mfg);
                if (mk is null) continue;
                foreach (var inst in mk.GetSubKeyNames())
                {
                    using var ik = mk.OpenSubKey(inst + @"\Device Parameters");
                    if (ik?.GetValue("EDID") is not byte[] edid || edid.Length < 128) continue;

                    var vendor = EdidVendor(edid);
                    var model = EdidModel(edid);
                    if (model.Length == 0) model = mfg;   // 退回注册表键名（如 DEL4098）

                    var text = (vendor + " " + model).Trim();
                    if (text.Length > 0) return text;
                }
            }
        }
        catch (Exception __ex) { AppLog.Catch("core", "SystemInfo.Display", __ex, LogLevel.Debug); }
        return "";
    }

    private static readonly Dictionary<string, string> MonitorVendorZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DEL"] = "Dell", ["AUS"] = "ASUS", ["SAM"] = "Samsung", ["ACR"] = "Acer",
        ["LEN"] = "Lenovo", ["HPN"] = "HP", ["HWP"] = "HP", ["GSM"] = "LG",
        ["BNQ"] = "BenQ", ["MSI"] = "MSI", ["PHL"] = "Philips", ["VSC"] = "ViewSonic",
        ["HKC"] = "HKC", ["AOC"] = "AOC", ["CMN"] = "京东方", ["BOE"] = "京东方",
        ["AUO"] = "友达光电", ["INL"] = "InnoLux", ["SDC"] = "三星显示", ["LGD"] = "LG Display",
        ["CSO"] = "华星光电", ["HEC"] = "HEC", ["SHP"] = "夏普",
    };

    private static string EdidVendor(byte[] edid)
    {
        var v = (edid[8] << 8) | edid[9];
        var c1 = (char)(((v >> 10) & 0x1F) + 'A' - 1);
        var c2 = (char)(((v >> 5) & 0x1F) + 'A' - 1);
        var c3 = (char)((v & 0x1F) + 'A' - 1);
        var code = new string(new[] { c1, c2, c3 });
        return MonitorVendorZh.TryGetValue(code, out var zh) ? zh : code;
    }

    private static string EdidModel(byte[] edid)
    {
        foreach (var off in new[] { 54, 72, 90, 108 })
        {
            if (off + 18 > edid.Length) continue;
            if (edid[off] != 0 || edid[off + 1] != 0 || edid[off + 3] != 0xFC) continue;
            var sb = new StringBuilder();
            for (var i = off + 5; i < off + 18; i++)
            {
                if (edid[i] == 0x0A) break;
                if (edid[i] >= 0x20 && edid[i] < 0x7F) sb.Append((char)edid[i]);
            }
            var s = sb.ToString().Trim();
            if (s.Length > 0) return s;
        }
        return "";
    }

}
