using System;
using System.Globalization;
using System.Runtime.InteropServices;

using ClassSoftwareHub.Desktop.Core;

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
            catch (Exception __ex) { AppLog.Catch("ui", "悬浮卡片窗口", __ex, LogLevel.Debug); }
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
                    catch (Exception __ex) { AppLog.Catch("ui", "悬浮卡片窗口", __ex, LogLevel.Debug); }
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
            catch (Exception __ex) { AppLog.Catch("ui", "悬浮卡片窗口", __ex, LogLevel.Debug); }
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
            catch (Exception __ex) { AppLog.Catch("ui", "悬浮卡片窗口", __ex, LogLevel.Debug); }
        }

    }
}
