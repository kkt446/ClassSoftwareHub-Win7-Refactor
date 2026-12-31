using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class SettingsPage : PageBase
{
    // ── 法律条款（关于 → 用户协议 / 隐私政策 / 免责声明） ──────────

    private void OpenLegal_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not SettingsCard card || card.Tag is not string key) return;
        App.MainWindow?.Shell.NavigateToLegal(key);
    }

    /// <summary>「正版授权」卡片的状态文案：官方构建、已激活、未激活三态。</summary>
    private void RefreshLicenseCard()
    {
        // ⛔ 官方发布版**不显示**「输入激活码」按钮（上游 dv1.2.0-insider1.11）：
        //    签名在编译期写进程序集，本来就不需要用户做任何事；摆一个永远点不出东西的
        //    按钮只会让人以为"这版还要激活"。已用激活码激活的自行编译版同理 —
        //    按钮留着也没意义（点开只是再念一遍状态），一并隐藏。
        var hideAction = Core.BuildIdentity.IsOfficial || Core.BuildIdentity.AutoActivate || Services.License.LicenseStore.IsActivated;
        try { LicenseActionButton.IsVisible = !hideAction; } catch (Exception __ex) { AppLog.Catch("ui", "SettingsPage.Legal", __ex, LogLevel.Debug); }

        if (Core.BuildIdentity.AutoActivate)
        {
            LicenseCard.Description = "自动激活：在线服务已启用，无需输入激活码。";
            return;
        }

        if (Core.BuildIdentity.IsOfficial)
        {
            LicenseCard.Description = "已通过官方激活，永久可用。";
            return;
        }

        if (Services.License.LicenseStore.IsActivated)
        {
            // ⛔ 激活后只报**激活时间**，不再报有效期（上游 insider1.11）：
            //    有效期是服务端签发的令牌属性，对老师没有任何可操作含义，
            //    反而容易被误读成"这个软件快过期了、到期就不能用了"。
            var activatedAt = Services.License.LicenseStore.ActivatedAtText;
            LicenseCard.Description = activatedAt is null
                ? $"已激活；设备码 {Services.License.LicenseStore.DeviceCode}"
                : $"已于 {activatedAt} 激活；设备码 {Services.License.LicenseStore.DeviceCode}";
            return;
        }

        LicenseCard.Description =
            "当前不是官方发布版：在线服务（投稿、反馈、回声洞、教室喊话、下载加速）需激活后使用。" +
            "点此输入激活码，或到官网下载官方版（无需激活）。";
    }

    private async void License_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            // 官方发布版与已激活的自行编译版都只展示状态，不再要求输入激活码
            if (Core.BuildIdentity.AutoActivate || Core.BuildIdentity.IsOfficial || Services.License.LicenseStore.IsActivated)
            {
                await new ContentDialog
                {
                    Title = "已激活",
                    Content = new TextBlock
                    {
                        Text = RefreshLicenseCardText(),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    CloseButtonText = "确定",
                }.ShowAsync();
                return;
            }

            // 用户主动点进来 → 解除「本次运行不再提示」的标记
            Services.License.LicenseGate.ClearDismissed();

            if (await Services.License.ActivationDialog.ShowAsync())
                RefreshLicenseCard();
        }
        catch (Exception ex)
        {
            Core.AppLog.Fail("license", ex, "打开激活对话框");
        }
    }

    private string RefreshLicenseCardText()
    {
        // 官方发布版：签名在编译期写入，无到期时间，也不做设备绑定
        if (Core.BuildIdentity.AutoActivate)
            return "自动激活已启用，在线服务全部可用，无需输入激活码。";
        if (Core.BuildIdentity.IsOfficial)
            return "已通过官方激活，永久可用。\n\n在线服务（投稿、反馈、回声洞、教室喊话、下载加速）全部启用。";

        // ⛔ 只报激活时间，不报有效期（上游 insider1.11，理由同 RefreshLicenseCard）
        var activatedAt = Services.License.LicenseStore.ActivatedAtText;
        var text = activatedAt is null
            ? "本机已激活正版授权，在线服务可用。"
            : $"本机已于 {activatedAt} 激活，在线服务可用。";
        return text + "\n\n设备码 " + Services.License.LicenseStore.DeviceCode + "（更换硬件后需要重新激活）";
    }
}
