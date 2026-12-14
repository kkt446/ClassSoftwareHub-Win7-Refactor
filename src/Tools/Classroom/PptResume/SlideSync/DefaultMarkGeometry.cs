using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

// SyncSettings 拆分：滑条默认值刻度线的几何换算。

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>
    /// 滑条上「出厂默认值在哪」那根短线的位置换算（2026-10-31 任务B）。
    /// 纯数学、不碰 Avalonia：界面把滑条的实际宽度喂进来，得到短线的左边距。
    /// 为什么要它：Avalonia 11 的 Slider 没有原生默认值标记，只能在同一个 Grid 里叠一条 2px 的 Border，
    /// 而它落在哪儿必须同时跟着「滑条长度」「最小值/最大值」「当前宽度」换算 —— 换个窗口宽度还写死像素就偏了。
    /// </summary>
    public static class DefaultMarkGeometry
    {
        /// <summary>刻度线宽度（与两个界面里 Border 的 Width="2" 一致）。</summary>
        public const double MarkWidth = 2;

        /// <summary>滑块半径（Fluent 的拇指约 20px 宽），拇指中心走不到滑条两头，所以两端各留这么多。</summary>
        public const double ThumbRadius = 10;

        /// <summary>
        /// 算出刻度线左边距：<c>inset + 百分比 * (宽度 - 2*inset) - 线宽/2</c>，
        /// 再夹到 <c>[0, 宽度-线宽]</c>（宽度未知/太窄/范围非法时返回 0，不让界面炸）。
        /// </summary>
        public static double Offset(double width, double min, double max, double value)
        {
            if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0) return 0;
            if (double.IsNaN(min) || double.IsNaN(max) || double.IsInfinity(min) || double.IsInfinity(max)) return 0;
            if (max <= min) return 0;
            if (double.IsNaN(value)) value = min;

            double fraction = (value - min) / (max - min);
            if (fraction < 0) fraction = 0;
            if (fraction > 1) fraction = 1;

            double travel = width - 2 * ThumbRadius;
            if (travel < 0) travel = 0;
            double left = ThumbRadius + fraction * travel - MarkWidth / 2;

            double maxLeft = width - MarkWidth;
            if (maxLeft < 0) maxLeft = 0;
            if (left < 0) left = 0;
            if (left > maxLeft) left = maxLeft;
            return left;
        }

        /// <summary>默认值在整条滑条上的百分比（0–100），写日志和报告时好读。</summary>
        public static double Percent(double min, double max, double value)
        {
            if (max <= min) return 0;
            double f = (value - min) / (max - min);
            if (f < 0) f = 0;
            if (f > 1) f = 1;
            return f * 100;
        }

        /// <summary>把 "最小,最大,默认值" 这样的 ConverterParameter 拆成三个数；拆不动返回 false。</summary>
        public static bool TryParseParameter(string? parameter, out double min, out double max, out double value)
        {
            min = 0;
            max = 0;
            value = 0;
            if (string.IsNullOrWhiteSpace(parameter)) return false;
            var parts = parameter!.Split(',');
            if (parts.Length < 3) return false;
            // 界面上的小数点可能是逗号（某些区域设置），这里只认点号，和 XAML 里写的保持一样。
            if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out min)) return false;
            if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out max)) return false;
            if (!double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
            return true;
        }
    }
}
