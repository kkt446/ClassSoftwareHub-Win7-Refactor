# CSH 重构计划表

> 分支：`refactor-preview`（预览分支，不动 `main` 基线）
> 原则：**每步可编译验证、可回退、不改变用户可见行为**。

## 已完成

| # | 事项 | 结果 |
|---|---|---|
| ✅ 0 | 按功能拆分目录 | 48 个功能各自独立文件夹，`Features/` 共 284 个文件；`Pages/` 从 132 清到 0 |
| ✅ 0b | 按导航层级重排 | `src/Tabs/<9大tab>` + `Tools/<分组>/<工具>` + `Global/<能力>`，归属从 `ToolDef.cs` 反推；配套 `tools/check-nav-tree.ps1` 防漂移（33 条核对通过） |
| ✅ 1 | 自检项目路径修复 | 显式路径改通配，干净重建后 92/92 真实通过 |
| ✅ 2 | 8 项缺陷修复（见 PR #17） | 课件续页设置入口、导出回退、GoBackOrHome、欢迎页加宽、DPI 模糊、背景白闪、ClassIsland 联动开关、ci-widget 双版本 |
| ✅ 3 | AppSettings 抽到 `src/Domain/` | 纯数据类物理挪出 SettingsStore，命名空间仍 Services（554 处引用不动）；SelfCheck 加**设置往返 10 断言**，92→102 |
| ✅ 4 | 架构第 1 步：DI 组合根 + `ISettingsStore` 接缝 | 加 `Microsoft.Extensions.DependencyInjection` 6.0.0 + `CommunityToolkit.Mvvm` 8.2.1；`App.Container` 在 `Settings.Load()` 后 Build；容器复用 App 单例并加 `ReferenceEquals` 自守卫。当前**只接线不消费**，行为零变化 |
| ✅ 5 | 大文件拆分（9 个 god class + 2 个桥接 + 2 个课件续页内部文件） | ToolSidebarWindow / NativeOverlayCard / MainWindow / HubAiPage / SettingsPage / SessionEngine / ControlPanel / SidebarLibraryPage / ShellPage；2026-12-14 补拆 `PptBridge`（1038）、`SeewoBridge`（783）、`DeckRemap`（835）、`SyncSettings`（953）。**拆分尚待 Windows 编译验证** |
| ✅ 6 | 同步正式版 dv1.2.4（`e4e1a71`） | 65 个文件改动全部合入重构目录：三个必修 bug（关于页、网页遮挡、协议跳转）+ 性能/审计优化 + 版本号 1.2.4 |

> ⚠️ 修正一处旧数：`AppSettings` 可持久化属性实测 **149 个**（早期记的 155/156 混入了 PinnedApp 等嵌套类属性）。往返测试的哨兵即钉 ≥149，只增不减。

## 待办

| 阶段 | 目标 | 具体内容 | 规模 | 风险 | 验证方式 | 状态 |
|---|---|---|---|---|---|---|
| **阶段 0** | 安全网补齐 | ① 设置序列化往返测试（已完成，149 属性 10 断言）；② 每页冒烟用 `--resource-check` 离屏代验（70/70），真逐页 VM 冒烟并入阶段 2 | 部分完成 | 低 | SelfCheck 现 102/102；离屏 resource-check 70/70 | 🟡 大部分完成 |
| **阶段 1** | 空 catch 收口 | 699 处空 `catch` 分类处理：能补日志的补日志，确属忽略的加注释说明为何忽略。**用户决定：与后期代码重写一起做，本轮不动** | 699 处 / 2686 catch | 低（不改逻辑） | 编译 0 错误 + SelfCheck | ⏸ 推迟到重写期 |
| **阶段 2** | 拆神类 | 9 个 god class 已按职责拆 partial（最大 3288 行），`PptBridge` / `SeewoBridge` / `DeckRemap` / `SyncSettings` 已拆；下一步在 Windows 上补跑编译 + SelfCheck | 已完成 | 中（引用密集） | 每拆一个编译 + 冒烟；保留原文件名做 facade | ✅ 完成（待 Windows 编译验证） |
| **阶段 3** | 拆 AppSettings | 已抽出到 `src/Domain/AppSettings.cs` 并有往返测试兜底；下一步按域分组（外观 / 侧边栏 / 工具 / 课件续页 / ClassIsland…），`SyncSettings`(14) 同样处理 | 149 属性 | 中（序列化兼容敏感，已有往返网） | 往返测试 + 旧设置文件读入测试 | 🟡 抽取完成，分组待做 |
| **阶段 4** | 单一事实源 | 找出多来源状态（如主题、窗口尺寸、侧边栏开关），统一到一个 Store；删重复字段 | 待审计 | 中高 | 逐项对照行为不变 | ⬜ 待开始 |
| **阶段 5** | 命名空间对齐 | `Features/Xxx` 的命名空间改成 `ClassSoftwareHub.Desktop.Features.Xxx`，目录与命名空间一致 | 284 个文件 | 低（纯机械，编译可验证） | 每批改完编译 + SelfCheck | ⬜ 待开始（可穿插做） |
| **阶段 6** | 收尾 | 删除 `refactor-preview` 分支合并回 `main`；更新 README 目录结构说明 | — | — | 完整回归 | ⬜ 待开始 |

## 约定

- **不动 `main`**：所有重构在 `refactor-preview` 上做，验证完再合。
- **每步一个提交**：提交信息写清「为什么」，方便回退到任意一步。
- **编译 + 自检是硬门槛**：任何一步编译不过或 SelfCheck 不过，就地回退，不带病前进。
- **⛔ 构建验证三铁律（2026-12-11 血的教训）**：曾因用 `': error '` 过滤输出，而 Avalonia 的错误格式是 `): Avalonia error AVLN2000`（冒号在 `Avalonia` 之前），过滤器完全抓不到，导致导航重排后几次报「0 错误」实为 **build 一直失败、跑的是旧产物**，且 `ControlPanel.axaml` 里一处 `avares://.../Features/...` 硬编码 URI 在目录搬走后已失效却无人察觉。以后每次构建判定必须同时满足：
  1. **看 exit code**（`$LASTEXITCODE == 0`），不看错误行数——计数会因格式漏检而虚报 0；
  2. 错误匹配用宽松 `\berror\b` **且排除** `LastError` 这类属性名误命中；
  3. 改了包引用后，**确认 `deps.json` 时间戳是本次新产出且登记了新包**（否则部署会缺程序集）。
  搬目录后必须全库扫 `avares://` 与相对 `Source="/..."` 的硬编码路径（`tools` 里留了审计口径）。
- **隐藏桌面测试**：`tools/hide_desktop.ps1`，绝不在用户桌面弹窗。
- **共用文件不硬拆**：被多功能共用的留在 Services / Core，避免制造新的交叉引用。

## 度量基线（重构前实测）

| 指标 | 值 |
|---|---|
| 空 catch | 699 / 2686（26%） |
| 最大单文件 | ToolSidebarWindow.axaml.cs 4480 行 |
| AppSettings 属性 | 155 |
| 源码目录（拆分前） | Pages 132 / Views 137 / Services 156 / Core 39 / Platform 32 / Shared 30 / SlideSync 29 / Data 23 / Controls 15 |
