# 重构总账

> 分支 `refactor-continue`（基于 PR #1 头提交 `6ef5b2d` 继续；PR 尚未合并）· 最后更新 2026-12-18（B6 真解耦三刀：CardGeometry（进度+顶部齿轮/竖带几何）/ FileSearchMatcher 两个纯函数抽型 + SelfCheck 154 断言；见第五、六节）
> 配套文档：[REFACTOR-PLAN.md](REFACTOR-PLAN.md)（计划）、[ARCHITECTURE.md](ARCHITECTURE.md)（目标架构）

## 一、拆了多少

### 大文件拆分（partial 类，零调用点改动）

| 原文件 | 原行数 | 现行数 | 降幅 | 拆出的文件 |
|---|---|---|---|---|
| `ToolSidebarWindow.axaml.cs` | 5042 | **915** | **-82%** | `.Native.cs` `.Layout.cs` `.Animation.cs` `.Grid.cs` `.Flyouts.cs` `.Controls.cs` `.Drag.cs` `.OutsideWatch.cs` `.Tools.cs` `.Topmost.cs` `.Window.cs` |
| `NativeOverlayCard.cs` | 3188 | **1163** | **-64%** | `.Window.cs`（WndProc + GDI 绘制）、`.Interop.cs`（Win32 interop + GDI 基础类型）、`.Layout.cs`（面板高度 / 分页 / DPI 布局） |
| `MainWindow.axaml.cs` | 3133 | **911** | **-71%** | `.WebSheet.cs` `.TitleBar.cs` `.Bounds.cs` `.Updates.cs` `.Tray.cs` `.Downloads.cs` `.Lifecycle.cs` `.WindowChrome.cs` `.Settings.cs` `.Links.cs` |
| `HubAiPage.axaml.cs` | 2249 | **529** | **-76%** | `.Bubbles.cs` `.Sessions.cs` `.Pickers.cs` `.SidePanel.cs` `.Sending.cs` |
| `SettingsPage.axaml.cs` | 2170 | **811** | **-63%** | `.Versions.cs` `.Storage.cs` `.Installers.cs` `.Backdrop.cs` `.Appearance.cs` `.Updates.cs` `.Links.cs` `.Navigation.cs` |
| `SessionEngine.cs` | 1866 | **1114** | **-40%** | `.Seewo.cs` `.Actions.cs` |
| `ControlPanel.axaml.cs` | 1909 | **677** | **-65%** | `.Settings.cs` `.Data.cs` `.Manage.cs` `.Timetable.cs` |
| `SidebarLibraryPage.axaml.cs` | 1624 | **706** | **-56%** | `.Drag.cs` |
| `ShellPage.axaml.cs` | 1867 | **799** | **-57%** | `.Caption.cs` `.Badges.cs` `.Search.cs` `.NavLayout.cs` `.Navigation.cs` |
| `PptBridge.cs` | 1482 | **1038** | -30% | `.Discovery.cs`（套件发现 / 连接 / 启动 / 诊断） |
| `SeewoBridge.cs` | 1536 | **783** | **-49%** | `.Discovery.cs`（端点发现 / 配置 / 进程检测）、`.Rpc.cs`（MCP 传输 / 响应解析） |
| `DeckRemap.cs` | 1304 | **835** | -36% | `DeckReader.cs`（.pptx 页面文字读取）、`DeckPageCache.cs`（页面文字缓存） |
| `SyncSettings.cs` | 1360 | **953** | -30% | `SubjectFolder.cs`（学科文件夹 / 配色 / 时机判定）、`DefaultMarkGeometry.cs`（滑条刻度几何） |
| `App.axaml.cs` | 1527 | **835** | **-45%** | `.SingleInstance.cs` `.StartupLinks.cs` `.Lifecycle.cs` |
| `PptResumeService.cs` | 1483 | **1202** | -19% | `.Schedule.cs`（课表与节次查询）、`.Appearance.cs`（主题与设置同步） |
| `AppDataPage.axaml.cs` | 1290 | **959** | -26% | `.Scan.cs` `.Dialogs.cs` |
| `UninstallPage.axaml.cs` | 1272 | **645** | **-49%** | `.Leftover.cs` `.Dialogs.cs` |
| `PickNumberToolPage.axaml.cs` | 1229 | **558** | **-55%** | `.Draw.cs` `.Group.cs` |
| `AnnounceLanService.cs` | 1178 | **541** | **-54%** | `.Discovery.cs` `.Inbound.cs` |
| `WelcomePage.axaml.cs` | 1176 | **553** | **-53%** | `.Recommend.cs` `.QuickLinks.cs` |
| `SubmitPage.axaml.cs` | 1157 | **419** | **-64%** | `.Downloads.cs` `.Import.cs` `.Submit.cs` `.Draft.cs` |
| `TeachingActions.cs` | 1156 | **278** | **-76%** | `.SystemActions.cs` `.WindowUtils.cs` |
| `FunctionPlotPage.axaml.cs` | 1130 | **510** | **-55%** | `.Drawing.cs` `.Analysis.cs` `.Keypad.cs` |
| `PptTouch.cs` | 1116 | **379** | **-66%** | `.Discovery.cs` `.Hook.cs` |
| `LeftoverResolver.cs` | 1107 | **415** | **-63%** | `.Grade.cs` `.Forbidden.cs` |
| `LeftoverCleaner.cs` | 1097 | **262** | **-76%** | `.Core.cs` `.Registry.cs` `.Elevated.cs` |
| `MarkdownToolPage.axaml.cs` | 1089 | **484** | **-56%** | `.Editing.cs` `.Layout.cs` `.Export.cs` |
| `SnipOverlayWindow.axaml.cs` | 1080 | **418** | **-61%** | `.Selection.cs` `.Lens.cs` `.Commit.cs` |

> 2026-12-15 夜：在 PR #1 头提交基线（6ef5b2d）上继续第二轮拆分；全部 .cs 文件已压到 **800 行以下**，
> 剩余两个 800+ 文件是 XAML 视图（SettingsPage.axaml 1050 行、ControlPanel.axaml 991 行），按约定不拆视图。

**合计**：本轮（含 2026-12-15 iPhone 侧追加拆分）累计拆出 **92 个职责清晰的 partial / 独立类型文件**，
夜间又追加拆出 **40+ 个**（PptBridge.LateBinding/State、PptResumeService.Card/Ui/Status/Events、
SessionEngine.Push/State、SnipEditorWindow.Actions/Undo/Draw、NativeOverlayCard.Paint/Panels/Present、
ToolSidebarWindow.Entry、SyncSettings.Helpers、UpdateFlow.AutoInstall、DeckRemap.Vote 等）；
`MainWindow` / `ToolSidebarWindow` / `ShellPage` / `SettingsPage` / `SessionEngine` / `NativeOverlayCard` / `App` / `PptResumeService` 等均已继续按职责拆分，
单文件最大从 5042 行降到 **1050 行（XAML 视图）**，`.cs` 最大 **799 行**（`ShellPage.axaml.cs`）。

### 为什么用 partial 而不是拆成独立类

这些方法都要访问窗口/页面的实例成员（`Position`、`ClientSize`、`RenderScaling`、`_edge`、
`_collapsed`、`_slideTimer`、`_flyout`…）。抽成独立类就得把宿主传进去、几十处调用点全改，
收益却一样。**partial 只挪代码、不动签名** —— 零调用点改动，风险最低。

### 目录结构（前几轮）

- 48 个功能各自独立文件夹
- 按导航三层重排：`src/Tabs/<9个大tab>` + `Tools/<分组>/<工具>` + `Global/<能力>`
- 归属从 `ToolDef.cs` 反推，配 `tools/check-nav-tree.ps1` 防漂移

## 二、干了啥（修掉的 bug）

### 课件续页（用户报的"关不掉"）

| Bug | 根因 | 修法 |
|---|---|---|
| 总开关关不掉 | 守卫只在 `App.axaml.cs` 启动路径判了一次，`EnsureStarted()` 自身没有。服务内 ~15 个按需入口（`CurrentLesson`/`Resume`/`OpenPanel`…）全无条件调它 | 守卫下沉到 `EnsureStarted()` 唯一收口，一处覆盖全部调用点 |
| 关掉再打开后插件永不安装 | `Shutdown()` 漏复位 `_ciWidgetTried`，`EnsureCiWidgetOnce` 看到 true 直接 return | `Shutdown` 一并复位 `_ciWidgetTried`/`_ledger`/`_theme`/`_appearance`/`_lastState` |
| 插件装了就再不更新 | 注释承诺"版本不旧就跳过"，代码只判 dll 存在 | 从 .cipx 读 manifest version 比对；**相等也重装**（三份包 version 全是 1.0.0.0） |
| 换包残留旧文件 | 只做覆盖式拷贝，1.7 包的 `README-1.7.md` 会留在 2.x 目录 | 重装前先清空插件目录（被占用时退回覆盖式） |
| 装错版本的包静默装入 | `Install()` 只校验 id，不校验 apiVersion | 比对 apiVersion 主版本，不匹配直接拒绝并提示该用哪份 |
| CI 主版本误判 | 只读 `FileVersion`，有些构建把它固定成 1.0.0.0 | 缺失或主版本 ≤1 时退 `ProductVersion` 再判 |

### 本机 API

| Bug | 根因 | 修法 |
|---|---|---|
| 端口被占用时静默失败 | `api.Start()` 失败只 dispose，`_api` 保持 null，但开关仍显示"已启用"、令牌照样能复制 | 新增 `ApiStatusText` 暴露真实状态 + 明确日志 + 面板显示 |

### 浮窗小组件

| 组件 | Bug | 修法 |
|---|---|---|
| MiniPickNumber | 收起浮窗后滚动动画空转，"抽取中"按钮永不恢复（**完全没接生命周期**） | 补 `Pause()`/`Resume()`，接进 ToolPaletteWindow |
| MiniMessage | 每敲一个字写一次盘（几十次 JSON 序列化 + 原子替换） | 改 600ms 防抖；`Pause()` 时立刻落盘 |
| MiniClock | 每次 `Reload()` 重复解码背景图 | 按路径缓存 Bitmap（解不开也缓存 null） |
| MiniTimer | `_pendingResume` 状态残留，重置后打开仍会自动跑 | `TimeSettingChanged`/`SetPreset`/`Reset_Click` 一并清掉 |

### 设置页

| Bug | 修法 |
|---|---|
| 两张 ClassIsland 卡片图标相同（都是 E8A5，文件/文档语义） | 课件续页卡改回 E714（播放画面，与 ToolCatalog 一致） |
| "位置与插件"卡描述画饼（写了选文件夹/装插件，实际只有跳转按钮） | 改成如实说明：详细操作都在课件续页面板 |

## 三、有啥多的（新增）

### 插件扩展点

**`src/Services/PluginRegistry.cs`** —— 第三方扩展的唯一注册入口。

```csharp
PluginRegistry.RegisterTool(new ToolDef
{
    Id = "plugin.my-tool",              // ⛔ 必须以 plugin. 开头
    Name = "我的工具",
    Desc = "一句话说明",
    Glyph = "\uE8A5",
    Page = typeof(MyToolPage),          // 必须是 Avalonia 控件
    Group = ToolGroup.Classroom,
}, owner: "my-plugin");
```

设计约束：

| 约束 | 原因 |
|---|---|
| **只增不改** | `ToolCatalog.All` 仍是内置工具的**唯一事实源**；插件工具单独存，由 `AllTools` 合并。出问题能一键判定"是不是插件带进来的" |
| **Id 必须带 `plugin.` 前缀** | 避免与内置 Id 撞车（撞车会让导航按 Id 反查拿到错误页面） |
| **失败不致命** | 重复/非法只记日志返回 false，绝不抛异常 —— 插件的问题不该让主程序起不来 |
| **合并顺序固定** | 内置在前、插件在后，导航位置稳定，插件不会把内置项挤走 |

已接入的位置（插件工具会自动出现在这些地方）：

- `NavLayout.Tools` —— 导航子项
- `NavLayout.All` —— 导航布局
- `SearchIndex` —— 搜索索引
- `ShellPage.NavigateTagCore` —— 按 Id 反查页面
- `ToolsPage` —— 工具索引页卡片

⚠️ **`NavLayout.Tools` / `All` 已从静态初始化器改成惰性属性**。原因是插件在启动早期注册，
静态初始化器可能在注册之前就求值 —— 那样插件工具永远不会出现在导航里，且表现为
"注册成功但导航没有"这种极难查的现象。

### 架构接缝（前几轮）

| 文件 | 作用 |
|---|---|
| `src/Domain/AppSettings.cs` | 纯数据设置类（149 个可持久化属性） |
| `src/Domain/ISettingsStore.cs` | 设置读写的可注入接缝 |
| `src/App/CompositionRoot.cs` | DI 组合根，含 `ReferenceEquals` 自守卫 |
| `src/App/...` | `App.Container` 容器入口 |

### 测试

| 项 | 说明 |
|---|---|
| SelfCheck **154 断言** | 92 基础 + 10 设置往返 + 5 Mvvm 工具链 + 30 CardGeometry（进度比例/进度条/药丸 + 顶部齿轮/竖带几何）+ 17 FileSearchMatcher（拆词/打分/大小） |
| 设置往返测试 | 反射枚举 149 个属性，逐个赋探针值往返比对；数量哨兵 ≥149 |
| Mvvm 探针 | 验证 `[ObservableProperty]`/`[RelayCommand]` 在 net6/LangVersion10 下真的工作 |
| 纯函数抽型（评审 B6） | `CardGeometry`（进度比例/进度条/药丸几何）与 `FileSearchMatcher`（拆词/打分/大小）脱离 Win32/Avalonia 依赖，SelfCheck 直接链源断言；抽出时抓着 `FormatSize` 既有 off-by-one（1024 B → "1.00 MB"），已修 |
| `--resource-check` | 70 个全局资源键，离屏验证，不弹窗 |

### 工具

| 脚本 | 作用 |
|---|---|
| `tools/nav-tree.ps1` | 按导航层级重排功能目录（从 ToolDef 反推归属） |
| `tools/check-nav-tree.ps1` | 校验目录归属与 ToolCatalog 声明一致（33 条） |
| `tools/split-features*.ps1` | 功能拆分脚本 |
| `tools/check-file-size.ps1` | 行数护栏：src 下 .cs > 800 行即非零退出；已挂进 build-check.yml |
| `tools/check-catch-ratchet.ps1` | 空吞 catch 棘轮：基线 `tools/catch-ratchet.txt`=7，只减不增，新增即红；已挂进 build-check.yml |
| `hide_desktop.ps1` | 隐藏桌面冒烟（**已修 `-Exe` 参数缺失的 bug**） |

## 四、构建验证三铁律

2026-12-11 血的教训：曾因用 `': error '` 过滤输出，而 Avalonia 的错误格式是
`): Avalonia error AVLN2000`（冒号在 `Avalonia` 之前），过滤器完全抓不到，
导致导航重排后几次报"0 错误"实为 **build 一直失败、跑的是旧产物**。

以后每次构建判定必须同时满足：

1. **看 exit code**（`$LASTEXITCODE == 0`），不看错误行数 —— 计数会因格式漏检而虚报 0
2. 错误匹配用宽松 `\berror\b` **且排除** `LastError` 这类属性名误命中
3. 改了包引用后，**确认 `deps.json` 时间戳是本次新产出且登记了新包**

搬目录后必须全库扫 `avares://` 与相对 `Source="/..."` 的硬编码路径。

另：**别手工把 obj 里的中间 dll 拷到 bin** —— obj 的 dll 未完成 XAML 资源嵌入，
运行会报 `No precompiled XAML found`。只信 clean build 的 bin 产物。

## 五、当前状态

| 项 | 状态 |
|---|---|
| 编译 | exit 0，0 错误 |
| SelfCheck | 154/154，退出码 0 |
| 离屏自检 | 70/70 资源键 |
| 隐藏桌面冒烟 | 136 行日志，0 异常 |
| 部署 | `dist/win7/app` 已同步 |
| 2026-12-14 iPhone 侧补拆 | `PptBridge` / `SeewoBridge` / `DeckRemap` / `SyncSettings` 已拆；已做括号与内容守恒静态校验 |
| 2026-12-14 同步正式版 dv1.2.4 | 已合入 `e4e1a71` 全部 65 个文件改动并映射到重构目录（含关于页、网页遮挡、协议跳转修复及性能/审计优化）；版本号 1.2.4 |
| 2026-12-15 继续拆分 | 共拆 28 个大文件，新增 54 个 partial（累计 92 个）；`MainWindow` / `ToolSidebarWindow` / `ShellPage` / `SettingsPage` / `App` 等再拆一层；Windows CI run #17 通过（0 错误 / 0 警告，SelfCheck 退出码 0） |
| 2026-12-15 夜 PR 基线续拆 | 在 `6ef5b2d` 之上继续拆到 `.cs` 全量 <800 行（最大 799 行 `ShellPage.axaml.cs`）；新增 40+ 个 partial/独立类型文件；build 0 errors/0 warnings、SelfCheck 全过、resource-check 70/70、隐藏桌面冒烟无异常 |
| 2026-12-16 续拆 | `MainWindow`(911→579) / `App`(835→335) / `GhostFile` / `FormulaEditor` / `UpdateService` / `PptResumeService` / `Ledger` / `QuickLookupWindow` / `AnnounceWindow` / `SelfDrawnFrame` / `ToolSidebarWindow` / `TypedownWindow` 等再拆，`.cs` 全量稳定 <800（当前最大 **715** `SidebarResumePanel.axaml.cs`）；本分支累计 95 个提交（至 `7e98b1d`） |
| 2026-12-17 CI 加固 | 评审文档落地 A 组：`build-check.yml` 的 SelfCheck 步骤补 `exit $code`（以前只打印、挂了不红，CI"通过"名不副实）；新增 `tools/check-file-size.ps1` 行数护栏并入 CI；修触发分支 `refactor/**`→加 `refactor*`（连字符分支此前根本不触发） |
| 2026-12-17 catch 棘轮 | `tools/check-catch-ratchet.ps1`：空吞 catch 基线 703 只减不增，超限即红（本地验证：基线=703 通过；把基线临时压到 700 时正确报"超 3 处"退出码 1）；已挂进 build-check.yml |
| 2026-12-18 B6 真解耦 | 第一刀 `CardGeometry`（卡片进度比例/进度条/药丸几何，18 断言，commit `96c6840`）；第二刀 `FileSearchMatcher`（`SplitTerms`/`Score`/`FormatSize`，17 断言，commit `5bc6093`），并抓出 `FormatSize` 既有 off-by-one（1024 B 显示 "1.00 MB"）已修；第三刀 `ComputeTopIcons`/`RailRect` 搬进 `CardGeometry`（`Rect32` 提为命名空间级、常量收进 `CardMetrics`，12 断言，commit `7b78886`）；SelfCheck 107→154；期间补回 SelfCheck 链入缺口（`using ...SlideSync.Ui` + AppSettings 4 个 partial），此前 SelfCheck 工程其实编不过、CI 只打印未判退出码的旧病已被 2026-12-17 加固揪出 |

| 2026-12-24 空 catch 收口 | 八批共 748 处无参空吞 catch 改为 `AppLog.Catch(..., LogLevel.Debug)`（	ools/catch-ratchet.txt 703 → 7，剩余 7 处均为带类型 catch）；每批验证 build 0/0、SelfCheck 154/154、resource-check 70/70、隐藏桌面冒烟无异常 |

| 2026-12-24 续拆 | AnnouncePage(794→668) / DocLibraryPage(784→560) / UpdateFlow(780→637) / TypedownWindow(748→582) 再拆；.cs 最大 715 行（`SidebarResumePanel.axaml.cs`），护栏阈值 800 仍通过 |

## 六、还没做

| 项 | 规模 | 说明 |
|---|---|---|
| 空 catch 收口 | **7 处带类型空 catch**（2026-12-24 实测；无参空吞 0） | 2026-12-24 八批收口：755 → 7，全部改为 `AppLog.Catch(..., LogLevel.Debug)`（日志系统自身 5 处改为带注释空 catch 避免递归）；棘轮基线同步下调到 7，只减不增，CI 强制 |
| partial → 真解耦 | `ToolSidebarWindow` 15 片 / `MainWindow` 13 片 / `SettingsPage` 11 片 | 见桌面《代码评审与后续方向》B 组：沿已拆边界抽类型（SidebarDragController / TrayManager / ApiHost），让编译器守边界。**已起步**：纯函数 `CardGeometry`、`FileSearchMatcher` 已抽型并纳入 SelfCheck；其余按 B 组顺序推进 |
| 运行时升级 | net6.0 已 EOL | spike 分支验证 .NET 8（官方仍支持 Win7 SP1 x64）全链路后再迁 |
| XAML 大文件 | `SettingsPage.axaml` 1050 / `ControlPanel.axaml` 991 | 本轮只治理了 .cs；XAML 按页签抽 UserControl |
| 命名空间对齐 | 全库 | `Tabs/Tools/Global` 下的类仍归旧 `Pages.*` 命名空间；SlideSync 移植区仍 block-scoped |
| 阶段 3 拆 AppSettings | 149 属性 | 已有往返测试兜底 |
| 阶段 4 单一事实源 | 待审计 | |
