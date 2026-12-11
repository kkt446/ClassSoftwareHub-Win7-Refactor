namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 设置存储的读写字接缝（架构 Application 层的第一个接口）。
///
/// <para>
/// 抽出动机：全项目有 554 处 <c>App.Settings</c> 静态访问，替换点为零、单测无从注入。
/// 有了这个接缝，新代码（ViewModel / 用例）可走构造注入 <see cref="ISettingsStore"/>，
/// 老代码的 <c>App.Settings</c> 继续原样工作，两条路指向**同一个实例**，不产生第二个真相。
/// </para>
///
/// <para>
/// ⚠️ 故意只暴露「读写存档」这一最小集。像 <c>Dir</c> 这种静态路径常量不进接口
/// （它不属于任何实例）；将来要加通知/脏标记等，另议，别把接口撑成 SettingsStore 的镜像。
/// </para>
/// <para>
/// 实现见 <see cref="SettingsStore"/>。原子写 / .bak 恢复 / 并发串行化那套逻辑一字未动，
/// 接口只是给它一个可注入的名字。
/// </para>
/// </summary>
public interface ISettingsStore
{
    /// <summary>当前内存里的设置对象（就地修改后需 <see cref="Save"/> 落盘）。</summary>
    AppSettings Current { get; }

    /// <summary>存档文件绝对路径（%LOCALAPPDATA%\ClassSoftwareHub\settings.json）。</summary>
    string FilePath { get; }

    /// <summary>从磁盘读回设置（含坏文件回退 .bak、IO 失败保内存 等容错）。</summary>
    void Load();

    /// <summary>把内存里的设置写盘（串行化 + 临时文件原子替换）。</summary>
    void Save();

    /// <summary>整体替换当前设置并立即落盘（导入 / 恢复备份用）。</summary>
    void Replace(AppSettings settings);
}
