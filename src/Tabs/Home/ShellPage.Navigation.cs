using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// ShellPage 的**页面导航路由**：NavigateTo 系列入口、反馈/法务/标签路由、NavTag 核心分发与失败日志。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class ShellPage
{
    /// <summary>外部（首页卡片等）跳转导航用：先高亮导航项，再切页面。</summary>
    public void NavigateTo(string tag)
    {
        // ⚠️ 防重入只挡「SelectTag 内部回环出来的 ItemInvoked」，别再自己压一遍闸 ——
        //    SelectTag 开头就检查 _inSelectTag，外面先置 true 会让它直接 no-op，
        //    高亮只能指望导航完成后的 SyncNavSelectionToFrame 兜底（跳同一页时连那次都没有）。
        if (_inSelectTag) return;
        SelectTag(tag);
        NavigateTag(tag);
    }

    /// <summary>
    /// 外部链接（csh://settings/…）进设置页的某个分组：切到设置页，再滚到那一块。
    /// 分组名认不出就停在页面顶部（<see cref="SettingsPage.ActivateSection"/> 自己兜底）。
    /// </summary>
    public void NavigateToSettings(string? section)
    {
        NavigateTo("settings");
        if (ContentFrame.Content is SettingsPage page) page.ActivateSection(section);
    }

    /// <summary>
    /// 返回上一页（2026-12-08）。给工具页里的「关闭」按钮用 ——
    /// 那些页是嵌在 ContentFrame 里的，自己没法直接退回去。
    /// 没有上一页时回首页兜底，避免按钮点了没反应。
    /// </summary>
    public void GoBackOrHome()
    {
        if (ContentFrame.CanGoBack) ContentFrame.GoBack();
        else NavigateTo("home");
    }

    /// <summary>
    /// 从外部（首页卡片等）进「实验性功能」：切到总览页，并把分组展开。
    /// 展开这一步是给"从外面跳进来"补的 —— 不然看不出这一组里还有子项。
    /// ⚠️ 在导航栏里点父项那条路**不走它**：那种情况 NavigationView 自己会 toggle 展开/收起。
    /// </summary>
    public void NavigateToExperimental()
    {
        NavigateTo("experimental");
        ExperimentalNav.IsExpanded = true;
    }

    /// <summary>
    /// 从外部（首页卡片等）进「内置工具」：切到工具索引页，并把分组展开。
    /// 与 <see cref="NavigateToExperimental"/> 对称 —— 从外面跳进来时看不出这一组还有子项。
    /// </summary>
    public void NavigateToTools()    {
        NavigateTo("tools-classroom");
        ClassroomToolsNav.IsExpanded = true;
    }

    /// <summary>进 Hub AI 二级设置页（设置 → Hub AI 那张卡）。</summary>
    public void NavigateToHubAiSettings() => NavigateTo("hubai-settings");

    /// <summary>
    /// 跳到「内置工具」里的某个工具页（浮窗里的「详细设置」用）。
    /// 先把工具列表页铺一层，这样工具页左上角的返回按钮能正常退回列表。
    /// </summary>
    public void NavigateToTool(Type pageType) => NavigateToTool(pageType, null, viaList: true);

    /// <summary>
    /// 带参数跳工具页。
    /// <paramref name="viaList"/> = false 时**不铺工具列表**：返回一次就回到来的那一页 ——
    /// 软件详情页点「校验」去哈希工具，用户心理是"看一眼再回来"，不该先退到工具列表。
    /// 导航高亮钉到**这一页自己的子项**上（反查 ToolCatalog，见 TagForPage 的注释）——
    /// 竖线跟着页面走，而不是停在「内置工具」父项上。
    /// </summary>
    public void NavigateToTool(Type pageType, object? parameter, bool viaList = true)
    {
        SelectTag(TagForPage(pageType) ?? "tools-classroom");
        if (viaList && ContentFrame.CurrentSourcePageType != typeof(ToolsPage))
        {
            // 铺列表页只为让工具页左上角的"返回"能退回列表 —— 这次导航要**压掉进页动画**
            //（SuppressNavigationTransitionInfo）。否则两次连续导航各播一次入场动画，
            // 从悬浮窗/侧边栏打开时，用户看到的就是"加载动画播了两次"（列表闪一下、工具页再闪一下）。
            // 列表页只是垫背的，不该有存在感；工具页自己那一次动画保留。
            ContentFrame.Navigate(typeof(ToolsPage), null,
                new FluentAvalonia.UI.Media.Animation.SuppressNavigationTransitionInfo());
        }
        ContentFrame.Navigate(pageType, parameter);
    }

    /// <summary>
    /// 进反馈中心的**表单页**（「报告问题」/「提出建议」卡片单击时调）。
    ///
    /// 导航高亮一起切到「反馈中心」—— 人确实还在反馈中心这一区里，只是从"选类型"走到了"填内容"。
    /// ⚠️ 这里**不铺选择页**：用户本来就是从选择页点进来的，它已经在返回栈里，
    ///    导航栏返回按钮（<c>ContentFrame.GoBack()</c>）一按就回去。
    /// </summary>
    public void NavigateToFeedbackForm(string kind)
    {
        SelectTag("feedback");

        // 这条路不经过 NavigateTagCore，授权提示得单独补一次
        PromptLicense("feedback-form");
        ContentFrame.Navigate(typeof(FeedbackFormPage), kind);
    }

    /// <summary>设置页「关于」里的法律条款入口：打开条款页并定位到指定文档（agreement/privacy/disclaimer）。</summary>
    public void NavigateToLegal(string key)
    {
        ContentFrame.Navigate(typeof(LegalPage), key);
    }

    /// <summary>只切页面，不动导航高亮（软件下载页内部按分类切换时用）。</summary>
    public void NavigateTag(string tag)
    {
        try
        {
            NavigateTagCore(tag);
        }
        catch (Exception ex)
        {
            // 某个页面自己加载失败（比如 XAML 里引了不存在的资源键）不该把整个应用带走 ——
            // 否则应用记住上次停留的页后，页面一坏就会「一启动就崩」，连设置都进不去。
            LogNavFailure(tag, ex);
            if (tag != "home")
            {
                try { NavigateTagCore("home"); } catch (Exception __ex) { AppLog.Catch("ui", "ShellPage.Navigation", __ex, LogLevel.Debug); }
            }
        }
    }

    /// <summary>需要在线授权的入口 → 提示文案。没列在这里的页面完全不受影响。</summary>
    private static readonly (string Tag, string Reason)[] LicensePrompts =
    {
        ("submit", "软件投稿要走官方服务端：当前不是正版，请输入激活码激活。"),
        ("announce", "教室喊话要走官方服务端：当前不是正版，请输入激活码激活。"),
        ("feedback", "反馈中心要走官方服务端：当前不是正版，请输入激活码激活。"),
        ("feedback-form", "提交反馈要走官方服务端：当前不是正版，请输入激活码激活。"),
        ("mirror", "系统镜像下载加速要走官方服务端：当前不是正版，请输入激活码激活。"),
        ("apps", "软件下载加速要走官方服务端：当前不是正版，请输入激活码激活。"),
    };

    /// <summary>
    /// 进入在线服务页面时主动提示一次授权。判定与去重都在 <see cref="Services.License.LicenseGate"/>：
    /// 官方构建、已激活、本次运行里已经点过「以后再说」的入口都不会再弹。
    /// </summary>
    private static void PromptLicense(string tag)
    {
        // 软件页的分类直达 tag 是 cat:&lt;分类&gt;，与 "apps" 是同一张页面
        var key = tag.StartsWith("cat:", StringComparison.Ordinal) ? "apps" : tag;

        foreach (var (candidate, reason) in LicensePrompts)
        {
            if (!string.Equals(candidate, key, StringComparison.Ordinal)) continue;
            _ = Services.License.LicenseGate.EnsureAsync(reason, key);
            return;
        }
    }

    private void NavigateTagCore(string tag)
    {
        CurrentTag = tag;   // 崩溃日志靠它记下"当时在哪一页"（见 App.OnUnhandledException）

        // 在线服务入口：非官方构建且未激活时，进来就提示一次（每页每次运行最多一次）
        PromptLicense(tag);

        // 内置工具子页：tag 就是 ToolCatalog 里的 Id（导航子项在 ShellPage.axaml 里 XAML 声明，
        // 见该处长注释 —— 必须 XAML 声明，FA 2.4.1 才把选中竖线画到子项上）。
        // 按 Id 反查拿页面类型，工具清单只有一份，不用给每个工具单独写 case。
        var toolDef = ClassSoftwareHub.Desktop.Services.PluginRegistry.AllTools.FirstOrDefault(t => t.Id == tag);
        if (toolDef?.Page is not null)
        {
            // ⭐ 载体选择（上游 2026-10-25 补，与工具窗口 NavigateTo 同一套）：
            //    有 Web 版、本机跑得起来 → 宿主页；否则原生页。⛔ 降级对用户是无感的，别加提示。
            // ⚠️ 为什么补：以前这里直接 Navigate 原生页，漏了载体检查 —— 导航栏点击、--page= 直达
            //    两条路全都进不了网页版，同一工具两副嘴脸。
            if (Services.ToolCarrier.RequestFor(toolDef.WebToolId, toolDef.Page, null) is { } toolRequest)
                ContentFrame.Navigate(typeof(Pages.ToolHostPage), toolRequest);
            else
                ContentFrame.Navigate(toolDef.Page);
            return;
        }

        switch (tag)
        {
            case "announce":
                // 教室喊话（上游 2026-10-25：从工具里提出来单独成项）。纯原生页，不经 ToolCarrier ——
                // 它的本体是「开关 + 后台轮询 + 全屏播报」，不是可替换的网页小工具。
                ContentFrame.Navigate(typeof(Pages.Tools.AnnouncePage));
                return;
            case "submit":
                // 自上游 1.8：导航项已移除，但这个 case 必须留着 —— 入口还有三处：
                // 软件下载页顶部按钮、首页「提交软件」卡片、命令行 --page=submit。
                // 删了它们会一起掉进 default 直接回首页，而且不报错。
                //
                // 自上游 dv1.2.2（2026-11-14）起改为打开**分步向导**（Views/Submit），
                // 旧的单页投稿（SubmitPage）保留在仓库里作为回退，但不再从路由进入。
                Views.Submit.SubmitWizardWindow.Open();
                return;
            case "feedback":
                ContentFrame.Navigate(typeof(FeedbackPage));
                return;
            case "about":
                // 「关于」页（自上游 dv1.2.2 移植）：集中展示版本、版权、常用链接，
                // 并收纳反馈中心 / 更新日志 / 运行日志 / 回声洞 / 条款 / 授权的入口。
                ContentFrame.Navigate(typeof(AboutPage));
                return;
            case "feedback-form":
                // 反馈中心的表单页。正常流程是从「反馈中心」点类型卡进来（带 kind 参数，
                // 走 NavigateToFeedbackForm）；这个 case 只服务 --page=feedback-form 直达 ——
                // 不带参数，页面自己退回草稿里记着的类型。
                ContentFrame.Navigate(typeof(FeedbackFormPage));
                return;
            case "downloads":
                ContentFrame.Navigate(typeof(DownloadsPage));
                return;
            case "machinecheck":
                ContentFrame.Navigate(typeof(MachineCheckPage));
                return;
            case "procguard":
                ContentFrame.Navigate(typeof(ProcessGuardPage));
                return;
            case "virtualkeyboard":
                // 虚拟键盘页（实验性，XAML 子项 Tag 同名）。2026-12-07 修复：此前这里
                // 是空 return，点导航子项没有任何反应（页面不切、高亮也不动）。
                ContentFrame.Navigate(typeof(VirtualKeyboardPage));
                return;
            case "autoshutdown":
                ContentFrame.Navigate(typeof(AutoShutdownPage));
                return;
            // ── 上游 dv1.1.3-insider1.3 ~ dv1.2.0-insider1.1 新增的两项（2026-10-18 移植） ──
            case "uninstall":
                ContentFrame.Navigate(typeof(UninstallPage));
                return;
            case "startup":
                ContentFrame.Navigate(typeof(StartupPage));
                return;
            case "sysfeatures":
                // 系统功能（自上游 dv1.2.0-insider1.8 移植）：HKLM / powercfg 设置，排队后一次提权写入。
                ContentFrame.Navigate(typeof(SystemFeaturesPage));
                return;
            case "systemtweaks":
                // 系统优化（自上游 dv1.2.0-insider1.8 移植）：HKCU 直写，整机组策略键走一次 reg import 提权。
                ContentFrame.Navigate(typeof(SystemTweaksPage));
                return;
            case "pagefile":
                // 虚拟内存（自上游 dv1.2.0-insider1.8 移植）：PagingFiles 在 HKLM，提权助手写 MULTI_SZ，重启后生效。
                ContentFrame.Navigate(typeof(PageFilePage));
                return;
            case "ppttouch":
                // PowerPoint 触控优化（自上游 dv1.2.0-insider1.9 移植，2026-11-01；dv1.2.0 正式版转正进系统工具）
                ContentFrame.Navigate(typeof(PptTouchPage));
                return;
            case "ghostfile":
                // 幽灵文件清理（自上游 dv1.2.0-insider1.10 移植，2026-11-03；dv1.2.0 正式版转正进系统工具）
                ContentFrame.Navigate(typeof(GhostFilePage));
                return;
            case "docs":
                // 文档库列表页（自上游 dv1.2.0-insider1.10 移植）：正文页走 DocArticlePage，不在导航里出现。
                ContentFrame.Navigate(typeof(DocLibraryPage));
                return;
            case "dictionary":
                // 查阅单词（自上游 dv1.2.0-insider1.8 移植，需求清单第 17 条）：纯原生页，
                // 词源调度在 Services/Dictionary 里，不经 ToolCarrier —— 它不是可替换的网页小工具。
                ContentFrame.Navigate(typeof(DictionaryPage));
                return;
            case "experimental":
                // 「实验性功能」分组的父项**自己就是总览入口**：点它 = 展开/收起分组 + 进这一页。
                ContentFrame.Navigate(typeof(ExperimentalPage));
                return;
            case "changelog":
                ContentFrame.Navigate(typeof(ChangelogPage));
                return;
            case "settings":
                ContentFrame.Navigate(typeof(SettingsPage));
                return;
            case "log-viewer":
                // 设置 → 诊断 → 日志查看（原版 2026-10-02 起是设置里的正式入口，不出现在导航栏）。
                ContentFrame.Navigate(typeof(LogViewerPage));
                return;
            case "sidebar":
                ContentFrame.Navigate(typeof(SidebarLayoutPage));
                return;
            // 2026-12-05：侧边布局按 Win10 版拆成四页，这里放四个子路由（导航栏仍只显示「侧边布局」一项）
            case "sidebar-library":
                ContentFrame.Navigate(typeof(SidebarLibraryPage));
                return;
            case "sidebar-apps":
                ContentFrame.Navigate(typeof(SidebarAppsPage));
                return;
            case "sidebar-look":
                ContentFrame.Navigate(typeof(SidebarLookPage));
                return;
            case "sidebar-tools":
                ContentFrame.Navigate(typeof(SidebarToolsPage));
                return;
            case "tools-classroom":
                // 课堂工具（2026-10-22 自上游移植：原「内置工具」拆成两项）
                ContentFrame.Navigate(typeof(ToolsPage), "classroom");
                return;
            case "tools-system":
                // 系统工具（同上）：同一个 ToolsPage 的另一种形态
                ContentFrame.Navigate(typeof(ToolsPage), "system");
                return;
            case "hubai":
                // Hub AI 对话页（2026-10-18 上游新增）：导航上半区，紧跟「软件下载」
                ContentFrame.Navigate(typeof(HubAiPage));
                return;
            case "hubai-settings":
                // Hub AI 二级设置页：不在导航栏，入口是「设置 → Hub AI」那张卡
                ContentFrame.Navigate(typeof(HubAiSettingsPage));
                return;
            case "tools":
                // 兼容旧 tag（历史调用点还在用的都走课堂组）
                ContentFrame.Navigate(typeof(ToolsPage), "classroom");
                return;
            case "mirror":
                // 系统镜像下载（2026-10-02：没有 tag 的话排障探针进不去这一页 —— 加上直达入口）
                ContentFrame.Navigate(typeof(Pages.Tools.MirrorToolPage));
                return;
            case "apps":
                ContentFrame.Navigate(typeof(SoftwarePage), "");
                return;
            case "home":
            default:
                if (tag.StartsWith("cat:", StringComparison.Ordinal))
                    ContentFrame.Navigate(typeof(SoftwarePage), tag.Substring(4));
                else
                    ContentFrame.Navigate(typeof(WelcomePage));
                return;
        }
    }

    /// <summary>页面加载失败的兜底日志（和 App 的崩溃日志写同一个文件，事后好查）。</summary>
    private static void LogNavFailure(string tag, Exception ex)
    {
        try
        {
            Core.AppLog.Error("crash", $"页面导航失败｜目标={tag}｜异常={ex}");
        }
        catch
        {
            // 日志写不进去就算了，别在这里再抛
        }
    }
}
