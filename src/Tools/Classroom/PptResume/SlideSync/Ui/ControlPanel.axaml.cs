using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Media;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    /// <summary>
    /// 课件续页的控制面板。卡片是 Win32 的 WS_EX_NOACTIVATE 图层窗口，拿不到键盘焦点，
    /// 所以“搜索课件、翻历史、跳页”这些需要输入的操作放到这个正经的 Avalonia 窗口里。
    ///
    /// 2026-10-24 老师第二轮要求：这个窗口同时是插件的统一入口，现在顶部四页
    /// 「课件库 / 设置 / 课表 / 关于」。课件库的数据来自内存里的 Ledger（Ledger.Load 已经在服务启动时做过），
    /// 打开面板和点“刷新”时整栏重建；面板开着时每 2 秒对一次记录数，变了才增量补详情
    /// （见 <see cref="RefreshLive"/>），因为放映过程中台账是每秒都在长的。
    /// 设置页绑定到服务持有的同一个 <see cref="SyncSettings"/>，改完立即生效，
    /// 存盘仍由宿主的 ConfigureFileHelper 负责，面板自己不写配置文件。
    /// </summary>
    public partial class ControlPanel : UserControl
    {
        readonly Ledger ledger;

        // 管理模式（左栏「管理 → 勾选 → 删除选中」）：只删台账记录，绝不碰课件文件本身。
        bool manageMode;
        bool deleteArmed;
        Avalonia.Threading.DispatcherTimer? deleteArmTimer;
        readonly SyncSettings settings;
        readonly Func<CardState>? stateProvider;
        readonly Action<string>? openFolder;
        readonly PptResumeService? service;
        readonly ObservableCollection<PanelGroup> groups = new ObservableCollection<PanelGroup>();

        List<CardFileItem> allFiles = new List<CardFileItem>();
        string currentKey = "";
        PanelRow? selectedRow;
        int selectedPage;
        bool loading;
        bool exporting;        // 导出进行中：防止连点打开两个保存对话框
        bool hintShown;        // 状态条那句“还没有记录”只是空台账提示，不是导出/跳页结果
        int shownCount;        // 左栏最近一次列出几份：状态条和增量刷新共用
        int liveRecords;       // 上次看到的台账记录总数：增量刷新靠它判断“有没有变”
        int liveFiles;         // 上次看到的课件份数：多出新课件要整栏重排
        DispatcherTimer? liveTimer;   // 台账在放映中是每秒变的，面板开着时定时补一次
        bool closed;           // 面板已离开页面：异步对话框回来时不能再往控件/配置里写
        bool hooked;           // 设置 / 搜索 / 页签事件是否已挂上（离开页面时摘掉，回来再挂）

        /// <summary>
        /// 设置页的绑定源（和主设置页是同一个对象）。只读引用，改动通过绑定写回。
        /// </summary>
        public SyncSettings Settings { get { return settings; } }

        /// <summary>颜色 / 圆角 / 左右那几个控件用的翻译层，见 <see cref="SlideSyncAppearanceViewModel"/>。</summary>
        public SlideSyncAppearanceViewModel Appearance { get; }

        /// <summary>科目下拉的选项（课表里的科目 + 已配置过的旧值，只增不删）。</summary>
        public ObservableCollection<string> SubjectOptions { get; } = new ObservableCollection<string>();

        /// <summary>
        /// 面板里点“立即跳转”。参数 = 哪份课件 + 第几页；服务把它交给和卡片相同的
        /// RequestJump(filePath, slide) 链路，不另开一条跳页实现。
        /// </summary>
        public event Action<string, int>? JumpRequested;

        /// <summary>
        /// 必须在本插件的服务里、Avalonia UI 线程上构造（非 UI 线程 new 控件会抛
        /// "Call from invalid thread"）。openFolder 由服务用宿主的 IUriNavigationService 实现；
        /// service 只给“预览卡片 / 外观摘要 / 关于页”取实时信息，允许为空（离线测试时为空）。
        /// </summary>
        public ControlPanel(Ledger ledger, SyncSettings settings, Func<CardState>? stateProvider,
                            Action<string>? openFolder = null, PptResumeService? service = null)
        {
            this.ledger = ledger ?? new Ledger();
            this.settings = settings ?? new SyncSettings();
            this.stateProvider = stateProvider;
            this.openFolder = openFolder;
            this.service = service;

            // 绑定源要先于 InitializeComponent 之后的 DataContext 赋值准备好。
            Appearance = new SlideSyncAppearanceViewModel(this.settings, service!);

            InitializeComponent();
            DataContext = this;

            GroupList.ItemsSource = groups;
            ApplyPanelBackground();
            ApplyCardBrushes();
            DetailPanel.IsVisible = false;
            EmptyPanel.IsVisible = true;
            JumpButton.IsEnabled = false;
            OpenFolderButton.IsEnabled = false;
            PreviewCardButton.IsEnabled = service != null;

            AddHandler(KeyDownEvent, OnPanelKeyDown, RoutingStrategies.Tunnel);

            // 排障（2026-12-08）：用户报「设置页按钮大多不生效」。
            // 在面板级挂一个冒泡的 Click 监听，把每一次按钮点击都记下来 ——
            //   有这条日志 = 点击到了面板、handler 该被调；
            //   没有 = 点击压根没进来（被遮挡 / 窗口不是前台 / 控件不在命中测试树里）。
            // ⚠️ 用 handledEventsToo:true，免得别的处理程序把事件标记成已处理导致漏记。
            AddHandler(Button.ClickEvent, (_, e) =>
            {
                try
                {
                    var src = e.Source as Button;
                    var id = src?.Name ?? "";
                    var txt = src?.Content as string ?? src?.Content?.ToString() ?? "";
                    Log("click: " + (id.Length > 0 ? id + "/" : "") + txt);
                }
                catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
            }, RoutingStrategies.Bubble, handledEventsToo: true);

            AttachedToVisualTree += OnAttached;
            DetachedFromVisualTree += OnDetached;

            // 科目名单可能早就存在设置里了；课表还没加载时先退回可编辑文本框，进页面时再对一次。
            RefreshSubjectsSafe();
            UpdateAbout();

            // 台账可能是服务启动时就 Load 好的，构造完就该决定“导出记录”能不能点，
            // 不能等挂到页面上才第一次判断（否则空台账的提示会晚一拍）。
            UpdateExportState();
        }

        // ---- 控制面板底色（老师要求：不要亚克力，就是一块实心颜色，且能改） ----

        /// <summary>
        /// 把设置里的 #AARRGGBB / #RRGGBB 解析成画刷；解析不了就退回兜底色。
        /// 老师手改配置文件写错一位也不能让窗口变成透明（那样看起来像程序崩了）。
        /// </summary>
        static IBrush BrushFrom(string hex, IBrush fallback)
        {
            string s = (hex ?? "").Trim();
            if (s.Length == 0) return fallback;
            if (!s.StartsWith("#", StringComparison.Ordinal)) s = "#" + s;

            // #RRGGBB 与 #AARRGGBB 都按 Avalonia 的口径解析（8 位时 Alpha 在最前面）。
            // 这也是 SyncSettings.PanelBackgroundColor 注释里写的口径，以及设置页 ColorPicker
            // 写回的口径（HexColorConverter 输出恒为 #AARRGGBB），三者必须一致。
            Color color;
            if (!Color.TryParse(s, out color)) return fallback;
            return new SolidColorBrush(color);
        }

        static double RelativeLuminance(Color c)
        {
            return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
        }

        /// <summary>
        /// 底色是老师自己配色，深浅都可能：底色偏暗时把主题切到暗色，免得深底深字看不清。
        /// </summary>
        /// <summary>
        /// 嵌在 CSH 主界面里（课件库页）显示时为 true：底色交给宿主 ——
        /// 别处页面都是"背景图/亚克力 + 半透明卡片"，这里再铺一层白就成了另一种世界。
        /// </summary>
        private bool _embedded;

        internal void SetEmbedded(bool on)
        {
            if (_embedded == on) return;
            _embedded = on;
            ApplyPanelBackground();
        }

        /// <summary>
        /// 设置页最上面那颗「关闭」：退出课件续页这一页。
        ///
        /// <para>2026-12-08（用户要求：新增关闭按钮，放设置页最上面）。</para>
        /// <para>
        /// 面板有两种存在形态：嵌在 CSH 的页面里（_embedded），或独立窗口（插件宿主里）。
        /// 嵌入时让主界面回上一页；独立窗口时把自己的窗口关掉。
        /// </para>
        /// </summary>
        void OnCloseSettingsClick(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_embedded)
                {
                    var shell = App.MainWindow?.Shell;
                    if (shell is null) { ShowHint("主窗口还没准备好"); return; }
                    shell.GoBackOrHome();
                    return;
                }

                // 独立窗口形态：关掉承载它的窗口（面板不是 Window，往上找 TopLevel 再关）。
                if (TopLevel.GetTopLevel(this) is Window win) win.Close();
            }
            catch (Exception ex)
            {
                try { Core.AppLog.Catch("ppt-resume", "关闭课件续页设置页", ex, Core.LogLevel.Debug); } catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
            }
        }

        /// <summary>「外观已并入全局设置」那个按钮：跳到 设置 → 外观 分组。</summary>
        private void OnOpenGlobalAppearance(object? sender, RoutedEventArgs e)        {
            try
            {
                // 排障（2026-12-08）：用户报「设置页按钮大多不生效」。这条日志用来区分
                //   ① 点击压根没进来（handler 没挂上 / 被别的东西挡住）
                //   ② 进来了但 MainWindow 为空（启动早期 / 托盘态窗口已销毁）
                //   ③ 进来了、也跳了，但目标页没切到对应分区
                var mw = App.MainWindow;
                Core.AppLog.Info("ppt-resume",
                    "设置页按钮｜项=打开全局外观｜MainWindow=" + (mw is null ? "null" : "ok")
                    + "｜Shell=" + (mw?.Shell is null ? "null" : "ok"));
                if (mw is null)
                {
                    ShowHint("主窗口还没准备好，稍后再试");
                    return;
                }
                mw.Shell.NavigateToSettings("appearance");
            }
            catch (Exception ex)
            {
                try { Core.AppLog.Catch("ppt-resume", "打开全局外观设置", ex, Core.LogLevel.Debug); } catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
            }
        }

        internal void ApplyPanelBackground()
        {
            // 2026-11-27：老存档里存的纯实白 #FFFFFFFF 会把窗口材质/自定义背景图整块盖住，
            //   看上去这个面板和别处不是一个世界。取值时兜一道，等同一次性迁移。
            if (_embedded)
            {
                // 嵌在主界面时不要自己的底色：露出宿主的背景图/亚克力，只保留卡片本身。
                // 主题变体也跟着宿主，不再按面板底色切深浅。
                Background = new SolidColorBrush(Colors.Transparent);
                return;
            }

            var panelColor = settings.PanelBackgroundColor;
            if (string.Equals(panelColor, "#FFFFFFFF", StringComparison.OrdinalIgnoreCase)) panelColor = "#B3FFFFFF";
            var brush = BrushFrom(panelColor, new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)));
            Background = brush;
            var solid = brush as ISolidColorBrush;
            if (solid != null)
            {
                // 阈值 0.45：更暗的底色（#6B7280 以下）用浅色正文，更亮的用深色正文。
                // 0.45 是二分点：中灰 #808080 亮度 0.50 判为浅底，深字对比度约 8.8:1；
                // 若判成深底，白字对 #808080 只有约 3.9:1，反而更差。
                bool dark = RelativeLuminance(solid.Color) < 0.45;
                var want = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                // 面板嵌在页面里，不再有 Window 的 RequestedThemeVariant；由页面套一层
                // ThemeVariantScope，这里只改最近的这个作用域，不动整个应用的主题。
                var scope = this.GetVisualAncestors().OfType<ThemeVariantScope>().FirstOrDefault();
                if (scope is not null && scope.RequestedThemeVariant != want)
                {
                    scope.RequestedThemeVariant = want;

                    // 光切变体不够：FluentAvalonia 的设置卡片（SettingsExpander 那一层层）是
                    // 启动时按当时的主题变体解析好、随后就冻住的，只改变体不会让它们重算 ——
                    // 结果就是深底上出现「浅灰卡片 + 浅色正文」，白字压浅底。
                    // 往资源里塞一个换过值的无关键，会触发一次 ResourceChanged，
                    // 那一批画刷就按新变体重新解析（实测：卡片底色由 #B3FFFFFF 变为深色档）。
                    // 必须排到下一轮：变体本身是异步传播的，同一帧里重算仍然会读到旧变体。
                    Avalonia.Threading.Dispatcher.UIThread.Post(NudgeThemeResources);
                }
            }
        }

        /// <summary>
        /// 两块卡片的底色（左课件库 / 右详情）。
        /// 2026-11-29：原来用 <c>{DynamicResource PanelCardBrush}</c>，在面板这个 ThemeVariantScope 里解析不到，
        /// 右卡直接透出背景照片，文字压在图上很难看。改成代码按当前主题直接给色，稳定可预期。
        /// </summary>
        private void ApplyCardBrushes()
        {
        try
        {
            var dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
            var brush = new SolidColorBrush(dark
                ? Color.FromArgb(0xF2, 0x1E, 0x1E, 0x1E)
                : Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF));
            if (DeckCard is not null) DeckCard.Background = brush;
            if (DetailCard is not null) DetailCard.Background = brush;
        }
        catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
        }


        /// <summary>
        /// 强迫一次资源重解析，让跟随主题的资源画刷按当前变体重算。
        /// 只是换一个无关键的值，不参与任何绑定，出错也无所谓。
        /// </summary>
        void NudgeThemeResources()
        {
            try
            {
                Resources["PanelColorThemeNudge"] = Guid.NewGuid().ToString("N");
            }
            catch
            {
                // 资源字典不可写时就算了，退化成「卡片跟随宿主主题」的老行为。
            }
        }

        void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e == null || e.PropertyName != nameof(SyncSettings.PanelBackgroundColor)) return;

            // 配置也可能是宿主在别的线程载入的：碰窗口属性必须先回到 UI 线程。
            if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    try { ApplyPanelBackground(); } catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
                });
                return;
            }

            try
            {
                ApplyPanelBackground();
            }
            catch (Exception ex)
            {
                Log("panel background failed: " + ex.Message);
            }
        }

        void OnAttached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
        {
            try
            {
                closed = false;
                ApplyPanelBackground();
                if (!hooked)
                {
                    settings.PropertyChanged += OnSettingsChanged;
                    SearchBox.TextChanged += OnSearchChanged;
                    Tabs.SelectionChanged += OnTabSelectionChanged;
                    hooked = true;
                }
                // 进页面时读一次台账（构造时不读，老师还在拖卡片时别做多余的事）。
                Reload();
                RefreshTimetable();
                StartLiveRefresh();
                SearchBox.Focus();
                Log("attached");
            }
            catch (Exception ex) { Log("panel attach failed: " + ex.Message); }
        }

        /// <summary>
        /// 台账在放映中是每秒都可能追加一条的，而面板是老师盯着看的窗口，不能停在打开那一刻。
        /// 两秒补一次、只在「课件库」页签并且窗口可见时跑，要不要真的刷新由 <see cref="RefreshLive"/> 判断。
        /// </summary>
        void StartLiveRefresh()
        {
            try
            {
                if (liveTimer == null)
                {
                    liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    liveTimer.Tick += OnLiveTick;
                }
                liveTimer.Start();
            }
            catch (Exception ex) { Log("live timer start failed: " + ex.Message); }
        }

        void OnLiveTick(object? sender, EventArgs e)
        {
            // 定时器回调里抛异常就是未观察的 UI 线程异常，会带崩宿主。
            try { RefreshLive(); }
            catch (Exception ex) { Log("live refresh failed: " + ex.Message); }
        }

        /// <summary>
        /// 增量刷新：记录数没变就什么都不做。多出新课件时整栏重排（Rebuild 会保住选中项），
        /// 只是同一份课件又记了一节时只更新右侧详情和状态条 —— 不动左栏，老师的滚动位置和选中项都不跳。
        /// </summary>
        internal void RefreshLive()
        {
            if (!IsVisible) return;
            if (Tabs.SelectedIndex != 0) return;   // 设置页/关于页不需要跟着台账重排

            int records = RecordCount();
            int files = FileCount();
            if (records == liveRecords && files == liveFiles) return;

            bool filesChanged = files != liveFiles;
            liveRecords = records;
            liveFiles = files;

            if (filesChanged)
            {
                Reload();
                return;
            }

            RefreshSelectedDetail();
            UpdateStatus(shownCount);
            UpdateAbout();
        }

        /// <summary>
        /// 右侧详情的增量刷新：同一份课件又记了一节，“上次停在第 N 页”要跟着变。
        /// 历史列表只在内容真的变了才重新赋值，免得把老师的滚动位置顶回顶部。
        /// </summary>
        void RefreshSelectedDetail()
        {
            if (selectedRow == null) return;
            var item = selectedRow.Item;
            var history = PanelData.History(ledger, item, PanelData.MaxHistoryRows);
            int page = history.Count > 0 ? history[0].Slide : 0;

            selectedPage = page;
            DetailPage.Text = PanelData.PageText(selectedPage);
            DetailTotal.Text = PanelData.TotalText(PanelData.TotalSlides(ledger, item));
            DetailLast.Text = PanelData.LastText(selectedPage);
            JumpButton.IsEnabled = true;   // 选中即允许点，页码缺失由 RequestJump 给提示，不靠置灰装死

            var old = HistoryList.ItemsSource as List<PanelHistoryRow>;
            bool same = old != null && old.Count == history.Count;
            for (int i = 0; same && i < history.Count; i++)
            {
                same = string.Equals(old![i].TimeText, history[i].TimeText, StringComparison.Ordinal)
                    && string.Equals(old[i].PageText, history[i].PageText, StringComparison.Ordinal)
                    && string.Equals(old[i].DurationText, history[i].DurationText, StringComparison.Ordinal);
            }
            if (same) return;

            HistoryList.ItemsSource = history;
            HistoryEmpty.IsVisible = history.Count == 0;
        }

        /// <summary>
        /// 离开页面时把挂出去的回调全摘掉：定时器不停的话，隐藏的面板会一直每两秒跑一次。
        /// 重新进页面时 OnAttached 会再挂上。
        /// </summary>
        void OnDetached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
        {
            try
            {
                closed = true;
                if (liveTimer != null)
                {
                    liveTimer.Stop();
                    liveTimer.Tick -= OnLiveTick;
                    liveTimer = null;
                }
                if (hooked)
                {
                    settings.PropertyChanged -= OnSettingsChanged;
                    SearchBox.TextChanged -= OnSearchChanged;
                    Tabs.SelectionChanged -= OnTabSelectionChanged;
                    hooked = false;
                }
            }
            catch (Exception ex) { Log("panel detach failed: " + ex.Message); }
        }

        /// <summary>切页签：不重新读台账；进设置页时重新对一遍课表科目和外观摘要。</summary>
        void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (Tabs.SelectedIndex == 1)
            {
                RefreshSubjectsSafe();
                try { Appearance.Refresh(); } catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
                // 进设置页时再对一次底色：官方设置页那边改完，这个窗口可能还没收到事件
                // （比如面板开着、老师在另一个窗口改完回来）。
                ApplyPanelBackground();
                RefreshApiStatus();
                return;
            }

            if (Tabs.SelectedIndex == 2)
            {
                RefreshTimetable();
                return;
            }

            // 关于页那句“共 N 条记录”是构造时算出来的，切过来的时候台账可能又记了几节。
            if (Tabs.SelectedIndex == 3) UpdateAbout();
        }

        /// <summary>重新从内存台账生成左栏和状态条。刷新按钮、打开窗口、测试都走这里。</summary>
        public void Reload()
        {
            if (loading) return;
            loading = true;
            try
            {
                CardState? st = null;
                try { st = stateProvider != null ? stateProvider() : null; } catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
                string key = "";
                if (st != null && st.Files != null)
                {
                    for (int i = 0; i < st.Files.Count; i++)
                    {
                        var f = st.Files[i];
                        if (f != null && f.IsCurrent) { key = f.Key; break; }
                    }
                }

                // maxHistory = 1：左栏只需要“第 N 页 · 3 小时前”，完整历史由 PanelData.History 现读。
                currentKey = key;
                allFiles = CardFileList.Build(ledger, currentKey, 500, 1);
                Rebuild();
                UpdateAbout();
                // 刷新入口也刷一次底色：配置文件被外部改过（导入配置、宿主重载设置）时，
                // PropertyChanged 未必走到这里，刷新一下正好兜住。
                ApplyPanelBackground();
            }
            catch (Exception ex)
            {
                Log("reload failed: " + ex.Message);
            }
            finally
            {
                loading = false;
            }
        }

        /// <summary>按搜索框内容过滤 + 分组，重建左栏；尽量保持原来选中的那一行。</summary>
        void Rebuild()
        {
            string? keepKey = selectedRow?.Item.Key ?? null;
            var filtered = PanelData.Search(allFiles, SearchBox.Text);
            var grouped = PanelData.Group(filtered);

            groups.Clear();
            PanelRow? restore = null;
            foreach (var g in grouped)
            {
                var rows = new List<PanelRow>();
                foreach (var f in g.Items)
                {
                    var row = new PanelRow(f, g.Subject, string.Equals(f.Key, currentKey, StringComparison.OrdinalIgnoreCase));
                    rows.Add(row);
                    if (keepKey != null && string.Equals(f.Key, keepKey, StringComparison.Ordinal)) restore = row;
                }
                groups.Add(new PanelGroup(g.Subject, rows));
            }

            if (restore != null) Select(restore);
            else if (selectedRow != null) ClearSelection();

            // 首次打开 / 搜索后原选中项不在结果里：自动选第一份，右侧不至于一片空白。
            if (selectedRow == null && groups.Count > 0 && groups[0].Rows.Count > 0)
                Select(groups[0].Rows[0]);

            UpdateEmptyState(filtered.Count);
            shownCount = filtered.Count;
            UpdateStatus(shownCount);

            // 增量刷新的基准：这次重建看到的就是“当前已知”的台账规模。
            liveRecords = RecordCount();
            liveFiles = FileCount();
        }

        void UpdateEmptyState(int filteredCount)
        {
            if (selectedRow != null)
            {
                DetailPanel.IsVisible = true;
                EmptyPanel.IsVisible = false;
                return;
            }
            DetailPanel.IsVisible = false;
            EmptyPanel.IsVisible = true;
            EmptyTitle.Text = filteredCount == 0 && allFiles.Count > 0
                ? "没有匹配的课件"
                : "从左侧选一份课件";
        }

        void Select(PanelRow row)
        {
            if (selectedRow != null) selectedRow.IsSelected = false;
            selectedRow = row;
            row.IsSelected = true;

            var item = row.Item;
            var history = PanelData.History(ledger, item, PanelData.MaxHistoryRows);
            selectedPage = history.Count > 0 ? history[0].Slide : 0;

            DetailName.Text = item.DisplayName;
            DetailMeta.Text = string.IsNullOrEmpty(item.FolderHint)
                ? row.Subject
                : row.Subject + " · " + item.FolderHint;
            DetailPage.Text = PanelData.PageText(selectedPage);
            DetailTotal.Text = PanelData.TotalText(PanelData.TotalSlides(ledger, item));
            DetailLast.Text = PanelData.LastText(selectedPage);
            HistoryList.ItemsSource = history;
            HistoryEmpty.IsVisible = history.Count == 0;
            // 两个按钮一律可点：能不能跳、文件夹在不在，由点击后的提示说清楚。
            // 以前这里按 selectedPage / item.Folder 置灰，老师点到灰按钮什么反应都没有，
            // 和“按钮坏了”一模一样（2026-10-31 真机反馈）。
            JumpButton.IsEnabled = true;
            OpenFolderButton.IsEnabled = true;
            DetailPanel.IsVisible = true;
            EmptyPanel.IsVisible = false;
        }

        void ClearSelection()
        {
            if (selectedRow != null) selectedRow.IsSelected = false;
            selectedRow = null;
            selectedPage = 0;
            HistoryList.ItemsSource = null;
            HistoryEmpty.IsVisible = false;
            JumpButton.IsEnabled = false;
            OpenFolderButton.IsEnabled = false;
        }

        void UpdateStatus(int shown)
        {
            StatusText.Text = PanelData.StatusLine(ledger.Root, RecordCount())
                + " · 当前列出 " + shown.ToString(CultureInfo.InvariantCulture) + " 份";

            // 记录数会随刷新变化，按钮的可用态跟着状态条一起更新，不另找时机。
            UpdateExportState();
        }

        /// <summary>台账里的记录总条数（关于页和状态条共用）。</summary>
        int RecordCount()
        {
            int records = 0;
            if (ledger.ByFile != null)
            {
                foreach (var kv in ledger.ByFile)
                {
                    if (kv.Value != null) records += kv.Value.Count;
                }
            }
            return records;
        }

        /// <summary>台账里有几份课件（按文件键算，和左栏的“份”是同一个口径）。</summary>
        int FileCount()
        {
            try
            {
                var byFile = ledger.ByFile;
                return byFile == null ? 0 : byFile.Count;
            }
            catch { return 0; }
        }


        void OnSearchChanged(object? sender, TextChangedEventArgs e)
        {
            if (loading) return;
            // 搜索是纯内存过滤：输入一个字就重排一次，不重新读台账。
            Rebuild();
        }


        void Log(string message)
        {
            try { settings.LogSink?.Invoke("panel: " + message); } catch (Exception __ex) { AppLog.Catch("ui", "课件续页控制面板", __ex, LogLevel.Debug); }
        }
    }

}
