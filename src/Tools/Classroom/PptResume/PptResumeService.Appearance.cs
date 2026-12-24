using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// PptResumeService 的**主题与设置同步**：跟随软件主题刷新卡片配色、设置防抖落盘、外观重算与画刷探测。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class PptResumeService
{
    private void OnAppThemeVariantChanged(object? sender, EventArgs e)
    {
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    lock (_gate)
                    {
                        if (!_loaded) return;
                        RecomputeAppearanceLocked();
                    }
                    RaiseChanged();
                }
                catch (Exception ex)
                {
                    AppLog.Catch("ppt-resume", "跟随软件主题刷新卡片颜色", ex, LogLevel.Debug);
                }
            });
        }
        catch (Exception __ex) { AppLog.Catch("ppt", "课件续页外观", __ex, LogLevel.Debug); }
    }

    private System.Threading.Timer? _saveTimer;

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 滑块一拖就是几十次变更，攒 600 ms 写一次盘。
        _saveTimer ??= new System.Threading.Timer(_ => SaveSettings(), null,
            System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
        try { _saveTimer.Change(600, System.Threading.Timeout.Infinite); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页外观", __ex, LogLevel.Debug); }

        if (e.PropertyName == nameof(SyncSettings.ApiEnabled)
            || e.PropertyName == nameof(SyncSettings.ApiPort)
            || e.PropertyName == nameof(SyncSettings.ApiToken))
        {
            lock (_gate)
            {
                if (_loaded)
                {
                    StopApiLocked();
                    StartApiLocked();
                }
            }
        }

        Dispatcher.UIThread.Post(ApplySettingsToCard);
    }

    private void ApplySettingsToCard()
    {
        try
        {
            DeckLauncher.Preferred = _settings.DeckOpenApp;
            RecomputeAppearanceLocked();
            _card?.Configure(_appearance ?? new CardAppearance(),
                _settings.AutoShowOverlay, _settings.AutoHide, _settings.AutoHideSeconds,
                _settings.EnableControlPanel);
            if (_engine is not null) _engine.Diag = _settings.DiagnosticLog;
        }
        catch (Exception ex)
        {
            AppLog.Catch("ppt-resume", "应用课件续页设置", ex, LogLevel.Debug);
        }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex)
        {
            AppLog.Catch("ppt-resume", "保存课件续页设置", ex, LogLevel.Debug);
        }
    }

    /// <summary>重新算一遍「软件主题 ⊕ 用户自定义」。</summary>
    public CardAppearance RecomputeAppearance()
    {
        EnsureStarted();
        RecomputeAppearanceLocked();
        return _appearance ?? new CardAppearance();
    }

    private void RecomputeAppearanceLocked()
    {
        _theme ??= AppTheme.Load(DataDir, null);
        ProbeUiThemeLocked();
        _appearance = CardAppearance.Resolve(_settings, _theme);
        _card?.SetAppearance(_appearance);
    }

    /// <summary>强调色优先取 Avalonia 运行时的系统强调色（软件主题色）。</summary>
    private void ProbeUiThemeLocked()
    {
        if (_theme is null) return;
        try
        {
            if (TryBrush("AccentFillColorDefaultBrush", out var c)
                || TryBrush("SystemAccentColor", out c)
                || TryBrush("SystemAccentColorDark1", out c))
            {
                _theme.AccentR = c.R;
                _theme.AccentG = c.G;
                _theme.AccentB = c.B;
                _theme.AccentFromUi = true;
                _theme.AccentNote = "avalonia:accent";
            }
            else
            {
                _theme.AccentFromUi = false;
                _theme.AccentNote = "default";
            }

            // 工具浮窗 / 文件搜索窗用的就是这把画刷；卡片底色跟着它，
            // 换主题时 ActualThemeVariantChanged 会再探一次。
            if (TryBrush("ApplicationPageBackgroundThemeBrush", out var bg))
            {
                _theme.BgR = bg.R;
                _theme.BgG = bg.G;
                _theme.BgB = bg.B;
                _theme.BackgroundHex = string.Format("#{0:X2}{1:X2}{2:X2}", bg.R, bg.G, bg.B);
            }
        }
        catch
        {
            _theme.AccentFromUi = false;
        }
    }

    private static bool TryBrush(string key, out Avalonia.Media.Color color)
    {
        color = default;
        try
        {
            var app = Avalonia.Application.Current;
            if (app is null) return false;
            if (!app.TryFindResource(key, out var value) || value is null) return false;
            if (value is Avalonia.Media.SolidColorBrush brush)
            {
                color = brush.Color;
                return true;
            }
            if (value is Avalonia.Media.Color direct)
            {
                color = direct;
                return true;
            }
        }
        catch (Exception __ex) { AppLog.Catch("ppt", "课件续页外观", __ex, LogLevel.Debug); }
        return false;
    }
}
