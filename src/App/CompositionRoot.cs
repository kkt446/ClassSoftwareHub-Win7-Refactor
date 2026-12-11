using Microsoft.Extensions.DependencyInjection;

namespace ClassSoftwareHub.Desktop.Bootstrap;

/// <summary>
/// 组合根：整个应用唯一「登记服务、连依赖」的地方（架构里的组合根层）。
///
/// <para>
/// 命名空间是 <c>Bootstrap</c> 而非 <c>App</c> —— 因为 <c>ClassSoftwareHub.Desktop.App</c>
/// 已被 Application 子类占用，再起同名子命名空间会让 <c>App.</c> 前缀在 Desktop 作用域里二义。
/// 物理文件夹仍在 <c>src/App/</c>（表达「组合根」意图），C# 里文件夹名与命名空间本就解耦。
/// </para>
///
/// <para>
/// 现状是绞杀者模式第一步 —— 只建容器、只登记已经现成的单例，**不改变任何调用方**。
/// 后续迁移：拆 ViewModel 时让 VM 从容器拿 <see cref="ClassSoftwareHub.Desktop.Services.ISettingsStore"/>，
/// 老 code-behind 的 <c>App.Settings</c> 继续原样跑，两条路指向同一个实例。
/// </para>
/// </summary>
public static class CompositionRoot
{
    /// <summary>
    /// 构建服务容器。必须在 <c>Settings.Load()</c> **之后**调用一次（见 App.axaml.cs 接线处）。
    /// 把既有单例交进来登记，避免容器再实例化出第二份。
    /// </summary>
    /// <remarks>
    /// ⚠️ 安全点：容器注册的 SettingsStore 是 Application 已持有的那个实例（<c>App.Settings</c>），
    /// 不是 new 一个新的。否则内存里出现两份设置，一份改了你另一份看不见 —— 最隐蔽的一类 bug。
    /// </remarks>
    public static ServiceProvider Build(Services.SettingsStore existingSettings)
    {
        var services = new ServiceCollection();

        // 设置存储：把 App 已 new 并 Load 过的实例登记成单例，接口与具体类型指向同一个对象。
        services.AddSingleton(existingSettings);
        services.AddSingleton<Services.ISettingsStore>(sp => sp.GetRequiredService<Services.SettingsStore>());

        // ── 后续按迁移进度逐个登记，先只放无参/易构造、且已被 App 持有的服务 ──
        // services.AddSingleton<IPinnedAppService, PinnedAppService>();
        // services.AddTransient<MainWindow>();

        var provider = services.BuildServiceProvider();

        // 自守卫：容器取回的 ISettingsStore 必须就是传进来的那个实例。
        // 为什么值得花这一次查找：本项目 554 处 App.Settings 是同一单例，一旦有人日后把上面
        // 的注册改成 new SettingsStore()（或加了个会另建实例的构造），内存里就会出现两份设置 ——
        // 改这份、读那份，静默不一致，是最难查的一类 bug。这里在启动当场抛，绝不容忍。
        if (!ReferenceEquals(provider.GetRequiredService<Services.ISettingsStore>(), existingSettings))
            throw new System.InvalidOperationException(
                "组合根：容器里的 ISettingsStore 与传入的 SettingsStore 不是同一实例，"
                + "会导致两份设置并存。注册必须复用 App 已持有的单例，不要 new。");

        return provider;
    }
}
