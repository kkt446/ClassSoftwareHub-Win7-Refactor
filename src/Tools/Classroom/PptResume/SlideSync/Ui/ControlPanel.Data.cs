using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Media;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui;

/// <summary>
/// ControlPanel 的**台账导出与关于页**：CSV 导出、导出状态、空台账提示、状态条、本机接口状态和关于信息。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class ControlPanel
{
        // ---- 导出记录（CSV） -------------------------------------------------------
        //
        // 导出的是“整本台账”，不是当前搜索结果：老师要的是能交给教务或自己归档的完整表格。
        // 拼表、转义、BOM 全在 Core\LedgerCsv.cs 的纯函数里，这里只负责对话框、写盘和状态条。

        /// <summary>顶部“导出记录”：选路径 → 写 UTF-8 BOM 的 CSV → 状态条报结果。</summary>
        async void OnExportClick(object? sender, RoutedEventArgs e)
        {
            if (exporting) return;

            // 先拍快照再弹对话框：对话框是异步的，这段时间老师可能点了刷新、服务也可能又记了一节；
            // 导出的应该是“按下按钮那一刻”的台账，而不是选了路径之后的。
            List<SessionRecord> records;
            try
            {
                records = LedgerCsv.Collect(ledger);
            }
            catch (Exception ex)
            {
                ShowHint("导出失败：" + ex.Message);
                return;
            }

            if (records.Count == 0)
            {
                // 按钮本来就该是禁用的（UpdateExportState）；这里再兜一次，
                // 防止台账在窗口开着的时候被清空、按钮状态还没跟上。
                ShowEmptyHint();
                return;
            }

            exporting = true;
            ExportButton.IsEnabled = false;
            try
            {
                var top = TopLevel.GetTopLevel(this);
                if (top == null)
                {
                    ShowHint("导出失败：找不到窗口宿主，无法打开保存对话框");
                    return;
                }

                var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "导出记录",
                    SuggestedFileName = LedgerCsv.SuggestedFileName(DateTime.Now),
                    DefaultExtension = "csv",
                    ShowOverwritePrompt = true,
                    FileTypeChoices = new[]
                    {
                        new FilePickerFileType("CSV 表格（Excel 可打开）")
                        {
                            Patterns = new[] { "*.csv" }
                        }
                    }
                });

                // 老师点了取消：什么都不做，连状态条都不动（不能把上一次的结果擦掉）。
                if (file == null) return;

                string? path = file.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path))
                {
                    // 云盘/移动设备这类非本地存储拿不到真实路径，File API 写不了，直接说清楚。
                    ShowHint("导出失败：这个位置不能直接写入，请选本机磁盘上的文件夹");
                    return;
                }

                WriteExport(path!, records);
            }
            catch (Exception ex)
            {
                // 对话框不受支持、路径没权限、磁盘满……都收成状态条上一句人话。
                // 绝不能让异常从 async void 冒出去：那是未观察的 UI 线程异常，会带崩宿主。
                Log("export failed: " + ex.Message);
                ShowHint("导出失败：" + ex.Message);
            }
            finally
            {
                exporting = false;
                try { UpdateExportState(); } catch (Exception __ex) { AppLog.Catch("ui", "课件续页面板数据", __ex, LogLevel.Debug); }
            }
        }

        /// <summary>
        /// 真正落盘的那一步。单独拆出来是因为对话框没法在离线测试里点，
        /// 而“写出来的字节对不对”恰恰是最该验的东西：测试可以反射直接调它。
        /// 同步写：一本台账撑死几百 KB，比异步续体在无消息泵的测试里卡住更省事。
        /// </summary>
        void WriteExport(string path, List<SessionRecord> records)
        {
            File.WriteAllBytes(path, LedgerCsv.ToBytes(records));
            ShowHint(LedgerCsv.StatusText(records.Count, path));
            Log("exported " + records.Count.ToString(CultureInfo.InvariantCulture)
                + " records to " + path);
        }

        /// <summary>
        /// 按记录数刷新“导出记录”的可用态：0 条禁用，并把“还没有记录”直接摆在状态条上
        /// （禁用按钮在 Avalonia 里不弹 ToolTip，光靠提示语老师看不到）。
        /// 有数据后只撤掉这句空台账提示，不覆盖上一次的“已导出 N 条到 …”。
        /// </summary>
        void UpdateExportState()
        {
            int n = RecordCount();
            bool has = n > 0;

            ExportButton.IsEnabled = has && !exporting;
            try
            {
                ToolTip.SetTip(ExportButton, has
                    ? "把整本台账导出成 CSV（Excel 可直接打开）"
                    : "还没有记录");
            }
            catch (Exception __ex) { AppLog.Catch("ui", "课件续页面板数据", __ex, LogLevel.Debug); }

            if (!has)
            {
                hintShown = true;
                HintText.Text = "还没有记录";
                HintText.IsVisible = true;
            }
            else if (hintShown)
            {
                // 之前显示的是“还没有记录”这句：有数据了就收起来，
                // 但如果是“已导出 N 条到 …”这类操作结果，留着让老师还能看见。
                hintShown = false;
                HintText.Text = "";
                HintText.IsVisible = false;
            }
        }

        void ShowEmptyHint()
        {
            hintShown = true;
            HintText.Text = "还没有记录";
            HintText.IsVisible = true;
        }

        /// <summary>
        /// 状态条右侧那一行小字：导出结果、跳页反馈都走这里。
        /// 空字符串等于收起，避免留一条空白把状态条撑高。
        /// </summary>
        void ShowHint(string? text)
        {
            hintShown = false;
            HintText.Text = text ?? "";
            HintText.IsVisible = !string.IsNullOrEmpty(HintText.Text);
        }

        /// <summary>
        /// 服务把跳页/开文件夹的最终结果写回面板底部（引擎在工作线程上报“已跳到第 N 页”
        /// 或“打不开 PowerPoint”）。可能从非 UI 线程调用，所以自己 Post 回 UI 线程。
        /// </summary>
        public void ShowStatus(string? text)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                ShowHint(text);
                return;
            }
            Dispatcher.UIThread.Post(() => ShowHint(text));
        }

        /// <summary>关于页：版本号读插件目录里的 manifest.yml，读不到就写“未知”。</summary>
        /// <summary>
        /// 刷新本机 API 的**真实**监听状态（2026-12-11）。
        /// 开关只是「用户想不想开」，这里显示的是「到底起来没有」——
        /// 端口被占用时两者不一致，插件连上去会 connection refused，
        /// 以前界面上没有任何地方能看出这个差别。
        /// </summary>
        void RefreshApiStatus()
        {
            try
            {
                if (ApiStatusText is null) return;
                ApiStatusText.Text = service?.ApiStatusText ?? "（服务未启动）";
            }
            catch (Exception ex) { Log("api status update failed: " + ex.Message); }
        }

        void UpdateAbout()
        {
            try
            {
                AboutNameText.Text = "课件续页";
                AboutVersionText.Text = "版本 " + ReadPluginVersion();
                AboutDataFolderText.Text = string.IsNullOrWhiteSpace(ledger.Root)
                    ? "（还没有数据目录）"
                    : ledger.Root;
                AboutRecordsText.Text = string.Format(CultureInfo.InvariantCulture, "共 {0} 条记录", RecordCount());
            }
            catch (Exception ex) { Log("about update failed: " + ex.Message); }
        }

        /// <summary>读主程序集版本（就是 ClassSoftwareHub 自己的版本号）。</summary>
        static string ReadPluginVersion()
        {
            try
            {
                var asm = typeof(ControlPanel).Assembly;
                var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
                if (info.Length > 0 && info[0] is System.Reflection.AssemblyInformationalVersionAttribute iv
                    && !string.IsNullOrWhiteSpace(iv.InformationalVersion))
                {
                    var v = iv.InformationalVersion;
                    int plus = v.IndexOf('+');
                    if (plus > 0) v = v.Substring(0, plus);
                    return v;
                }
                return asm.GetName().Version?.ToString(3) ?? "未知";
            }
            catch (Exception __ex) { AppLog.Catch("ui", "课件续页面板数据", __ex, LogLevel.Debug); }
            return "未知";
        }
}
