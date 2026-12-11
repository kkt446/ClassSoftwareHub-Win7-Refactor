// AppSettings 字段初始化器引用的外部静态常量 —— 自检最小桩。
// 真实定义在 Core/ShellConfig.cs、Core/Dictionary/LexiconFormat.cs、Services/Updating/UpdateInstallModes.cs，
// 但这些文件会拖入配置读取 / 词库 / 更新器等运行时依赖，自检不需要，只把 AppSettings 用到的常量补齐。
// ⚠️ 常量值必须与真实一致，否则测出来的「默认值」是假的。

namespace ClassSoftwareHub.Desktop.Core
{
    internal static class ShellConfig
    {
        // 真实：IsInsider ? "insider" : "stable"；自检按正式安装取 stable。
        public static string DefaultUpdateChannel => "stable";
    }
}

namespace ClassSoftwareHub.Desktop.Core.Dictionary
{
    internal static class DictSourceModes
    {
        public const string OfflineFirst = "offline-first";
    }
}

namespace ClassSoftwareHub.Desktop.Updating
{
    internal static class UpdateInstallModes
    {
        public const string OnNextLaunch = "on-next-launch";
    }
}
