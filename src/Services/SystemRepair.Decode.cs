using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ClassSoftwareHub.Desktop.Core;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop.Services;

public static partial class SystemRepair
{
    // ══════════════════════════════════════════════════════════════════════════
    //  输出解码
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 进度整行的形状。两种都要认，缺一种日志就会被进度行灌满：
    /// <list type="bullet">
    ///   <item>方括号进度条 —— <c>[====25.0%====]</c>（DISM）、<c>[    20.0%    ]</c>；</item>
    ///   <item>文字进度 —— <c>验证 25% 完成。</c>（**中文版 sfc 就是这个形式，没有方括号**）、<c>Verification 25% complete.</c>。</item>
    /// </list>
    /// ⛔ 必须**整行**匹配，别拿"含百分号"当判据 —— 结束摘要里也带百分号，那样会被当进度吞掉。
    /// </summary>
    private static readonly Regex ProgressLine = new(
        @"^(?:[\[\s=]*\d{1,3}(?:[.,]\d+)?%[\s=\]]*|.{0,24}?\d{1,3}(?:[.,]\d+)?%\s*(?:完成|complete)[.。]?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PercentValue =
        new(@"(\d{1,3})(?:[.,]\d+)?%", RegexOptions.Compiled);

    /// <summary>
    /// 按控制台代码页解码。<br/>
    /// ⛔⛔ <b>不能用 <c>Encoding.GetEncoding(936)</c></b>：.NET 的代码页表在
    /// <c>System.Text.Encoding.CodePages</c> 那个包里，本项目没引用它，直接调会抛
    /// <c>NotSupportedException</c>（实测本机输出目录里确实没有这个程序集）。
    /// ⛔ 也不能指望 <c>chcp 65001</c> 让子进程改吐 UTF-8 —— 实测只对一部分工具有效，
    /// <c>net.exe</c> 完全不理它，会当场变成乱码。走系统 API 拿同一张表最稳。
    /// <para>
    /// ⛔⛔ <b><c>ExactSpelling = true</c> 一个都不能少</b>：.NET 默认（ExactSpelling 为 false）
    /// 会按 CharSet 去猜导出名 —— <c>CharSet.Unicode</c> 下会去找 <c>MultiByteToWideCharW</c>，
    /// 而 kernel32 里的真实导出名就是 <c>MultiByteToWideChar</c>（没有 A/W 后缀）。
    /// 猜不到就抛 EntryPointNotFoundException，于是整条链路**静默退回 UTF-8**，
    /// 中文输出全变成「��」—— 2026-10-16 实测踩到过，症状极隐蔽。
    /// </para>
    /// </summary>
    [DllImport("kernel32.dll", EntryPoint = "MultiByteToWideChar",
        CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage, uint dwFlags, byte[]? lpMultiByteStr, int cbMultiByte,
        [Out] char[]? lpWideCharStr, int cchWideChar);

    private static uint _codePage;

    /// <summary>
    /// 系统级的 OEM 代码页（中文系统 = 936）。
    /// <para>
    /// ⛔⛔ <b>为什么不去问 Win32 的 <c>GetACP</c> / <c>GetOEMCP</c>：</b>这两个 API 报的是
    /// **本进程**的活动代码页，而本应用的 <c>app.manifest</c> 里有
    /// <c>&lt;activeCodePage&gt;UTF-8&lt;/activeCodePage&gt;</c> —— 实测在本进程里它们都返回
    /// <b>65001</b>，而 <c>cmd.exe</c> 子进程吐出来的仍然是系统 GBK。
    /// 照 65001 解就是满屏「��」（2026-10-16 实测踩到过，症状是"输出全是乱码但程序不报错"）。
    /// </para>
    /// <para>
    /// ⛔ 也别指望给子进程 <c>chcp 65001</c>：实测只对一部分工具有效，
    /// <c>net.exe</c> 完全不理它，会当场变成乱码。权威来源是注册表里那条系统设置。
    /// </para>
    /// </summary>
    private static uint ReadSystemOemCodePage()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Nls\CodePage", writable: false);

            if (key?.GetValue("OEMCP") is string text
                && uint.TryParse(text, out var codePage) && codePage > 0)
            {
                return codePage;
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("repair", "读取系统 OEM 代码页", ex, LogLevel.Debug);
        }

        return 0;
    }

    /// <summary>控制台输出的代码页。注册表 → 托管区域设置 → UTF-8 依次兜底，并把探测值打进日志。</summary>
    private static uint ConsoleCodePage
    {
        get
        {
            if (_codePage != 0) return _codePage;

            var fromRegistry = ReadSystemOemCodePage();

            var fromCulture = 0;
            try
            {
                fromCulture = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
            }
            catch (Exception ex)
            {
                AppLog.Catch("repair", "读取 CurrentCulture.OEMCodePage", ex, LogLevel.Debug);
            }

            AppLog.Info("repair", $"代码页探测｜注册表 OEMCP={fromRegistry}｜托管 OEMCodePage={fromCulture}");

            _codePage = fromRegistry != 0 ? fromRegistry
                      : fromCulture > 0 ? (uint)fromCulture
                      : 65001;

            AppLog.Info("repair", $"控制台输出解码｜代码页={_codePage}");
            return _codePage;
        }
    }

    private static bool _decodeWarned;

    private static string Decode(List<byte> bytes)
    {
        if (bytes.Count == 0) return "";

        var raw = bytes.ToArray();

        try
        {
            var need = MultiByteToWideChar(ConsoleCodePage, 0, raw, raw.Length, null, 0);
            if (need > 0)
            {
                var chars = new char[need];
                var got = MultiByteToWideChar(ConsoleCodePage, 0, raw, raw.Length, chars, need);
                if (got > 0) return new string(chars, 0, got);
            }

            WarnDecodeOnce($"MultiByteToWideChar 返回 {need}");
        }
        catch (Exception ex)
        {
            WarnDecodeOnce($"解码输出失败（{ex.GetType().Name}）");
        }

        return Encoding.UTF8.GetString(raw);
    }

    /// <summary>⛔ 只报一次 —— 输出可能上千行，每行都记会把日志淹掉。</summary>
    private static void WarnDecodeOnce(string reason)
    {
        if (_decodeWarned) return;
        _decodeWarned = true;
        AppLog.Warn("repair", $"控制台输出解码回退｜原因={reason}｜实际=UTF-8｜影响=中文输出会出现乱码");
    }
}
