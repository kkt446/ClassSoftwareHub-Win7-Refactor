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
/// HubAiPage 的**模型与思考参数控件**：加载模型/思考档位、可用性刷新、选择变更、启用入口、发送按钮和输入框快捷键。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class HubAiPage
{
    // ══════════════════════════════════════════════════════
    //  模型 / 思考参数就地切换（2026-10-18）
    // ══════════════════════════════════════════════════════

    /// <summary>回填下拉时压住 SelectionChanged，否则进页就写一遍盘。</summary>
    private bool _loadingPickers;

    private void LoadPickers()
    {
        _loadingPickers = true;
        try
        {
            AiModelStore.EnsureMigrated();
            EnsureEffortItems();

            // 只列出用户配置过的模型
            ModelPicker.Items.Clear();
            foreach (var entry in AiModelStore.All)
                ModelPicker.Items.Add(new ComboBoxItem { Content = entry.Name, Tag = entry.Id });

            var active = AiModelStore.Active;

            if (active is null)
            {
                ModelPicker.PlaceholderText = "尚未配置模型";
                ThinkToggle.IsEnabled = false;
                EffortPicker.IsEnabled = false;
                return;
            }

            ModelPicker.SelectedItem = ModelPicker.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => (string?)i.Tag == active.Id);

            ThinkToggle.IsChecked = active.Thinking;
            EffortPicker.SelectedIndex = active.Effort switch { "low" => 0, "max" => 2, _ => 1 };

            UpdatePickerAvailability();
        }
        finally
        {
            _loadingPickers = false;
        }
    }

    private void EnsureEffortItems()
    {
        if (EffortPicker.Items.Count > 0) return;

        EffortPicker.Items.Add(new ComboBoxItem { Content = "轻度", Tag = "low" });
        EffortPicker.Items.Add(new ComboBoxItem { Content = "标准", Tag = "high" });
        EffortPicker.Items.Add(new ComboBoxItem { Content = "最深", Tag = "max" });
    }

    /// <summary>按当前模型的能力决定哪些控件可点。<c>glm-5.3</c> 这类强制思考的模型连开关都要锁死。</summary>
    private void UpdatePickerAvailability()
    {
        var entry = AiModelStore.Active;
        if (entry is null) return;

        var profile = AiProviders.ById(entry.ProviderId).ThinkingProfile;

        ThinkToggle.IsEnabled = profile.SupportsToggle && !profile.ForcedThinking;
        EffortPicker.IsEnabled = profile.SupportsEffort && entry.Thinking;

        if (profile.ForcedThinking) ThinkToggle.IsChecked = true;

        ToolTip.SetTip(ThinkToggle, profile switch
        {
            { ForcedThinking: true } => "该模型强制思考，无法关闭",
            { SupportsToggle: false } => "该服务商没有思考开关",
            _ => "开启后模型会先思考再回答，思考过程显示在气泡上方",
        });
    }

    private void ModelPicker_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingPickers) return;
        if (ModelPicker.SelectedItem is not ComboBoxItem { Tag: string id }) return;

        AiModelStore.Activate(id);

        _loadingPickers = true;
        try
        {
            var entry = AiModelStore.Active;
            if (entry is not null)
            {
                ThinkToggle.IsChecked = entry.Thinking;
                EffortPicker.SelectedIndex = entry.Effort switch { "low" => 0, "max" => 2, _ => 1 };
            }

            UpdatePickerAvailability();
        }
        finally
        {
            _loadingPickers = false;
        }

        AppLog.Step("hubai", $"切换模型｜条目={AiModelStore.Active?.Name}｜模型={AiModelStore.Active?.Model}");
    }

    private void ThinkToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_loadingPickers || AiModelStore.Active is not { } entry) return;

        entry.Thinking = ThinkToggle.IsChecked == true;
        AiModelStore.SaveEntry(entry);

        UpdatePickerAvailability();
    }

    private void EffortPicker_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingPickers || AiModelStore.Active is not { } entry) return;
        if (EffortPicker.SelectedItem is not ComboBoxItem { Tag: string effort }) return;

        entry.Effort = effort;
        AiModelStore.SaveEntry(entry);
    }

    /// <summary>
    /// 跳到 Hub AI 设置页。
    /// 与上游一致：走 <c>App.MainWindow.Shell.NavigateTo("hubai-settings")</c>，
    /// 这个 tag 已登记在 <c>ShellPage.NavigateTag</c>（二级设置页，导航栏高亮由外层处理）。
    /// </summary>
    private void GoEnable_Click(object? sender, RoutedEventArgs e)
        => App.MainWindow?.Shell.NavigateTo("hubai-settings");

    private void HubAiSend_Click(object? sender, RoutedEventArgs e)
    {
        // 生成过程中这个按钮就是"停止"。
        // 取消归运行时管：_streamCts 在会话运行时方案下没有赋值点，点它无效，不要再用。
        if (_busy)
        {
            _runtime.Stop();
            return;
        }

        _ = SendAsync();
    }

    /// <summary>
    /// Enter 发送、Shift+Enter 换行。
    ///
    /// <para>
    /// ⚠️ 靠 <c>AcceptsReturn="False"</c> 兜底：那样 TextBox 本身就**不会**把 Enter 变成换行，
    /// 所以即使下面这段判断出岔子，最坏也只是 Shift+Enter 也发了出去，而不会变成"Enter 换行"。
    /// </para>
    /// <para>
    /// ⚠️ 移植：WinUI 的 <c>InputKeyboardSource.GetKeyStateForCurrentThread</c> 在 Avalonia 没有
    /// 对应物，直接用 <see cref="KeyEventArgs.KeyModifiers"/> 的**位与**判断 Shift
    /// （不用 <c>HasFlag</c>，理由与原版相同：标志枚举里 HasFlag 在只置了别的位时会给出误导结果）。
    /// </para>
    /// </summary>
    private void HubAiInput_KeyDown(object? sender, KeyEventArgs e)
    {
        // ↑ 键（输入框为空时）：把最后一条提问拉回输入框，进入"编辑重发"状态。
        // 对标成熟工具的做法：改完直接替换那一轮，而不是再追加一条"我说错了"。
        if (e.Key == Key.Up
            && string.IsNullOrWhiteSpace(HubAiInput.Text)
            && !_busy)
        {
            var lastUser = _runtime.Chat.Snapshot().LastOrDefault(m => m.Role == "user");
            if (lastUser is not null)
            {
                HubAiInput.Text = lastUser.Content ?? "";
                HubAiInput.SelectionStart = HubAiInput.Text.Length;

                _editingFromHistory = true;

                // 记住"改的是存档里的哪一条" —— 提交时要挂到它的父节点下（新开一支），
                // 而不是把后面整段截掉。
                _editSource = _branch.LastOrDefault(x => x.Role == "user");
                e.Handled = true;
            }
            return;
        }

        if (e.Key != Key.Enter) return;

        var shiftDown = (e.KeyModifiers & KeyModifiers.Shift) == KeyModifiers.Shift;

        if (shiftDown)
        {
            // Shift+Enter：手动在光标处插一个换行（AcceptsReturn=False 下 TextBox 不会自己插）
            e.Handled = true;

            var caret = HubAiInput.SelectionStart;
            var text = HubAiInput.Text ?? "";

            if (caret < 0 || caret > text.Length) caret = text.Length;

            HubAiInput.Text = text.Insert(caret, "\n");
            HubAiInput.SelectionStart = caret + 1;
            return;
        }

        e.Handled = true;
        if (!_busy) _ = SendAsync();
    }
}
