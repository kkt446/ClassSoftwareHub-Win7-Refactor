using System;
using System.IO;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class PptResumeService
{
    // ── 卡片接线 ─────────────────────────────────────────────────────────

    private void BuildCardLocked()
    {
        var c = new NativeOverlayCard();
        c.Configure(_appearance ?? new CardAppearance(),
            _settings.AutoShowOverlay, _settings.AutoHide, _settings.AutoHideSeconds,
            _settings.EnableControlPanel);
        c.JumpRequested += OnCardJumpRequested;
        c.HistoryJumpRequested += OnCardHistoryJumpRequested;
        c.PositionChanged += OnCardPositionChanged;
        c.PanelRequested += OpenPanel;
        c.OpenDeckRequested += OnCardOpenDeckRequested;
        c.SwitchToSuiteRequested += OnCardSwitchToSuiteRequested;
        c.Log = m => { try { _ledger?.Log("card: " + m); } catch { } };
        c.Start();
        _card = c;
    }

    private void OnCardJumpRequested()
    {
        var st = _lastState;
        var page = st?.Previous ?? 0;
        RequestJump("", page > 0 ? page : 0);
    }

    private void OnCardHistoryJumpRequested(string filePath, int slide) => RequestJump(filePath, slide);

    private void OnCardPositionChanged(bool onRight, int verticalPercent)
    {
        _settings.CardOnLeft = !onRight;
        _settings.CardVerticalPercent = verticalPercent;
    }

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
            DeckLauncher.Open(filePath, m => { try { _ledger?.Log(m); } catch { } });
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
        try { PptBridge.ForegroundSuiteWindow(); } catch { }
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
