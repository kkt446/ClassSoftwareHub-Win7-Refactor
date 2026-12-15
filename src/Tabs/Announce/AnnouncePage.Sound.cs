using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

public sealed partial class AnnouncePage : PageBase
{
    // ════════════════════════ 出场方式与提示音 ════════════════════════

    private void Animation_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (AnimationCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;

        App.Settings.Current.AnnounceAnimation = tag;
        App.Settings.Save();
    }

    private void SyncSoundName() => SoundNameText.Text = AnnounceSound.DisplayName;

    private async void PickSound_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var filters = AnnounceSound.Extensions
                .Select(ext => "*" + ext)
                .ToList();
            var fileTypes = new List<FilePickerFileType>
            {
                new("音频文件") { Patterns = filters },
            };

            // Win7 走 IFileDialog 兜底（FilePickerCompat 统一分发）
            var result = await FilePickerCompat.PickFilesAsync(top, "选择提示音", false, fileTypes);
            if (result.Files.Count == 0) return;

            AnnounceSound.CustomPath = result.Files[0];
            SyncSoundName();
            AnnounceSound.Play();   // 挑完立刻响一下试听
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce", "选择提示音文件", ex, Core.LogLevel.Debug);
        }
    }

    private void TestSound_Click(object? sender, RoutedEventArgs e) => AnnounceSound.Play();

    private void ResetSound_Click(object? sender, RoutedEventArgs e)
    {
        AnnounceSound.CustomPath = "";
        SyncSoundName();
        AnnounceSound.Play();
    }

    // ════════════════════════ 本机预览（不联网） ════════════════════════

    private void PreviewShort_Click(object? sender, RoutedEventArgs e)
        => Preview("请李明同学到办公室拿东西", "教务处", 15);

    private void PreviewLong_Click(object? sender, RoutedEventArgs e)
        => Preview("通知：明天上午第二节课后，请各班班长到教务处领取本学期期中考试的答题卡与草稿纸，"
                   + "并按班级人数核对清楚后签字确认；如有缺页或印刷不清请当场说明，逾期不再补发。",
                   "教务处", 20);

    private void PreviewNoFrom_Click(object? sender, RoutedEventArgs e)
        => Preview("请把教室多媒体柜的钥匙交到门卫室", "", 20);

    private void Preview(string text, string from, int durationSec)
    {
        AppLog.Step("announce", "预览喊话窗口｜联网=否");
        AnnounceWindow.Preview(new AnnounceMessage
        {
            Id = "preview-" + Guid.NewGuid().ToString("N")[..6],
            Text = text,
            From = from,
            Duration = durationSec,
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        }, quiet: QuietToggle.IsChecked == true, speak: SpeakToggle.IsChecked == true);
    }

    // ════════════════════════ 发送 ════════════════════════

    private void Content_Changed(object? sender, TextChangedEventArgs e)
    {
        var len = ContentBox.Text?.Length ?? 0;
        CountText.Text = $"{len} / 100";
        SendButton.IsEnabled = len > 0 && len <= 100 && !_sending;
    }

    private async void Send_Click(object? sender, RoutedEventArgs e)
    {
        // async void 中逃逸的异常会直接终止进程，并使发送按钮永久禁用，统一在入口处兜住。
        try { await Send_ClickAsync(sender, e); }
        catch (Exception ex)
        {
            _sending = false;
            SendButton.IsEnabled = (ContentBox.Text?.Length ?? 0) > 0;
            AppLog.Catch("announce", "发送喊话", ex);
        }
    }

    private async Task Send_ClickAsync(object? sender, RoutedEventArgs e)
    {
        if (_sending) return;

        var text = ContentBox.Text?.Trim() ?? "";
        if (text.Length == 0)
        {
            ShowResult(false, "请先输入要展示的内容。");
            return;
        }

        var manualCode = (TargetCodeBox.Text ?? "").Trim();
        if (manualCode.Length > 0 && !AnnounceService.IsValidPairCode(manualCode))
        {
            ShowResult(false, "配对码应为 6 位数字。");
            return;
        }

        // 目标 = 勾选的局域网设备 ∪ 勾选的已保存设备 ∪ 手填的码（按码去重）
        var targets = new List<string>();
        targets.AddRange((PeerList.ItemsSource as List<LanPeerItem>)?.Where(p => p.IsSelected)
            .Select(p => p.PairCode) ?? Enumerable.Empty<string>());
        targets.AddRange((SavedList.ItemsSource as List<SavedPeerItem>)?.Where(p => p.IsSelected)
            .Select(p => p.Code) ?? Enumerable.Empty<string>());
        if (manualCode.Length > 0) targets.Add(manualCode);
        targets = targets.Distinct().ToList();

        if (targets.Count == 0)
        {
            ShowResult(false, "请勾选要发送的电脑，或填一个配对码。");
            return;
        }

        var duration = 30;
        if (DurationCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
            && int.TryParse(tag, out var d))
            duration = d;

        _sending = true;
        SendButton.IsEnabled = false;
        SendResult.IsOpen = false;

        var from = FromBox.Text ?? "";
        var msg = new AnnounceMessage
        {
            Id = Guid.NewGuid().ToString("N")[..12],   // 两条通道共用，接收端据此去重
            Text = text,
            From = from,
            Duration = duration,
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        var lanOk = 0;
        var serverOk = 0;
        var failed = 0;
        var revoked = new List<string>();   // 对方已在它的接收端把我们删了

        foreach (var code in targets)
        {
            // 发现得到的优先直连；发现不到的（已保存但不在同一网段）走服务器
            var peer = AnnounceLanService.Peers.FirstOrDefault(p => p.PairCode == code);
            if (peer is not null && await AnnounceLanService.TrySendAsync(peer, msg))
            {
                lanOk++;
                continue;
            }

            var r = await AnnounceService.SendAsync(text, from, duration, new[] { code });
            if (r.Ok) serverOk++;
            else if (string.Equals(r.Error, "revoked", StringComparison.OrdinalIgnoreCase)) revoked.Add(code);
            else failed++;
        }

        // 服务端说「对方已删除你的登记」：把本地那条也删掉，免得一直留着发不出去
        if (revoked.Count > 0)
        {
            App.Settings.Current.AnnounceSavedPeers.RemoveAll(p => revoked.Contains(p.Code));
            App.Settings.Save();
            RenderSaved();
        }

        _sending = false;
        SendButton.IsEnabled = (ContentBox.Text?.Length ?? 0) > 0;

        // 手填的码发成功了就顺手存起来，下次直接勾选（已存在的不会重复加）
        if (manualCode.Length > 0 && lanOk + serverOk > 0) SavePeer(manualCode, notify: false);

        var parts = new List<string>();
        if (lanOk > 0) parts.Add($"局域网直达 {lanOk} 台");
        if (serverOk > 0) parts.Add($"服务器中转 {serverOk} 台");
        if (failed > 0) parts.Add($"失败 {failed} 台");
        if (revoked.Count > 0) parts.Add($"{revoked.Count} 台已删除本机的登记（已从「已保存的电脑」移除）");

        if (failed == 0)
        {
            ContentBox.Text = "";   // 内容清空、署名保留（连续喊话常见）
            ShowResult(true, "已发送：" + string.Join("，", parts) + "。");
        }
        else
        {
            ShowResult(lanOk + serverOk > 0, "已发送：" + string.Join("，", parts) + "。");
        }
    }

    private void ShowResult(bool ok, string message)
    {
        SendResult.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        SendResult.Title = ok ? "已完成" : "未完成";
        SendResult.Message = message;
        SendResult.IsOpen = true;
    }
}
