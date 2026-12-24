using System;
using System.Collections.Generic;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class PptResumeService
{
    // ── 插件界面（控制面板 / 浮层卡片）─────────────────────────────────────

    public SyncSettings Settings => _settings;
    public Ledger? Ledger => _ledger;
    public SessionEngine? Engine => _engine;
    public ICardSink? Card => _card;
    public CardAppearance? Appearance => _appearance;
    public AppTheme? Theme => _theme;
    public bool Armed => _armed;
    public string ArmReason => _armReason;

    /// <summary>侧边栏续页卡此刻是否显示在屏幕上（给侧边栏点完记日志用）。</summary>
    public bool CardVisible => _card != null && _card.IsPanelVisible;

    /// <summary>课表里的科目名单（给控制面板每行的下拉用）。</summary>
    public IReadOnlyList<string> SubjectNames()
    {
        EnsureStarted();
        lock (_gate)
        {
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_timetable is not null)
            {
                foreach (var subject in _timetable.Subjects)
                {
                    var name = (subject.Name ?? "").Trim();
                    if (name.Length > 0) names.Add(name);
                }
            }
            foreach (var name in _data.Subjects.Keys) names.Add(name);
            return names.ToList();
        }
    }

    /// <summary>打开课件续页：把主窗口叫出来，导航到内嵌面板那一页。</summary>
    public void OpenPanel()
    {
        EnsureStarted();

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var main = App.MainWindow;
                if (main is null) return;
                if (!main.IsVisible) main.ShowFromTray();
                main.Activate();
                main.Shell.NavigateToTool(typeof(Pages.Tools.PptResumePage));
            }
            catch (Exception ex)
            {
                AppLog.Catch("ppt-resume", "打开控制面板", ex, LogLevel.Debug);
            }
        });
    }

    /// <summary>由页面创建内嵌控件；服务保留引用，卡片和跳转状态才能刷进去。</summary>
    public ControlPanel? CreatePanel()
    {
        EnsureStarted();
        if (!Dispatcher.UIThread.CheckAccess()) return null;
        var panel = new ControlPanel(_ledger ?? new Ledger(), _settings,
            () => _lastState ?? new CardState(), OpenPanelFolder, this);
        panel.JumpRequested += OnPanelJumpRequested;
        _panel = panel;
        return panel;
    }

    /// <summary>页面离开时解绑，别让服务继续往已经卸载的控件上写字。</summary>
    public void ReleasePanel(ControlPanel panel)
    {
        if (panel is null) return;
        try { panel.JumpRequested -= OnPanelJumpRequested; } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }
        if (ReferenceEquals(_panel, panel)) _panel = null;
    }

    /// <summary>设置页「预览卡片」／卡片托盘入口。</summary>
    public void ShowCardNow()
    {
        EnsureStarted();
        try
        {
            var c = _card;
            if (c is not null) c.Expand();
        }
        catch (Exception ex)
        {
            AppLog.Catch("ppt-resume", "预览卡片", ex, LogLevel.Debug);
        }
    }

    /// <summary>面板 / 卡片发起的跳页：统一走引擎的 RequestJumpTo。</summary>
    public void RequestJump(string filePath, int slide, bool fromPanel = false)
    {
        EnsureStarted();
        try
        {
            var engine = _engine;
            if (engine is null) return;

            if (!string.IsNullOrWhiteSpace(filePath) && slide > 0)
            {
                _panelJumpAt = DateTime.UtcNow;
                engine.RequestJumpTo(filePath, slide);
            }
            else
            {
                engine.RequestJump();
            }

            var c = _card;
            if (c is not null) c.ShowStatus("正在跳转…");
            if (fromPanel) _panel?.ShowStatus("正在跳转…");
        }
        catch (Exception ex)
        {
            var c = _card;
            if (c is not null) c.ShowStatus("跳转失败：" + ex.Message);
            if (fromPanel) _panel?.ShowStatus("跳转失败：" + ex.Message);
        }
    }

    /// <summary>退出软件时收掉卡片 / 引擎 / 面板，并落盘设置。</summary>
    public void Shutdown()
    {
        SyncSettings? settings;
        SidebarCardSink? card;
        SessionEngine? engine;
        ControlPanel? panel;

        lock (_gate)
        {
            if (!_loaded) return;
            _loaded = false;
            _armed = false;

            settings = _settings;
            card = _card;
            _card = null;
            engine = _engine;
            _engine = null;
            panel = _panel;
            _panel = null;

            // 2026-12-11：运行期状态必须一起复位，否则「关掉再打开」会带着上一次的残留。
            //   ⚠️ _ciWidgetTried 尤其关键：EnsureCiWidgetOnce 看到它已 true 就直接 return，
            //      于是关开一次开关之后，插件**再也不会被重新安装**。对正在开发插件的人
            //      就是「改了包、关开开关、以为重装了，其实什么都没发生」。
            //   _ledger / _theme / _appearance 也置空：下次 EnsureStarted 会重新从磁盘加载，
            //      留着旧实例等于绕过「共用台账开关改了要重启才生效」的既有约定。
            _ledger = null;
            _theme = null;
            _appearance = null;
            _lastState = null;
            _ciWidgetTried = false;
        }

        try { settings.PropertyChanged -= OnSettingsPropertyChanged; } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }
        try
        {
            if (Avalonia.Application.Current is not null)
                Avalonia.Application.Current.ActualThemeVariantChanged -= OnAppThemeVariantChanged;
        }
        catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }
        StopApiLocked();
        try { _saveTimer?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }
        _saveTimer = null;

        if (engine is not null)
        {
            try { engine.StateChanged -= OnEngineState; } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }
            try { engine.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }
        }

        if (panel is not null)
        {
            try { panel.JumpRequested -= OnPanelJumpRequested; } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }
        }
        try { card?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页界面", __ex, LogLevel.Debug); }

        SaveSettings();
    }
}
