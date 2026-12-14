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

namespace ClassSoftwareHub.Desktop.SlideSync.Ui;

/// <summary>
/// ControlPanel 的**课表页**：课表状态刷新、科目进度行、导入课表、学期开始、恢复当前课、选文件和打开数据目录。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class ControlPanel
{
        // ---- 课表页 ---------------------------------------------------------------

        /// <summary>刷新课表页：导入状态、单双周、当前/下一节、各科进度。</summary>
        void RefreshTimetable()
        {
            try
            {
                var snap = service?.Snapshot();
                if (snap is null) return;

                TimetableText.Text = snap.Timetable is null
                    ? "尚未导入课表。"
                    : "已导入 " + Path.GetFileName(snap.TimetableSource) + "：" + CsesSchedule.Describe(snap.Timetable);
                ClearTimetableButton.IsEnabled = snap.Timetable is not null;

                if (!SemesterStartBox.IsFocused)
                    SemesterStartBox.Text = snap.SemesterStart;

                if (!CsesSchedule.TryDate(snap.SemesterStart, out _))
                {
                    ParityText.Text = "未填学期起始：单双周课表都按可用处理。";
                }
                else
                {
                    var parity = CsesSchedule.WeekParity(snap.SemesterStart, DateTime.Now);
                    ParityText.Text = parity switch
                    {
                        "odd" => "本周：单周",
                        "even" => "本周：双周",
                        _ => "学期还没开始（按填写的日期推算）。",
                    };
                }

                LessonText.Text = snap.Lesson is null
                    ? "当前没有排课"
                    : (snap.Lesson.Ongoing ? "现在：" : "临近：") + snap.Lesson.Subject + " · " + snap.Lesson.TimeText;
                ResumeCurrentButton.IsEnabled = snap.Lesson is not null;

                BuildCsesSubjectRows(snap.Subjects);
            }
            catch (Exception ex) { Log("timetable refresh failed: " + ex.Message); }
        }

        void BuildCsesSubjectRows(IReadOnlyList<PptSubjectView> subjects)
        {
            CsesSubjectList.Children.Clear();
            if (subjects.Count == 0)
            {
                CsesSubjectList.Children.Add(new TextBlock
                {
                    Text = "还没有科目。导入课表后，这里会列出所有科目。",
                    FontSize = 12,
                    Opacity = 0.6,
                });
                return;
            }

            foreach (var subject in subjects)
                CsesSubjectList.Children.Add(BuildCsesSubjectRow(subject));
        }

        Control BuildCsesSubjectRow(PptSubjectView subject)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("110,*,Auto"),
                Margin = new Thickness(0, 3, 0, 3),
            };

            row.Children.Add(new TextBlock
            {
                Text = subject.Name,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var detail = new TextBlock
            {
                FontSize = 12,
                Opacity = 0.68,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Text = subject.HasRecord
                    ? subject.FileName + " · 第 " + subject.Slide
                      + (subject.Total > 0 ? " / " + subject.Total : "") + " 页"
                      + (subject.SavedAt.Length > 0 ? " · " + subject.SavedAt : "")
                      + (subject.InTimetable ? "" : " · 不在课表中")
                    : "还没有课件记录",
            };
            Grid.SetColumn(detail, 1);
            row.Children.Add(detail);

            var buttons = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };

            var resume = SmallButton("续播");
            resume.IsEnabled = subject.HasRecord;
            resume.Click += (_, _) =>
            {
                if (service?.Resume(subject.Name) == true)
                    ShowStatus("正在唤起演示程序，从「" + subject.Name + "」上次的页码继续…");
            };
            buttons.Children.Add(resume);

            var pick = SmallButton("选择课件");
            pick.Click += async (_, _) =>
            {
                try { await PickForSubjectAsync(subject.Name); }
                catch (Exception ex) { ShowStatus("选择课件失败：" + ex.Message); }
            };
            buttons.Children.Add(pick);

            if (subject.HasRecord)
            {
                var clear = SmallButton("清除");
                clear.Click += (_, _) =>
                {
                    service?.RemoveRecord(subject.Name);
                    RefreshTimetable();
                };
                buttons.Children.Add(clear);
            }

            Grid.SetColumn(buttons, 2);
            row.Children.Add(buttons);
            return row;
        }

        static Button SmallButton(string text) => new()
        {
            Content = text,
            MinWidth = 0,
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
        };

        async void OnImportTimetableClick(object? sender, RoutedEventArgs e)
        {
            try
            {
                var top = TopLevel.GetTopLevel(this);
                if (top is null) return;

                var filters = new List<FilePickerFileType>
                {
                    new("CSES 课表（JSON / YAML）") { Patterns = new[] { "*.json", "*.cses", "*.yml", "*.yaml" } },
                    new("所有文件") { Patterns = new[] { "*" } },
                };

                var result = await FilePickerCompat.PickFilesAsync(top, "导入 CSES 课表", false, filters);
                if (result.Files.Count == 0)
                {
                    if (!string.IsNullOrEmpty(result.Error)) ShowStatus(result.Error);
                    return;
                }

                var (ok, message) = service!.ImportCses(result.Files[0]);
                ShowStatus(message);
                if (ok) RefreshTimetable();
            }
            catch (Exception ex) { ShowStatus("导入课表失败：" + ex.Message); }
        }

        void OnClearTimetableClick(object? sender, RoutedEventArgs e)
        {
            service?.ClearTimetable();
            RefreshTimetable();
        }

        void OnApplySemesterClick(object? sender, RoutedEventArgs e)
        {
            var (_, message) = service!.ApplySemesterStart(SemesterStartBox.Text ?? "");
            ShowStatus(message);
            RefreshTimetable();
        }

        void OnResumeCurrentClick(object? sender, RoutedEventArgs e)
        {
            if (service?.ResumeCurrent() == true)
                ShowStatus("正在唤起演示程序，从上次的页码继续…");
        }

        async System.Threading.Tasks.Task PickForSubjectAsync(string subject)
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var filters = new List<FilePickerFileType>
            {
                new("演示文稿") { Patterns = new[] { "*.pptx", "*.ppt", "*.ppsx", "*.pps", "*.pptm" } },
                new("所有文件") { Patterns = new[] { "*" } },
            };

            var result = await FilePickerCompat.PickFilesAsync(top, "选择「" + subject + "」的课件", false, filters);
            if (result.Files.Count == 0)
            {
                if (!string.IsNullOrEmpty(result.Error)) ShowStatus(result.Error);
                return;
            }

            var (_, message) = service!.AssignFile(subject, result.Files[0]);
            ShowStatus(message);
            RefreshTimetable();
        }

        // ---- 关于页 ---------------------------------------------------------------

        /// <summary>仓库地址：点开系统浏览器。宿主导航服务拿不到时也还有这一条路。</summary>
        void OnRepoClick(object? sender, RoutedEventArgs e)
        {
            const string url = "https://github.com/c1201y/ClassSoftwareHub-windows7";
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) { Log("open repo failed: " + ex.Message); }
        }

        /// <summary>打开台账/日志所在的数据目录。</summary>
        void OnAboutOpenFolderClick(object? sender, RoutedEventArgs e)
        {
            string folder = ledger.Root ?? "";
            if (string.IsNullOrWhiteSpace(folder)) return;
            try
            {
                if (openFolder != null)
                {
                    openFolder(folder);
                    return;
                }
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
                psi.ArgumentList.Add(folder);
                Process.Start(psi);
            }
            catch (Exception ex) { Log("open data folder failed: " + ex.Message); }
        }
}
