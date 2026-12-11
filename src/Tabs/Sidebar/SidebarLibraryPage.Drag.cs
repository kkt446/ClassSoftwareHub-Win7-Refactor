using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// <see cref="SidebarLibraryPage"/> 的**自己画的拖拽**：按下 → 跟手 → 让位 → 松手落位。
///
/// <para>
/// 从 1624 行主文件拆出的第一块（2026-12-11），也是最大的一块。
/// 为什么不用 Avalonia 的 DragDrop：需要"拖动时原位让出空档、其余行按帧位移"这种
/// 连续动画，内置拖放只给"放下"这一个时刻，画不出中间的让位过程。
/// </para>
/// <para>
/// ⚠️ 位移补间是**自己按帧插值**的（见"位移补间"一节），别改回 TranslateTransform：
/// RenderTransform 在触屏高刷下会和命中测试错位，手指按下去选中的是上一行的位置。
/// </para>
public sealed partial class SidebarLibraryPage
{
    // ── 自己画的拖拽：按下 → 跟手 → 让位 → 松手落位 ────────────────────────

    private void BeginPress(object? sender, PointerPressedEventArgs e, string id, bool fromPreview)
    {
        if (InsideButton(e.Source)) return;             // 小按钮的点击自己处理，别抢
        if (sender is not Control src) return;
        if (_swapping) return;                          // ↑/↓ 正在滑动，等它落位
        if (_flying) return;                            // 落位"收势"还没走完，等它（免得替身卡撞车/残留）

        Log($"按下 {id} 来源={(fromPreview ? "预览" : "模块库")} 行数={_tiles.Count} 设备={e.Pointer.Type}");

        _dragId = id;
        _dragFromPreview = fromPreview;
        _dragging = false;
        _armed = false;
        _holeSlot = -1;
        _hiddenRow = null;
        _dragSrcIndex = fromPreview ? _ids.IndexOf(id) : -1;
        _pressSource = src;
        _heldPointer = e.Pointer;
        _pressInRoot = e.GetPosition(WorkspaceRoot);
        _maxMove = 0;

        // 按下这一刻的滚动位置。拖动结束时一律回到这里 —— 拖一下不该把页面留在别处。
        // ⚠️ 必须在**按下**时记，不能等接管时再记：触摸可能先微微飘了几像素（没到阈值），
        //    那时 ScrollViewer 已经把页面挪走一点了，等接管再记就等于"认下"了这个偏移。
        _pageScrollOffset = PageScroll.Offset.Y;

        var inSrc = e.GetPosition(src);

        // 替身一开始就跟源元素一样大 —— 这样"抠起来"的那一下和卡片严丝合缝，不会错位
        _srcW = src.Bounds.Width;
        _srcH = src.Bounds.Height;
        _grabRatio = new Point(
            _srcW > 1 ? Math.Clamp(inSrc.X / _srcW, 0, 1) : 0.5,
            _srcH > 1 ? Math.Clamp(inSrc.Y / _srcH, 0, 1) : 0.5);

        MeasureRowsTop();

        _isTouch = e.Pointer.Type == PointerType.Touch;

        if (_isTouch)
        {
            // ⚠️ 触摸**先不抢指针**。手指落在卡片上时，人很可能只是想上下滚页面；
            //    这时候抢走指针 + 把滚动锁掉，整页就再也滚不动了（只能在空白处滑）—— 群里反馈过。
            //    先按住、并确认手指定住了，才判定为"想拖卡片"；没定住就撒手，手势原样留给 ScrollViewer。
            HintPress(true);
            _downAt = DateTime.UtcNow;
            _lastMoveAt = _downAt;
            ArmHoldTimer();
            return;
        }

        // 鼠标 / 笔：没有"上下滑页面"这回事，按下就算想拖，保持原来的即时手感
        _armed = true;
        LockScroll();
        e.Pointer.Capture(src);
        e.Handled = true;                              // 别让外层的滚动条抢走
    }

    /// <summary>
    /// 触摸闸门（每 60ms 检查一次）：按够久 + 手指定住，两个条件都满足才接管指针开始拖。
    /// 条件不满足就继续等；手指滑走了（超过 TouchSlop）直接放弃，把手势让给页面滚动。
    /// ⚠️ 这里拿的是**缓存的 Pointer**，并且捕获包在 try 里 ——
    ///    手指在这个瞬间抬起时 Capture 会抛/失败，忽略即可（随后 PointerReleased 会收尾）。
    /// </summary>
    private void OnHoldTick(object? sender, EventArgs e)
    {
        var timer = (DispatcherTimer)sender!;
        if (_dragId is null || _pressSource is null || _armed || _heldPointer is null)
        {
            timer.Stop();
            return;
        }

        if (_maxMove > TouchSlop)
        {
            Log($"触摸闸门：手指已移动 {_maxMove:F0}px -> 判定为滚动，放弃拖 {_dragId}");
            timer.Stop();
            CancelPress();
            return;
        }

        var now = DateTime.UtcNow;
        if ((now - _downAt).TotalMilliseconds < TouchHoldMs) return;              // 按得还不够久

        var still = (now - _lastMoveAt).TotalMilliseconds >= TouchStillMs;
        if (!still && (now - _downAt).TotalMilliseconds < TouchHoldMaxMs) return; // 手指还在动，再等等

        timer.Stop();
        _armed = true;
        LockScroll();

        // ⚠️⚠️ 原版还要调 CancelDirectManipulations() 让 WinUI 的 ScrollViewer 当场松开触点
        //     （DirectManipulation 会反手抢走我们的捕获）。Avalonia 没有 DirectManipulation
        //     这一套，指针一旦被捕获、移动事件就只发给我们，所以这一步在移植版里不存在。
        try { _heldPointer.Capture(_pressSource); } catch { }
        Log($"触摸闸门到点 -> 接管 {_dragId}");
    }

    /// <summary>
    /// 根节点上的指针移动：闸门期间只统计"手指走了多远、是不是已经定住"。
    /// ⚠️ 挂在根上（handledEventsToo）是因为闸门期间我们**还没捕获指针**，
    ///    卡片自己的 PointerMoved 在手指滑出去之后就收不到了。
    /// </summary>
    private void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragId is null || !ReferenceEquals(e.Pointer, _heldPointer)) return;
        if (_armed) return;                             // 已接管：后面交给卡片自己的 PointerMoved

        var p = e.GetPosition(WorkspaceRoot);
        var d = Math.Abs(p.X - _pressInRoot.X) + Math.Abs(p.Y - _pressInRoot.Y);
        if (d > _maxMove + StillSlop)                   // 真的动了（忽略触摸抖动）→ 重置"定住"计时
        {
            _maxMove = d;
            _lastMoveAt = DateTime.UtcNow;
        }

        if (_isTouch && _maxMove > TouchSlop) CancelPress();   // 手指滑走了 = 想滚页面，不抢
    }

    /// <summary>放弃这次按下（触摸闸门里判定成滚动、或指针提前抬起）：全部状态复位，不动数据、不碰滚动设置。</summary>
    private void CancelPress()
    {
        _holdTimer?.Stop();
        HintPress(false);
        _dragId = null;
        _dragging = false;
        _armed = false;
        _pressSource = null;
        _heldPointer = null;
        _holeSlot = -1;
        _dragSrcIndex = -1;
        _maxMove = 0;
    }

    /// <summary>按下时的轻反馈：卡片暗一点点，让触摸用户知道"已经按住了"，再等半秒就能拖。</summary>
    private void HintPress(bool on)
    {
        if (_pressSource is null) return;
        _pressSource.Opacity = on ? 0.75 : 1;
    }

    private void ArmHoldTimer()
    {
        _holdTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GateTickMs) };
        _holdTimer.Tick -= OnHoldTick;                 // 每次重挂，别叠订阅
        _holdTimer.Tick += OnHoldTick;
        _holdTimer.Start();                            // 每 60ms 看一眼"够久了没、手指定住没有"
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragId is null || !ReferenceEquals(e.Pointer, _heldPointer)) return;
        if (!_armed) return;                            // 触摸还没过闸门，等它（这期间页面该滚还能滚）

        var inRoot = e.GetPosition(WorkspaceRoot);
        if (!_dragging)
        {
            if (Math.Abs(inRoot.X - _pressInRoot.X) + Math.Abs(inRoot.Y - _pressInRoot.Y) < DragSlop) return;

            _dragging = true;
            if (_dragFromPreview) HideSourceRow();       // 预览里拿起来的：这一行先收掉，别和跟手替身"变成两个"
            else if (_pressSource is not null) _pressSource.Opacity = 0.45;   // 库里拖出来的：原位只留个淡影
            ShowGhost();
        }

        e.Handled = true;
        _pointerInLayer = e.GetPosition(DragLayer);
        PlaceGhost();                                   // 尺寸动画可能还没跑完，位置交给每帧回调兜住

        var inStrip = e.GetPosition(PreviewStrip);
        var inside = inStrip.X >= 0 && inStrip.Y >= 0
                     && inStrip.X <= PreviewStrip.Bounds.Width && inStrip.Y <= PreviewStrip.Bounds.Height;

        UpdateHole(inside ? SlotFromPointer(e.GetPosition(PreviewPanel).Y) : -1);

        // 进了预览条就收缩成"预览格子"的样子，离开再变回卡片大小 —— 拖到哪儿就是哪儿的样子
        if (!_dragFromPreview) MorphGhost(inside);

        // 从预览里往外拖：提示"松手就移除"
        RemoveHint.IsVisible = !inside && _dragFromPreview;
    }

    /// <summary>
    /// 从预览里把某一行拿起来：这一行自己先收起来（高度归零 + 全透明），屏幕上只留跟手的那张替身。
    /// ⚠️ 用 Height / Opacity 而**不是**折叠（IsVisible=false）—— 折叠会连带丢掉指针捕获
    ///    （捕获点就在这行里面的格子上），拖动当场就断。
    /// ⚠️ 紧接着把各行的让位偏移**不带动画**地设一遍：这行高度归零后，它后面的行在布局上会立刻往上爬一格，
    ///    而空档正好开在它原来的位置、那些行要留在原地 —— 两者抵消。所以拿起来这一下，屏幕上除了
    ///    "多了一张跟着手走的卡"，别的什么都不该动。
    /// </summary>
    private void HideSourceRow()
    {
        if (_dragSrcIndex < 0 || _dragSrcIndex >= _tiles.Count) return;

        _hiddenRow = _tiles[_dragSrcIndex];
        _hiddenRow.Opacity = 0;
        _hiddenRow.Height = 0;

        // 空档就落在它自己原来的位置（行下标 == 可见位置：可见位置只在"排在它后面"的行上才会减一）
        _holeSlot = _dragSrcIndex;
        ApplyRowOffsets(animate: false);
        AnimatePad();
        ShowHole();
    }

    /// <summary>把"拿起来"的那一行放回去（收尾兜底；正常路径随后会整页重建）。</summary>
    private void RestoreHiddenRow()
    {
        if (_hiddenRow is not null)
        {
            _hiddenRow.Height = TileH;
            _hiddenRow.Opacity = 1;
            _hiddenRow = null;
        }
        foreach (var t in _tiles)
        {
            CancelTween(t);
            SetRowShift(t, 0);
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragId is null || !ReferenceEquals(e.Pointer, _heldPointer)) return;

        if (!_armed)
        {
            // 触摸：还没过闸门就抬手了 —— 那是"点了一下"，库里卡片就加进侧边栏
            var tapId = _dragId;
            var tapFromPreview = _dragFromPreview;
            CancelPress();
            if (!tapFromPreview) AddToEnd(tapId);
            return;
        }

        var id = _dragId;
        var fromPreview = _dragFromPreview;
        var dragged = _dragging;

        var inStrip = e.GetPosition(PreviewStrip);
        var inside = inStrip.X >= 0 && inStrip.Y >= 0
                     && inStrip.X <= PreviewStrip.Bounds.Width && inStrip.Y <= PreviewStrip.Bounds.Height;

        // ⚠️ 这一步必须在 EndDrag 之前算：_dragSrcIndex / _rowsTop 都是拖动期间的状态，收尾时会清掉。
        var index = inside
            ? InsertIndexFromSlot(SlotFromPointer(e.GetPosition(PreviewPanel).Y))
            : -1;

        // ⚠️ 拖动过（场上有替身卡）时：先**留着替身** —— 落位收势（SettleGhost）走完才撤它。
        //    不这么做的话，"提起来"的三样装饰（蓝描边 / 投影 / Opacity 0.95）会在收尾那一帧
        //    同时蒸发、底下的卡同时由灰变亮 —— 突变观感不好。
        //    照上游的三步走：① 目标形态先就位 → ② 装饰退场 → ③ 最后才撤替身。
        var keepGhost = dragged && _ghost is not null;

        // ⚠️ 释放捕获会**同步**触发 PointerCaptureLost → 我们的处理器会去 CancelDrag()，
        //    那里面又 Refresh() 重建列表 —— 等于在收尾到一半时把列表换掉，后面的 MoveTo 踩在新建的对象上。
        //    用 _ending 把这段圈起来：自己收尾的时候，CaptureLost 不参与。
        //    （原版 ReleasePointerCapture → Avalonia 的 Pointer.Capture(null)。）
        _ending = true;
        try { e.Pointer.Capture(null); } catch { }
        _ending = false;
        EndDrag(keepGhost: keepGhost);

        // ① 目标形态先就位（此刻替身还完整盖在上面，看不出底下换了什么）
        if (!dragged)
        {
            HideGhost();
            if (!fromPreview) AddToEnd(id);             // 没拖动 = 点了一下 → 加到末尾
            return;
        }

        if (inside && index >= 0)
        {
            MoveTo(id, index);
        }
        else if (fromPreview)
        {
            _ids.Remove(id);                            // 拖出预览 = 移除
            Save();
            Refresh();
        }
        else
        {
            Refresh();                                  // 从库里拖到空处：当没干（顺手把视觉复原）
        }

        // ② ③ 才让"提起来"的装饰退场，走完再撤替身（撤的时候两者已经长得一模一样）
        if (keepGhost) SettleGhost(HideGhost);
        else HideGhost();
    }

    /// <summary>拖到一半被系统打断（触点被抢、窗口失焦…）：收拾干净，不动数据。</summary>
    private void CancelDrag()
    {
        if (_dragId is null || _ending) return;
        Log($"拖动被打断（{_dragId}）—— 滚动锁扣到手指抬起");
        var midDrag = _dragging;
        EndDrag(keepScrollLocked: midDrag);
        if (midDrag) _latchScroll = true;
        Refresh();
    }

    private void EndDrag(bool keepScrollLocked = false, bool keepGhost = false)
    {
        _holdTimer?.Stop();
        HintPress(false);
        if (!keepGhost) HideGhost();                    // keepGhost：留着替身做"落位收势"（见 SettleGhost）
        HideHole();
        RestoreHiddenRow();
        RemoveHint.IsVisible = false;
        if (_pressSource is not null) _pressSource.Opacity = 1;

        if (_armed)
        {
            if (keepScrollLocked)
            {
                // ⚠️ 这时候**不能**放心把页面交给外层滚动：Avalonia 没有 WinUI 那套
                //    DirectManipulation 攒位移的问题，但"拖完顺手跳一下"同样不该有 ——
                //    所以只把页面钉回按下时的位置，锁留着，等手指抬起再放。
                RestorePageScrollOffset();
            }
            else
            {
                UnlockScroll();
            }
        }

        _dragId = null;
        _dragging = false;
        _armed = false;
        _pressSource = null;
        _heldPointer = null;
        _holeSlot = -1;
        _dragSrcIndex = -1;
        _maxMove = 0;
    }

    /// <summary>把空档合上（收尾兜底；正常路径随后整页重建）。</summary>
    private void HideHole()
    {
        _holeSlot = -1;
        if (_hole is not null) FadeElement(_hole, 0, 90);
        AnimatePad();
    }

    /// <summary>
    /// 拖的时候把整页滚动锁掉：不然触摸拖拽会被外层 ScrollViewer 当"滚动"处理，整页跟着跑。
    /// ⚠️ Avalonia 没有 WinUI 的 ScrollMode.Disabled / DirectManipulation ——
    ///    指针被我们捕获之后，移动事件就不再发给 ScrollViewer，等效于"滚动锁"。
    ///    所以这里什么都不用改，只保留方法（语义锚点：调用点不变）。
    /// </summary>
    private void LockScroll()
    {
    }

    /// <summary>
    /// 把页面滚动位置钉回"按下时"记录的位置。
    /// ⛔ 只写有限值：NaN/Infinity 写进 ScrollViewer.Offset 会让 Avalonia 的 CoerceOffset
    ///    与双向绑定互相触发、直接把栈跑爆（2026-10-18 崩溃 0xc00000fd）。这里顺手挡一道。
    /// </summary>
    private void RestorePageScrollOffset()
    {
        var x = PageScroll.Offset.X;
        if (!double.IsFinite(x)) x = 0;
        var y = _pageScrollOffset;
        if (!double.IsFinite(y)) y = 0;
        PageScroll.Offset = new Vector(x, y);
    }
    private void UnlockScroll()
    {
        _latchScroll = false;
        RestorePageScrollOffset();
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e) => ReleaseScrollLatch();

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e) => ReleaseScrollLatch();

    /// <summary>把"扣住的滚动锁"放开（手指抬起、或又开始了一次新操作）。</summary>
    private void ReleaseScrollLatch()
    {
        if (!_latchScroll) return;
        Log("手指抬起 -> 放开滚动锁");
        UnlockScroll();
    }

    // ── 跟手的那张"替身卡片" ──────────────────────────────────────────────
    //
    // 它有两层内容（库卡片样式 / 预览格子样式）叠在一起，靠透明度交叉切换：
    // 从库里拖出来时是卡片大小、卡片样子；拖进预览条就一边缩小一边换成格子样子。
    // 位置**不是**在移动事件里算的 —— 尺寸是动画在改，移动事件频率又和尺寸动画无关，
    // 两边各算各的就会差一帧、看起来就是"错位"。统一放到每帧回调里算，永远对齐。

    private void ShowGhost()
    {
        if (_dragId is null || SidebarModules.Find(_dragId) is not { } m) return;

        // 从预览里拖出来：本来就是格子体积；从库里拖：先用卡片的真实体积
        _ghostTileMode = _dragFromPreview;
        var w = _ghostTileMode ? TileW : (_srcW > 1 ? _srcW : TileW);
        var h = _ghostTileMode ? TileH : (_srcH > 1 ? _srcH : TileH);

        _ghostCard = GhostCardContent(m);
        _ghostTile = GhostTileContent(m);
        _ghostCard.Opacity = _ghostTileMode ? 0 : 1;
        _ghostTile.Opacity = _ghostTileMode ? 1 : 0;

        var layers = new Grid();
        layers.Children.Add(_ghostCard);
        layers.Children.Add(_ghostTile);

        var ghost = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(8),
            Background = Views.SidebarBrush.Get(this, "ModCardBg"),
            BorderBrush = Views.SidebarBrush.Get(this, "ModAccent"),
            BorderThickness = new Thickness(1.5),
            Opacity = 0.95,
            Child = layers,
            // ⚠️ 原版是 ThemeShadow + Translation(0,0,32)（WinUI 合成器的 3D 投影）；
            //    Avalonia 用 BoxShadow 还原同一观感（向上浮起的投影）。
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 8, Blur = 24, Color = Color.FromArgb(60, 0, 0, 0) }),
        };

        _ghost = ghost;
        DragLayer.Children.Add(ghost);
        HookGhostFrame();
        PlaceGhost();
    }

    /// <summary>ghost 里的"库卡片"层（横排：图标 + 名称 / 说明）。</summary>
    private Control GhostCardContent(SidebarModule m)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = m.Name,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Views.SidebarBrush.Get(this, "ModText")
        });
        text.Children.Add(new TextBlock
        {
            Text = m.Hint,
            FontSize = 11.5,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Views.SidebarBrush.Get(this, "ModTextDim")
        });

        // ⚠️ 原版 ColumnSpacing=12 → 文本列自带 12 的左边距
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center
        });
        text.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    /// <summary>ghost 里的"预览格子"层（竖排：图标 + 短名，跟真侧边栏一个模样）。</summary>
    private Control GhostTileContent(SidebarModule m)
    {
        var content = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 19,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = m.ShortName,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Views.SidebarBrush.Get(this, "ModText")
        });
        return content;
    }

    /// <summary>
    /// 把 ghost 在「库卡片尺寸」和「预览格子尺寸」之间平滑过渡（进/出预览条时切）。
    /// ⚠️ 原版是 Storyboard + DoubleAnimation（依赖动画）；Avalonia 没有 Storyboard，
    ///    尺寸/透明度动画统一并进本页自己的补间引擎（时长、缓动照搬）。
    /// </summary>
    private void MorphGhost(bool toTile)
    {
        if (_ghost is null || _ghostTileMode == toTile) return;
        _ghostTileMode = toTile;

        var fromW = _ghost.Width;
        var fromH = _ghost.Height;
        var toW = toTile ? TileW : (_srcW > 1 ? _srcW : TileW);
        var toH = toTile ? TileH : (_srcH > 1 ? _srcH : TileH);

        Tween01(_ghost, MorphMs, easeInOut: false, p =>
        {
            if (_ghost is null) return;
            _ghost.Width = fromW + (toW - fromW) * p;
            _ghost.Height = fromH + (toH - fromH) * p;
        });

        if (_ghostCard is not null) FadeElement(_ghostCard, toTile ? 0 : 1, MorphMs / 2);
        if (_ghostTile is not null) FadeElement(_ghostTile, toTile ? 1 : 0, MorphMs / 2);
    }

    private void HookGhostFrame()
    {
        if (_ghostFrameHooked) return;
        // ⚠️ 原版挂 CompositionTarget.Rendering（WinUI 合成器的每帧回调）；
        //    Avalonia 里等价的公开入口不稳定，用 15ms 的 DispatcherTimer 兜住（≈60fps，与补间同款）。
        _ghostFrameTick ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _ghostFrameTick.Tick -= OnGhostFrame;
        _ghostFrameTick.Tick += OnGhostFrame;
        _ghostFrameTick.Start();
        _ghostFrameHooked = true;
    }

    private void UnhookGhostFrame()
    {
        if (!_ghostFrameHooked) return;
        _ghostFrameTick?.Stop();
        _ghostFrameHooked = false;
    }

    /// <summary>
    /// 每帧把 ghost 摆到"指针减去抓点比例"的位置。
    /// ⚠️ 用 Bounds（布局后的真值），不是 Width —— 后者是动画的目标值，
    ///    在 150ms 的收缩过程里读它，位置会和看得见的尺寸对不上，又变成错位。
    ///    （原版读 ActualWidth / ActualHeight；Avalonia 的对应物是 Bounds.Width / Bounds.Height。）
    /// </summary>
    private void OnGhostFrame(object? sender, EventArgs e) => PlaceGhost();

    private void PlaceGhost()
    {
        if (_ghost is null) return;
        var w = _ghost.Bounds.Width > 0.5 ? _ghost.Bounds.Width : _ghost.Width;
        var h = _ghost.Bounds.Height > 0.5 ? _ghost.Bounds.Height : _ghost.Height;
        Canvas.SetLeft(_ghost, _pointerInLayer.X - _grabRatio.X * w);
        Canvas.SetTop(_ghost, _pointerInLayer.Y - _grabRatio.Y * h);
    }

    private void HideGhost()
    {
        UnhookGhostFrame();
        if (_ghost is null) return;
        DragLayer.Children.Remove(_ghost);
        _ghost = null;
        _ghostCard = null;
        _ghostTile = null;
    }

    /// <summary>
    /// 落位后的"收势"：把提起来的那几样装饰退场（透明度补满 + 可选的"轻落一下"收缩），
    /// 走完才把替身撤掉。
    ///
    /// 为什么要有这一步：落位若是一帧里 <c>HideGhost()</c> + <c>Refresh()</c>
    /// 直接交接 —— "提起来"的三样标记（蓝描边 1.5px、投影、Opacity 0.95）在**一帧之内**同时蒸发，
    /// 底下的卡同时由灰变亮，就是那下突变。拆成"先就位、再收势、最后撤替身"三步才干净。
    ///
    /// ⚠️「轻落一下」（「动画方案」选了它才有）：替身先轻微下沉再缓出复位。
    ///    选了「平滑收势」时 <see cref="_dropDip"/> 就是 1.0，整段跳过 —— 别起一个原地不动的动画白占资源。
    /// ⚠️ 上游这段走 Composition 的关键帧动画（Scale.X/Y 上挂着 PopGhost 的动画，基础值会被盖住）；
    ///    本仓库的替身没有 Composition 那层浮起动画，直接用 RenderTransform 缩放即可，观感一致。
    /// ⚠️ 纯装饰：一律 try/catch —— 坏了顶多收势不好看，绝不能影响交接。
    /// </summary>
    private void SettleGhost(Action done)
    {
        if (_ghost is not { } g) { done(); return; }

        UnhookGhostFrame();                 // 别再让它每帧跟着指针摆 —— 就定在松手那一格收势
        _flying = true;                     // 收势期间挡住新的按下（见 BeginPress）

        var fromOpacity = g.Opacity;

        StartTween(g, t =>
        {
            try
            {
                g.Opacity = fromOpacity + (1.0 - fromOpacity) * t;

                // 「轻落一下」：0 → 最低点（压下去）→ 缓出复位（尾巴长）
                if (_dropDip < 0.999)
                {
                    var scale = t < DipAt
                        ? 1.0 + (_dropDip - 1.0) * (t / DipAt)
                        : _dropDip + (1.0 - _dropDip) * EaseOutCubic((t - DipAt) / (1 - DipAt));
                    g.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                    g.RenderTransform = new ScaleTransform(scale, scale);
                }
            }
            catch { /* 纯装饰 */ }
        }, 0, 1, SettleMs, easeInOut: false, done: () =>
        {
            _flying = false;                // ⚠️ 闸门等替身真的收掉再解
            done();
        });
    }

    // ── 让位：行不动位，靠每行自己的偏移；空档画在浮层上 ──────────────────────
    //
    // 两套坐标，别混：
    //   · 「行下标 k」= _tiles / _ids 里的下标 —— 整个拖动过程中**始终不变**（只有落位时才改 _ids）
    //   · 「可见位置 v」= 把被拿起来的那一行摘掉之后重新数的位置
    // 某一行的让位偏移 = 空档在它上面（v >= 空档位置）就往下退一格，否则不动。
    //
    // ⚠️ 为什么不把空档做成 StackPanel 里的一个元素（老做法）：那样空档每跨过一行，那一行是被**布局**
    //    瞬间顶走的，没有中间过程 —— 用户看到的就是"截屏自己突变到上面去了"。

    /// <summary>可见行的个数（被拿起来的那一行不算）。</summary>
    private int VisibleCount => _tiles.Count - (_dragSrcIndex >= 0 ? 1 : 0);

    /// <summary>行下标 → 可见位置。</summary>
    private int VisibleIndex(int k) => _dragSrcIndex >= 0 && k > _dragSrcIndex ? k - 1 : k;

    /// <summary>这一行该偏移多少：正数 = 往下退。</summary>
    /// <remarks>
    /// 被拿起来那一行的高度已经归零，所以**布局自己就把它后面的行往上收了一格**，
    /// 这里只需要再加"空档造成的下退"。别再补一次"往上" —— 那会和布局的收拢重复掉落。
    /// </remarks>
    private double RowOffset(int k) =>
        _holeSlot >= 0 && VisibleIndex(k) >= _holeSlot ? GapDip : 0;

    /// <summary>把所有行挪到当前让位状态该在的位置。animate=false 用于"刚拿起来"那一下（必须瞬时就位）。</summary>
    private void ApplyRowOffsets(bool animate)
    {
        for (var k = 0; k < _tiles.Count; k++)
        {
            if (k == _dragSrcIndex) continue;           // 被拿起来那行正跟手，不参与让位
            SlideRow(_tiles[k], RowOffset(k), animate);
        }
    }

    /// <summary>
    /// 指针落在第几个可见位置（0 = 第一行上面，VisibleCount = 最后一行下面）。
    /// 行高固定 56、行距 3，所以直接按格子推 —— 不去量每行的实际位置：量出来的位置带着它自己的让位偏移，
    /// 那正是老写法"落点忽上忽下"的来源。
    /// </summary>
    private int SlotFromPointer(double yInPanel)
    {
        for (var v = 0; v < VisibleCount; v++)
        {
            if (yInPanel < _rowsTop + v * GapDip + TileH / 2) return v;
        }
        return VisibleCount;
    }

    /// <summary>可见位置 → 插回 _ids 的下标（被拿起来的那一行自己占着一个下标，要跳过去）。</summary>
    private int InsertIndexFromSlot(int slot) =>
        slot + (_dragSrcIndex >= 0 && slot >= _dragSrcIndex ? 1 : 0);

    /// <summary>量第一行在 PreviewPanel 里的 Y —— 空档画在哪儿、指针落在第几格，都靠它。</summary>
    private void MeasureRowsTop()
    {
        _rowsTop = 0;
        if (PreviewPanel.Children.Count <= 1) return;
        if (PreviewPanel.Children[1] is not Control first) return;
        // ⚠️ Avalonia 的 TransformToVisual 返回可空 Matrix?（两元素不同树时为 null）：
        //    用它把原点变换过去取 Y。
        _rowsTop = first.TransformToVisual(PreviewPanel)?.Transform(new Point(0, 0)).Y ?? 0;
    }

    /// <summary>
    /// 空档挪到第 slot 个可见位置（-1 = 合上，例如指针拖出了预览条）。
    /// ⚠️ 传进来的必须是**可见位置**，别直接塞行下标。
    /// </summary>
    private void UpdateHole(int slot)
    {
        if (slot == _holeSlot) return;
        _holeSlot = slot;
        Log($"空档 -> {slot}（可见 {VisibleCount} 行 / 整体 {_tiles.Count} 行）");

        ApplyRowOffsets(animate: true);
        AnimatePad();
        ShowHole();
    }

    /// <summary>空档提示框：跟行一样大小，画在浮层上（在行的下面一层）。</summary>
    private void ShowHole()
    {
        if (_holeSlot < 0)
        {
            if (_hole is not null) FadeElement(_hole, 0, 110);
            return;
        }

        if (_hole is null)
        {
            _hole = new Border
            {
                Width = TileW,
                Height = TileH,
                CornerRadius = new CornerRadius(6),
                Background = Views.SidebarBrush.Get(this, "ModHoverBg"),
                BorderBrush = Views.SidebarBrush.Get(this, "ModAccent"),
                BorderThickness = new Thickness(1),
                Opacity = 0
            };
            HoleLayer.Children.Add(_hole);
        }

        // 位置是**瞬时**换的：空档换格时，被跨过的那一行正好滑过来把它盖住、再露出来，
        // 看着就是"缝被填上、又在下一格重新裂开"。给空档自己也做滑动，反而会和行的动画对不齐。
        Canvas.SetLeft(_hole, 0);
        Canvas.SetTop(_hole, _rowsTop + _holeSlot * GapDip);
        FadeElement(_hole, 1, 110);
    }

    /// <summary>末尾垫片：空档打开时补一格高度（预览条跟着变长），合上时收回去。</summary>
    private void AnimatePad()
    {
        if (_pad is not { } pad) return;
        var to = _holeSlot >= 0 ? GapDip : 0;
        if (Math.Abs(pad.Height - to) < 0.5) return;
        var from = pad.Height;
        Tween01(pad, SlotMs, easeInOut: false, p => pad.Height = from + (to - from) * p);
    }

    // ── 位移补间：自己按帧插值（别改回 TranslateTransform） ─────────────────
    //
    // 为什么行位移没法用动画、只能这样一帧一帧算：**见下面 <see cref="RowShift"/> 的注释** ——
    // 真正的自变量是"位移有没有到达自身高度"，到达了就整片不重画。
    // 所以行位移只能改 Margin，而 Margin 是布局属性，没有对应的 Animation 类型，只能自己插值。
    //
    // ⚠️ 别重走这两次误判（2026-09-29 各浪费一轮）：
    //    ① 以为"漏了 EnableDependentAnimation"；② 以为"照抄 MainWindow.PlaySheetAnimation 的写法就行"。
    //    两次的依赖属性值都在逐帧正常变化，屏幕却一动不动。
    // （移植版里尺寸 / 透明度动画也统一走这套补间 —— Avalonia 没有 Storyboard，见 MorphGhost 的注释。）

    private sealed class SlideTween
    {
        public object Key = null!;              // 补间的归属（通常是控件本身）；同 key 的新补间顶掉旧的
        public Action<double> Apply = _ => { };
        public double From;
        public double To;
        public int Ms;
        public long StartMs;
        public bool EaseInOut;
        public Action? Done;
    }

    private static readonly List<SlideTween> _tweens = new();
    private static DispatcherTimer? _tweenTick;
    private static DispatcherTimer? _ghostFrameTick;

    /// <summary>
    /// 读 / 写一行的让位偏移。
    ///
    /// ⚠️⚠️ **偏移走 Margin，不走 RenderTransform**（2026-09-29 实测，这条是整件事的根）：
    ///    只要用 <c>TranslateTransform.Y</c> 把一行挪到"整个离开它自己那一格"（我们的让位恰好就是挪一格 = 59 = 行高 + 间距），
    ///    在 WinUI 3 上这行就**整片不再重画** —— 依赖属性的值是对的（TransformToVisual 读出来分毫不差），
    ///    但屏幕上一片空白。用户看到的就是「一旦我下滑，剩下的组件全部划消失了」。
    ///    对照实验（同一帧、同一数值 30）：走 RenderTransform 但没离开格子的两行**画得出来**；
    ///    整格离开的两行**完全看不到**。改成 Margin 就正常 —— 它是布局属性，走的是和 Height 同一条必然重画的路径。
    ///    负的 Bottom 刚好把 Top 顶掉，所以这一行总占高不变、后面的行不会被顶走。
    ///    （Avalonia 的布局也是 Margin 驱动，同一招照搬。）
    /// </summary>
    private static double RowShift(Control row) => row.Margin.Top;

    private static void SetRowShift(Control row, double v)
    {
        row.Margin = new Thickness(0, v, 0, -v);
    }

    /// <summary>把行挪到目标偏移。animate=false 直接落值（用于"刚拿起来"那一下）。</summary>
    private void SlideRow(Control row, double to, bool animate)
    {
        if (!animate)
        {
            CancelTween(row);
            SetRowShift(row, to);
            return;
        }

        var from = RowShift(row);
        if (Math.Abs(from - to) < 0.5) return;

        StartTween(row, v => SetRowShift(row, v), from, to, SlotMs, easeInOut: false, done: null);
    }

    /// <summary>0→1 的归一化补间（尺寸 / 透明度 / 垫片高度都用它）。</summary>
    private static void Tween01(object key, int ms, bool easeInOut, Action<double> apply) =>
        StartTween(key, apply, 0, 1, ms, easeInOut, null);

    /// <summary>起一个补间。同一 key 上已有的补间被顶掉（后发制人）。</summary>
    private static void StartTween(object key, Action<double> apply, double from, double to, int ms,
                                   bool easeInOut, Action? done)
    {
        CancelTween(key);
        _tweens.Add(new SlideTween
        {
            Key = key,
            Apply = apply,
            From = from,
            To = to,
            Ms = ms,
            StartMs = Environment.TickCount64,
            EaseInOut = easeInOut,
            Done = done
        });
        EnsureTweenTick();
    }

    private static void CancelTween(object key)
    {
        for (var i = _tweens.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_tweens[i].Key, key)) _tweens.RemoveAt(i);
        }
    }

    private static void EnsureTweenTick()
    {
        if (_tweenTick is null)
        {
            _tweenTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            _tweenTick.Tick += (_, _) => StepTweens();
        }
        if (!_tweenTick.IsEnabled) _tweenTick.Start();
    }

    private static void StepTweens()
    {
        for (var i = _tweens.Count - 1; i >= 0; i--)
        {
            var tw = _tweens[i];
            var p = tw.Ms <= 0 ? 1 : Math.Min(1, (Environment.TickCount64 - tw.StartMs) / (double)tw.Ms);
            var e = tw.EaseInOut ? EaseInOutCubic(p) : EaseOutCubic(p);
            tw.Apply(tw.From + (tw.To - tw.From) * e);

            if (p >= 1)
            {
                _tweens.RemoveAt(i);
                tw.Done?.Invoke();      // ⚠️ 放在移除之后：回调里可能 Refresh()（整列表换掉）
            }
        }
        if (_tweens.Count == 0) _tweenTick?.Stop();
    }

    private static double EaseOutCubic(double p) => 1 - Math.Pow(1 - p, 3);

    private static double EaseInOutCubic(double p) =>
        p < 0.5 ? 4 * p * p * p : 1 - Math.Pow(-2 * p + 2, 3) / 2;

    /// <summary>
    /// 透明度淡入淡出（原版 Storyboard + FillBehavior.Stop 的等价物）：
    /// 先把基准值写成目标值，再用补间从旧值滑过去，动画结束正好落在基准值上。
    /// </summary>
    private static void FadeElement(Control el, double to, int ms)
    {
        if (Math.Abs(el.Opacity - to) < 0.01) return;
        var from = el.Opacity;
        el.Opacity = to;                                // 基准值 = 目标值：动画跑完自动交还给它
        Tween01(el, ms, easeInOut: false, p => el.Opacity = from + (to - from) * p);
    }

    /// <summary>指针是不是按在某个可点控件上（那些小按钮要自己处理点击，别被拖拽抢走）。
    /// ⚠️ Avalonia 11 没有 WinUI 的 ButtonBase 基类可用，这里枚举预览里实际会用到的可点控件。</summary>
    private static bool InsideButton(object? src)
    {
        var d = src as Visual;
        while (d is not null)
        {
            // 原版判 ButtonBase；Avalonia 里等价覆盖：Button（操作按钮）+ ToggleSwitch（底部五颗开关）
            if (d is Button or ToggleSwitch) return true;
            d = d.GetVisualParent();
        }
        return false;
    }

    /// <summary>拖拽过程的流水账（出问题看 %LOCALAPPDATA%\ClassSoftwareHub\layout.log）。</summary>
    private void Log(string text)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassSoftwareHub");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "layout.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {text}{Environment.NewLine}");
        }
        catch
        {
            // 日志写不进去就算了
        }
    }

    private void MoveTo(string id, int index)
    {
        var from = _ids.IndexOf(id);
        if (from >= 0)
        {
            if (from < index) index--;                  // 先摘后插，位置要减一
            _ids.RemoveAt(from);
        }

        index = Math.Clamp(index, 0, _ids.Count);
        _ids.Insert(index, id);
        Save();
        Refresh();
    }
}
