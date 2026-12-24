using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Controls.Shapes;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// SnipOverlayWindow 的**落地与收尾**：完成/取消、提交选区/悬停/滚动截屏/全屏、进入编辑窗、窗口移动缩放和日志。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SnipOverlayWindow
{
    // ── 落地：裁剪 + 进编辑窗 ─────────────────────────────────

    private void Done_Click(object? sender, RoutedEventArgs e)
    {
        if (_sel is Rect s && s.Width >= 4 && s.Height >= 4) CommitRect(s);
    }

    private void CancelSel_Click(object? sender, RoutedEventArgs e) => Cancel();

    private void CommitRect(Rect selDip)
    {
        var px = (int)Math.Round(selDip.X * _scale);
        var py = (int)Math.Round(selDip.Y * _scale);
        var pw = Math.Max(1, (int)Math.Round(selDip.Width * _scale));
        var ph = Math.Max(1, (int)Math.Round(selDip.Height * _scale));

        if (_mode == SnipMode.Scroll)
        {
            CommitScrollRegion(px, py, pw, ph);
            return;
        }

        CommitRegion(px, py, pw, ph, "矩形");
    }

    private void CommitHover()
    {
        var frame = _frame;
        var dip = _hoverDip;
        if (frame is null || dip is null)
        {
            Log("窗口方式：光标下没找到窗口");
            return;
        }

        var px = (int)Math.Round(dip.Value.X * _scale);
        var py = (int)Math.Round(dip.Value.Y * _scale);
        var pw = Math.Max(1, (int)Math.Round(dip.Value.Width * _scale));
        var ph = Math.Max(1, (int)Math.Round(dip.Value.Height * _scale));
        CommitRegion(px, py, pw, ph, "窗口");
    }

    /// <summary>
    /// 长截屏（上游 2026-12-06 重做）：框一块**任意区域**，交出屏幕坐标，之后由用户自己滚。
    ///
    /// <para>
    /// ⚠️ 必须**先关掉框选层**再交给会话：这一层铺满全屏还置顶，
    /// 留着它会吃掉滚轮消息，也会把自己照进每一帧里。
    /// </para>
    /// </summary>
    private void CommitScrollRegion(int px, int py, int pw, int ph)
    {
        var frame = _frame;
        if (frame is null) { Cancel(); return; }

        var screenX = frame.X + px;
        var screenY = frame.Y + py;

        Log($"长截屏区域：{pw}×{ph} @{screenX},{screenY}");
        Close();

        _ = StartScrollAsync(screenX, screenY, pw, ph);
    }

    private static async Task StartScrollAsync(int x, int y, int w, int h)
    {
        try
        {
            // 等框选层真的消失（关窗有淡出，首帧带着遮罩会把固定条判错）
            await Task.Delay(400);
            ScrollCaptureBar.Show(x, y, w, h);
        }
        catch (Exception ex)
        {
            Log("长截屏启动失败: " + ex);
        }
    }

    private void CommitFullscreen()
    {
        var frame = _frame;
        if (frame is null) { Cancel(); return; }
        CommitRegion(0, 0, frame.Width, frame.Height, "全屏");
    }

    /// <summary>裁 frame 上的一块（帧内物理像素）→ 打开编辑窗，然后关掉框选层。</summary>
    private void CommitRegion(int px, int py, int pw, int ph, string how)
    {
        var frame = _frame;
        if (frame is null) { Cancel(); return; }

        var bmp = ScreenCapture.ToBmp(frame, px, py, pw, ph);
        var screenX = frame.X + px;
        var screenY = frame.Y + py;

        Close();

        if (bmp is null)
        {
            Log("裁剪失败");
            return;
        }

        Log($"截屏({how})：{pw}x{ph} @{screenX},{screenY}");
        _ = FinishAsync(frame, px, py, pw, ph);
    }

    private static async Task FinishAsync(ScreenFrame frame, int cropX, int cropY, int cropW, int cropH)
    {
        try
        {
            // 截完直接进编辑窗（涂鸦/几何/文字/马赛克 → 复制 / 保存 / 钉图）
            SnipEditorWindow.Open(frame, cropX, cropY, cropW, cropH);
            await Task.CompletedTask;
            TeachingActions.RefocusPrevious();
        }
        catch (Exception ex)
        {
            Log("打开编辑窗失败: " + ex);
        }
    }

    private void Cancel()
    {
        Log("截屏取消");
        Close();
    }

    private double DpiScale()
    {
        try
        {
            if (RenderScaling > 0) return RenderScaling;
        }
        catch (Exception __ex) { AppLog.Catch("ui", "SnipOverlayWindow.Commit", __ex, LogLevel.Debug); }
        return 1.0;
    }

    // ── Win32 窗口操作（无边框窗口外框 = 客户区，物理像素）────

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private void MoveResizeWin(int x, int y, int w, int h)
    {
        var hwnd = Backdrop.TryGetHwnd(this);
        if (hwnd == IntPtr.Zero) return;
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static void Log(string msg) => ScreenCapture.Log(msg);
}
