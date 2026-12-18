using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class SettingsPage : PageBase
{
    // ── 全局快捷键（自上游 dv1.2.3-insider1.2 移植）────────────────────────

    /// <summary>
    /// 快捷键总开关。关着的时候组合键一律不注册 —— 系统级组合键属于用户的资源，
    /// 不该在没得到同意时就占掉。
    /// </summary>
    private void HotkeysSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        App.Settings.Current.HotkeysEnabled = HotkeysSwitch.IsChecked == true;
        App.Settings.Save();
        ApplyHotkeySettings();
    }

    /// <summary>组合键文本框改动：校验 + 落盘 + 重新注册。</summary>
    private void HotkeyBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_loading) return;

        var settings = App.Settings.Current;
        settings.HotkeyShow = HotkeyShowBox.Text ?? "";
        settings.HotkeyAnnounce = HotkeyAnnounceBox.Text ?? "";
        settings.HotkeyTimer = HotkeyTimerBox.Text ?? "";
        settings.HotkeyPptTouch = HotkeyPptTouchBox.Text ?? "";
        settings.HotkeyFileSearch = HotkeyFileSearchBox.Text ?? "";

        settings.HotkeysEnabled = HotkeysSwitch.IsChecked == true;
        App.Settings.Save();
        ApplyHotkeySettings();
    }

    /// <summary>一键回到出厂组合（Ctrl+Alt+0 … Ctrl+Alt+4）。</summary>
    private void HotkeyReset_Click(object? sender, RoutedEventArgs e)
    {
        _loading = true;
        try
        {
            HotkeyShowBox.Text = "Ctrl+Alt+1";
            HotkeyAnnounceBox.Text = "Ctrl+Alt+2";
            HotkeyTimerBox.Text = "Ctrl+Alt+3";
            HotkeyPptTouchBox.Text = "Ctrl+Alt+0";
            HotkeyFileSearchBox.Text = "Ctrl+Alt+4";
        }
        finally
        {
            _loading = false;
        }

        var settings = App.Settings.Current;
        settings.HotkeyShow = "Ctrl+Alt+1";
        settings.HotkeyAnnounce = "Ctrl+Alt+2";
        settings.HotkeyTimer = "Ctrl+Alt+3";
        settings.HotkeyPptTouch = "Ctrl+Alt+0";
        settings.HotkeyFileSearch = "Ctrl+Alt+4";
        App.Settings.Save();
        ApplyHotkeySettings();
    }

    /// <summary>
    /// 让主窗口按当前设置重新注册全部组合键，并把「哪一项没生效、为什么」写回界面 ——
    /// 用户设了 Ctrl+Alt+4 却按不出反应时，这一行是唯一的线索。
    /// </summary>
    private void ApplyHotkeySettings()
    {
        try
        {
            App.MainWindow?.ApplyHotkeys();

            if (HotkeysSwitch.IsChecked != true)
            {
                HotkeyStatusText.Text = "已关闭，所有组合键均未注册。";
                return;
            }

            var conflicts = App.MainWindow?.HotkeyConflicts ?? Array.Empty<string>();
            if (conflicts.Count == 0)
            {
                HotkeyStatusText.Text = "全部组合键已生效。";
                return;
            }

            HotkeyStatusText.Text = "以下组合键没有生效：" + string.Join("；", conflicts);
        }
        catch (Exception ex)
        {
            HotkeyStatusText.Text = "注册组合键失败：" + ex.Message;
        }
    }

    /// <summary>把存档里的组合键与开关刷到界面控件上（进设置页时调一次）。</summary>
    private void LoadHotkeySettings()
    {
        var s = App.Settings.Current;

        _loading = true;
        try
        {
            HotkeysSwitch.IsChecked = s.HotkeysEnabled;
            HotkeyShowBox.Text = s.HotkeyShow;
            HotkeyAnnounceBox.Text = s.HotkeyAnnounce;
            HotkeyTimerBox.Text = s.HotkeyTimer;
            HotkeyPptTouchBox.Text = s.HotkeyPptTouch;
            HotkeyFileSearchBox.Text = s.HotkeyFileSearch;
        }
        finally
        {
            _loading = false;
        }

        ApplyHotkeySettings();
    }
}
