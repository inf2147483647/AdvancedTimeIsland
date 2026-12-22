// 液态玻璃「逐字自动反色」文字（进程内 / 独立进程共用）。
// 需求：液态玻璃上的文本逐字判断其背后画面的深浅，自动在黑色 / 白色之间切换；
//   仅当该文本"未自定义颜色"时生效——「自定义字体颜色」关闭，或开启但选的是纯白/纯黑（自动反色本身的两种取值）时启用
//   （模型 AutoContrastText）；选了其它自定义颜色由宿主置 false；「按学科分色」命中的课程名
//   （SubjectColorArgb != 0）与强调色标题保持原色、不参与反色。
// 背景数据来自 FloatScheduleGlassBackdrop 随帧发布的色格表（卡片坐标系，归一化 0~1）：采样线程把
// 「折射帧(src-over)叠在实时桌面抓屏源上」的实际可见背景降采样成 64×N 色格（折射帧中部全透明，
// 只读它会得到清零的透明黑——不能用）；这里把 TextBlock 拆成逐字 Run，利用 TextLayout 拿到每个字的
// 实际包围盒 → 取该字区域的平均背景色
// （叠加当前行高亮 / 间色底 / 课间底色）→ 按 WCAG 相对亮度选择对比度更高的黑字或白字。
using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>单个自适应文本：逐字 Run + 背景采样所需的几何缓存。</summary>
public sealed class FloatScheduleAdaptiveText
{
    // 纯黑字与纯白字对同一背景的 WCAG 对比度相等点：相对亮度 L ≈ 0.1791。
    // L 高于它 → 背景偏浅，黑字对比度更高；低于它 → 背景偏深，白字对比度更高。
    const double BlackTextLuminanceThreshold = 0.1791;

    readonly TextBlock _block;
    readonly IBrush? _fallbackBrush;
    readonly uint _overlayArgb;
    readonly double _overlayAlpha;
    readonly double _overlayR, _overlayG, _overlayB;
    readonly List<Run> _runs = new();
    readonly List<int> _runStarts = new();
    readonly List<int> _runLengths = new();
    byte[] _state = Array.Empty<byte>();   // 0=回退色 1=黑 2=白

    // 几何缓存：TextLayout 引用或控件尺寸变化时重建（整表重建 / 字号 / 字重 / 文本变化）
    TextLayout? _cachedLayout;
    Size _cachedBlockSize;
    double[]? _rx, _ry, _rw, _rh;
    bool[]? _valid;

    FloatScheduleAdaptiveText(TextBlock block, IBrush? fallbackBrush, uint overlayArgb)
    {
        _block = block;
        _fallbackBrush = fallbackBrush;
        _overlayArgb = overlayArgb;
        _overlayAlpha = ((overlayArgb >> 24) & 0xFF) / 255.0;
        _overlayR = (overlayArgb >> 16) & 0xFF;
        _overlayG = (overlayArgb >> 8) & 0xFF;
        _overlayB = overlayArgb & 0xFF;
    }

    /// <summary>
    /// 把 TextBlock 改成逐字 Run（每个字可独立设色）并登记到 refs.AdaptiveTexts。
    /// 调用前 TextBlock 已带 Text 也可：这里会先清空 Text 再写入 Inlines。
    /// </summary>
    public static void MakeAdaptive(TextBlock block, string? text, IBrush? fallbackBrush, uint overlayArgb, FloatScheduleProgressRefs refs)
    {
        if (block == null) return;
        text ??= string.Empty;
        block.Text = null;
        var inlines = block.Inlines;
        if (inlines == null) return;
        inlines.Clear();
        var item = new FloatScheduleAdaptiveText(block, fallbackBrush, overlayArgb);
        // 按字素簇拆分（emoji / 组合字符作为一个整体），并记录每个 Run 在纯文本里的起始下标
        var e = StringInfo.GetTextElementEnumerator(text);
        int idx = 0;
        while (e.MoveNext())
        {
            var s = e.GetTextElement();
            if (string.IsNullOrEmpty(s)) continue;
            var run = new Run(s) { Foreground = fallbackBrush };
            inlines.Add(run);
            item._runs.Add(run);
            item._runStarts.Add(idx);
            item._runLengths.Add(s.Length);
            idx += s.Length;
        }
        item._state = new byte[item._runs.Count];
        if (item._runs.Count > 0) refs.AdaptiveTexts.Add(item);
    }

    /// <summary>对一组自适应文本按当前玻璃背景刷新颜色（UI 线程；背景提交、布局完成后调用）。</summary>
    public static void ApplyAll(IReadOnlyList<FloatScheduleAdaptiveText>? items, FloatScheduleGlassBackdrop? glass, Visual? card)
    {
        if (items == null || items.Count == 0 || card == null) return;
        for (int i = 0; i < items.Count; i++) items[i].Refresh(glass, card);
    }

    /// <summary>按当前玻璃背景色格刷新这一条文本的逐字颜色；没有背景数据时恢复主题回退色。</summary>
    public void Refresh(FloatScheduleGlassBackdrop? glass, Visual card)
    {
        if (_runs.Count == 0) return;
        if (glass == null || !glass.HasContent)
        {
            RestoreFallback();
            return;
        }
        if (TopLevel.GetTopLevel(_block) == null) return;   // 已不在可视树（整表重建后旧引用）
        // 【Avalonia 12 关键坑】改 Run.Foreground 会让 TextBlock 量算失效（IsMeasureValid/IsArrangeValid=false）；
        // 若在布局 pass 跑完之前直接读 TextBlock.TextLayout，getter 会现场建出一个宽度塌成 0 的坏布局并缓存，
        // 随后的布局 pass 按它量出 0 宽 → 整块文字宽度变 0（表现为反色后文字消失/错位）。
        // 所以量算未就绪时先跳过，等这次被标记的布局 pass 跑完，由 LayoutUpdated 钩子再调 Refresh（那时 TextLayout 已正确重建）。
        if (!_block.IsMeasureValid || !_block.IsArrangeValid) return;
        var layout = _block.TextLayout;
        var blockSize = _block.Bounds.Size;
        if (layout == null || blockSize.Width <= 1 || blockSize.Height <= 1) return;
        var origin = _block.TranslatePoint(default, card);
        if (origin == null) return;
        double cardW = card.Bounds.Width, cardH = card.Bounds.Height;
        if (cardW <= 1 || cardH <= 1) return;

        if (!ReferenceEquals(layout, _cachedLayout) || _cachedBlockSize != blockSize || _rx == null)
            RebuildGeometry(layout, blockSize);

        var rx = _rx!; var ry = _ry!; var rw = _rw!; var rh = _rh!; var valid = _valid!;
        double ox = origin.Value.X, oy = origin.Value.Y;
        for (int i = 0; i < _runs.Count; i++)
        {
            if (!valid[i]) continue;                       // 被裁剪隐藏的字（省略号吞掉）不处理
            var runText = _runs[i].Text;
            if (string.IsNullOrWhiteSpace(runText)) continue;   // 空白字无字形，不必反色

            double nx0 = (ox + rx[i]) / cardW;
            double ny0 = (oy + ry[i]) / cardH;
            double nx1 = (ox + rx[i] + rw[i]) / cardW;
            double ny1 = (oy + ry[i] + rh[i]) / cardH;
            if (!glass.TrySampleAverageColor(nx0, ny0, nx1, ny1, out double r, out double g, out double b))
                continue;

            // 叠加该行文字下方的半透明着色底（当前课高亮 / 间色 / 课间底色）
            if (_overlayAlpha > 0)
            {
                double inv = 1.0 - _overlayAlpha;
                r = r * inv + _overlayR * _overlayAlpha;
                g = g * inv + _overlayG * _overlayAlpha;
                b = b * inv + _overlayB * _overlayAlpha;
            }

            bool white = RelativeLuminance(r, g, b) < BlackTextLuminanceThreshold;
            ApplyRunState(i, white ? (byte)2 : (byte)1, white);
        }
    }

    void RestoreFallback()
    {
        if (_fallbackBrush == null) return;
        for (int i = 0; i < _runs.Count; i++)
        {
            if (_state[i] == 0) continue;
            _runs[i].Foreground = _fallbackBrush;
            _state[i] = 0;
        }
    }

    void ApplyRunState(int i, byte want, bool white)
    {
        if (_state[i] == want) return;
        _runs[i].Foreground = white ? Brushes.White : Brushes.Black;
        _state[i] = want;
    }

    /// <summary>从 TextLayout 提取每个 Run（单字）在 TextBlock 内的包围盒（DIP，含行偏移）。</summary>
    void RebuildGeometry(TextLayout layout, Size blockSize)
    {
        _cachedLayout = layout;
        _cachedBlockSize = blockSize;
        int n = _runs.Count;
        var rx = new double[n]; var ry = new double[n];
        var rw = new double[n]; var rh = new double[n];
        var valid = new bool[n];
        var pad = _block.Padding;
        double lineTop = pad.Top;
        foreach (var line in layout.TextLines)
        {
            int lineStart = line.FirstTextSourceIndex;
            int lineEnd = lineStart + line.Length;
            for (int i = 0; i < n; i++)
            {
                int s = _runStarts[i], e = s + _runLengths[i];
                int from = Math.Max(s, lineStart), to = Math.Min(e, lineEnd);
                if (to <= from) continue;
                IReadOnlyList<TextBounds> boundsList;
                try { boundsList = line.GetTextBounds(from, to - from); }
                catch { continue; }
                double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
                for (int k = 0; k < boundsList.Count; k++)
                {
                    var rc = boundsList[k].Rectangle;
                    if (rc.Width <= 0 || rc.Height <= 0) continue;
                    if (rc.X < minX) minX = rc.X;
                    if (rc.Y < minY) minY = rc.Y;
                    if (rc.X + rc.Width > maxX) maxX = rc.X + rc.Width;
                    if (rc.Y + rc.Height > maxY) maxY = rc.Y + rc.Height;
                }
                if (maxX <= minX || maxY <= minY) continue;
                double x0 = pad.Left + minX, x1 = pad.Left + maxX;
                double y0 = lineTop + minY, y1 = lineTop + maxY;
                if (!valid[i])
                {
                    rx[i] = x0; ry[i] = y0; rw[i] = x1 - x0; rh[i] = y1 - y0; valid[i] = true;
                }
                else
                {
                    // 极端情况下同一字跨行：合并包围盒
                    double ux0 = Math.Min(rx[i], x0), uy0 = Math.Min(ry[i], y0);
                    double ux1 = Math.Max(rx[i] + rw[i], x1), uy1 = Math.Max(ry[i] + rh[i], y1);
                    rx[i] = ux0; ry[i] = uy0; rw[i] = ux1 - ux0; rh[i] = uy1 - uy0;
                }
            }
            lineTop += line.Height;
        }
        _rx = rx; _ry = ry; _rw = rw; _rh = rh; _valid = valid;
    }

    static double ChannelToLinear(double c)
    {
        c /= 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    // WCAG 2.x 相对亮度（0=黑，1=白）
    static double RelativeLuminance(double r, double g, double b)
        => 0.2126 * ChannelToLinear(r) + 0.7152 * ChannelToLinear(g) + 0.0722 * ChannelToLinear(b);
}