using System;
using System.Collections.Generic;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

public sealed partial class ImageColorToolPage : PageBase
{
    // ══════════════════════════ 取色算法（移植 imageColors.ts）══════════════════════════

    private readonly record struct Rgb(int R, int G, int B);

    private readonly record struct Hsl(int H, int S, int L);

    private sealed record Variant(string Key, string Label, double Delta, Hsl Hsl, string Hex, Color Color);

    private sealed record Palette(
        string SeedHex, Hsl SeedHsl, Color SeedColor, IReadOnlyList<Variant> Variants);

    /// <summary>主入口：从缩放后的像素里提取柔和配色（跟网页版逐行对齐）。</summary>
    private static Palette? ExtractPalette(List<Rgb> pixels)
    {
        if (pixels.Count == 0) return null;

        var total = pixels.Count;
        var boxes = MedianCut(pixels, TargetClusters);

        // 候选色打分：频率 × 饱和度权重 × 亮度权重 ×「中等饱和度」加分
        var candidates = new List<(Rgb Rgb, Hsl Hsl, double Score)>();
        foreach (var box in boxes)
        {
            var rgb = AverageColor(box);
            var hsl = RgbToHsl(rgb.R, rgb.G, rgb.B);
            var s = hsl.S / 100.0;
            var l = hsl.L / 100.0;
            var frequency = box.Count / (double)total;

            var satWeight = s < 0.1 ? 0.15 : 1.0;                       // 灰扑扑的压到 0.15
            var lightWeight = l < 0.12 || l > 0.88 ? 0.25 : 1.0;        // 太暗/太亮的压到 0.25
            var midSatBonus = 1 + 0.6 * (1 - Math.Min(1, Math.Abs(s - 0.55) / 0.45));

            candidates.Add((rgb, hsl, frequency * satWeight * lightWeight * midSatBonus));
        }
        if (candidates.Count == 0) return null;

        var seed = candidates[0];
        foreach (var item in candidates)
            if (item.Score > seed.Score) seed = item;

        // 把种子色夹进柔和区间：亮度 25–75，饱和度 30–85
        var baseHsl = new Hsl(
            seed.Hsl.H,
            (int)Clamp(seed.Hsl.S, BaseSMin, BaseSMax),
            (int)Clamp(seed.Hsl.L, BaseLMin, BaseLMax));

        var variants = new List<Variant>();
        foreach (var (key, label, delta) in Variants)
        {
            var l = Clamp(baseHsl.L + delta, 0, 100);
            // 饱和度随亮度轻微反向调整：越亮越降饱和，越暗略微提饱和
            var s = Clamp(baseHsl.S - delta * 0.4, 0, 100);
            var hsl = new Hsl(baseHsl.H, R(s), R(l));
            var rgb = HslToRgb(hsl.H, hsl.S, hsl.L);
            variants.Add(new Variant(key, label, delta, hsl, HexOf(rgb), ToColor(rgb)));
        }

        return new Palette(
            HexOf(seed.Rgb), seed.Hsl, ToColor(seed.Rgb), variants);
    }

    /// <summary>
    /// 中位切分法：反复挑「颜色跨度最大」的区域，按跨度最大的通道排序后从中间切开，
    /// 直到切出 target 个区域（或再也切不动）。
    /// </summary>
    private static List<List<Rgb>> MedianCut(List<Rgb> pixels, int target)
    {
        var boxes = new List<List<Rgb>> { pixels };
        while (boxes.Count < target)
        {
            var pick = -1;
            var maxRange = -1;
            for (var i = 0; i < boxes.Count; i++)
            {
                if (boxes[i].Count < 2) continue;
                var range = BoxRange(boxes[i]).Range;
                if (range > maxRange) { maxRange = range; pick = i; }
            }
            if (pick < 0) break;

            var box = boxes[pick];
            boxes.RemoveAt(pick);
            var channel = BoxRange(box).Channel;
            box.Sort((a, b) => Channel(a, channel) - Channel(b, channel));
            var mid = box.Count / 2;
            boxes.Add(box.GetRange(0, mid));
            boxes.Add(box.GetRange(mid, box.Count - mid));
        }
        return boxes.Where(b => b.Count > 0).ToList();
    }

    private static (int Range, int Channel) BoxRange(List<Rgb> box)
    {
        int rMin = 255, rMax = 0, gMin = 255, gMax = 0, bMin = 255, bMax = 0;
        foreach (var (r, g, b) in box)
        {
            if (r < rMin) rMin = r;
            if (r > rMax) rMax = r;
            if (g < gMin) gMin = g;
            if (g > gMax) gMax = g;
            if (b < bMin) bMin = b;
            if (b > bMax) bMax = b;
        }
        var rr = rMax - rMin;
        var gr = gMax - gMin;
        var br = bMax - bMin;
        var range = Math.Max(rr, Math.Max(gr, br));
        var channel = range == rr ? 0 : range == gr ? 1 : 2;
        return (range, channel);
    }

    private static int Channel(Rgb c, int index) => index switch
    {
        0 => c.R,
        1 => c.G,
        _ => c.B,
    };

    private static Rgb AverageColor(List<Rgb> box)
    {
        long r = 0, g = 0, b = 0;
        foreach (var (pr, pg, pb) in box) { r += pr; g += pg; b += pb; }
        var n = box.Count > 0 ? box.Count : 1;
        return new Rgb(R(r / (double)n), R(g / (double)n), R(b / (double)n));
    }

    /// <summary>RGB(0–255) → HSL(h 0–360, s/l 0–100)</summary>
    private static Hsl RgbToHsl(int r, int g, int b)
    {
        var rn = r / 255.0;
        var gn = g / 255.0;
        var bn = b / 255.0;
        var max = Math.Max(rn, Math.Max(gn, bn));
        var min = Math.Min(rn, Math.Min(gn, bn));
        var l = (max + min) / 2;
        double h = 0, s = 0;
        if (max != min)
        {
            var d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == rn) h = (gn - bn) / d + (gn < bn ? 6 : 0);
            else if (max == gn) h = (bn - rn) / d + 2;
            else h = (rn - gn) / d + 4;
            h *= 60;
        }
        return new Hsl(R(h), R(s * 100), R(l * 100));
    }

    /// <summary>HSL(h 0–360, s/l 0–100) → RGB(0–255)</summary>
    private static Rgb HslToRgb(double h, double s, double l)
    {
        var hn = ((h % 360) + 360) % 360 / 360.0;
        var sn = Clamp(s, 0, 100) / 100.0;
        var ln = Clamp(l, 0, 100) / 100.0;
        if (sn == 0)
        {
            var v = R(ln * 255);
            return new Rgb(v, v, v);
        }
        var q = ln < 0.5 ? ln * (1 + sn) : ln + sn - ln * sn;
        var p = 2 * ln - q;

        double Hue(double t)
        {
            var tt = t;
            if (tt < 0) tt += 1;
            if (tt > 1) tt -= 1;
            if (tt < 1.0 / 6) return p + (q - p) * 6 * tt;
            if (tt < 1.0 / 2) return q;
            if (tt < 2.0 / 3) return p + (q - p) * (2.0 / 3 - tt) * 6;
            return p;
        }

        return new Rgb(
            R(Hue(hn + 1.0 / 3) * 255),
            R(Hue(hn) * 255),
            R(Hue(hn - 1.0 / 3) * 255));
    }
}
