using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// SubmitPage 的**提交链路**：载荷构建、联系方式加密、校验、提交、忙碌状态、结果提示与多入口投递。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SubmitPage
{
    private Dictionary<string, object?> BuildPayload()
    {
        var downloads = _downloads
            .Where(item => item.Url.Trim().Length > 0)
            .Select(item =>
            {
                var entry = new Dictionary<string, object?>
                {
                    ["platform"] = item.Platform.Trim(),
                    ["note"] = item.Note.Trim(),
                    ["size"] = item.Size.Trim(),
                    ["url"] = item.Url.Trim(),
                };
                var hash = NormalizeHash(item.Hash);
                if (hash.Length > 0) entry["hash"] = hash;
                // 只写用户**显式选过**的 kind；自动识别不写这个字段（详情页会按链接推断）
                // （2026-10-18 自上游 1.2.0 移植）
                if (item.Kind.Length > 0) entry["kind"] = item.Kind;
                return entry;
            })
            .ToList();

        var payload = new Dictionary<string, object?>
        {
            ["id"] = (IdBox.Text ?? "").Trim(),
            ["name"] = (NameBox.Text ?? "").Trim(),
            ["icon"] = (IconBox.Text ?? "").Trim(),
            ["category"] = (CategoryCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
            ["tagline"] = (TaglineBox.Text ?? "").Trim(),
            ["description"] = (DescBox.Text ?? "").Trim(),
            ["version"] = (VersionBox.Text ?? "").Trim(),
            ["size"] = (SizeBox.Text ?? "").Trim(),
            ["system"] = (SystemBox.Text ?? "").Trim(),
            // 列表页的系统筛选只认这个字段（网页端 HomePage.vue 的 app.platforms）
            ["platforms"] = SelectedPlatforms(),
            ["website"] = (WebsiteBox.Text ?? "").Trim(),
            ["github"] = (GithubBox.Text ?? "").Trim(),
            ["notice"] = (NoticeBox.Text ?? "").Trim(),
            ["store"] = (StoreBox.Text ?? "").Trim(),
            ["downloads"] = downloads,
            // 下划线开头 = 只给审核工单看的元数据，合并时会被剥掉，不会发布到站点
            ["_联系方式"] = EncryptContact(),
        };

        var sortText = (SortBox.Text ?? "").Trim();
        if (sortText.Length > 0 && long.TryParse(sortText, out var sort)) payload["sort"] = sort;

        return payload;
    }

    /// <summary>联系方式字段：本地加密成 ASCII armor 密文；留空或加密失败返回空串，由必填校验兜底。</summary>
    private string EncryptContact()
    {
        var contact = (ContactBox.Text ?? "").Trim();
        if (contact.Length == 0) return "";
        try { return Services.AgeEncryption.EncryptToArmor(contact); }
        catch { return ""; } // 公钥是编译期常量、已随实现验证，失败视同未填，走必填提示
    }

    /// <summary>必填校验 + 校验值格式检查；返回要显示的错误，null 表示没问题。</summary>
    private string? Validate(Dictionary<string, object?> payload)
    {
        var missing = ((string?)payload["id"] ?? "").Length == 0
                      || ((string?)payload["name"] ?? "").Length == 0
                      || ((string?)payload["category"] ?? "").Length == 0
                      || ((string?)payload["tagline"] ?? "").Length == 0
                      || ((string?)payload["description"] ?? "").Length == 0
                      || ((string?)payload["_联系方式"] ?? "").Length == 0
                      || ((List<Dictionary<string, object?>>)payload["downloads"]!).Count == 0;
        if (missing) return "带 * 的必填项尚未填写完整（至少需一条下载直链）。";

        // 适用系统（上游 2026-10-24：system 文本降为选填说明，平台改走复选框）
        if (((List<string>)payload["platforms"]!).Count == 0)
            return "请至少勾选一个适用系统。";

        var downloads = (List<Dictionary<string, object?>>)payload["downloads"]!;
        for (var i = 0; i < downloads.Count; i++)
        {
            if (downloads[i].TryGetValue("hash", out var hash) && hash is string text && !IsHashLike(text))
                return $"第 {i + 1} 个下载项的校验值格式不正确：需为纯十六进制，位数需匹配一种算法（32/40/56/64/96/128）。";
        }
        return null;
    }

    // ══════════ 提交 ══════════
    private async void Submit_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var payload = BuildPayload();
        var error = Validate(payload);
        if (error is not null)
        {
            ShowResult(false, "无法提交", error);
            return;
        }

        _busy = true;
        SetBusy(true);
        ShowResult(false, "", "");
        FallbackPanel.IsVisible = false;
        Toast.Text = "";

        try
        {
            var (reply, endpoint) = await PostAsync(payload);
            if (reply is null)
            {
                // 所有入口都不通：存草稿 + 给兜底面板
                SaveDraft(payload);
                _pending = payload;
                RefreshDraftButton();
                ShowResult(false, "提交失败", "无法连接提交服务（网络或地区限制）。内容已保存于本机，可重试或使用下方的备用方式。");
                FallbackPanel.IsVisible = true;
                return;
            }

            if (endpoint is not null) Services.SubmitEndpoint.Remember(endpoint);

            if (reply.Value.Success)
            {
                ClearDraft();
                _pending = null;
                RefreshDraftButton();
                ShowResult(true, "已提交", string.IsNullOrWhiteSpace(reply.Value.Message)
                    ? "提交成功，审核通过后上架。"
                    : reply.Value.Message!);
            }
            else
            {
                ShowResult(false, "提交未通过校验", reply.Value.Error ?? "服务端未接受该内容，检查后可重试。");
            }
        }
        catch (Exception ex)
        {
            ShowResult(false, "提交失败", "发生意外错误：" + ex.Message);
        }
        finally
        {
            _busy = false;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        SubmitButton.IsEnabled = !busy;
        SubmitButton.Content = busy ? "正在提交" : "提交";
        FallbackRetryButton.IsEnabled = !busy;
        FallbackRetryButton.Content = busy ? "正在提交" : "重试";
    }

    private void ShowResult(bool ok, string title, string message)
    {
        if (title.Length == 0)
        {
            ResultBar.IsOpen = false;
            return;
        }
        ResultBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ResultBar.Title = title;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }

    private readonly record struct Reply(bool Success, string? Message, string? Error);

    /// <summary>按顺序试每个入口，返回第一个"确实是提交接口"的响应；全不通返回 (null, null)。</summary>
    private async Task<(Reply? reply, string? endpoint)> PostAsync(Dictionary<string, object?> payload)
    {
        foreach (var baseUrl in Services.SubmitEndpoint.Ordered())
        {
            try
            {
                using var cts = new CancellationTokenSource(Services.SubmitEndpoint.TimeoutMs);
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var response = await Http.PostAsync(baseUrl + "/api/submit", content, cts.Token);
                var text = await response.Content.ReadAsStringAsync(cts.Token);

                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                var hasSuccess = root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
                var hasError = root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String;
                if (!hasSuccess && !hasError) continue;   // 不是提交接口的响应（回源还没生效时会返回 nginx 错误页）

                var message = root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String ? msg.GetString() : null;
                return (new Reply(hasSuccess, message, hasError ? err.GetString() : null), baseUrl);
            }
            catch
            {
                // 连不上 / 超时 / 响应不是 JSON → 换下一个入口
            }
        }
        return (null, null);
    }
}
