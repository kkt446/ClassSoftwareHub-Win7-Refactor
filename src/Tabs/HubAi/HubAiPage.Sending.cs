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
/// HubAiPage 的**发送与工具审批**：发送主流程、会话运行、成功/失败收尾、工具审批和工具清单加载。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class HubAiPage
{
    private async Task SendAsync()
    {
        // ⛔ 五个调用点都是 `_ = SendAsync()` / `Post(() => _ = SendAsync())` 这种
        //    不管结果的形式。这个方法体里 AiModelStore.Active、MachineProbe.CollectAsync、
        //    LoadTools、rt.Start 全都没兜 —— 一旦抛，任务异常没人观察（日志里什么都没有），
        //    而且 _busy 会一直停 true，输入框此后再也发不出去，只能重开页面。
        //    在入口兜住，异常至少能落进日志、界面也能恢复。
        try
        {
            await SendCoreAsync();
        }
        catch (Exception ex)
        {
            AppLog.Exception("hubai", ex, "发送消息");
            AddNotice("发送失败：" + ex.Message);
        }
        finally
        {
            // 走 SetBusy 而不是直接写 _busy —— 它同时要把输入框解锁、
            // 把「停止」换回「发送」、清掉「正在思考」状态。只置 _busy=false 的话
            // 界面会停在"停止"姿态且输入框一直禁用，等于没恢复。
            SetBusy(false);
        }
    }

    private async Task SendCoreAsync()
    {
        var text = HubAiInput.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;

        // 看历史时留下的「本次对话共 N tokens」页脚要清掉 ——
        // 它属于上一段对话，留在顶部会与新消息混淆。
        foreach (var stale in HubAiMessages.Children.OfType<TextBlock>()
                     .Where(t => t.Tag as string == HistoryFooterTag).ToList())
        {
            HubAiMessages.Children.Remove(stale);
        }

        var model = AiModelStore.Active;
        if (model is null)
        {
            AddNotice("尚未添加模型。请到「设置 → Hub AI → 模型服务」添加一个。");
            return;
        }

        var cfg = model.ToConfig(SecretStore.Load(model.EffectiveSecretId));

        if (!cfg.IsUsable)
        {
            AddNotice("当前模型的配置不完整。请到「设置 → Hub AI → 模型服务」填写服务地址与模型名称。");
            return;
        }

        // 同一条会话同时只允许一条流。HubAiRuntime.Start 也会挡，但那是不声不响地 return，
        // 页面这边就会一直停在"生成中"（插进去的用户气泡永远等不到回答）。
        if (_runtime.IsRunning)
        {
            AddNotice("这一条还在生成中，请等它结束，或先点停止。");
            return;
        }

        // ⭐ 编辑重发不再"截断重写"，而是**新开一支**：旧的提问和它的回答原样留在存档里，
        //    界面上用 ‹1/2› 切回来。
        if (_editingFromHistory)
        {
            _editingFromHistory = false;
            if (_editSource is not null) ForkForEdit(_editSource);
            _editSource = null;
        }

        // 上下文按会话隔离：发送前取（或建）当前会话的运行时。
        _runtime = HubAiRuntime.For(_currentSessionId);
        BindRuntime(_runtime);
        var rt = _runtime;

        var sessionAtStart = _currentSessionId;

        // ⭐ 分叉发送：新节点挂在指定父节点下（编辑重发 = 旧提问的父节点、重新生成 = 同一个提问）。
        //    正常续聊：挂在当前分支的叶子上。⛔ 正常续聊不能传 null —— SaveBranch 里 null 等于
        //    "从根起"，续聊的新节点会与之前的存档断开，整棵树碎成一段段孤链（上游 insider 版的实际行为）。
        string? forkParentId;
        bool appendUser;

        if (_forkPending)
        {
            forkParentId = _forkParentId;
            appendUser = _forkAppendUser;
            var forkKeep = _forkKeep;

            _forkPending = false;
            _forkAppendUser = true;
            _forkParentId = null;

            // 上下文截到分叉点：旧分支的内容不能带进这一轮，否则模型会同时看到"两条并行的问题"
            var prefix = forkKeep <= 0
                ? new List<SessionEntry>()
                : _branch.Take(forkKeep).ToList();

            rt.Chat.Restore(prefix.Select(ToMessage));
        }
        else
        {
            forkParentId = CurrentLeafId(sessionAtStart);
            appendUser = true;
        }

        HubAiInput.Text = string.Empty;
        SetBusy(true);
        _lastUserText = text;

        // 重新生成时不补提问气泡 —— 那一条本来就在界面上
        if (appendUser) HubAiMessages.Children.Add(MakeBubble(text, alignRight: true));

        // 一旦开始对话，欢迎屏收起、本机状态显示出来
        WelcomePanel.IsVisible = false;
        SidePanel.IsVisible = true;

        // 这一轮的气泡：运行时有变化就往它里面刷（切走再回来也能接上）
        var bubble = NewAssistantBubble();
        _liveBubble = bubble;

        // ⚠️ 先把"这条消息属于哪段存档"钉住：下面采集本机概况是 await 的，几百毫秒里
        //    用户完全可能已经切到别的会话；等回来再读页面字段，存档就写进别人那段了。
        var sessionId = sessionAtStart;

        var snapshot = _snapshot ?? await MachineProbe.CollectAsync();
        _snapshot = snapshot;

        // 记下"这一轮开始前上下文有多少条"：收尾时多出来的部分才是这一轮新产生的节点
        var before = rt.Chat.Snapshot().Count;

        // ⛔ 不 await、不等结果 —— 交给运行时在后台跑。
        //    页面切走 / 切会话都不影响它跑完；回来重新订阅 Changed 就能看到实时内容。
        rt.Start(
            cfg,
            snapshot,
            LoadTools(),
            text,
            onCompleted: doneUsage => OnUi(() => FinishRun(rt, sessionId, forkParentId, before, bubble, doneUsage)),
            onFailed: ex => OnUi(() => FailRun(rt, sessionId, forkParentId, before, bubble, ex)),
            appendUserMessage: appendUser,
            approveTool: ApproveToolAsync);
    }

    /// <summary>
    /// 一轮问答收尾（成功 / 用户停止都走这里）。
    /// 单独抽出来是因为 <see cref="HubAiRuntime.Start"/> 是**不等待**的：try/finally 结构
    /// 不再成立，收尾动作由回调触发。
    /// <para>
    /// rt / sessionId / bubble 都是**发起时**钉住的，不能改成读页面字段：
    /// 这一轮可能在后台跑完，那时用户早已切走，读页面字段会把结果写进别的会话。
    /// </para>
    /// </summary>
    private void FinishRun(HubAiRuntime rt, string? sessionId, string? forkParentId, int before,
                           Bubble? bubble, AiUsage usage, string? emptyText = "（已停止）")
    {
        // 只有页面还停在这条运行时上，才允许动界面
        var onScreen = ReferenceEquals(rt, _runtime);

        if (onScreen)
        {
            ShowStatus(null);
            RenderSoftwareHits();
            RenderActions(rt);
            SetBusy(false);
        }

        var body = rt.LiveBody;

        if (onScreen && bubble is not null)
        {
            // 一个 token 都没收到就结束了：把"已停止"写在气泡里，别留个空胶囊
            if (string.IsNullOrWhiteSpace(body))
            {
                if (emptyText is not null) MarkdownText.Apply(bubble.Body, emptyText);
            }
            else
            {
                // ⚠️ 最后那一小段增量可能被 PaintLive 的 80ms 节流吃掉 —— 收尾补一次全量重绘
                MarkdownText.Apply(bubble.Body, body);
            }

            bubble.Box.IsVisible = true;
            FinishBubble(bubble, usage, body);

            if (ReferenceEquals(_liveBubble, bubble)) _liveBubble = null;
        }

        PersistSession(rt, sessionId, forkParentId, before, usage);
    }

    /// <summary>请求失败：先把错误写清楚，再走统一的收尾（存档它已经生成的半截内容）。</summary>
    private void FailRun(HubAiRuntime rt, string? sessionId, string? forkParentId, int before,
                         Bubble bubble, Exception ex)
    {
        AppLog.Exception("hubai", ex, $"对话请求｜会话={sessionId ?? "(新建)"}｜已有气泡={before}");

        var onScreen = ReferenceEquals(rt, _runtime);

        if (onScreen)
        {
            AddNotice("请求失败：" + ex.Message);

            // 一个字都没生成出来 → 把错误顶在气泡里，否则那个气泡是空的
            if (string.IsNullOrWhiteSpace(rt.LiveBody))
                MarkdownText.Apply(bubble.Body, ex.Message);
        }

        FinishRun(rt, sessionId, forkParentId, before, bubble, AiUsage.Empty, emptyText: null);
    }

    /// <summary>当前是否已经有一个授权框在等（同一时刻只允许一个）。</summary>
    private bool _approvalOpen;

    /// <summary>
    /// 会改动系统的工具执行前的确认框。
    /// <para>
    /// ⛔ 默认动作是**拒绝**（DefaultButton = Close，Esc / 回车都不会误放行）。
    /// ⚠️ 运行时在后台线程回调，这里必须先切回 UI 线程再弹窗。
    /// ⚠️ 移植：FA 的 ContentDialog 直接 ShowAsync()，无需 XamlRoot。
    /// </para>
    /// </summary>
    /// <returns>true = 用户允许。</returns>
    private Task<bool> ApproveToolAsync(string id, string arguments)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        OnUi(async () =>
        {
            if (_approvalOpen)
            {
                tcs.TrySetResult(false);
                return;
            }

            _approvalOpen = true;

            try
            {
                var detail = string.IsNullOrWhiteSpace(arguments) ? "（无参数）" : arguments.Trim();
                if (detail.Length > 400) detail = detail[..400] + "…";

                var content = new StackPanel { Spacing = 8 };

                content.Children.Add(new TextBlock
                {
                    Text = $"助手要执行「{id}」，这个操作会改动本机状态。",
                    TextWrapping = TextWrapping.Wrap,
                });

                content.Children.Add(new TextBlock
                {
                    Text = detail,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                });

                var dialog = new ContentDialog
                {
                    Title = "允许这次操作？",
                    Content = content,
                    PrimaryButtonText = "允许",
                    CloseButtonText = "拒绝",
                    DefaultButton = ContentDialogButton.Close,
                };

                var result = await dialog.ShowAsync();
                tcs.TrySetResult(result == ContentDialogResult.Primary);
            }
            catch (Exception ex)
            {
                AppLog.Exception("hubai", ex, "工具授权对话框｜处置=异常按拒绝处理");
                tcs.TrySetResult(false);
            }
            finally
            {
                _approvalOpen = false;
            }
        });

        return tcs.Task;
    }

    /// <summary>启用的工具。总闸关着、或工具包没装，都返回空 —— 模型于是只能看着体检单回答。</summary>
    private static IReadOnlyList<ToolDefinition> LoadTools() => ActiveTools.Load();
}
