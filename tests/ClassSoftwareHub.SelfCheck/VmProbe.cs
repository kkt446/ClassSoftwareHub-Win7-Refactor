using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClassSoftwareHub.SelfCheck;

/// <summary>
/// Mvvm 选型验证探针。用 CommunityToolkit.Mvvm 的源码生成器写一个最小 ViewModel，
/// 由 CheckVmTooling() 断言生成的属性 / 命令 / 变更通知确实工作。
///
/// <para>
/// 为什么放在自检里：主工程用了 <c>net6.0-windows7.0 / LangVersion 10 / Nullable</c> 这套组合，
/// 源生成器能否在此正确产出，取决于 Roslyn 版本与语言版本。阶段 2 要写大量 ViewModel，
/// 如果生成器在这套工具链上有意外，越晚发现越贵。这里跑通即证明工具链无惊喜。
/// </para>
/// <para>
/// 本文件不引用任何 Avalonia / 网络 / 提权代码，自检仍是纯托管离线。
/// </para>
/// </summary>
public sealed partial class VmProbe : ObservableObject
{
    // [ObservableProperty] 应把下划线字段 _hello 变成公开属性 Hello，赋值即触发 PropertyChanged。
    [ObservableProperty]
    private string _hello = "a";

    // 带 changing / changed 钩子：生成器应回调同名 partial 方法。
    [ObservableProperty]
    private int _counter;

    public int HelloChangingCount;
    public int HelloChangedCount;

    partial void OnHelloChanging(string value) => HelloChangingCount++;
    partial void OnHelloChanged(string value) => HelloChangedCount++;

    // [RelayCommand] 应生成 DoItCommand（ICommand），执行它即调用方法体。
    public int DoItCount;

    [RelayCommand]
    private void DoIt() => DoItCount++;
}
