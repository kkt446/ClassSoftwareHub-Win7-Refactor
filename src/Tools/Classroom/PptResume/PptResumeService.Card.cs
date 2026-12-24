using System;
using System.IO;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class PptResumeService
{
    // ── 卡片接线 ─────────────────────────────────────────────────────────

    private void BuildCardLocked()
    {
        // 2026-12-20：原来是 Win32 的 NativeOverlayCard（贴屏幕边、GDI 自绘）；现在卡片是
        // 侧边栏旁的 Avalonia 面板 SidebarResumePanel，显示策略仍在 SidebarCardSink 里
        // （有课件才出现 / 每份课件只展开一次 / 无人操作收成窄条 / 课件关掉就藏）。
        var c = new SidebarCardSink();
        // 关键：Start() 之前先把用户设置灌进去。sink 的 Start()/Evaluate() 会拿这些值建面板；
        // 少了这一步，AutoShowOverlay / AutoHide / AutoHideSeconds / 齿轮开关 / 外观全用默认值，
        // 直到用户动一下设置控件（PropertyChanged）才生效。
        c.Configure(_appearance ?? new CardAppearance(),
            _settings.AutoShowOverlay, _settings.AutoHide, _settings.AutoHideSeconds,
            _settings.EnableControlPanel);
        c.JumpRequested += OnCardJumpRequested;
        c.HistoryJumpRequested += OnCardHistoryJumpRequested;
        c.PanelRequested += OpenPanel;
        c.OpenDeckRequested += OnCardOpenDeckRequested;
        c.SwitchToSuiteRequested += OnCardSwitchToSuiteRequested;
        c.Log = m => { try { _ledger?.Log("card: " + m); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页卡片", __ex, LogLevel.Debug); } };
        c.Start();
        _card = c;
    }

    /// <summary>
    /// 侧边栏「课件续页」模块被点：把卡片打开 / 收起（没有课件也显示，直到再点一次或点卡片上的收起）。
    /// </summary>
    public void ToggleCardFromSidebar()
    {
        EnsureStarted();
        try
        {
            _card?.ToggleFromSidebar();
        }
        catch (Exception ex)
        {
            AppLog.Catch("ppt-resume", "从侧边栏切换续页卡", ex, LogLevel.Debug);
        }
    }

    /// <summary>侧边栏隐藏时把卡片一起收起来（见 <see cref="FloatingWindowCoordinator"/>）。</summary>
    public void HideCardForSidebar()
    {
        try { _card?.HideForSidebar(); }
        catch (Exception ex) { AppLog.Catch("ppt-resume", "随侧边栏收起续页卡", ex, LogLevel.Debug); }
    }

    private void OnCardJumpRequested()
    {
        var st = _lastState;
        var page = st?.Previous ?? 0;
        RequestJump("", page > 0 ? page : 0);
    }

    private void OnCardHistoryJumpRequested(string filePath, int slide) => RequestJump(filePath, slide);

    private void OnCardOpenDeckRequested(string filePath, int slide)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _card?.ShowStatus("课件不在了");
            return;
        }

        var now = DateTime.UtcNow;
        if (string.Equals(filePath, _lastOpenDeckPath, StringComparison.OrdinalIgnoreCase)
            && (now - _lastOpenDeckAt).TotalSeconds < 8) return;
        _lastOpenDeckPath = filePath;
        _lastOpenDeckAt = now;

        try
        {
            DeckLauncher.Open(filePath, m => { try { _ledger?.Log(m); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页卡片", __ex, LogLevel.Debug); } });
            _engine?.RequestJumpOnOpen(filePath, slide);
            _card?.ShowStatus("正在打开课件…");
        }
        catch (Exception ex)
        {
            _ledger?.Log("open deck failed: " + ex.Message);
            _card?.ShowStatus("打不开课件");
        }
    }

    private void OnCardSwitchToSuiteRequested()
    {
        try { PptBridge.ForegroundSuiteWindow(); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页卡片", __ex, LogLevel.Debug); }
    }

    private void OnPanelJumpRequested(string filePath, int slide) => RequestJump(filePath, slide, true);

    private void OpenPanelFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            _panel?.ShowStatus("没有可打开的文件夹");
            return;
        }
        if (!Directory.Exists(folder))
        {
            _panel?.ShowStatus("找不到这个文件夹，可能已被移动：" + folder);
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _panel?.ShowStatus("打不开文件夹：" + ex.Message);
        }
    }
}