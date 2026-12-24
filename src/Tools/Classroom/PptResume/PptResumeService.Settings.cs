using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.SlideSync;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class PptResumeService
{
    // ── 设置 / 外观 ──────────────────────────────────────────────────────

    private void LoadSettingsLocked()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<SyncSettings>(json);
                if (loaded is not null) _settings = loaded;
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("ppt-resume", "读取课件续页设置", ex, LogLevel.Debug);
        }

        _settings.DataFolder = LedgerDir;
        DeckLauncher.Preferred = _settings.DeckOpenApp;
    }

    /// <summary>
    /// 本机接口的**真实**运行状态（2026-12-11）。以前只有 <c>_api is not null</c> 这个内部事实，
    /// 面板和插件都看不到：端口被别的程序占了，开关仍显示「已启用」、令牌照样能复制，
    /// 但插件连上去是 connection refused —— 排查时完全没有抓手。
    /// </summary>
    public string ApiStatusText
    {
        get
        {
            if (!_settings.ApiEnabled) return "未启用";
            if (_api is not null) return "运行中｜http://127.0.0.1:" + _api.Port;
            return "启动失败（端口 " + _settings.ApiPort + " 可能被占用）";
        }
    }

    /// <summary>启动本机 HTTP 接口；令牌首次使用时自动生成并落盘。</summary>
    private void StartApiLocked()
    {
        if (!_settings.ApiEnabled || _api is not null) return;
        if (string.IsNullOrWhiteSpace(_settings.ApiToken))
        {
            _settings.ApiToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            SaveSettings();
        }

        var api = new SlideSyncApi(this, _settings.ApiPort, _settings.ApiToken);
        if (api.Start())
        {
            _api = api;
        }
        else
        {
            // 启动失败要留下**明确的**一条日志（不是只记异常堆栈）：
            // 端口占用是最常见的失败原因，用户/插件作者一搜就能对上。
            api.Dispose();
            AppLog.Info("slidesync-api",
                "本机接口启动失败｜端口=" + _settings.ApiPort + "｜可能被其它程序占用｜可在设置里换端口");
        }
    }

    private void StopApiLocked()
    {
        var api = _api;
        _api = null;
        try { api?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "PptResumeService.Settings", __ex, LogLevel.Debug); }
    }
}
