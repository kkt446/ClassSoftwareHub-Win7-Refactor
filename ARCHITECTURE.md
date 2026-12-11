# CSH 目标架构

> 配套文档：[REFACTOR-PLAN.md](REFACTOR-PLAN.md)（分阶段执行计划）
> 约束：`net6.0-windows7.0` / Avalonia 11.2.8 / 必须支持 Win7 SP1

## 一、现状诊断（实测）

| 指标 | 值 | 问题 |
|---|---|---|
| MVVM 框架 | 无 | `ObservableObject` 0 个、`[ObservableProperty]` 0 个 |
| 手写 `INotifyPropertyChanged` | 15 个文件 | 各写各的，属性变更通知靠人工维护 |
| ViewModel 类 | 1 个 | 名义存在，实际逻辑仍在 code-behind |
| 最大 code-behind | `ToolSidebarWindow.axaml.cs` 4480 行 | UI、业务、平台调用混在一起 |
| 静态类 | 261 个 | 全局可变状态，无法替换、无法单测 |
| 设置类 | `AppSettings` 156 属性单文件 | god object，所有功能共享 |
| 空 catch | 699 / 2686 | 26% 的异常被静默吞掉 |

结论：**核心缺陷不是"缺框架"，而是缺三类接缝——UI 与逻辑的接缝、状态与使用的接缝、模块之间的接缝。**

## 二、选型

| 关注点 | 选型 | 版本 | 理由 |
|---|---|---|---|
| MVVM | CommunityToolkit.Mvvm | 8.2.2 | 源码生成器消除样板；netstandard2.0，net6 兼容；比 ReactiveUI 轻 |
| DI | Microsoft.Extensions.DependencyInjection | 8.0.x | 官方、无魔法、构造注入足够 |
| 跨模块通信 | `WeakReferenceMessenger`（Toolkit 内置） | — | 避免功能之间直接引用 |
| 日志 | 沿用 `Services/Log` | — | 已存在，不重复造 |
| 设置持久化 | 沿用现有 `SettingsStore` 的原子写 + `.bak` 恢复逻辑 | — | 这段逻辑经过实战考验，只包接口不动实现 |

**明确排除**：

- **ReactiveUI**：范式重、学习成本高，且容易写出比 code-behind 更难维护的响应式链。
- **Prism / Caliburn.Micro**：WPF 血统，Avalonia 支持非一等。
- **升级 .NET 8 / Avalonia 11.3+**：直接失去 Win7 支持。`net6.0-windows7.0` + Avalonia 11.2.8 是本项目的**硬天花板**，也是项目存在的理由。

## 三、目标结构

```
src/
├─ Domain/                纯模型，零外部依赖
│                          AppSettings、PinnedApp、AnnounceBinder、AnnounceSavedPeer…
├─ Application/           用例编排，只依赖 Domain
│   ├─ Settings/          ISettingsStore 接口 + 实现
│   ├─ Announce/          功能用例
│   └─ <Feature>/         各功能用例
├─ Infrastructure/        外部世界，实现 Application 定义的接口
│   ├─ Win32/             窗口、DPI、托盘、鼠标穿透
│   ├─ Network/           HTTP、局域网发现、ClassIsland 联动
│   └─ Storage/           文件、缓存、日志
├─ Presentation/          只依赖 Application
│   ├─ Shell/             MainWindow + ShellViewModel + 导航
│   ├─ Features/<Name>/   View + ViewModel 成对
│   └─ Controls/          共享控件、样式
└─ App/                   组合根：DI 注册、启动流程
```

### 依赖规则

1. `Presentation → Application → Domain`，单向，不回头。
2. `Infrastructure` 只实现 `Application` 里的接口，不被上层直接 new。
3. **功能之间不互相引用**；需要通信走 Messenger 或 Application 层的中介接口。
4. 共享基础设施（网络、日志、存储）留在 `Infrastructure`，不塞进某个功能文件夹。

## 四、迁移策略：绞杀者模式

不推倒重来。**新代码按新架构写，老代码在被触碰时才迁移。**

| 步 | 动作 | 风险 | 验证 | 状态 |
|---|---|---|---|---|
| 1 | 引入 DI 容器与组合根，先注册现有服务，不改造任何调用方 | 低 | 编译 + 冷启动冒烟 | ✅ 已落地（`App.Container` + `CompositionRoot`，含 `ReferenceEquals` 自守卫） |
| 2 | `AppSettings` 抽 `ISettingsStore` 接口并注入，逐步消灭静态访问 | 低 | 设置往返测试 | 🟡 接口 + 抽取完成，**消费（VM 注入）推迟到阶段 2 拆 god page 时一起做** |
| 3 | 6 个 god page 逐个拆 ViewModel，View 只留绑定与纯视图逻辑 | 中 | 每页隐藏桌面冒烟 | ⏸ 与阶段 1 空 catch 收口一并归入"后期重写" |
| 4 | 261 个静态类按被引用次数排序，逐个改实例 + 注入 | 中 | 编译 + 自检 | ⬜ 待开始 |
| 5 | 功能间直接引用改 Messenger | 低 | 编译 + 冒烟 | ⬜ 待开始 |

> 命名说明：组合根命名空间用 `Bootstrap` 而非 `App`（后者被 `Application` 子类占用，同名子命名空间会让 `App.` 前缀在 `Desktop` 作用域二义）；容器属性叫 `App.Container` 而非惯用的 `App.Services`（App 类内部几十处 `Services.XXX` 是命名空间限定，同名静态属性会把它遮蔽）。**物理文件夹名表达分层意图，C# 命名空间迁移期保持旧值**——同 `src/Domain/` 里的类仍归 `Services` 命名空间一个道理，避免 554 处引用连带改动。

**为什么不整体重写**：本仓库有约 11000 行 god class，注释中沉淀了大量"⛔ 别这么干"的踩坑记录（如 `SettingsStore` 里"`File.WriteAllText` 会先截断原文件，写一半崩溃就留下半截 JSON"）。重写等于丢弃这些经验并重新踩一遍。

## 五、新代码范式示例

```csharp
// Domain —— 纯数据
public sealed class PinnedApp
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

// Application —— 接口 + 用例
public interface ISettingsStore
{
    AppSettings Current { get; }
    void Save();
    void Load();
}

public interface IPinnedAppService
{
    IReadOnlyList<PinnedApp> All { get; }
    void Pin(PinnedApp app);
    void Unpin(string path);
}

// Presentation —— ViewModel
public sealed partial class SidebarViewModel : ObservableObject
{
    private readonly IPinnedAppService _pinned;

    [ObservableProperty] private string _search = "";

    public ObservableCollection<PinnedApp> Apps { get; } = new();

    public SidebarViewModel(IPinnedAppService pinned) => _pinned = pinned;

    [RelayCommand]
    private void Refresh()
    {
        Apps.Clear();
        foreach (var a in _pinned.All) Apps.Add(a);
    }
}

// App —— 组合根
services.AddSingleton<ISettingsStore, SettingsStore>();
services.AddSingleton<IPinnedAppService, PinnedAppService>();
services.AddTransient<SidebarViewModel>();
```

## 六、与重构计划的关系

本架构不额外增加阶段，直接对应 `REFACTOR-PLAN.md`：

- 阶段 2（拆神类）→ 第三节的 Presentation 分层 + 第四节的步骤 3
- 阶段 3（拆 AppSettings）→ 第四节的步骤 2
- 阶段 4（单一事实源）→ 第四节的步骤 4、5
- 阶段 0（自检）→ 每一步的验证手段

每个迁移步骤都必须满足：**编译通过 + SelfCheck 通过 + 隐藏桌面冒烟无异常**，否则就地回退。
