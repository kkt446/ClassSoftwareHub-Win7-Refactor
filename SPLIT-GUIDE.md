# 移植 / 拆分守则

> 2026-12-18 定稿，基于 2026-12-15 → 12-18 三轮拆分的实踩经验。
> 配套：[REFACTOR-PLAN.md](REFACTOR-PLAN.md) · [REFACTOR-REPORT.md](REFACTOR-REPORT.md) · 桌面《代码评审与后续方向》20261217。

## 拆大文件（partial 拆分）

1. **只搬代码、不动签名** —— 调用点零改动是本轮 100+ 提交零回归的根因。要抽独立类型再走 B5 真解耦，别混做。
2. **取原文**：`read` 工具直接读文件；**别**信脚本里手拼的行号。切完必须再 `read` 一次主文件验证边界。
3. **1-based 转 0-based**；切片前看块尾是否含原类闭括号；切完**主/新两侧都数花括号，open 必须为 0**，不为 0 立刻 `git checkout` 重切。
4. **新文件头**：`using ...` + `namespace ...;` + `partial class X`。若切走的块本身含原类声明行（`public sealed class X`），新文件重写为 `partial`、主文件不再保留声明；别两边都有。
5. **命名**：`X.Purpose.cs`，与主类同目录同命名空间；partial 字段跨文件可见，`x:Name` 字段不用重复声明。

## 高频 using 补齐（首建必踩）

| 缺的类型 | 补的 using |
|---|---|
| `AvaloniaDialog`（别名） | `using AvaloniaDialog = FluentAvalonia.UI.Controls.ContentDialog;` |
| `TextWrapping` / `TextTrimming` / `SolidColorBrush` / `Transform` / `FontFamily` / `Stretch` / `Thickness` | `Avalonia.Media` |
| `AutomationProperties` | `Avalonia.Automation` |
| `RoutedEventArgs` | `Avalonia.Interactivity` |
| `Dispatcher` / `DispatcherTimer` | `Avalonia.Threading` |
| `InputElement` / `PointerEventArgs` | `Avalonia.Input` |
| `IRenderRoot` | `Avalonia.Rendering` |
| `Panel` / `Border` / `Grid` / `Button` / `TextBlock` / `FontIcon` | `Avalonia.Controls` / `FluentAvalonia.UI.Controls` |
| `Orientation` / `Alignment` | `Avalonia.Layout` |
| `ISetter` / `Selector` | `Avalonia.Styling` |
| `AppLog` / `PinyinTable` | `ClassSoftwareHub.Desktop.Core` |
| `LexiconFormat` / `QueryModes` | `ClassSoftwareHub.Desktop.Core.Dictionary` |
| `AppSettings` / `DictionaryService` / `ThemeBrush` / `SettingsStore` / `FileSearchService` / `FileSearchMatcher` / `TrayIcon` | `ClassSoftwareHub.Desktop.Services` |
| `PageBase` / `GhostNative` / `Backdrop` / `TopmostGuard` / `ShellConfig` | `ClassSoftwareHub.Desktop.Platform` |
| `CardState` / `PptLesson` / `PptScheduledLesson` / `CardAppearance` / `CardFileGroups` / `CardFileList` | `ClassSoftwareHub.Desktop.SlideSync` |
| `CardGeometry` | `ClassSoftwareHub.Desktop.SlideSync.Ui` |

## 编译判定三铁律

1. `dotnet build -c Release -v q --nologo` 后**看 `$LASTEXITCODE`**，不看错误行数。
2. 错误过滤用 `\berror\b`，**排除** `LastError` 属性名误命中；Avalonia 的错误格式 `): Avalonia error AVLN2000` 冒号在 `Avalonia` 之前，只用 `': error '` 会漏。
3. 改了 `Program.cs` / `*.csproj` Include 后，**必须重跑一次 SelfCheck 的 build** —— `--no-build` 会跑旧 DLL、报 PASS=旧数量。

## SelfCheck 链入

- `tests/ClassSoftwareHub.SelfCheck/ClassSoftwareHub.SelfCheck.csproj` 用 `<Compile Include="../../src/**/X.cs" />` 通配；新文件要**显式加**（`Link="Sources/X.cs"`）。
- 若链入 `AppSettings`，**必须**同时链入它所有 partial（当前 5 个：`.cs` `.Types` `.Tail` `.AnnounceAi` `.KeyboardTimer`）；否则 CS0117/CS0103。
- 纯函数抽出来后**立刻**加断言；断言失败往往 = 真抓到 bug（如 `FormatSize` 既有 off-by-one）。

## 提交

- `git commit -F $msg`，`$msg` 用 `[System.IO.File]::WriteAllText($tmp, $msg, (New-Object System.Text.UTF8Encoding($false)))` 写 UTF8 无 BOM。
- 消息里写清楚「原文件:行号区间 → 新文件 · 验证结果」，例：`NativeOverlayCard.Paint.cs 628→405；build 0/0、SelfCheck 142/142、resource-check 70/70、冒烟无异常`。
- 尾签：`Co-Authored-By: Claude Fable 5 <noreply@anthropic.com>`。

## 验证四连（每次提交前必跑）

1. 主工程 `dotnet build -c Release -v q --nologo` → exit 0、0 error。
2. SelfCheck `dotnet build -c Release -v q --nologo` + `dotnet run --no-build` → `全部通过` exit 0。
3. `Start-Process $exe -ArgumentList '--resource-check' -WindowStyle Hidden -PassThru -Wait` → exit 0（70/70）。
4. `C:\Users\xzq\.dsh\dsh_orb\copy-audit\hide_desktop.ps1 -Page home -WaitSeconds 12 -Exe $exe` → 最新 `%LOCALAPPDATA%\ClassSoftwareHub\logs\<session>\app.log` 无 `NullReference|Unhandled|InvalidOperationException|AVLN`。

## 别踩的坑

- **别**手工把 obj 中间 dll 拷到 bin —— XAML 资源未嵌入，运行报 `No precompiled XAML found`。
- **别**动主仓库 `C:\Users\xzq\Desktop\github\ClassSoftwareHub-windows7`（另一会话在维护）。
- **别**动 `refactor-preview` / `pr-1` 分支（PR 尚未合并，它们是 PR 的源/基线）；工作分支是 `refactor-continue`。
- `pwsh cd` 不改变 .NET 进程的 CWD，**永远用绝对路径**读写文件。
- 拆完**立刻** `git status` + `git ls-files --error-unmatch <newfile>` 确认新文件已 `git add`。
