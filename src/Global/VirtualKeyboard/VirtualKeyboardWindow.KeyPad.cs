using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Services.VirtualKeyboard;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class VirtualKeyboardWindow : Window
{
    // ── 键帽 ────────────────────────────────────────────────

    /// <summary>
    /// 一个键帽。**就是一颗真的系统按钮**（可锁定的用 <see cref="ToggleButton"/>）——
    /// 不设 <c>Style</c>、不设任何颜色，模板 / 圆角 / 悬停 / 按下 / 焦点全由系统给。
    /// Avalonia 没有 WPF 那个 ButtonBase（ToggleButton 直接继承 Button），字段类型用 Button。
    /// </summary>
    private sealed class KeyPad
    {
        private readonly VirtualKeyboardWindow _owner;
        private readonly Button _button;
        private readonly TextBlock _caption;
        private readonly TextBlock? _top;

        public KeyDef Def { get; }

        public Control Element => _button;

        public KeyPad(VirtualKeyboardWindow owner, KeyDef def, double fontScale, double keyHeight)
        {
            _owner = owner;
            Def = def;

            var content = new Grid();

            if (def.Top.Length > 0)
            {
                // 精简模式把数字印在字母键的上方 —— 系统那个键盘就是这么干的。
                _top = new TextBlock
                {
                    Text = def.Top,
                    FontSize = TopFontDip * fontScale,
                    Opacity = 0.6,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                    Margin = new Thickness(0, 4, 0, 0),
                    IsHitTestVisible = false,
                };
                content.Children.Add(_top);
            }

            _caption = new TextBlock
            {
                Text = def.Caption(false),
                FontSize = CaptionFontDip * fontScale,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            content.Children.Add(_caption);

            var latchable = def.Role is KeyRole.Modifier or KeyRole.Shift or KeyRole.Caps;
            _button = latchable ? new ToggleButton() : new Button();

            // 系统 Button 默认 MinWidth 很大。键帽是 Star 分列的，不清零整盘会被撑爆。
            _button.MinWidth = 0;
            _button.MinHeight = 0;
            _button.Padding = new Thickness(0);
            _button.Margin = new Thickness(0, 0, KeyGapDip, KeyGapDip);   // 代替原版 Grid 的行/列间距
            _button.Height = keyHeight;
            _button.CornerRadius = new CornerRadius(KeyCornerDip);
            _button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            _button.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
            _button.Content = content;
            _button.Click += OnClick;

            // 无障碍名 —— 自动验证脚本靠它认键。
            Avalonia.Automation.AutomationProperties.SetName(_button, def.Accessible);
            Avalonia.Automation.AutomationProperties.SetAutomationId(_button, "kbd-" + def.Accessible);
            ToolTip.SetTip(_button, def.Accessible);
        }

        /// <summary>行高变化时同步键帽自身高度（ApplyScale 调）。</summary>
        public void SetKeyHeight(double height) => _button.Height = height;

        private void OnClick(object? sender, RoutedEventArgs e) => _owner.HandleKey(Def);

        /// <summary>按当前上档 / 粘滞状态刷新显示。可锁定的键帽顺便把点亮态同步给系统模板。</summary>
        public void ApplyState(bool shiftOn, bool capsOn, ushort stickyMod, double fontScale)
        {
            _caption.FontSize = CaptionFontDip * fontScale;
            if (_top is not null) _top.FontSize = TopFontDip * fontScale;

            var upperNow = shiftOn || (capsOn && KeyCode.IsLetter(Def.Vk));
            _caption.Text = Def.Caption(upperNow);

            if (_button is ToggleButton toggle)
            {
                toggle.IsChecked = Def.Role switch
                {
                    KeyRole.Shift => shiftOn,
                    KeyRole.Caps => capsOn,
                    KeyRole.Modifier => stickyMod == Def.Vk,
                    _ => false,
                };
            }
        }
    }
}
