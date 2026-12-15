#if CSH_CONSOLE
using System;
using System.Diagnostics;

namespace ClassSoftwareHub.Desktop.Platform;

internal static partial class DiagConsole
{
    /// <summary>
    /// 把 Avalonia 内部 Trace 日志接到控制台。
    ///
    /// 必须过滤：<c>LogToTrace</c> 一开详细级别，<c>[Layout]</c> 就每帧刷好几条，
    ///    十几秒就能把真正有用的诊断行顶出屏幕。排障要的是「平台/字体/绑定哪儿不对」，
    ///    不是布局管理器的心跳。
    /// </summary>
    private sealed class AvaloniaTraceListener : TraceListener
    {
        /// <summary>噪音区域黑名单（用黑名单而不是白名单，免得漏掉没见过的关键告警）。</summary>
        private static readonly string[] Muted = { "[Layout]", "[Render]" };

        /// <summary>只收整行 —— 半行拼接出来的日志读起来毫无意义。</summary>
        public override void Write(string? message) { }

        public override void WriteLine(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;

            // Avalonia 的日志一律以 "[区域]" 开头，不是这个形状的就是别的库的 Trace，放行也无妨。
            if (!message.StartsWith('[')) return;

            foreach (var m in Muted)
                if (message.StartsWith(m, StringComparison.Ordinal)) return;

            Line("  · Avalonia " + message.Trim(), Kind.Trace);
        }
    }
}
#endif
