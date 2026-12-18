using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Diagnostics;
using ClassSoftwareHub.Desktop.Services.HubAi;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// HubAiPage 的**侧栏与动效**：分支状态、历史栏收起展开动画、网页开关、消息入场动画。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class HubAiPage
{
    /// <summary>当前正在生成的那个助手气泡（换会话/重开后重置）。</summary>
    private Bubble? _liveBubble;

    /// <summary>当前会话正在显示的那一支（根 → 叶子）。分支切换、分叉定位都靠它。</summary>
    private List<SessionEntry> _branch = new();

    /// <summary>
    /// 「下一次发送要分叉」的标记（编辑重发 / 重新生成用）。
    /// 分叉方式是"挂到某个父节点下再发"而不是截断上下文：
    /// 旧的那一支原样留在存档里，界面上用 ‹1/2› 切回来。
    /// </summary>
    private bool _forkPending;

    /// <summary>分叉要挂到哪个节点下（null = 从根开始，等于新开一支）。</summary>
    private string? _forkParentId;

    /// <summary>分叉时保留的前缀条数（父节点在分支里的下标 + 1）。</summary>
    private int _forkKeep;

    /// <summary>这次分叉要不要把输入框的文字当成一条新提问追加（重新生成时为 false）。</summary>
    private bool _forkAppendUser = true;

    /// <summary>
    /// 是否处于「编辑上一条重发」状态（↑ 键把上一条 user 消息拉回输入框）。
    /// ⭐ 提交时不再"截断那一轮"，而是以 <see cref="_editSource"/> 的父节点为新分支起点。
    /// </summary>
    private bool _editingFromHistory;

    /// <summary>「编辑重发」针对的存档节点（被拉回输入框的那条提问）。</summary>
    private SessionEntry? _editSource;

    /// <summary>最近一次采集的结果。对话时直接复用，不再重采（首屏那张卡已经采过一次）。</summary>
    private MachineSnapshot? _snapshot;

    /// <summary>
    /// 跑一轮问答。
    ///
    /// <para>
    /// 三个关键细节：
    /// <list type="number">
    ///   <item><b>节流刷新</b>：SSE 一个 token 一个回调，每次都赋 <c>TextBlock.Text</c> 会卡死，
    ///         这里按 80ms 合批。</item>
    ///   <item><b>换气泡</b>：模型可能先说话、再调工具、再说话。第二段必须换新气泡，
    ///         否则"我先看看磁盘"和最终结论会糊成一段。</item>
    ///   <item><b>贴底才跟随</b>：用户往上翻历史时不能强行拽到底。</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <summary>欢迎屏的建议卡：点一下就等于替用户把这句话发出去。</summary>
    /// <summary>
    /// 侧栏的滑入 / 滑出。
    ///
    /// <para>
    /// **布局由 IsVisible 决定，动画只负责位移与透明度**。
    /// 不能用「列宽 Auto + 动画面板 Width」：折叠后 Width 与 IsVisible 的状态会不一致，
    /// Auto 列仍按残留宽度占位，两栏明明收起了，内容却被挤到偏右。
    /// 现在：收起 = 播完淡出后设 <c>false</c>（列宽立刻归 0），展开 = 先 <c>true</c> 再滑进来。
    /// </para>
    /// <para>
    /// ⚠️ 移植：WinUI 的 <c>Storyboard + DoubleAnimation + EnableDependentAnimation</c> 在 Avalonia
    /// 里用 <see cref="Transitions"/>（改属性值即开始过渡）等价实现 —— Avalonia 没有"合成动画 /
    /// 非合成动画"的区分，也就不需要 EnableDependentAnimation。
    /// </para>
    /// </summary>
    /// <param name="exitX">收起时往哪边滑：左侧栏 -20、右侧栏 +20。</param>
    private static async void AnimateSidePanel(Control panel, bool collapse, double exitX)
    {
        try
        {
        if (panel.RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform();
            panel.RenderTransform = translate;
        }

        var duration = TimeSpan.FromMilliseconds(collapse ? 160 : 220);
        Easing easing = collapse ? new CubicEaseIn() : new CubicEaseOut();

        panel.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = duration,
                Easing = easing,
            },
        };

        translate.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.XProperty,
                Duration = duration,
                Easing = easing,
            },
        };

        if (collapse)
        {
            panel.Opacity = 0;
            translate.X = exitX;

            // 等过渡播完（时长与上面一致），再收起并复位
            await Task.Delay(duration);

            panel.Transitions = null;
            translate.Transitions = null;

            panel.IsVisible = false;

            // 恢复成"展开态"的初始值，下次滑入才不会从错误位置开始
            translate.X = 0;
            panel.Opacity = 1;
        }
        else
        {
            panel.IsVisible = true;
            panel.Opacity = 0;
            translate.X = exitX;

            // 延后一拍再改目标值，确保"起始值"已经生效，过渡才会真的播出来
            await Task.Delay(16);

            panel.Opacity = 1;
            translate.X = 0;
        }
        }
        catch (Exception ex)
        {
            AppLog.Catch("ui", "播放侧栏动画", ex, LogLevel.Debug);
        }
    }

    /// <summary>输入框聚焦：整块输入容器描边变强调色，模拟网页那边 `:focus-within` 的效果。</summary>
    /// <summary>联网开关：跟「思考」对等，只影响是否把搜索工具交给模型。</summary>
    private void WebToggle_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.HubAiWebEnabled = WebToggle.IsChecked ?? false;
        App.Settings.Save();
    }

    /// <summary>
    /// 新消息入场：淡入 + 上浮 10px。
    /// ⚠️ 移植：WinUI 里位移/透明度是**非合成动画**，必须开 `EnableDependentAnimation`；
    ///    Avalonia 的 <see cref="Transitions"/> 没有这个区分，照常改属性值即可。
    /// </summary>
    private static void PlayEnter(Control element)
    {
        if (element.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            element.RenderTransform = transform;
        }

        transform.Y = 10;
        element.Opacity = 0;

        element.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(220),
            },
        };

        transform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Duration = TimeSpan.FromMilliseconds(260),
                Easing = new CubicEaseOut(),
            },
        };

        // 延后一拍再改目标值，确保"起始值"已经生效（元素可能刚被加进视觉树）
        Dispatcher.UIThread.Post(() =>
        {
            element.Opacity = 1;
            transform.Y = 0;
        }, DispatcherPriority.Render);
    }

    /// <summary>收起 / 展开左侧历史栏</summary>
    private void ToggleHistory_Click(object? sender, RoutedEventArgs e)
    {
        var collapse = HistoryPanel.IsVisible;

        AnimateSidePanel(HistoryPanel, collapse, exitX: -20);

        App.Settings.Current.HubAiHistoryCollapsed = collapse;
        App.Settings.Save();
    }
}
