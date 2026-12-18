namespace ClassSoftwareHub.Desktop.SlideSync.Ui;

/// <summary>
/// 整数矩形（L/T/R/B），与 Win32 RECT 同构。
/// 2026-12-18 从 <c>NativeOverlayCard.Interop.cs</c> 提成命名空间级类型：
/// 几何纯函数（<see cref="CardGeometry"/>）要能脱离 Win32 依赖被 SelfCheck 离线编译。
/// </summary>
public struct Rect32
{
    public int L, T, R, B;
    public Rect32(int l, int t, int r, int b) { L = l; T = t; R = r; B = b; }
    public int Right { get { return R; } }
    public int Top { get { return T; } }
    public int Height { get { return B - T; } }
}
