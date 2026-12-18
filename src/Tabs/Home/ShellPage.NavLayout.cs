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
/// ShellPage 的**导航布局重建**：按 NavLayout 重摆可移动项、锚点插入、导航项图标创建和导航项自检。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class ShellPage
{
    // ══════════════════════════════════════════════════════════════
    //  导航栏布局自定义（2026-11-04 需求，自上游 dv1.2.0-insider1.10 移植）
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 按 <see cref="NavLayout"/> 把可移动项摆到该在的位置（2026-11-04 导航自定义）。
    ///
    /// <para>
    /// 可重复调用：设置页改完一项就调一次 <see cref="ReloadNavLayout"/>，导航立刻跟着变。
    /// 做法是**先全部撤下来再重摆** —— 逐个移动要处理索引漂移，而且「从一个分组换到另一个分组」
    /// 根本没法用 Remove/Insert 在原对象上表达。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 撤的是**导航项对象本身**：XAML 里带 x:Name 的那几个（教室喊话 / 查阅单词 / 文档库）
    /// 撤下来后对象还在，原样插回去即可（图标、角标、无障碍名字都不丢），不必重建；
    /// 两个工具分组下面的子项同理 —— 它们本来就在 XAML 里声明，这里只是**挪位置**。
    /// 本移植版从不重建已有项，只有「清单里有、XAML 里没有」的新 tag 才现造一个。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 顺序规则与上游不同（本移植版的导航顺序本来就与上游不一致，硬要求是"默认状态与改动前逐项一致"）：
    /// 上游把「查阅单词 / 文档库」插到「课堂工具」之前、把「教室喊话」插到「函数图像」之前；
    /// 本移植版这三项原本就在两个工具分组**之后**（查阅单词 → 侧边布局 → 教室喊话），
    /// 所以改成**锚点表**：每一项提到一级时插在它本来就该在的那个固定项之前（见 <see cref="AnchorFor"/>）。
    /// 这样两个设置数组都为空时，结果与改动前逐项一致：项、顺序、图标、文案全不变。
    /// </para>
    /// </summary>
    private void ApplyNavLayout()
    {
        // 0) 默认存档（两个数组都为空）= 用户没改过布局 ⇒ **一律不碰导航树**，直接用 XAML 里那份。
        //
        // ⚠️ 2026-11-05 实测出来的坑：这里原本无条件「先全撤下再逐项插回」，结果把
        //    FluentAvalonia 的 ViewportManager 搞坏了 —— 打开「实验性功能」分组下的任何子页
        //    （--page=pagefile / ppttouch / ghostfile / machinecheck …）都会在首帧抛
        //    InvalidOperationException: An anchor control must be a visual descendent of the ScrollContentPresenter，
        //    整个进程当场退出。选中二级子项时 FA 要拿 NavigationViewItem 的容器去注册滚动锚点，
        //    而那个容器已经被我们 Remove 过一次、引用悬空了。
        //    默认状态本来就不需要搬动任何一项（XAML 的顺序就是默认顺序），跳过即可，零风险。
        var settings = App.Settings.Current;
        if (settings.NavTopLevel is not { Length: > 0 } && settings.NavSecondLevel is not { Length: > 0 })
        {
            ApplyNavBadges();
            return;
        }

        // 0.1) 先把"现在导航里有的对象"按 tag 记下来 —— 搬动时复用同一个实例（见方法注释）
        var existing = new Dictionary<string, NavigationViewItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in EnumerateNavItems(Nav.MenuItems))
        {
            if (item.Tag is string tag && tag.Length > 0) existing[tag] = item;
        }

        var managed = new HashSet<string>(
            NavLayout.All.Select(p => p.Tag), StringComparer.OrdinalIgnoreCase);

        // 1) 把上次摆在一级的可移动项全部撤下来（含 XAML 里那几个静态项）
        for (var i = Nav.MenuItems.Count - 1; i >= 0; i--)
        {
            if (Nav.MenuItems[i] is NavigationViewItem { Tag: string tag } && managed.Contains(tag))
                Nav.MenuItems.RemoveAt(i);
        }

        // 2) 两个分组的子项整体摘下来（对象留在 existing 里，第 5 步按新顺序挂回去）
        ClassroomToolsNav.MenuItems.Clear();
        SystemToolsNav.MenuItems.Clear();

        // 3) 一级：按 NavLayout 的顺序逐项插到各自锚点前面
        foreach (var placeable in NavLayout.All.Where(p => NavLayout.IsTopLevel(p.Tag)))
            InsertTopLevel(placeable, existing);

        // 4) 二级：按分组挂回各自父项。顺序与总览页卡片同源（NavLayout.SecondLevel），两处不会对不上。
        foreach (var group in new[] { ToolGroup.Classroom, ToolGroup.System })
        {
            var parent = group == ToolGroup.System ? SystemToolsNav : ClassroomToolsNav;
            foreach (var placeable in NavLayout.SecondLevel(group))
                parent.MenuItems.Add(NavigationItemFor(placeable, existing));
        }

        // 5) 当前页可能刚被搬了位置（一级 ⇄ 二级）—— 重新点亮，否则高亮会停在已撤下的那一项上。
        // ⚠️ 先清空再选：上面增删过 MenuItems，NavigationView 里缓存的选中容器可能已经悬空，
        //    直接重选会在下一帧踩到 ViewportManager 的 anchor 断言（见方法开头那段实测说明）。
        Nav.SelectedItem = null;
        SelectTag(CurrentTag);

        // 6) 角标：重建后新造出来的项还没挂（旧对象上的已随对象带走，_navLabels 记着原文，重复调用无害）
        ApplyNavBadges();

        AppLog.Step("shell", $"导航布局：一级 {Nav.MenuItems.OfType<NavigationViewItem>().Count()} 项，"
            + $"课堂工具 {ClassroomToolsNav.MenuItems.Count} 项，系统工具 {SystemToolsNav.MenuItems.Count} 项，"
            + $"提到一级的 {NavLayout.All.Count(p => NavLayout.IsTopLevel(p.Tag))} 项");
    }

    /// <summary>
    /// 设置页改完导航项之后调这个，立即生效（不重启、不重开窗口）。
    /// </summary>
    public void ReloadNavLayout()
    {
        ApplyNavLayout();

        // 正停在工具总览页时，卡片列表也得跟着变：那个页 NavigationCacheMode=Enabled，
        // 不重新导航一次就不会重算（变化本身在 OnNavigatedTo 里）。
        if (CurrentTag is "tools-classroom" or "tools-system") NavigateTo(CurrentTag);
    }

    /// <summary>
    /// 把一个提到一级的可移动项插到它的锚点之前。
    /// 锚点认不出来（理论上不会）就追加到末尾 —— 总比整项消失强。
    /// </summary>
    private void InsertTopLevel(
        NavPlaceable placeable, IReadOnlyDictionary<string, NavigationViewItem> existing)
    {
        var item = NavigationItemFor(placeable, existing);
        var anchor = AnchorFor(placeable);

        var index = anchor is null ? -1 : Nav.MenuItems.IndexOf(anchor);
        if (index < 0) index = Nav.MenuItems.Count;

        Nav.MenuItems.Insert(index, item);
    }

    /// <summary>
    /// 这一项提到一级时插在**哪个固定项之前**。
    ///
    /// <para>
    /// ⛔ 不能照抄上游的「课堂类插在课堂工具前、系统类插在系统工具前、教室喊话插在函数图像前」——
    ///    本移植版的静态导航顺序是「… 函数图像 / 课堂工具 / 系统工具 / 查阅单词 / 侧边布局 / 教室喊话 / 实验性功能」，
    ///    照抄会让默认状态下三项都换位置（硬要求：默认必须与改动前逐项一致）。
    /// </para>
    /// <para>
    /// 规则：查阅单词与文档库在「侧边布局」之前（文档库紧跟查阅单词，两者同属"查资料"这一类），
    /// 教室喊话在「实验性功能」之前；工具项则回到自己那一组的父项之前（课堂类在「课堂工具」前、
    /// 系统类在「系统工具」前）—— 默认状态下没有任何工具提到一级，所以这条只在用户改过之后才生效。
    /// 同一锚点下多项的先后由 <see cref="NavLayout.All"/> 的顺序决定（页面项在前、工具按工具清单顺序）。
    /// </para>
    /// </summary>
    private NavigationViewItem? AnchorFor(NavPlaceable placeable)
    {
        switch (placeable.Tag.ToLowerInvariant())
        {
            case "dictionary":
            case "docs":
                return SidebarNav;
            case "announce":
                return ExperimentalNav;
            default:
                return placeable.Group == ToolGroup.System ? SystemToolsNav : ClassroomToolsNav;
        }
    }

    /// <summary>
    /// 可移动项对应的导航项：导航里已经有这个 tag 就复用原对象，没有才现造一个。
    /// </summary>
    private NavigationViewItem NavigationItemFor(
        NavPlaceable placeable, IReadOnlyDictionary<string, NavigationViewItem> existing)
    {
        if (existing.TryGetValue(placeable.Tag, out var item)) return item;

        // ⚠️ 走到这里说明「NavLayout 里有、ShellPage.axaml 里没有」—— 加工具时别忘了同步 XAML
        //    （FA 2.4.1 的选中竖线只认 XAML 声明的子项，代码造的项能显示但高亮会退回父项）。
        AppLog.Warn("shell", $"导航项 {placeable.Tag} 不在 XAML 里，运行时补建（选中竖线可能不稳）");
        return new NavigationViewItem
        {
            Content = placeable.Name,
            Tag = placeable.Tag,
            IconSource = NavIconSource(placeable.Glyph),
        };
    }

    /// <summary>
    /// 代码造导航项时用的图标源（对应 WinUI 的 <c>new FontIcon { Glyph = … }</c> 那一手）。
    /// ⚠️ FA 里 <c>NavigationViewItem</c> 的图标属性叫 <c>IconSource</c>，且只收 IconSource 家族 ——
    ///    字体要显式带上 SymbolThemeFontFamily，否则会落到系统默认字体、画出一堆方块。
    /// </summary>
    private FontIconSource NavIconSource(string glyph)
    {
        var source = new FontIconSource { Glyph = glyph, FontSize = 24 };
        try
        {
            if (this.TryFindResource("SymbolThemeFontFamily", ActualThemeVariant, out var value)
                && value is FontFamily family)
                source.FontFamily = family;
        }
        catch
        {
            // 取不到就交给 FA 的默认模板处理（最坏是图标字体不对，不影响导航）
        }
        return source;
    }


    /// <summary>
    /// 自检：导航里「内置工具」的子项（在 <c>ShellPage.axaml</c> 里声明）必须与
    /// <see cref="Data.ToolCatalog.All"/> 一一对应（Tag ↔ Id，顺序一致）。
    ///
    /// <para>⚠️ 为什么子项写在 XAML 而不是代码里：FluentAvalonia 2.4.1 的导航选中模型**只认 XAML
    /// 一次声明的子项** —— 代码往 <c>MenuItems</c> 里后加的子项能渲染、但选中时认不到，
    /// 选中指示条（导航栏左边那根竖线）会退回画在父项上。详见 ShellPage.axaml 里的长注释。</para>
    ///
    /// <para>所以工具清单变成两处维护，这个方法就是防"改一处漏一处"的哨兵：对不上记一条日志。</para>
    /// </summary>
    private void VerifyToolNavItems()
    {
        try
        {
            // 2026-10-22：内置工具拆成「课堂工具 / 系统工具」两个父项，子项按 ToolDef.Group 分派，
            // 校验时把两组合起来比。2026-10-29：按**集合**比而不是按顺序 ——
            // 分组之后两组的声明顺序与 ToolCatalog 的混合顺序本来就不一致，按 SequenceEqual
            // 每次启动都会误报一条不一致；真正要防的是"少一项 / 多一项"。
            // 「教室喊话」在 ToolCatalog 里但走导航一级项（见 ToolCatalog 末尾注释），不参与分组校验。
            // 自上游 1.8：「函数图像」同样走导航一级项，靠 ToolDef.Standalone 标记跳过分组校验。
            // 「实验性功能」组混装两类：ToolCatalog 里的工具（如自动关机，Group=System 却按风险放实验性），
            // 以及不进 ToolCatalog 的实验功能（程序专杀 / 虚拟键盘）—— 所以这一组只要求"能覆盖 catalog"，
            // 不要求反过来一一对应。
            var grouped = ClassroomToolsNav.MenuItems.OfType<NavigationViewItem>()
                .Concat(SystemToolsNav.MenuItems.OfType<NavigationViewItem>())
                .Select(i => i.Tag as string ?? "").Where(id => id.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var experimental = ExperimentalNav.MenuItems.OfType<NavigationViewItem>()
                .Select(i => i.Tag as string ?? "").Where(id => id.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var cat = Data.ToolCatalog.All
                .Where(t => !string.Equals(t.Id, "announce", StringComparison.Ordinal) && !t.Standalone)
                .Select(t => t.Id)
                .ToHashSet(StringComparer.Ordinal);

            // 虚拟键盘是已知特例：XAML 子项声明在「课堂工具」组（历史原因），但刻意不进
            // ToolCatalog（它是实验功能不是工具，见 NavLayout.Tools 注释）。
            // 自检把它当合法例外，不再报警。
            grouped.Add("virtualkeyboard");
            experimental.Add("virtualkeyboard");

            var missing = cat.Except(grouped).Except(experimental).OrderBy(x => x).ToList();
            var extra = grouped.Except(cat).Except(experimental).OrderBy(x => x).ToList();
            if (missing.Count > 0 || extra.Count > 0)
            {
                Platform.PortLog.Step("⚠️ 导航「内置工具」子项与 ToolCatalog 不一致："
                                      + (missing.Count > 0 ? "缺导航项=[" + string.Join(",", missing) + "] " : "")
                                      + (extra.Count > 0 ? "导航项不在 catalog=[" + string.Join(",", extra) + "] " : "")
                                      + cat.Count + " 个工具（两处要一起改）");
            }
        }
        catch
        {
            // 自检失败不该影响启动
        }
    }
}
