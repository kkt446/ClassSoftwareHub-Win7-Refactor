#if CSH_CONSOLE
using System;
using System.Runtime.InteropServices;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Platform;

internal static partial class DiagConsole
{
    // ── 控制台字号（只为让最上边那块 115 列的 ASCII 招牌能整块显示） ──
    //
    // 为什么单独改字号：win-x64 的默认控制台字体在 200% 缩放的屏幕上一个字要占 16px，
    //    990px 宽的黑窗只能排 60 来列 —— 招牌会被右边裁掉、只能看到半截。
    //    换成「Consolas 14px」之后同样宽度能排 130+ 列，招牌完整、日志也一行能多看 30 个字。
    // 取不到就算了（老系统 / 非经典控制台会直接失败）—— 绝不能因为它挂掉整个诊断台。

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ConsoleFontInfoEx
    {
        public int cbSize;
        public uint nFont;
        public Coord dwFontSize;
        public int FontFamily;
        public int FontWeight;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FaceName;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCurrentConsoleFontEx(IntPtr hConsoleOutput, bool bMaximumWindow,
        ref ConsoleFontInfoEx lpConsoleCurrentFontEx);

    /// <summary>
    /// 把控制台字体换成窄一点的等宽字体，保证 115 列招牌与长日志行都排得下。
    ///
    /// 字号必须**自适应**：同一句 SetCurrentConsoleFontEx 在不同 DPI 下换算不一样
    ///    （200% 缩放时请求 14 实际渲染成 30px 高，一行只排 78 列，115 列的招牌照样被裁）。
    ///    做法：逐档试字号 → 用 GetConsoleFontSize 量出**真实字形像素宽** → 算「屏幕宽度能排几列」，
    ///    够 118 列才收工。不能拿 Console.WindowWidth 当判据：刚把它设成 130，它当然报 130，
    ///    但窗口可能比屏幕还宽 —— 那样只是把右边顶到屏幕外，等于还是看不全。
    /// </summary>
    private static bool TryUseNarrowFont()
    {
        var hOut = GetStdHandle(-11);
        var heights = new short[] { 16, 14, 12, 11, 10, 9, 8 };

        foreach (var h in heights)
        {
            try
            {
                var info = new ConsoleFontInfoEx
                {
                    cbSize = Marshal.SizeOf<ConsoleFontInfoEx>(),
                    nFont = 0,
                    dwFontSize = new Coord { X = 0, Y = h },   // 宽度 0 = 由系统按字体比例算
                    FontFamily = 54,                           // FF_MODERN | TMPF_VECTOR | TMPF_TRUETYPE
                    FontWeight = 400,
                    FaceName = "Consolas",
                };

                if (!SetCurrentConsoleFontEx(hOut, false, ref info)) continue;

                // 把窗口开到 130 列，然后量「一列占多少像素」 = 窗口像素宽 / 实际列数。
                // 不能拿 GetConsoleFontSize 的字形宽当准：进程 DPI 不感知时它返回的是**逻辑**像素
                //    （200% 缩放下报 8px、实际渲染 16px），照它算会得出"排得下"的错误结论。
                try
                {
                    if (Console.BufferWidth < 140) Console.BufferWidth = 140;
                    if (Console.WindowWidth < 130) Console.WindowWidth = 130;
                }
                catch (Exception __ex) { AppLog.Catch("ui", "DiagConsole.Font", __ex, LogLevel.Debug); }

                // 判据：**只按招牌需要的列数（118）开窗口**，然后量窗口像素宽。
                //   · 排得下 ⇒ 窗口宽 ≈ 118×字宽，明显小于屏幕宽；
                //   · 排不下 ⇒ conhost 把窗口顶满屏幕，
                //     而 Console.WindowWidth 照样报 118 —— 所以只能看像素宽，不能看列数。
                //   门限要比"顶满屏幕"更严（screenW-40），否则会被那条"卡满"的边界骗过去。
                try { Console.WindowWidth = 118; } catch { continue; }

                var winPx = ConsoleWindowWidthPx();
                var screenW = GetSystemMetrics(0);              // SM_CXSCREEN
                if (winPx <= 0 || screenW <= 0) continue;

                if (winPx > screenW - 40) continue;   // 这一档放不下（窗口被顶满屏幕）→ 换更小的字号

                return true;                          // 118 列已完整落在屏内，115 列招牌必放得下
            }
            catch { /* 这一档不行就试下一档 */ }
        }

        return false;
    }

    /// <summary>控制台窗口的像素宽度（拿不到返回 0）。</summary>
    private static int ConsoleWindowWidthPx()
    {
        try
        {
            var h = GetConsoleWindow();
            if (h == IntPtr.Zero) return 0;
            if (!GetWindowRect(h, out var r)) return 0;
            return r.Right - r.Left;
        }
        catch { return 0; }
    }

    /// <summary>当前控制台窗口列数；没有真实控制台（重定向 / 无窗口）时返回 0。</summary>
    private static int SafeWidth()
    {
        try { return Console.WindowWidth; } catch { return 0; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Coord GetConsoleFontSize(IntPtr hConsoleOutput, uint nFont);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    /// <summary>取当前进程挂着的控制台窗口句柄（没有控制台时是 IntPtr.Zero）。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetConsoleWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect lpRect);
}
#endif
