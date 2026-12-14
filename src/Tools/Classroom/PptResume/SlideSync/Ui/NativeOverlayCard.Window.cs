using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    // 从 NativeOverlayCard.cs 抽出的窗口过程 + GDI 绘制 + interop（2026-12-11）。
    //
    // 为什么这三块一起搬：GdiCanvas/Color32/Rect32 这些嵌套类型依赖同一组 P/Invoke
    // 声明（CreateFontW/SelectObject/FillRect…），而 interop 又只被绘制代码用。
    // 单独把 GDI 类抽出去会让几十个 DllImport 断链 —— 实测过一次，124 个编译错误。
    // 用 partial 保留在同一个类里，声明与调用点都在，零风险。
    //
    // ⚠️ 本文件里的 WndProc 有两条硬约束（写在类注释里，这里再提醒一次）：
    //    ① WS_EX_NOACTIVATE 窗口必须处理 WM_MOUSEACTIVATE 并返回 MA_NOACTIVATE(3)，
    //       返回 4（不存在的值）会让窗口进入未定义状态：点击被吞一半、WM_TIMER 停发。
    //    ② WS_EX_NOACTIVATE 窗口收不到 WM_TIMER，自动隐藏倒计时必须靠后台线程
    //       PostMessage(WM_APP_HIDE) 唤醒 —— 别改成 SetTimer。
    public sealed partial class NativeOverlayCard
    {
        // ---- window procedure -------------------------------------------------

        IntPtr WindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                switch (msg)
                {
                    case WM_MOUSEACTIVATE:
                        lastActivity = DateTime.UtcNow;
                        return (IntPtr)MA_NOACTIVATE;   // deliver the click, never take focus

                    case WM_SETCURSOR:
                        SetCursor(LoadCursor(IntPtr.Zero, IDC_HAND));
                        return (IntPtr)1;

                    case WM_DPICHANGED:
                        // Dragged to (or started on) a monitor with a different scale factor:
                        // recompute the card's metrics and re-hang it on that monitor's edge.
                        dpi = (int)(wParam.ToInt64() & 0xFFFF);
                        ApplyWorkArea(WorkingArea());
                        // ApplyLook 会按新 DPI 重算宽度、内容高度和窗口 region；原来这里只调
                        // ApplyMetrics，圆角区域会停留在旧尺寸上。
                        ApplyLook();
                        Place();
                        InvalidateRect(hWnd, IntPtr.Zero, false);
                        return IntPtr.Zero;

                    case WM_DISPLAYCHANGE:
                        // 2026-10-24 审出的真 bug：教室里插拔投影仪是最常见的动作，换分辨率（比如
                        // 1920x1080 → 1024x768 镜像）时 Windows 只会广播 WM_DISPLAYCHANGE，
                        // dpi 没变就不会有 WM_DPICHANGED。原来这里没人处理：screenRight 还是旧值，
                        // 卡片按"贴右 = screenRight - cardWidth"算出来直接落在新屏幕外面（x=1684），
                        // 老师那边表现就是"插上投影仪卡片不见了"。
                        ApplyWorkArea(WorkingArea());
                        ApplyLook();
                        Place();
                        InvalidateRect(hWnd, IntPtr.Zero, false);
                        return IntPtr.Zero;

                    case WM_SETTINGCHANGE:
                        // 任务栏自动隐藏、任务栏换边、显示缩放设置变化都会走这条广播。工作区没变就
                        // 什么都不做 —— 这条消息发得很勤，每次 SetWindowPos 会让卡片闪一下。
                        {
                            Rect32 wa = WorkingArea();
                            if (wa.L != screenLeft || wa.T != screenTop ||
                                wa.Right != screenRight || wa.B != screenTop + screenHeight)
                            {
                                ApplyWorkArea(wa);
                                ApplyLook();
                                Place();
                                InvalidateRect(hWnd, IntPtr.Zero, false);
                            }
                            return IntPtr.Zero;
                        }

                    case WM_PAINT:
                        Paint(hWnd);
                        return IntPtr.Zero;

                    case WM_ERASEBKGND:
                        return (IntPtr)1;

                    // 一次物理点击会同时送来 DOWN 和 UP：早期两个都触发动作，
                    // 结果“点一下”等于“展开并立刻跳页 / 跳两次”，看起来就是点什么都没反应。
                    case WM_LBUTTONDOWN:
                        lastActivity = DateTime.UtcNow;
                        RestartHideTimer();
                        BeginDrag(hWnd);
                        return IntPtr.Zero;

                    // 按住拖动。鼠标可能已经跑到窗口外面，所以按下时 SetCapture，
                    // 后续的 MOUSEMOVE / BUTTONUP 才会继续送到这个窗口。
                    case WM_MOUSEMOVE:
                        if (dragArmed)
                        {
                            POINT p;
                            if (GetCursorPos(out p))
                            {
                                int dx = p.X - dragStartCursor.X, dy = p.Y - dragStartCursor.Y;
                                if (!dragging && (Math.Abs(dx) > Scaled(4) || Math.Abs(dy) > Scaled(4))) dragging = true;
                                if (dragging)
                                {
                                    lastActivity = DateTime.UtcNow;
                                    SetWindowPos(hWnd, HWND_TOPMOST, dragStartRect.Left + dx, dragStartRect.Top + dy,
                                        cardWidth, cardHeight, SWP_NOACTIVATE);
                                }
                            }
                        }
                        return IntPtr.Zero;

                    case WM_LBUTTONUP:
                    {
                        // 2026-10-24 审出的真 bug：原来先 ReleaseCapture() 再判 dragging。
                        // ReleaseCapture 会同步送回一条 WM_CAPTURECHANGED，那条消息里会把
                        // dragArmed/dragging 清掉（见下面的分支）；顺序反了，拖动就永远判不出来，
                        // 松手那一下会被当成点击，把放映跳走。所以先把"这一下算什么"记下来再放开捕获。
                        bool wasArmed = dragArmed;
                        bool wasDrag = dragArmed && dragging;
                        dragArmed = false;
                        dragging = false;
                        ReleaseCapture();
                        if (wasDrag)
                        {
                            DropCard();
                            return IntPtr.Zero;   // 拖完这一下不当点击，免得顺手把放映跳走
                        }
                        if (wasArmed)
                        {
                            OnClick((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                        }
                        return IntPtr.Zero;
                    }

                    case WM_CAPTURECHANGED:
                        // 捕获被别的窗口抢走（宿主弹窗、Alt+Tab、放映窗口抢前台……）时，
                        // 后面那条 WM_LBUTTONUP 就永远不会来了。以前这里没人处理：dragArmed 卡在
                        // true，ApplyPending 里"拖动中无论如何不许隐藏"那条判断（1465 行）就一直成立
                        // —— 课件关了卡片还赖在屏幕上，而且之后每次点击都被当成拖动、跳页再也点不动。
                        // 拖到一半被抢，就把此刻的位置当成一次正常落点提交（DropCard 会记住位置）。
                        if (!quit && (dragArmed || dragging))
                        {
                            bool wasDrag2 = dragging;
                            dragArmed = false;
                            dragging = false;
                            if (wasDrag2) DropCard();
                        }
                        return IntPtr.Zero;

                    case WM_APP_APPLY:
                        ApplyPending();
                        return IntPtr.Zero;

                    case WM_APP_HIDE:
                        DoCollapse();
                        return IntPtr.Zero;

                    case WM_CLOSE:
                        DestroyWindow(hWnd);
                        return IntPtr.Zero;

                    case WM_DESTROY:
                        if (hWnd == pumpHwnd || hWnd == hwnd) { quit = true; PostQuitMessage(0); }
                        return IntPtr.Zero;
                }

                if (taskbarCreated != 0 && msg == (int)taskbarCreated)
                {
                    SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    return IntPtr.Zero;
                }
            }
            catch { }
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        void ApplyPending()
        {
            applyCount++;
            CardState st;
            lock (gate) { st = pending; }
            // 2026-10-24 审出：引擎第一次推状态之前 pending 就是 null（Run 里刚建好窗口就会
            // 调一次 ApplyPending），原来这里直接 st.DeckOpen 抛 NRE，被窗口过程/Run 的
            // catch 吞掉，只剩 lastError 一行字。没有状态就当没这回事，等 Apply() 再来。
            if (st == null) return;
            // 只有"有课件"（正在放映，或者打开着某份课件）时卡片才该出现。待命期间（比如上课前
            // 1 分钟）还没有课件，屏幕上必须干干净净；设置页的"预览"给 20 秒豁免。
            // 功能7（2026-10-24）：课前预备态也属于"该露面"——它没有课件，但正是要提示老师
            // 打开哪份、从第几页接着讲。所以把 ReadyOnly 并进来，而不是让服务端去伪造 DeckOpen。
            bool hasDeck = st.DeckOpen || st.ReadyOnly;
            // 这一轮收到的"课件是不是开着"，和上一轮比出来的上升沿要在下面用，所以先记下来。
            // 必须用 st.DeckOpen 本身的边沿，不能用 hasDeck：hasDeck 有 8 秒防抖闩锁，
            // 会把这个"关→开"的瞬间糊掉（A 关掉后 8 秒内打开 B，hasDeck 一直是 true）。
            bool deckOpenNow = st.DeckOpen;
            bool deckJustOpened = deckOpenNow && !deckWasOpen;
            deckWasOpen = deckOpenNow;
            // 预备态和面板不共存：面板是上一份课件留下的临时菜单，课前预备时不该还停在列表上。
            if (st.ReadyOnly && (filePanel || historyPanel || sameNamePanel)) ResetPanels();
            // 2026-10-23 用户报：「显示出来后，正在识别课件时拖动悬浮窗会直接隐藏」。识别那一两秒
            // 里 DeckOpen 会抖（COM 还没回话、标题兜底还没命中），卡片就跟着闪没了。认出过一次
            // 之后保持 8 秒，抖动不算"课件没了"。
            if (hasDeck)
            {
                deckLatchUntil = DateTime.UtcNow.AddSeconds(8);
            }
            else if (DateTime.UtcNow < deckLatchUntil)
            {
                hasDeck = true;
            }
            bool preview = DateTime.UtcNow < previewUntil;
            // 自动化「隐藏悬浮卡片」只收卡片，不拆引擎：suppressShow 为真时即便课件还开着也不显示。
            // 以前这条走的是 Disarm，卡片一收整节课都不再记台账，属于把"收起"当成了"停用"。
            if (deckJustOpened) suppressShow = false;
            bool shouldShow = (hasDeck || preview) && !suppressShow;
            // 拖动过程中无论如何不能把自己藏掉——否则一松手就找不着了。
            if (dragging || dragArmed)
            {
                shouldShow = true;
            }
            // 课件关了、预览到点了：面板不能继续留在屏幕上。
            if (!shouldShow) ResetPanels();
            // 单文件历史面板的数据源被清空时也收起来；文件夹进来的面板二看的是快照，
            // 台账后来被清空也不该把老师正在翻的那一页抽走。
            else if (historyPanel && !historyBackToFiles && HistoryTotal(st) == 0) historyPanel = false;
            // 台账或科目变了之后，旧的筛选/页码可能已经越界（那门课被清掉、新记录换了科目）。
            // 必须在算高度之前夹回有效范围：夹晚了，高度按不存在的页算，面板就会空一大截。
            if (filePanel) ClampFileView(st);
            // 功能9：正在问「哪一份？」的那一行如果变了（另一份被删掉、已经不用问了），
            // 就把面板收回到课件库 —— 否则老师会盯着一张没有候选的空面板，只有一个「返回」。
            else if (sameNamePanel && SameNameTarget(st) == null)
            {
                sameNamePanel = false;
                sameNameFile = null;
                filePanel = true;
            }

            appliedHash = st.Hash();
            ApplyLook();
            // 外观可能刚刚变过（换边、改垂直位置、改缩放），所以每次都要重新摆一遍。
            Place();

            if (shouldShow != shown)
            {
                shown = shouldShow;
                ShowWindow(hwnd, shouldShow ? SW_SHOWNOACTIVATE : SW_HIDE);
                var log = Log;
                if (log != null)
                {
                    try { log("show=" + shouldShow + " deck=" + hasDeck + " preview=" + preview + " file=" + st.FileName); }
                    catch { }
                }
            }
            if (!shouldShow)
            {
                // 屏幕上已经什么都没有了（课件关了、或者预览 20 秒到点了），下一轮出现要重新
                // 弹小窗。不在这里清掉的话，"先在设置页点过预览"会让之后打开课件只显示把手。
                expandedForDeck = false;
                return;
            }

            // 打开课件就把小窗弹出来（用户 2026-10-13 要求："打开课件 → 先弹小窗，15 秒后
            // 自己贴边收回"）。每份课件只自动弹这一次：老师手动点了收回箭头之后，
            // 不能因为他动一下鼠标又弹回来，那样比不弹还烦。
            // 设置页的"预览"也算一轮：老师改完颜色/大小，得看到整张卡片，不是光一个把手。
            if (autoShow && (st.Showing || hasDeck || preview))
            {
                // 2026-10-16 用户报的 bug（第 4 条）：放映中每翻一页引擎都会重推状态（哈希变了），
                // 原来这里在 st.Showing 时无条件 DoExpand()，老师刚点收起箭头，下一页又自己弹开。
                // 现在一份课件只自动弹一次（expandedForDeck），之后翻页只改数字，不再动展开状态。
                // 2026-10-23（用户第 2 条）：换课件时把"这一轮已经弹过"的记号复位，于是新课件
                // 会再弹一次；同一份课件里翻页仍然不受影响（记号还是 true）。
                string deckKey = st.FileName.Length > 0 ? (st.FileName + "|" + st.SlideCount) : "";
                if (deckKey.Length > 0)
                {
                    bool switchedDeck = lastDeckKey.Length > 0 && !string.Equals(deckKey, lastDeckKey, StringComparison.Ordinal);
                    lastDeckKey = deckKey;
                    if (switchedDeck) expandedForDeck = false;
                }
                // 同名的另一份（或者同一份被关掉又打开）文件名和页数都一样，上面判不出来，
                // 这里补一条"课件从关到开"的上升沿。老师手动点过收回箭头之后，
                // 只要这份课件还开着，deckJustOpened 就一直是 false，不会又弹回来。
                if (deckJustOpened) expandedForDeck = false;

                if (!expandedForDeck)
                {
                    expandedForDeck = true;
                    DoExpand();
                }
            }
            else if (!hasDeck)
            {
                expandedForDeck = false;   // 课件关掉了，下次打开是新的一轮
                lastDeckKey = "";          // 同一份课件重新打开也算新的一轮，要再弹一次
            }
            // A slideshow window is topmost, and so are apps like the browser a teacher left open.
            // Being topmost is not enough -- the card has to be re-raised into the front of that
            // band every time it changes, or the show (or that browser) ends up covering it.
            if (expanded)
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            // 展开 ⇄ 收起的透明度不一样（见 ApplyAlpha），而 ApplyAlpha 以前只在初始化时算过一次，
            // 所以药丸一直沿用展开时那档亮度——2026-10-23 用户报「缩成药丸时还是这个亮度」就是这个。
            ApplyAlpha();
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        void BeginDrag(IntPtr hWnd)
        {
            try
            {
                dragArmed = true;
                dragging = false;
                if (!GetCursorPos(out dragStartCursor) || !GetWindowRect(hWnd, out dragStartRect))
                {
                    dragArmed = false;
                    return;
                }
                SetCapture(hWnd);
            }
            catch { dragArmed = false; }
        }

        /// <summary>
        /// 松手落地：按卡片中心落在屏幕哪半边决定贴左还是贴右，竖直位置换算成百分比。
        /// 位置只保存这两个值（贴边 + 百分比），和设置页里那两个设置完全一致 ——
        /// “拖动”和“改设置”不会各存一套互相打架，卡片也只认这两个值来摆位。
        /// </summary>
        void DropCard()
        {
            try
            {
                RECT r;
                if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out r)) return;
                int cx = (r.Left + r.Right) / 2;
                bool onRight = cx >= (screenLeft + screenRight) / 2;
                int winH = r.Bottom - r.Top;
                int span = screenHeight - winH;
                int pct = span > 0 ? (int)Math.Round((r.Top - screenTop) * 100.0 / span) : 50;
                if (pct < 0) pct = 0;
                if (pct > 100) pct = 100;

                // 先就地生效，别等宿主回推外观（那一趟要跨线程，卡片会先闪回旧位置）。
                look.OnRight = onRight;
                look.VerticalPercent = pct;
                Place();
                ApplyWindowRegion();
                InvalidateRect(hwnd, IntPtr.Zero, false);
                lastActivity = DateTime.UtcNow;
                RestartHideTimer();

                var handler = PositionChanged;
                if (handler != null) handler(onRight, pct);
            }
            catch { }
        }

        void OnClick(int x, int y)
        {
            lastActivity = DateTime.UtcNow;
            RestartHideTimer();
            if (!expanded) { DoExpand(); return; }
            // 收回箭头比跳页优先：它就画在卡片里，点错了把放映跳走是事故。
            if (Inside(collapseHit, x, y)) { DoCollapse(); return; }

            // 控制面板齿轮：不管卡片正开着哪个面板都要能点，所以排在 filePanel/historyPanel
            // 两个分支之前（那两个分支末尾都会 return，放进里面就会被吞掉）。
            if (panelHit.R > panelHit.L && Inside(panelHit, x, y))
            {
                var panelEvent = PanelRequested;
                if (panelEvent != null) panelEvent();
                return;
            }

            // 课前预备态（2026-10-24 功能7/8）：整张卡都是「打开并接着讲」——按钮画得再大也只有
            // 32px 高，课前那两分钟老师是瞄一眼就点，不该让他对准按钮。齿轮和竖带在上面已经判过，
            // 所以这里不会把控制面板/收起抢掉。也不受 ClickToJump 开关限制：这不是"跳页"，
            // 而是打开老师自己的课件（外部文件关联，见服务里的 OpenDeckRequested 处理）。
            CardState readyState;
            lock (gate) { readyState = pending; }
            if (readyState != null && readyState.ReadyOnly)
            {
                if (readyState.ReadyFile.Length > 0 && readyState.ReadySlide > 0)
                {
                    var open = OpenDeckRequested;
                    if (open != null) open(readyState.ReadyFile, readyState.ReadySlide);
                }
                return;
            }

            // 面板三「哪一份？」（功能9）：点某一行 = 用那一份自己的路径 + 页码跳过去。
            // 和面板二一样是老师自己点开的显式菜单，不受 ClickToJump / showingCard 限制。
            // 整卡跳页的判定在最后，这里每一条都 return，所以面板开着时点空白处不会跳页。
            if (sameNamePanel)
            {
                CardState ss;
                lock (gate) { ss = pending; }
                CardFileItem? target = SameNameTarget(ss);
                for (int i = 0; i < CardFileList.MaxSameName && target != null && i < target.SameName.Count; i++)
                {
                    string? path = sameNameRowPaths[i];
                    int slide = sameNameRowSlides[i];
                    if (path == null || slide <= 0 || !Inside(sameNameRowHits[i], x, y)) continue;
                    // 先收面板再发事件：服务层处理完会推新状态回来。顺序反了，会出现
                    // 「面板还开着、卡片正文已经换了」的一帧。
                    sameNamePanel = false;
                    sameNameFile = null;
                    filePanel = false;
                    selectedFile = null;
                    historyBackToFiles = false;
                    Relayout();
                    var jumpSame = HistoryJumpRequested;
                    if (jumpSame != null) jumpSame(path, slide);
                    return;
                }
                if (Inside(backHit, x, y)) { CloseSameNamePanel(); return; }
                return;   // 面板里点空白处：不跳页，也不替老师把面板收掉
            }

            // 文件夹面板（面板一）：筛选条 > 课件行 > 翻页 > 返回。
            // 顺序就是从上到下的显示顺序：上面的行先判，点歪到别的行上时按离得近的那个来。
            if (filePanel)
            {
                CardState fs;
                lock (gate) { fs = pending; }
                FilePageGroups(fs);   // 先把页码夹到当前数据上，命中矩形才和画出来的行对得上
                for (int i = 0; i < MaxFilterChips; i++)
                {
                    string? key = filterKeys[i];
                    if (key == null || !Inside(filterHits[i], x, y)) continue;
                    if (!string.Equals(key, fileFilter, StringComparison.Ordinal))
                    {
                        fileFilter = key;
                        filePage = 0;   // 换筛选就必须回第一页，否则可能停在对方没有的页码上
                        lastActivity = DateTime.UtcNow;
                        RestartHideTimer();
                        Relayout();
                    }
                    return;
                }
                for (int i = 0; i < MaxFileRows; i++)
                {
                    string? key = fileRowKeys[i];
                    if (key == null || !Inside(fileRowHits[i], x, y)) continue;
                    // 功能9：这一行背后有几份内容可能不同的同名文件 —— 先问「哪一份？」，
                    // 不替老师挑（ChooseJumpPath 挑的那份未必是他要的，猜错就是讲错页）。
                    var same = FileByKey(fs, key);
                    if (same != null && same.SameName != null && same.SameName.Count > 1)
                    {
                        OpenSameNamePanel(same);
                        return;
                    }
                    OpenFileHistory(fs, key);
                    return;
                }
                if (pagePrevHit.R > pagePrevHit.L && Inside(pagePrevHit, x, y)) { TurnFilePage(fs, -1); return; }
                if (pageNextHit.R > pageNextHit.L && Inside(pageNextHit, x, y)) { TurnFilePage(fs, +1); return; }
                if (Inside(backHit, x, y)) { CloseFilePanel(); return; }
                return;   // 面板里点空白处：不替老师把面板收掉
            }

            // 历史面板：点某条记录就跳到那一页，点“返回”回上一层。这是老师自己点开的
            // 显式菜单，所以不受 ClickToJump / showingCard 的限制（那两条是防误触整卡跳页的）。
            if (historyPanel)
            {
                CardState hs;
                lock (gate) { hs = pending; }
                var items = HistoryItems(hs);
                for (int i = 0; i < MaxHistoryRows; i++)
                {
                    int slide = historyRowSlides[i];
                    if (slide <= 0 || !Inside(historyRowHits[i], x, y)) continue;
                    // 面板二里每条记录自己就带着文件路径（可能和当前课件不是同一份），
                    // 跳页必须按“这条记录的文件 + 页码”发，不能只发页码。
                    string filePath = items != null && i < items.Count ? items[i].FilePath : "";
                    CloseHistoryPanel();
                    var jump = HistoryJumpRequested;
                    if (jump != null) jump(filePath ?? "", slide);
                    return;
                }
                if (Inside(backHit, x, y)) { CloseHistoryPanel(); return; }
                return;   // 面板里点空白处：不跳页，也不替老师把面板收掉
            }

            // 右下角文件夹图标：进“打开过的全部课件”。必须排在整卡跳页之前，
            // 否则放映中 showingCard=true，这个图标永远点不开。
            if (folderHit.R > folderHit.L && Inside(folderHit, x, y)) { OpenFilePanel(); return; }

            // 入口行要排在“整卡点击跳页”之前：放映中 showingCard=true，后面那段会把
            // 任何不在跳转行上的点击都拦掉，历史入口就永远点不开了。
            if (historyHit.R > historyHit.L && Inside(historyHit, x, y)) { OpenHistoryPanel(); return; }

            // 权限不一致时的「切换到课件窗口」：它不是跳页，不受 ClickToJump / 放映中只点跳转行的限制。
            if (switchHit.R > switchHit.L && Inside(switchHit, x, y))
            {
                var sw = SwitchToSuiteRequested;
                if (sw != null) sw();
                return;
            }

            if (!look.ClickToJump) return;
            // 正在放映时只有“上次停在第 N 页”那一行可点：老师随手点在卡片别处就把放映跳走，
            // 是比不响应更糟的事故。
            if (showingCard && !Inside(jumpHit, x, y)) return;
            var h = JumpRequested;
            if (h != null) h();
        }

        /// <summary>
        /// 右上角那个文件夹图标：实心黄色文件夹（2026-10-18 用户给了图样，要求“用这个样子”），
        /// 左上小 tab + 夹身，叠一层更亮的夹盖，全用 GDI 圆角矩形拼，不引图片资源。
        /// 尺寸从传入矩形算（约 24 逻辑像素），96/144 dpi 下形状一致，只是整体放大。
        /// </summary>
        void DrawFolderIcon(GdiCanvas g, Rect32 r, Color32 c)
        {
            int s = Math.Max(1, (r.B - r.T) / 12);   // 24px 时 s=2
            var body = Color32.FromArgb(255, 0xF7, 0xC3, 0x3F);   // 文件夹主色（暖黄）
            var lid = Color32.FromArgb(255, 0xFF, 0xDD, 0x7A);    // 夹盖更亮一点，做出层次
            var edge = Color32.FromArgb(255, 0xE0, 0xA5, 0x1E);   // 描边，深一档

            // 夹身：左上角被 tab 抬起，所以整块从 y+4s 开始，圆角 2s
            g.FillRounded(body, new Rect32(r.L + 2 * s, r.T + 4 * s, r.R - 2 * s, r.B - 2 * s), 2 * s, true, true);
            // tab：夹身左上那一小块
            g.FillRounded(body, new Rect32(r.L + 2 * s, r.T + 2 * s, r.L + 7 * s, r.T + 6 * s), s, true, true);
            // 夹盖：一条更亮的横带，压住 tab 与夹身的接缝
            g.FillRounded(lid, new Rect32(r.L + 3 * s, r.T + 5 * s, r.R - 3 * s, r.T + 7 * s), 0, false, false);
            // 描边：给图标一个轮廓，白底卡片上也不至于糊成一团
            g.StrokeRounded(edge, new Rect32(r.L + 2 * s, r.T + 4 * s, r.R - 2 * s, r.B - 2 * s), 2 * s, true, true);
        }

        /// <summary>
        /// 右上角齿轮（控制面板入口）。GDI 没有多边形/椭圆，用圆角矩形拼：
        /// 8 个齿（上下左右 + 四个斜向）+ 一个实心圆做轮盘，最后用背景色在中间“挖”一个孔。
        /// 尺寸全部按传入矩形算，96/144 dpi 下同形等比，不引图片资源。
        /// </summary>
        void DrawGearIcon(GdiCanvas g, Rect32 r, Color32 c, Color32 bg)
        {
            int size = r.B - r.T;
            if (size < 12) return;
            int cx = (r.L + r.R) / 2, cy = (r.T + r.B) / 2;
            // 2026-10-24 出图复盘：轮盘 0.30、齿宽 0.17 时 24px 下齿太细、盘太小，整颗图标画出来像
            // 雪花（老师要的是"设置"，认不出来就白留这个入口）。盘加粗到 0.34、齿加宽到 0.22、
            // 孔缩到 0.11，齿根被盘盖住的部分更多，chunky 一点才读得出齿轮。
            int disc = Math.Max(3, (int)Math.Round(size * 0.34));    // 轮盘半径
            int hole = Math.Max(1, (int)Math.Round(size * 0.11));    // 中心孔
            int outer = Math.Max(disc + 2, (int)Math.Round(size * 0.47));
            int inner = Math.Max(2, (int)Math.Round(size * 0.29));
            int tw = Math.Max(2, (int)Math.Round(size * 0.22));      // 齿宽

            // 上下左右四个齿
            g.FillRounded(c, new Rect32(cx - tw / 2, cy - outer, cx + tw / 2, cy - inner), tw / 2, true, true);
            g.FillRounded(c, new Rect32(cx - tw / 2, cy + inner, cx + tw / 2, cy + outer), tw / 2, true, true);
            g.FillRounded(c, new Rect32(cx - outer, cy - tw / 2, cx - inner, cy + tw / 2), tw / 2, true, true);
            g.FillRounded(c, new Rect32(cx + inner, cy - tw / 2, cx + outer, cy + tw / 2), tw / 2, true, true);

            // 四个斜齿：沿 45° 方向，中心取内半径和外半径的中点
            int mid = (inner + outer) / 2;
            int d = (int)Math.Round(mid * 0.70710678);
            for (int sx = -1; sx <= 1; sx += 2)
            {
                for (int sy = -1; sy <= 1; sy += 2)
                {
                    int px = cx + sx * d, py = cy + sy * d;
                    g.FillRounded(c, new Rect32(px - tw / 2, py - tw / 2, px + tw / 2, py + tw / 2), tw / 2, true, true);
                }
            }

            // 轮盘盖住齿根，最后用背景色挖孔 —— 负空间画法，不需要描边就能看出是齿轮。
            g.FillRounded(c, new Rect32(cx - disc, cy - disc, cx + disc, cy + disc), disc, true, true);
            g.FillRounded(bg, new Rect32(cx - hole, cy - hole, cx + hole, cy + hole), hole, true, true);
        }

        static bool Inside(Rect32 r, int x, int y)
        {
            return x >= r.L && x < r.R && y >= r.T && y < r.B;
        }

        /// <summary>
        /// 把一行的命中区裁到"看得见的内容区"里（2026-10-24 审出的真 bug）。
        /// 行框画的时候左右各外扩 7px 免瞄准（<c>pad-Scaled(7)</c> / <c>w-pad+Scaled(7)</c>），
        /// 贴右时右边那一截 = <c>w-pad+7</c> 已经压到竖带上了（236-14+7=229 对竖带 218 起）：
        /// 老师点行尾那 11px，OnClick 最先判的是竖带 → 卡片直接收起，行根本没被点中。
        /// 齿轮的命中区往下也伸进第一行（GearHit.B=40 对首行 top=36），同样让开。
        /// 菜单行与竖带的裁法原本只在「哪一份？」面板里做，这里抽成一处给所有面板共用。
        /// </summary>
        Rect32 ClipHit(Rect32 row, Rect32 rail, Rect32 gearHit)
        {
            int t = row.T;
            int r = row.R;
            if (gearHit.B > t && gearHit.B < row.B) t = gearHit.B;
            // 竖带在右（贴右）时砍右端；贴左时竖带在最左边，行框本来不压它，这里一并兼容。
            if (rail.L > row.L && rail.L < r) r = rail.L;
            else if (rail.R > row.L && rail.R < row.R) r = rail.R;
            if (r < row.L) r = row.L;
            if (t > row.B) t = row.B;
            return new Rect32(row.L, t, r, row.B);
        }

        // ---- GDI painting -----------------------------------------------------

        /// <summary>
        /// 课前预备态正文（2026-10-24 功能7）。行高必须和 <see cref="ContentHeight96"/> 里
        /// ReadyOnly 那一段一一对应：正文 22×2 → 按钮间距 8 → 按钮 32，底部再留 12。
        /// 少算一行，按钮就会被窗口下边缘裁掉（96dpi 下窗口只有 128 高）。
        /// </summary>
        void DrawReady(GdiCanvas g, CardState st, int w, int pad, int padR, int inner, int y, int btnH,
                       Color32 accent, Color32 text, Color32 muted)
        {
            showingCard = false;          // 预备态还没在放映，不给"整卡跳页"的老逻辑留口子
            jumpHit = new Rect32(0, 0, 0, 0);
            switchHit = new Rect32(0, 0, 0, 0);
            int step = Scaled(22);

            // 「上次停在第 N 页」用正文色：这是老师扫一眼就要读到的数字。
            string pageLine = "上次停在第 " + st.ReadySlide.ToString(CultureInfo.InvariantCulture) + " 页";
            g.Text(g.Ellipsis(pageLine, g.FontSub2, inner), g.FontSub2, text,
                   new Rect32(pad, y, w - padR, y + step), Align.Left, false);
            y += step;

            // 「还有 M 页没讲」：只有页数已知时才画（SlideCount<=0 时服务端给 0）。
            // 用弱化色——它是补充信息，正文里最该被读到的是"停在第几页"。
            if (st.ReadyRemaining > 0)
            {
                string rest = "还有 " + st.ReadyRemaining.ToString(CultureInfo.InvariantCulture) + " 页没讲";
                g.Text(g.Ellipsis(rest, g.FontSub2, inner), g.FontSub2, muted,
                       new Rect32(pad, y, w - padR, y + step), Align.Left, false);
                y += step;
            }

            // 实心 accent 按钮，和正常卡片那颗「从第 N 页接着讲」同一套视觉；文案换成"打开"，
            // 因为这一步真的会拉起演示软件，不只是跳页。
            y += Scaled(BtnGapTop96);
            var btn = new Rect32(pad, y, w - padR, y + btnH);
            g.FillRounded(accent, btn, Scaled(8), true, true);
            g.Text("打开并接着讲", g.FontTitle, Color32.White, btn, Align.Center, true);
            readyOpenHit = btn;
        }

        void Paint(IntPtr hWnd)
        {
            PAINTSTRUCT ps;
            IntPtr hdc = BeginPaint(hWnd, out ps);
            if (hdc == IntPtr.Zero) return;
            try
            {
              try
              {
                RECT rc;
                GetClientRect(hWnd, out rc);
                int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
                if (w <= 0 || h <= 0) return;

                CardState st;
                string status;
                lock (gate) { st = pending; status = statusText; }
                // 2026-10-24：pending 只由 Apply 写，正常永远非空，但 ContentHeight96 早就按 null 兜底了，
                // 这里对齐一下。否则真有人把 null 传进来，异常会被下面的 catch 吞进 paintError，
                // 表现是「卡片只画了半张 / 一片空白」而不是一条错误——这种静默失败最难查。
                if (st == null) st = new CardState();

                IntPtr memDc = CreateCompatibleDC(hdc);
                IntPtr bmp = CreateCompatibleBitmap(hdc, w, h);
                IntPtr oldBmp = SelectObject(memDc, bmp);
                try
                {
                    using (var g = new GdiCanvas(memDc, w, h, dpi, look))
                    {
                        // 配色全部来自 ClassIsland 主题（见 CardAppearance），插件不另立一套色板。
                        var bg = Color32.FromArgb(255, (byte)look.BgR, (byte)look.BgG, (byte)look.BgB);
                        var accent = Color32.FromArgb(255, (byte)look.AccentR, (byte)look.AccentG, (byte)look.AccentB);
                        var text = Color32.FromArgb(255, (byte)look.TextR, (byte)look.TextG, (byte)look.TextB);
                        var muted = Color32.FromArgb(255, (byte)look.MutedR, (byte)look.MutedG, (byte)look.MutedB);
                        var hairline = Color32.Mix(bg, text, 0.12);
                        int radius = Scaled(look.Radius);
                        g.Clear(bg);

                        // 命中区每次重画都先清空：分页/历史一变，旧矩形不能继续可点。
                        readyOpenHit = new Rect32(0, 0, 0, 0);
                        historyHit = new Rect32(0, 0, 0, 0);
                        backHit = new Rect32(0, 0, 0, 0);
                        for (int i = 0; i < MaxHistoryRows; i++)
                        {
                            historyRowHits[i] = new Rect32(0, 0, 0, 0);
                            historyRowSlides[i] = 0;
                        }
                        folderHit = new Rect32(0, 0, 0, 0);
                        panelHit = new Rect32(0, 0, 0, 0);
                        for (int i = 0; i < MaxFileRows; i++) { fileRowHits[i] = new Rect32(0, 0, 0, 0); fileRowKeys[i] = null; }
                        for (int i = 0; i < MaxFilterChips; i++) { filterHits[i] = new Rect32(0, 0, 0, 0); filterKeys[i] = null; }
                        pagePrevHit = new Rect32(0, 0, 0, 0);
                        pageNextHit = new Rect32(0, 0, 0, 0);
                        // 2026-10-24 审：整张卡片的跳页区和竖带原来是各个分支自己赋的（收起分支赋
                        // 全窗、展开分支末尾赋竖带），只有"正常卡"分支会主动把 jumpHit 清成 0。
                        // 面板分支里万一以后加了提前 return，就会留着上一次的跳页区 —— 点到面板
                        // 空白处会把放映跳走。统一在这里先清，各分支再按需覆盖。
                        jumpHit = new Rect32(0, 0, 0, 0);
                        switchHit = new Rect32(0, 0, 0, 0);
                        collapseHit = new Rect32(0, 0, 0, 0);
                        for (int i = 0; i < CardFileList.MaxSameName; i++)
                        {
                            sameNameRowHits[i] = new Rect32(0, 0, 0, 0);
                            sameNameRowPaths[i] = null;
                            sameNameRowSlides[i] = 0;
                        }

                        if (!expanded)
                        {
                            // 收起态：一条竖着的药丸，落点和展开态那条左边缘竖带是同一条线。
                            // 老师原话「1：课件进度条现在缩成药丸也竖屏显示进度条」——所以药丸里
                            // 也有一条竖向进度：从下往上按 已讲页数/总页数 填 accent，剩余浅灰，
                            // 扫一眼就知道讲到哪了（和 ClassIsland 课程时间条一个意思，只是转了 90°）。
                            // 2026-10-24 追加：进度条下面加蓝字「已翻 N」，再下面一行红字「共 M」
                            // （老师原话「进度条下面加蓝字(此课件已翻ppt页数），下面再加一行红字(总共ppt页数)」）。
                            // 于是从上到下的顺序是：箭头 → 竖向进度条 → 蓝字 → 红字。
                            var pill = CollapsedPill();
                            jumpHit = new Rect32(0, 0, w, h);   // 收起时点标签任意处都是“展开”
                            collapseHit = new Rect32(0, 0, 0, 0);
                            showingCard = st != null && st.Showing;
                            // 药丸永远贴窗口左边：贴左时它压在屏幕左边缘（那条边保持直角），
                            // 贴右时它离屏边还有一截，整颗胶囊全圆角。
                            bool rl = look.OnRight, rr = !look.OnRight;
                            // 收起把手：白底 + 纯黑箭头（2026-10-17 用户要求“背景白色，箭头改为纯黑”）。
                            // 白底上的黑箭头对比最强，不用再描边。
                            g.FillRounded(bg, pill, radius, rl, rr);
                            g.StrokeRounded(hairline, pill, radius, rl, rr);
                            int capH = Scaled(26);
                            // 箭头指向卡片主体：贴在右边缘时朝左（❮），贴在左边缘时朝右（❯）。
                            g.Text(look.OnRight ? "\u276E" : "\u276F", g.FontHuge, Color32.FromArgb(255, 0, 0, 0),
                                   new Rect32(pill.L, pill.T + Scaled(2), pill.R, pill.T + Scaled(2) + capH), Align.Center, true);

                            // 页码和展开态大页码同一个来源：正在放映取 Current，否则取上次停的 Previous。
                            int pillPage = st == null ? 0 : (st.Showing ? st.Current : st.Previous);
                            int pillTotal = st == null ? 0 : st.SlideCount;

                            int padX = Scaled(6);
                            int lineBottomPad = Scaled(6);        // 离药丸下沿
                            // 2026-10-25 用户反馈：药丸下面那两行数字不要了，药丸里只留箭头 + 进度条。
                            int barBottom = pill.B - lineBottomPad;
                            int barTop = pill.T + Scaled(2) + capH + Scaled(2);
                            int bx = pill.L + padX, bxr = pill.R - padX;
                            // 药丸进度条按科目着色（2026-10-25 用户第 9 条「每科改颜色」）：
                            // 当前课件的科目在设置表里对得上就用那一科的颜色，对不上（或没配）还是主题强调色。
                            var barColor = accent;
                            int[]? subjectAccent = PillBarAccent(look, st);
                            if (subjectAccent != null)
                            {
                                barColor = Color32.FromArgb(255, (byte)subjectAccent[0],
                                                            (byte)subjectAccent[1], (byte)subjectAccent[2]);
                            }

                            // 药丸里的竖向进度条：轨道铺满箭头以下、文字以上的剩余高度，科目色从底往上填。
                            if (bxr - bx >= Scaled(4) && barBottom - barTop >= Scaled(8))
                            {
                                int pillRange = barBottom - barTop;
                                // 圆角只给 4px（不超过半宽）：药丸里的轨道又窄又长，用半宽当圆角时
                                // 30% 那一点点填充会画成一颗圆球，看不出「条」的意思（出图确认过）。
                                int barRadius = Math.Min(Scaled(4), (bxr - bx) / 2);
                                g.FillRounded(ProgressTrack, new Rect32(bx, barTop, bxr, barBottom), barRadius, true, true);
                                int fh = PillFillHeight(pillRange, pillPage, pillTotal);
                                if (fh > 0)
                                {
                                    g.FillRounded(barColor, new Rect32(bx, barBottom - fh, bxr, barBottom),
                                                  barRadius, true, true);
                                }
                            }
                        }
                        else
                        {
                            bool rl = !look.OnRight, rr = look.OnRight;
                            // 2026-10-24：传 (0,0,w-1,h-1) 会让 1px 描边内缩一整像素（贴着黑行/黑列内侧画），
                            // 右/下外面反而露出一行/一列底色；传 (0,0,w,h) 描边才正好压在窗口最外一圈像素上。
                            g.StrokeRounded(hairline, new Rect32(0, 0, w, h), radius, rl, rr);

                            // 竖带在哪一边，正文就让出哪一边（贴右时竖带在右，左边就不必让了）。
                            int pad = Scaled(look.OnRight ? ContentPadRight96 : ContentPadLeft96);
                            int padR = Scaled(look.OnRight ? ContentPadLeft96 : ContentPadRight96);
                            int inner = w - pad - padR;
                            int y = Scaled(CardPadTop96);
                            int lineSmall = Scaled(20), stepSmall = Scaled(22);
                            int lineJump = Scaled(22), stepJump = Scaled(26);
                            // 新五行版式（2026-10-24）的四个行高/尺寸，和 ContentHeight96 共用同一张表。
                            int lineTitle = Scaled(TitleStep96);
                            int linePage = Scaled(PageBlockStep96);
                            int btnH = Scaled(BtnHeight96);
                            int barH = Math.Max(2, Scaled(BarHeight96));
                            int lineHist = Scaled(HistStep96);

                            // 右上角齿轮（控制面板）和左边缘那条竖带共用一份几何，Paint 与测试用的是同一套数。
                            var top = ComputeTopIcons(w, dpi, showPanelButton, look.OnRight);
                            var rail = RailRect(w, h, dpi, look.OnRight);

                            // 面板二（某份文件的历史）自己就是标题，不再画顶部“当前课件”那一行：
                            // 否则老师点开的是另一份课件，标题却写着当前这份，会看错。
                            bool panelTwo = historyPanel && selectedFile != null;
                            if (look.ShowFileName && !filePanel && !sameNamePanel && !panelTwo)
                            {
                                string title = st.FileName.Length > 0 ? st.FileName : (st.Showing ? "正在放映" : "课件续页");
                                // 右边只留齿轮（文件夹和右上角箭头都删了），长文件名不会从图标底下穿过去。
                                int iconsLeft = top.GearIcon.R > top.GearIcon.L ? top.GearIcon.L : w - padR;
                                int titleWidth = Math.Max(Scaled(40), iconsLeft - pad - Scaled(4));
                                // 标题 12.5px 加粗深色（视觉规格），竖着居中才和右边齿轮同一条中线。
                                g.Text(g.Ellipsis(title, g.FontTitle, titleWidth), g.FontTitle, text,
                                       new Rect32(pad, y, w - padR, y + lineTitle), Align.Left, true);
                                y += lineTitle;
                            }

                            if (filePanel)
                            {
                                // 面板一：台账里打开过的课件。抬头不显示路径，老师不需要看 c:\...。
                                // 2026-10-23 用户第 3 条（"全部课件历史记录长的太丑"）重排：
                                // 抬头压一条分隔线、文件名升到 FontSmall、当前行整行淡强调底 + 左侧竖条、
                                // 返回改成居中弱化文字。行高和面板总高都不变，只换排版。
                                g.Text("课件库", g.FontTiny, muted,
                                       new Rect32(pad, y, w - pad, y + lineSmall), Align.Left, false);
                                int sepY = y + lineSmall - Scaled(2);
                                g.FillRounded(hairline, new Rect32(pad, sepY, w - pad, sepY + Math.Max(1, Scaled(1))), 0, false, false);
                                y += Scaled(FileHeadStep);

                                // 筛选条（2026-10-24 功能2）：纯鼠标交互。卡片窗口是 WS_EX_NOACTIVATE，
                                // 拿不到键盘焦点，任何输入框/快捷键都会把放映界面顶掉。
                                var subjects = Subjects(st);
                                if (HasFilterBar(st))
                                {
                                    var chips = FilterChips(g, subjects, inner);
                                    int chipH = Scaled(20);
                                    int gap = Scaled(4);
                                    int cx = pad;
                                    for (int i = 0; i < chips.Count; i++)
                                    {
                                        string key = chips[i];
                                        string label = key.Length == 0 ? "全部" : key;
                                        int cw = ChipWidth(g, label);
                                        var chip = new Rect32(cx, y + Scaled(3), cx + cw, y + Scaled(3) + chipH);
                                        bool on = string.Equals(key, fileFilter, StringComparison.Ordinal);
                                        // 选中态用主题色的淡底，未选中用比底色深一档的淡底：都是现有的
                                        // bg/accent/text 混出来的，不引新配色。
                                        g.FillRounded(on ? Color32.Mix(bg, accent, 0.18) : Color32.Mix(bg, text, 0.05),
                                                      chip, chipH / 2, true, true);
                                        g.Text(g.Ellipsis(label, g.FontTiny, cw - Scaled(8)), g.FontTiny,
                                               on ? accent : muted, chip, Align.Center, true);
                                        // 命中区比 chip 高一档（整条筛选行）：鼠标不用瞄准药丸的边缘。
                                        // 贴右时最后一个 chip 可能被"补进选中项"挤出行宽（见 FilterChips），
                                        // 这里统一裁掉压在竖带上的那一截（ClipHit）。
                                        filterHits[i] = ClipHit(new Rect32(chip.L, y, chip.R, y + Scaled(FileFilterStep)), rail, top.GearHit);
                                        filterKeys[i] = key;
                                        cx += cw + gap;
                                    }
                                    y += Scaled(FileFilterStep);
                                }

                                var page = FilePageGroups(st);
                                int rows = CardFileGroups.CountItems(page);
                                if (rows == 0)
                                {
                                    // 空台账也把面板打开：显示一句“还没有记录”，老师知道是没记录，
                                    // 而不是图标坏了。筛选后为空也要说话，否则像筛选把课件弄丢了。
                                    // 这一层只留“返回”。
                                    string empty = fileFilter.Length > 0 ? "这个科目还没有记录" : "还没有记录";
                                    g.Text(g.Ellipsis(empty, g.FontTiny, inner), g.FontTiny, muted,
                                           new Rect32(pad, y, w - pad, y + lineJump), Align.Left, false);
                                    y += Scaled(FileRowStep);
                                }
                                int rowIndex = 0;
                                for (int gi = 0; gi < page.Count; gi++)
                                {
                                    var grp = page[gi];
                                    // 科目分组标题：小号字 + 比正文更弱的颜色，只做分段的记号，不抢课件名。
                                    g.Text(g.Ellipsis(grp.Subject, g.FontTiny, inner), g.FontTiny,
                                           Color32.Mix(bg, muted, 0.80),
                                           new Rect32(pad, y, w - pad, y + Scaled(FileGroupStep)), Align.Left, true);
                                    y += Scaled(FileGroupStep);

                                    for (int k = 0; k < grp.Items.Count; k++)
                                    {
                                        var f = grp.Items[k];
                                        if (f == null) continue;
                                        var row = new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2));
                                        if (rowIndex < MaxFileRows)
                                        {
                                            // 记的是归并键，不是 st.Files 的下标：分组+筛选+分页之后两者不再对应。
                                            // 行框右端压着竖带那 11px 必须裁掉，否则点行尾会当成"收起"（ClipHit）。
                                            fileRowHits[rowIndex] = ClipHit(row, rail, top.GearHit);
                                            fileRowKeys[rowIndex] = f.Key;
                                            rowIndex++;
                                        }
                                        // 正在讲的这份：整行淡强调底 + 左边一小条，扫一眼就知道“现在在哪份”。
                                        if (f.IsCurrent)
                                        {
                                            g.FillRounded(Color32.Mix(bg, accent, 0.10), row, Scaled(6), true, true);
                                            g.FillRounded(accent, new Rect32(row.L + Scaled(2), y + Scaled(4), row.L + Scaled(4), y + lineJump - Scaled(4)), Scaled(1), true, true);
                                        }
                                        // 行尾的「第 N 页 · 3 小时前」右对齐；文件名先按剩余宽度截断，两段不会叠。
                                        int detailW = g.TextWidth(f.Detail, g.FontTiny);
                                        int nameW = inner - detailW - Scaled(14);
                                        if (nameW < Scaled(24)) nameW = inner;   // 细节太长时宁可截细节，也不把文件名挤没
                                        g.Text(g.Ellipsis(f.DisplayName, g.FontSmall, nameW), g.FontSmall,
                                               f.IsCurrent ? accent : text,
                                               new Rect32(pad, y, w - pad, y + lineJump - Scaled(1)), Align.Left, false);
                                        if (detailW > 0 && detailW < inner - Scaled(24))
                                        {
                                            // 行尾详情右对齐到"内容右边界"，不是 w-pad：贴右时 pad=14，
                                            // w-pad=222 已经压进竖带（rail.L=218），最后几个字会被竖带盖掉
                                            // （144dpi 的 shots\audit-card-144-right-files.png 一眼可见）。
                                            int detailRight = w - pad;
                                            // 竖带在右边时才需要让开；在左边时（贴左布局 pad=28）行尾离竖带还远。
                                            if (rail.L > pad && rail.L < detailRight) detailRight = rail.L - Scaled(2);
                                            g.Text(f.Detail, g.FontTiny, muted,
                                                   new Rect32(pad, y, detailRight, y + lineJump - Scaled(1)), Align.Right, false);
                                        }
                                        y += Scaled(FileRowStep);
                                    }
                                }

                                // 分页条：只在真的多页时占位置。上一页/下一页各占左右半边，
                                // 中间的「1/3」只做指示、不可点，于是两个命中区不可能重叠。
                                int pageSize2 = FilePageSize(st);
                                int pages = CardFileGroups.PageCount(FileItems(st).Count, pageSize2);
                                if (pages > 1)
                                {
                                    string pageText = (filePage + 1) + "/" + pages;
                                    int midW = g.TextWidth(pageText, g.FontTiny);
                                    int midX = (w - midW) / 2;
                                    var midRect = new Rect32(midX, y, midX + midW, y + Scaled(FilePagerStep));
                                    pagePrevHit = ClipHit(new Rect32(pad - Scaled(7), y - Scaled(2), midX - Scaled(4), y + Scaled(FilePagerStep) - Scaled(2)), rail, top.GearHit);
                                    pageNextHit = ClipHit(new Rect32(midX + midW + Scaled(4), y - Scaled(2), w - pad + Scaled(7), y + Scaled(FilePagerStep) - Scaled(2)), rail, top.GearHit);
                                    bool canPrev = filePage > 0, canNext = filePage < pages - 1;
                                    var off = Color32.Mix(bg, muted, 0.45);
                                    g.Text("\u2039 上一页", g.FontTiny, canPrev ? muted : off,
                                           new Rect32(pad, pagePrevHit.T, pagePrevHit.R, pagePrevHit.B), Align.Left, true);
                                    g.Text(pageText, g.FontTiny, muted, midRect, Align.Center, true);
                                    g.Text("下一页 \u203A", g.FontTiny, canNext ? muted : off,
                                           new Rect32(pageNextHit.L, pageNextHit.T, w - pad, pageNextHit.B), Align.Right, true);
                                    y += Scaled(FilePagerStep);
                                }

                                var fileBack = ClipHit(new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2)), rail, top.GearHit);
                                backHit = fileBack;
                                int backSep = y + lineJump - Scaled(2);
                                g.FillRounded(hairline, new Rect32(pad, backSep, w - pad, backSep + Math.Max(1, Scaled(1))), 0, false, false);
                                g.Text("\u2039 返回", g.FontTiny, muted,
                                       new Rect32(pad, y, w - pad, y + lineJump), Align.Center, false);
                            }
                            else if (sameNamePanel)
                            {
                                // 面板三（2026-10-24 功能9）「哪一份？」：一行一份候选文件。
                                // 左边是它的文件夹（弱化色 —— 同名文件之间唯一的区别就是位置），
                                // 右边是「第 N 页 · 时间」。默认那一份（ChooseJumpPath 挑出来的）
                                // 用强调色 + 淡强调底 + 左侧竖条，和课件库的"当前"行同一套视觉。
                                var same = SameNameTarget(st);
                                if (same != null)
                                {
                                    string head = "哪一份？（同名 " + same.SameName.Count.ToString(CultureInfo.InvariantCulture) + " 份）";
                                    g.Text(g.Ellipsis(head, g.FontSmall, inner), g.FontSmall, text,
                                           new Rect32(pad, y, w - pad, y + lineSmall), Align.Left, false);
                                    int sameHeadSep = y + lineSmall - Scaled(2);
                                    g.FillRounded(hairline, new Rect32(pad, sameHeadSep, w - pad, sameHeadSep + Math.Max(1, Scaled(1))), 0, false, false);
                                    y += Scaled(FileHeadStep);

                                    for (int i = 0; i < same.SameName.Count && i < CardFileList.MaxSameName; i++)
                                    {
                                        var cand = same.SameName[i];
                                        if (cand == null) continue;
                                        bool current = string.Equals(cand.FilePath, same.FilePath, StringComparison.OrdinalIgnoreCase);
                                        // 一行占 SameNameRowStep（两截）：上面文件夹、下面「第 N 页 · 时间」。
                                        var row = new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + Scaled(SameNameRowStep) - Scaled(2));
                                        // 命中区比文字行高一档（整行可点）；
                                        // 但行首会顶到右上角的齿轮、行尾会伸进右侧竖带：这两块在 OnClick 里比面板先判，
                                        // 真点下去其实不会抢，可命中矩形叠着容易被当成"点错行"，所以只把命中区裁开，
                                        // 画出来的行底不动（和课件库的行同一套视觉）。
                                        int hitT = row.T;
                                        int hitR = row.R;
                                        if (top.GearHit.B > hitT) hitT = top.GearHit.B;
                                        if (rail.L > row.L && rail.L < hitR) hitR = rail.L;
                                        sameNameRowHits[i] = new Rect32(row.L, hitT, hitR, row.B);
                                        sameNameRowPaths[i] = cand.FilePath;
                                        sameNameRowSlides[i] = cand.Slide;
                                        if (current)
                                        {
                                            g.FillRounded(Color32.Mix(bg, accent, 0.10), row, Scaled(6), true, true);
                                            g.FillRounded(accent, new Rect32(row.L + Scaled(2), y + Scaled(4), row.L + Scaled(4), y + Scaled(SameNameRowStep) - Scaled(4)), Scaled(1), true, true);
                                        }
                                        // 第一截：文件夹。路径不能用尾部省略号 —— 两份同名文件差的就是路径尾部，
                                        // 「…\桌面\class…」和「…\课件\class…」截完长得一模一样。
                                        g.Text(FitFolderHint(g, cand.FolderHint, inner), g.FontSmall,
                                               current ? accent : text,
                                               new Rect32(pad, y, w - pad, y + lineJump), Align.Left, false);
                                        // 第二截：页码 + 距上次多久，弱一档颜色，和第一截错开基线。
                                        g.Text(cand.Detail, g.FontTiny, muted,
                                               new Rect32(pad, y + Scaled(SameNameRowStep - 18), w - pad, y + Scaled(SameNameRowStep)), Align.Left, false);
                                        y += Scaled(SameNameRowStep);
                                    }

                                    var sameBack = new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2));
                                    // 返回行同理让开竖带，命中矩形不叠在上面。
                                    int sameBackR = sameBack.R;
                                    if (rail.L > sameBack.L && rail.L < sameBackR) sameBackR = rail.L;
                                    backHit = new Rect32(sameBack.L, sameBack.T, sameBackR, sameBack.B);
                                    int sameSep = y + lineJump - Scaled(2);
                                    g.FillRounded(hairline, new Rect32(pad, sameSep, w - pad, sameSep + Math.Max(1, Scaled(1))), 0, false, false);
                                    g.Text("\u2039 返回", g.FontTiny, accent,
                                           new Rect32(pad, y, w - pad, y + lineJump), Align.Center, false);
                                }
                            }
                            else if (historyPanel)
                            {
                                // 面板二：整块替换正常卡片正文。不做滚动，最多列 6 条。
                                // 正文画在 DrawHistoryPanel 里（2026-10-24 功能3 搬出去，方便离线出图）。
                                DrawHistoryPanel(g, st, w, pad, inner, y, lineSmall, lineJump, stepJump, accent, muted);
                            }
                            else if (st.ReadyOnly)
                            {
                                // 课前预备态（2026-10-24 功能7）：标题行已经在上面画过文件名，
                                // 这里只画「上次停在第 N 页」「还有 M 页没讲」和那颗按钮。
                                DrawReady(g, st, w, pad, padR, inner, y, btnH, accent, text, muted);
                            }
                            else
                            {
                                // 行一：大页码（40px 粗）+ 右侧两行小字。
                                // 「共 N 页」是事实，「还剩 N 页 · 约 M 分钟」才是老师判断要不要快进的依据
                                // （2026-10-24 功能1），所以后者字号大一号、颜色更实。
                                int page = st.Showing ? st.Current : st.Previous;
                                string pageText = page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "\u2014";
                                // 页码用正文字色（视觉规格：「页码 40px 加粗（深色）」）。早先试过给放映中的
                                // 页码上 accent，出图一看 40px 的大橙数字把整张卡的重心全抢走了，按钮反而
                                // 不像主操作，所以两种状态都回正文色。
                                g.Text(pageText, g.FontPage, text,
                                       new Rect32(pad, y, pad + Scaled(PageColumn96), y + linePage), Align.Left, false);

                                // 页码列按数字实际宽度收窄（2026-10-24）：固定 70 时右列只剩 124px，
                                // 「还剩 17 页 · 约 17 分钟」就得退让成「剩 17 页 · 17 分钟」。一位数的页码
                                // 只用 46px 就够了，让出来的宽度刚够右列把话说完；上限仍是 PageColumn96，
                                // 三位数页也不会挤到右列里去。
                                int pageColW = Math.Max(Scaled(46), Math.Min(Scaled(PageColumn96),
                                                         g.TextWidth(pageText, g.FontPage) + Scaled(8)));
                                int rightX = pad + pageColW;
                                int rightW = w - padR - rightX;
                                if (rightW > Scaled(24))
                                {
                                    int totalPages = st.SlideCount;
                                    string totalText = totalPages > 0
                                        ? "共 " + totalPages.ToString(CultureInfo.InvariantCulture) + " 页"
                                        : "页数未知";
                                    g.Text(g.Ellipsis(totalText, g.FontSub, rightW), g.FontSub, muted,
                                           new Rect32(rightX, y + Scaled(2), w - padR, y + Scaled(22)), Align.Right, false);

                                    string remainText;
                                    if (st.Finished) remainText = "上次已讲完";
                                    else if (!st.Showing && st.Previous > 0) remainText = "上次停在这一页";
                                    else if (st.RemainingPages > 0)
                                        remainText = "还剩 " + st.RemainingPages.ToString(CultureInfo.InvariantCulture) + " 页 · 约 "
                                                   + st.RemainingMinutes.ToString(CultureInfo.InvariantCulture) + " 分钟";
                                    else if (st.Showing && totalPages > 0) remainText = "已经讲到最后一页";
                                    else if (st.BlockedNotice.Length > 0) remainText = "权限不一致·读不到页码";
                                    else remainText = st.SuiteOnly ? "正在识别课件…" : "等待放映";
                                    g.Text(g.Ellipsis(FitRemain(g, remainText, rightW), g.FontSub2, rightW), g.FontSub2, text,
                                           new Rect32(rightX, y + Scaled(24), w - padR, y + linePage), Align.Right, false);
                                }
                                y += linePage;

                                // 行二：实心 accent 圆角按钮，宽 = 卡片内容宽，高 32（96dpi），白字 12.5 粗。
                                // 整块按钮就是「跳页」的命中区（见 OnClick 里的 jumpHit）；没有上次进度
                                // 或者老师关掉这一行时画一个灰掉的同形按钮：位置留着，卡片高度不抖。
                                showingCard = st.Showing || st.SuiteOnly;   // 等课件时整张卡片都不可点（只有把手能点）
                                jumpHit = new Rect32(0, 0, 0, 0);
                                switchHit = new Rect32(0, 0, 0, 0);
                                y += Scaled(BtnGapTop96);
                                var btn = new Rect32(pad, y, w - padR, y + btnH);
                                if (st.BlockedNotice.Length > 0)
                                {
                                    // 权限分裂读不到 COM：按钮不灰死，换成一个仍然有用的动作（切到课件窗口）。
                                    g.FillRounded(accent, btn, Scaled(8), true, true);
                                    g.Text("切换到课件窗口", g.FontTitle, Color32.White, btn, Align.Center, true);
                                    switchHit = btn;
                                }
                                else if (look.ShowJumpLine && st.Previous > 0)
                                {
                                    g.FillRounded(accent, btn, Scaled(8), true, true);
                                    string jump = st.Finished
                                        ? "从头开始"
                                        : "从第 " + st.Previous.ToString(CultureInfo.InvariantCulture) + " 页接着讲";
                                    g.Text(g.Ellipsis(jump, g.FontTitle, inner - Scaled(12)), g.FontTitle, Color32.White,
                                           btn, Align.Center, true);
                                    jumpHit = btn;
                                }
                                else
                                {
                                    g.FillRounded(Color32.Mix(bg, text, 0.06), btn, Scaled(8), true, true);
                                    string why = st.SuiteOnly ? "正在识别课件…" : (st.Showing ? "还没讲到下一页" : "还没有上次的进度");
                                    g.Text(g.Ellipsis(why, g.FontTitle, inner - Scaled(12)), g.FontTitle, muted,
                                           btn, Align.Center, true);
                                }
                                y += btnH + Scaled(BarGapTop96);

                                // 行三：进度条。4px 高（96dpi）、圆角、轨道 #CDD0D5、填充 accent。
                                // 参照 ClassIsland 的课程时间条：长度本身就是信息，不用再写字。
                                var bar = new Rect32(pad, y, w - padR, y + barH);
                                g.FillRounded(ProgressTrack, bar, barH / 2, true, true);
                                int barFill = ProgressFillWidth(bar.R - bar.L, page, st.SlideCount);
                                if (barFill > 0)
                                    g.FillRounded(accent, new Rect32(bar.L, bar.T, bar.L + barFill, bar.B), barH / 2, true, true);
                                y += barH + Scaled(HistGapTop96);

                                // 行四（整张卡最后一行）：历史入口。老师原话「历史记录放最下面」，
                                // 所以它在卡片最底下一行，弱化色——和上面那块实心按钮区分开：
                                // 一个是「打开列表」，一个是「立刻跳页」，误点的后果不一样。
                                // 没有历史时这一行改显示课表上下文或提示，信息不丢，高度也不变。
                                int histTotal = HistoryTotal(st);
                                if (histTotal > 0)
                                {
                                    string hist = "历史 · " + histTotal.ToString(CultureInfo.InvariantCulture) + " 次 \u203A";
                                    historyHit = new Rect32(pad - Scaled(7), y, w - padR + Scaled(7), y + lineHist);
                                    g.Text(g.Ellipsis(hist, g.FontSub, inner), g.FontSub, muted,
                                           new Rect32(pad, y, w - padR, y + lineHist), Align.Left, true);
                                }
                                else
                                {
                                    string foot = BitsText(st);
                                    bool diagOnly = foot.Length == 0;
                                    if (diagOnly) foot = status;
                                    if (foot.Length > 0)
                                    {
                                        g.Text(g.Ellipsis(foot, g.FontSub, inner), g.FontSub, diagOnly ? accent : muted,
                                               new Rect32(pad, y, w - padR, y + lineHist), Align.Left, true);
                                    }
                                }
                                y += lineHist;
                            }

                            // 左边缘那条竖向把手 = 「缩小成药丸」的按钮（2026-10-24 老师原话
                            // 「把他放在悬浮窗最左边竖着跟悬浮窗的宽一样长」）。整条卡片高度都能点，
                            // 所以原来右上角那个小箭头没了；箭头竖着指（❮）表示往左收进去。
                            // 从卡片左边缘往内拖仍然是移动窗口的手势（超过 4px 就不算点击），不会误触收起。
                            collapseHit = rail;
                            if (rail.R > rail.L)
                            {
                                // 竖带底色比卡片深一档，右边缘压一条 hairline——让「这里能按」看得出来。
                                // 左侧圆角跟着卡片走，右侧是直角，贴住卡片主体。
                                // 0.06 出图时几乎看不见（#EEEEEE 只压到 #E9E9EA），提到 0.10 刚好看得出来
                                // 又不像是选中态；箭头也跟着放大一档（FontSmall），18px 宽的竖带放得下。
                                // 圆角只给卡片外侧那条边，内侧压直角贴住卡片主体；分隔线画在朝内的那一侧。
                                bool railOnRight = look.OnRight;
                                g.FillRounded(Color32.Mix(bg, text, 0.10), rail, radius, !railOnRight, railOnRight);
                                int sepX = railOnRight
                                    ? Math.Min(rail.R, rail.L + Math.Max(1, Scaled(1)))
                                    : Math.Max(rail.L, rail.R - Math.Max(1, Scaled(1)));
                                var sep = railOnRight
                                    ? new Rect32(rail.L, radius, sepX, Math.Max(radius + 1, h - radius))
                                    : new Rect32(sepX, radius, rail.R, Math.Max(radius + 1, h - radius));
                                g.FillRounded(hairline, sep, 0, false, false);
                                // 箭头指向卡片收进去的方向：贴右时朝右（❯），贴左时朝左（❮）。
                                g.Text(railOnRight ? "\u276F" : "\u276E", g.FontSmall, muted, rail, Align.Center, true);
                            }

                            // 控制面板齿轮（2026-10-24：老师让把右上角那个文件夹「这个删了，原位置改成设置」）。
                            // 面板是独立的 Avalonia 窗口，卡片这边只发 PanelRequested，不把面板代码搬进来。
                            if (top.GearIcon.R > top.GearIcon.L)
                            {
                                DrawGearIcon(g, top.GearIcon, muted, bg);
                                panelHit = top.GearHit;
                            }
                            // 文件夹图标已删，folderHit 保持空（上面已清零），OnClick 里那个分支自然进不去；
                            // DrawFolderIcon / OpenFilePanel 和课表面板代码都还在，只是暂时不可达。
                        }
                    }

                    BitBlt(hdc, 0, 0, w, h, memDc, 0, 0, 0x00CC0020 /*SRCCOPY*/);
                }
                finally
                {
                    SelectObject(memDc, oldBmp);
                    DeleteObject(bmp);
                    DeleteDC(memDc);
                }
              }
              catch (Exception ex) { paintError = ex.GetType().Name + " " + ex.Message; }
              paintCount++;
            }
            finally
            {
                EndPaint(hWnd, ref ps);
            }
        }

        struct RECT { public int Left, Top, Right, Bottom; }

        static Rect32 WorkingArea()
        {
            RECT r;
            if (SystemParametersInfo(0x0030 /*SPI_GETWORKAREA*/, 0, out r, 0))
                return new Rect32(r.Left, r.Top, r.Right, r.Bottom);
            return new Rect32(0, 0, 1920, 1040);
        }

        public void Dispose()
        {
            try
            {
                if (hideTimer != null) hideTimer.Dispose();
                if (consistencyTimer != null) consistencyTimer.Dispose();
                if (hwnd != IntPtr.Zero) PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                else if (pumpHwnd != IntPtr.Zero) PostMessage(pumpHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        // ---- interop ----------------------------------------------------------

        // 外观相关的 Win32 常量：整窗透明（layered）、圆角裁形（window region）、私有字体加载。
        const int WS_EX_LAYERED = 0x00080000;
        const uint LWA_ALPHA = 0x00000002;
        const int RGN_OR = 2;
        const uint FR_PRIVATE = 0x10;

        delegate IntPtr WndProcDelegate(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEX
        {
            public int cbSize;
            public int style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public bool fErase;
            public RECT rcPaint;
            public bool fRestore;
            public bool fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG
        {
            public IntPtr hwnd;
            public int message;
            public IntPtr wParam;
            public IntPtr lParam;
            public int time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
        [DllImport("user32.dll")]
        static extern IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern void PostQuitMessage(int nExitCode);
        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")]
        static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        static extern IntPtr DispatchMessage(ref MSG lpmsg);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        // 拖拽用（2026-10-16 用户第 3 条）：光标位置 + 鼠标捕获 + 窗口矩形。
        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT lpPoint);
        [DllImport("user32.dll")]
        static extern IntPtr SetCapture(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        struct POINT { public int X, Y; }
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);
        [DllImport("user32.dll")]
        static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);
        [DllImport("user32.dll")]
        static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);
        [DllImport("user32.dll")]
        static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint RegisterWindowMessage(string lpString);
        // kernel32, not user32: declaring this one in user32.dll throws
        // EntryPointNotFoundException at call time, which silently killed the whole overlay thread.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string? lpModuleName);
        [DllImport("user32.dll")]
        static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);
        [DllImport("user32.dll")]
        static extern IntPtr SetCursor(IntPtr hCursor);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out RECT pvParam, uint fWinIni);
        [DllImport("user32.dll")]
        static extern int GetDpiForWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")]
        static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

        [DllImport("user32.dll")]
        static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint crKey, byte bAlpha, uint dwFlags);
        [DllImport("user32.dll")]
        static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
        [DllImport("gdi32.dll")]
        static extern int CombineRgn(IntPtr dest, IntPtr src1, IntPtr src2, int mode);
        // gdi32, 不能在 user32：这个类在 P/Invoke 上已经栽过两次（GetModuleHandle、DrawTextW），
        // 每次都是整个浮层默默失效。
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern int AddFontResourceExW(string lpszFilename, uint fl, IntPtr pdv);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
        [DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr ho);
        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, int rop);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
            uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision,
            uint iQuality, uint iPitchAndFamily, string pszFaceName);
        [DllImport("gdi32.dll")]
        static extern int SetTextColor(IntPtr hdc, int crColor);
        [DllImport("gdi32.dll")]
        static extern int SetBkMode(IntPtr hdc, int iBkMode);
        // DrawText 在 user32.dll，不在 gdi32.dll（这里写错过一次，结果整张卡片一个字都画不出来，
        // 而且异常被消息循环吞掉，看起来就是“插件什么都没做”）。CharSet.Unicode 也不能少，
        // 否则中文按 ANSI 编组会画成乱码。
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int DrawTextW(IntPtr hdc, string lpchText, int nCount, ref RECT lprc, uint uFormat);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateSolidBrush(int crColor);
        [DllImport("gdi32.dll")]
        static extern bool RoundRect(IntPtr hdc, int left, int top, int right, int bottom, int width, int height);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreatePen(int iStyle, int cWidth, int crColor);
        [DllImport("gdi32.dll")]
        static extern bool Rectangle(IntPtr hdc, int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")]
        static extern IntPtr GetStockObject(int i);
        // FillRect 只认 lprc 指针，不认画笔：给什么颜色就逐像素填满，不会像 Rectangle 那样
        // 把右/下边界当成"边框"丢掉（见 GdiCanvas.Clear 上的 2026-10-24 注释）。
        [DllImport("user32.dll")]
        static extern int FillRect(IntPtr hdc, ref RECT lprc, IntPtr hbr);

        static int Rgb(byte r, byte g, byte b) { return r | (g << 8) | (b << 16); }

        struct Color32
        {
            public byte A, R, G, B;
            public static Color32 FromArgb(byte a, byte r, byte g, byte b) { return new Color32 { A = a, R = r, G = g, B = b }; }
            public static Color32 White { get { return FromArgb(255, 255, 255, 255); } }

            /// <summary>
            /// 混合两个颜色：GDI 没有逐图元 alpha，"半透明高亮底色"只能提前混好再按不透明色画。
            /// </summary>
            public static Color32 Mix(Color32 a, Color32 b, double t)
            {
                return FromArgb(255,
                    (byte)Math.Round(a.R * (1 - t) + b.R * t),
                    (byte)Math.Round(a.G * (1 - t) + b.G * t),
                    (byte)Math.Round(a.B * (1 - t) + b.B * t));
            }
        }

        internal struct Rect32
        {
            public int L, T, R, B;
            public Rect32(int l, int t, int r, int b) { L = l; T = t; R = r; B = b; }
            public int Right { get { return R; } }
            public int Top { get { return T; } }
            public int Height { get { return B - T; } }
        }

        enum Align { Left, Center, Right }

        /// <summary>Minimal GDI drawing surface: fill, stroke and text. No framework types.</summary>
        sealed class GdiCanvas : IDisposable
        {
            readonly IntPtr dc;
            readonly int width, height;
            readonly IntPtr fontSmall, fontBig, fontTiny, fontHuge;
            // 2026-10-24 五行版式专用的四个字号（规格里写死的 96dpi 稿值，仍然跟随 FontDelta）。
            readonly IntPtr fontTitle, fontSub, fontSub2, fontPage;
            readonly IntPtr nullPen;

            const int FW_NORMAL = 400, FW_SEMIBOLD = 600;
            const uint CLEARTYPE = 5, ANTIALIASED = 4, DEFAULT_CHARSET = 1, DEFAULT_PITCH = 0;
            const int TRANSPARENT = 1;
            const uint DT_LEFT = 0x00000000, DT_CENTER = 0x00000001, DT_RIGHT = 0x00000002, DT_VCENTER = 0x00000004,
                       DT_SINGLELINE = 0x00000020, DT_END_ELLIPSIS = 0x00008000, DT_WORDBREAK = 0x00000010,
                       DT_CALCRECT = 0x00000400;

            readonly int savedBkMode, savedTextColor;
            readonly IntPtr savedFont;
            // 2026-10-24 审出：nullPen 被选进 DC 之后，Dispose 里直接 DeleteObject 是无效的
            // （GDI 拒绝删除"正被选进 DC"的画笔），于是每画一帧就漏一个画笔句柄。
            // 必须先把 memDC 原来那支笔还回去，再删自己的。
            readonly IntPtr savedPen;

            /// <summary>
            /// Font point sizes are authored at 96 dpi and scaled like everything else.
            /// public 是给外面 MeasurePillText 用的：嵌套类的私有成员，外层类看不见（只能反过来）。
            /// </summary>
            public static int FontHeight(double points, int dpi) { return -(int)Math.Round(points * dpi / 96.0); }

            /// <summary>
            /// 药丸里那两行页码（「已翻 N」蓝 /「共 M」红）用的字号：和 fontTiny 同号，
            /// 即比 fontSmall 小一档。定宽（NativeOverlayCard.ComputePillWidth）也读这一个数，
            /// 两边各写一套字号的话量出来的宽度和画出来的就不一样了。
            /// </summary>
            public static int PillPointSize(CardAppearance look)
            {
                return Math.Max(8, look.FontSecondary + look.FontDelta - 2);
            }

            public GdiCanvas(IntPtr dc, int w, int h, int dpi, CardAppearance look)
            {
                this.dc = dc; width = w; height = h;
                // 字体族和字号都取自 ClassIsland 的主题（HarmonyOS Sans SC + 它的字号体系），
                // 老师换字体或调字号时卡片跟着变，而不是插件自己另立一套。
                string face = string.IsNullOrWhiteSpace(look.FontFamily) ? "Microsoft YaHei UI" : look.FontFamily;
                int d = look.FontDelta;
                int small = Math.Max(9, look.FontSecondary + d);
                int tiny = PillPointSize(look);
                int big = Math.Max(18, look.FontLarge + d + 18);
                int huge = Math.Max(12, look.FontBody + d + 6);
                // 12.5 是规格里的标题字号，GDI 的 CreateFontW 收整数字高，所以这里走 double 再取整。
                double titlePt = Math.Max(9.0, 12.5 + d);
                double subPt = Math.Max(8.0, 10.5 + d);
                double sub2Pt = Math.Max(8.5, 11.5 + d);
                double pagePt = Math.Max(20.0, 40.0 + d);
                fontSmall = CreateFontW(FontHeight(small, dpi), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                fontBig = CreateFontW(FontHeight(big, dpi), 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                fontTiny = CreateFontW(FontHeight(tiny, dpi), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                fontHuge = CreateFontW(FontHeight(huge, dpi), 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                fontTitle = CreateFontW(FontHeight(titlePt, dpi), 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                fontSub = CreateFontW(FontHeight(subPt, dpi), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                fontSub2 = CreateFontW(FontHeight(sub2Pt, dpi), 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                fontPage = CreateFontW(FontHeight(pagePt, dpi), 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE, DEFAULT_PITCH, face);
                savedBkMode = SetBkMode(dc, TRANSPARENT);
                savedTextColor = SetTextColor(dc, 0xFFFFFF);
                savedFont = SelectObject(dc, fontSmall);
                // GDI 的 Rectangle / RoundRect 是"用画刷填、用画笔描边"：内存 DC 默认那支笔是 1px 黑笔，
                // 于是每个填充都会在边上留一条黑线——收起把手右边那条竖线（r.R - radius 处）就是这么来的
                // （2026-10-17 用户报的「有条线是bug」）。换成空笔，填充就只填不描边；
                // 真正要描边的地方由 StrokeRounded 自己选笔、画完再还回来。
                nullPen = CreatePen(5 /*PS_NULL*/, 0, 0);
                savedPen = SelectObject(dc, nullPen);
            }

            public IntPtr FontSmall { get { return fontSmall; } }
            public IntPtr FontBig { get { return fontBig; } }
            public IntPtr FontTiny { get { return fontTiny; } }
            public IntPtr FontHuge { get { return fontHuge; } }
            /// <summary>标题 / 实心按钮上的 12.5px 加粗字。</summary>
            public IntPtr FontTitle { get { return fontTitle; } }
            /// <summary>「共 N 页」「历史 · N 次」这类 10.5px 弱化字。</summary>
            public IntPtr FontSub { get { return fontSub; } }
            /// <summary>「还剩 N 页 · 约 M 分钟」这条 11.5px 加粗字，比 FontSub 实一档。</summary>
            public IntPtr FontSub2 { get { return fontSub2; } }
            /// <summary>大页码那一列用的 40px 加粗字。</summary>
            public IntPtr FontPage { get { return fontPage; } }

            public void Clear(Color32 c)
            {
                // 2026-10-24：悬浮卡片「边缘有黑线」的根因就在这里。GDI 的 Rectangle/RoundRect 把 l/t/r/b
                // 当"外接矩形"，即使已经选了 PS_NULL 空笔，也不会写右边界列 x=w-1 和下边界行 y=h-1（被当成边框
                // 剥掉了）；而 Paint 每次都新建 CreateCompatibleBitmap，内容全 0 就是纯黑，于是卡面右下永远各有
                // 1 像素纯黑，90% 不透明合成到屏幕上就是一条黑线（左侧/顶部那 1px 是 StrokeRounded 的 hairline）。
                // 清屏必须用不认画笔、逐像素填满的 FillRect，不能用 Rectangle。
                RECT r = new RECT { Left = 0, Top = 0, Right = width, Bottom = height };
                IntPtr b = CreateSolidBrush(Rgb(c.R, c.G, c.B));   // FillRect 直接吃 brush，不用再 SelectObject
                try { FillRect(dc, ref r, b); }
                finally { DeleteObject(b); }
            }

            public void FillRounded(Color32 c, Rect32 r, int radius, bool roundLeft, bool roundRight)
            {
                if (c.A < 255) { FillSolid(c, r); return; }   // GDI has no per-primitive alpha
                using (var b = new Brush(dc, c))
                {
                    if (roundLeft || roundRight) RoundRect(dc, r.L, r.T, r.R, r.B, radius * 2, radius * 2);
                    else Rectangle(dc, r.L, r.T, r.R, r.B);
                }
                if (roundLeft != roundRight)
                {
                    // Square off the side that must stay flush with the screen edge.
                    using (var b = new Brush(dc, c))
                    {
                        if (roundRight) Rectangle(dc, r.L, r.T, r.L + radius, r.B);
                        else Rectangle(dc, r.R - radius, r.T, r.R, r.B);
                    }
                }
            }

            void FillSolid(Color32 c, Rect32 r)
            {
                using (var b = new Brush(dc, c)) Rectangle(dc, r.L, r.T, r.R, r.B);
            }

            public void StrokeRounded(Color32 c, Rect32 r, int radius, bool roundLeft, bool roundRight)
            {
                IntPtr pen = CreatePen(0, 1, Rgb(c.R, c.G, c.B));
                IntPtr old = SelectObject(dc, pen);
                IntPtr oldBrush = SelectObject(dc, GetStockObject(5 /*NULL_BRUSH*/));
                if (roundLeft || roundRight) RoundRect(dc, r.L, r.T, r.R, r.B, radius * 2, radius * 2);
                else Rectangle(dc, r.L, r.T, r.R, r.B);
                SelectObject(dc, oldBrush);
                SelectObject(dc, old);
                DeleteObject(pen);
            }

            public void Text(string text, IntPtr font, Color32 c, Rect32 r, Align align, bool centerVertically)
            {
                IntPtr old = SelectObject(dc, font);
                SetTextColor(dc, Rgb(c.R, c.G, c.B));
                uint f = DT_SINGLELINE | DT_END_ELLIPSIS;
                if (align == Align.Center) f |= DT_CENTER;
                else if (align == Align.Right) f |= DT_RIGHT;
                else f |= DT_LEFT;
                if (centerVertically) f |= DT_VCENTER;
                var rc = new RECT { Left = r.L, Top = r.T, Right = r.R, Bottom = r.B };
                DrawTextW(dc, text, text.Length, ref rc, f);
                SelectObject(dc, old);
            }

            public string Ellipsis(string text, IntPtr font, int maxWidth)
            {
                if (string.IsNullOrEmpty(text)) return "";
                if (MeasureWidth(text, font) <= maxWidth) return text;
                for (int cut = text.Length - 1; cut > 1; cut--)
                {
                    var t = text.Substring(0, cut) + "…";
                    if (MeasureWidth(t, font) <= maxWidth) return t;
                }
                return text;
            }

            /// <summary>量一段文字的像素宽：文件列表要把“第 N 页 · 3 小时前”右对齐，先得知道它多宽。</summary>
            public int TextWidth(string text, IntPtr font)
            {
                return string.IsNullOrEmpty(text) ? 0 : MeasureWidth(text, font);
            }

            int MeasureWidth(string text, IntPtr font)
            {
                IntPtr old = SelectObject(dc, font);
                var rc = new RECT { Left = 0, Top = 0, Right = 10000, Bottom = 100 };
                DrawTextW(dc, text, text.Length, ref rc, DT_SINGLELINE | DT_CALCRECT);
                SelectObject(dc, old);
                return rc.Right - rc.Left;
            }

            sealed class Brush : IDisposable
            {
                readonly IntPtr dc, brush, old;
                public Brush(IntPtr dc, Color32 c)
                {
                    this.dc = dc;
                    brush = CreateSolidBrush(Rgb(c.R, c.G, c.B));
                    old = SelectObject(dc, brush);
                }
                public void Dispose()
                {
                    SelectObject(dc, old);
                    DeleteObject(brush);
                }
            }

            public void Dispose()
            {
                SelectObject(dc, savedFont);
                SetBkMode(dc, savedBkMode);
                SetTextColor(dc, savedTextColor);
                // 先把笔还回 DC，再删：顺序反了 DeleteObject 会失败，句柄就漏了（见 savedPen 的注释）。
                SelectObject(dc, savedPen);
                DeleteObject(nullPen);
                DeleteObject(fontSmall);
                DeleteObject(fontBig);
                DeleteObject(fontTiny);
                DeleteObject(fontHuge);
                DeleteObject(fontTitle);
                DeleteObject(fontSub);
                DeleteObject(fontSub2);
                DeleteObject(fontPage);
            }
        }
    }
}
