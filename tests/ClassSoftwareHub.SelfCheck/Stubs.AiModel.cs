// AppSettings 往返测试所需的**最小叶子类型桩**。
// 真实定义分散在 Tabs/Announce/AnnounceTrust.cs 与 Services/HubAi/AiModel.cs，
// 但 AiModel.cs 会拖入 AiProviders / AiConfig / App / AppLog 一大串运行时依赖，
// 自检工程只关心「这些类型能否 JSON 往返」，故按相同字段给桩即可。
//
// ⚠️ 字段名必须与真实类**一字不差**，否则测的是桩不是存档格式。改真实类字段时同步这里。
// 自检不引用真实 AnnounceTrust.cs / AiModel.cs，因此不会类型重复。

namespace ClassSoftwareHub.Desktop.Services
{
    /// <summary>桩：对应 Tabs/Announce/AnnounceTrust.cs 的同名类。</summary>
    public sealed class AnnounceSavedPeer
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public long SavedTicks { get; set; }
    }

    /// <summary>桩：对应 Tabs/Announce/AnnounceTrust.cs 的同名类。</summary>
    public sealed class AnnounceBinder
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Label { get; set; } = "";
        public string Ip { get; set; } = "";
        public long SeenTicks { get; set; }
        public string Via { get; set; } = "lan";
        public string SenderId { get; set; } = "";
    }

    /// <summary>桩：对应 Tabs/Announce/AnnounceTrust.cs 的同名类。</summary>
    public sealed class PendingUnbind
    {
        public string Ip { get; set; } = "";
        public string Code { get; set; } = "";
        public long CreatedTicks { get; set; }
    }
}

namespace ClassSoftwareHub.Desktop.Services.HubAi
{
    /// <summary>桩：对应 Services/HubAi/AiModel.cs 的 AiModelEntry（去掉 Subtitle/ToConfig 等非存档成员）。</summary>
    public sealed class AiModelEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string ProviderId { get; set; } = "deepseek";
        public string BaseUrl { get; set; } = "";
        public string Model { get; set; } = "";
        public bool Thinking { get; set; } = true;
        public string Effort { get; set; } = "high";
        public int ContextLimit { get; set; }
        public string SecretId { get; set; } = "";
    }
}
