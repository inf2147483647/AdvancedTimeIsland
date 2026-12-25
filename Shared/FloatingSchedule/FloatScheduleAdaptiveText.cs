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
// 【颜色过渡】首次落色直接切（避免 5s 整表重建时每个新 TextBlock 都闪一次过渡）；之后黑↔白翻转
//   或回退主题原色，都在 250ms 内按 smoothstep 平滑过渡（中途再次翻转则从当前显示色重新起算）。
//   过渡不写 Run.Foreground（会触发 TextBlock 整块重排，见下方 Avalonia 12 量算坑），而是改每个 Run
//   自己持有的可变 SolidColorBrush.Color 再 TextBlock.InvalidateVisual()——只重绘不重排。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>单个自适应文本：逐字 Run + 背景采样所需的几何缓存。</summary>
public sealed class FloatScheduleAdaptiveText
{
    // 纯黑字与纯白字对同一背景的 WCAG 对比度相等点：相对亮度 L ≈ 0.1791。
    // L 高于它 → 背景偏浅，黑字对比度更高；低于它 → 背景偏深，白字对比度更高。
    const double BlackTextLuminanceThreshold = 0.1791;

    /// <summary>文字颜色变化（黑↔白 / 回退主题色）的过渡时长（毫秒）。</summary>
    public const double ColorTransitionMs = 250.0;
    // 过渡节拍：约 60fps（Windows 上 DispatcherTimer 粒度约 15.6ms，设 15ms 让它每拍都对齐下一拍）。
    const double TransitionFrameMs = 15.0;

    readonly TextBlock _block;
    readonly IBrush? _fallbackBrush;
    readonly uint _overlayArgb;
    readonly double _overlayAlpha;
    readonly double _overlayR, _overlayG, _overlayB;
    readonly List<Run> _runs = new();
    readonly List<int> _runStarts = new();
    readonly List<int> _runLengths = new();
    byte[] _state = Array.Empty<byte>();                 // 目标态：0=回退色 1=黑 2=白
    SolidColorBrush[] _runBrushes = Array.Empty<SolidColorBrush>(); // 每个 Run 独立可变画刷
    Color[] _fromColor = Array.Empty<Color>();           // 本次过渡起点色
    Color[] _toColor = Array.Empty<Color>();             // 本次过渡目标色
    Color[] _curColor = Array.Empty<Color>();            // 当前正在显示的颜色
    double[] _animStartMs = Array.Empty<double>();       // <0 = 无过渡；否则为本次过渡起始时钟（ms）
    bool[] _settled = Array.Empty<bool>();               // 是否已落过色（首次落色直接切，不播过渡）

    // ===== 过渡动画驱动（UI 线程；全进程共用一个节拍器，有过渡才跑，全部收敛即停）=====
    static readonly List<FloatScheduleAdaptiveText> _animating = new();
    static DispatcherTimer? _transitionTimer;
    static readonly long _clockOrigin = Stopwatch.GetTimestamp();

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
            var run = new Run(s);
            inlines.Add(run);
            item._runs.Add(run);
            item._runStarts.Add(idx);
            item._runLengths.Add(s.Length);
            idx += s.Length;
        }
        int n = item._runs.Count;
        item._state = new byte[n];
        item._runBrushes = new SolidColorBrush[n];
        item._fromColor = new Color[n];
        item._toColor = new Color[n];
        item._curColor = new Color[n];
        item._animStartMs = new double[n];
        item._settled = new bool[n];
        // 回退色（主题文字色）取纯色画刷的 Color；渲染器传进来的 textFg / subFg 都是 SolidColorBrush
        Color initial = fallbackBrush is ISolidColorBrush fsb ? fsb.Color
            : block.Foreground is ISolidColorBrush bsb ? bsb.Color
            : Colors.White;
        for (int i = 0; i < n; i++)
        {
            var brush = new SolidColorBrush(initial);
            item._runBrushes[i] = brush;
            item._fromColor[i] = item._toColor[i] = item._curColor[i] = initial;
            item._animStartMs[i] = -1;
            item._runs[i].Foreground = brush;
        }
        if (n > 0) refs.AdaptiveTexts.Add(item);
    }

    /// <summary>对一组自适应文本按当前玻璃背景刷新颜色（UI 线程；背景提交、布局完成后调用）。</summary>
    public static void ApplyAll(IReadOnlyList<FloatScheduleAdaptiveText>? items, FloatScheduleGlassBackdrop? glass, Visual? card)
    {
        if (items == null || items.Count == 0 || card == null) return;
        for (int i = 0; i < items.Count; i++) items[i].Refresh(glass, card);
    }

    /// <summary>单调毫秒时钟（过渡计时用；测试可直接用 Step 注入时间）。</summary>
    internal static double NowMs() => (Stopwatch.GetTimestamp() - _clockOrigin) * 1000.0 / Stopwatch.Frequency;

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
        // （颜色过渡期间不再改 Run.Foreground，只改画刷 Color + InvalidateVisual，不会反复把量算打脏。）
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
            ApplyRunState(i, white ? (byte)2 : (byte)1, white ? Colors.White : Colors.Black);
        }
    }

    void RestoreFallback()
    {
        if (_fallbackBrush == null) return;
        if (_fallbackBrush is not ISolidColorBrush fb)
        {
            // 非纯色回退画刷（渐变等）无法逐通道插值：直接切回原画刷，下次自动落色再直接切
            for (int i = 0; i < _runs.Count; i++)
            {
                if (_state[i] == 0) continue;
                _state[i] = 0;
                _animStartMs[i] = -1;
                _settled[i] = false;
                _runs[i].Foreground = _fallbackBrush;
            }
            _animating.Remove(this);
            return;
        }
        for (int i = 0; i < _runs.Count; i++)
        {
            if (_state[i] == 0) continue;
            ChangeColor(i, 0, fb.Color, animate: true);
        }
    }

    void ApplyRunState(int i, byte want, Color target)
    {
        if (_state[i] == want) return;
        ChangeColor(i, want, target, animate: true);
    }

    /// <summary>
    /// 把第 i 个字的目标色切到 <paramref name="want"/>：首次落色直接切（整表 5s 重建时不闪过渡）；
    /// 之后颜色变化在 <see cref="ColorTransitionMs"/> 内平滑过渡；过渡中途再次翻转则从当前显示色重新起算。
    /// </summary>
    void ChangeColor(int i, byte want, Color target, bool animate)
    {
        _state[i] = want;
        if (!animate || !_settled[i] || _curColor[i] == target)
        {
            _animStartMs[i] = -1;
            _curColor[i] = _fromColor[i] = _toColor[i] = target;
            _settled[i] = true;
            var brush = _runBrushes[i];
            brush.Color = target;
            if (!ReferenceEquals(_runs[i].Foreground, brush)) _runs[i].Foreground = brush;
            return;
        }
        _fromColor[i] = _curColor[i];
        _toColor[i] = target;
        _animStartMs[i] = NowMs();
        EnsureAnimating(this);
    }

    /// <summary>
    /// 【UI 线程】把颜色过渡推进到单调时钟 <paramref name="nowMs"/>；返回是否仍有未完成的过渡。
    /// 只改可变画刷的 Color 并触发 TextBlock 重绘（InvalidateVisual），不改 Run.Foreground → 不触发布局重排。
    /// </summary>
    internal bool Step(double nowMs)
    {
        bool dirty = false, active = false;
        for (int i = 0; i < _runs.Count; i++)
        {
            double start = _animStartMs[i];
            if (start < 0) continue;
            double raw = (nowMs - start) / ColorTransitionMs;
            if (double.IsNaN(raw) || raw >= 1.0)
            {
                _animStartMs[i] = -1;
                if (_curColor[i] != _toColor[i])
                {
                    _curColor[i] = _toColor[i];
                    _runBrushes[i].Color = _toColor[i];
                    dirty = true;
                }
                continue;
            }
            active = true;
            if (raw < 0) raw = 0;
            double t = raw * raw * (3.0 - 2.0 * raw);   // smoothstep：缓入缓出
            var c = LerpColor(_fromColor[i], _toColor[i], t);
            if (c == _curColor[i]) continue;
            _curColor[i] = c;
            _runBrushes[i].Color = c;
            dirty = true;
        }
        if (dirty) _block.InvalidateVisual();
        return active;
    }

    static Color LerpColor(Color a, Color b, double t)
    {
        static byte Mix(byte x, byte y, double k) => (byte)Math.Round(x + (y - x) * k);
        return Color.FromArgb(Mix(a.A, b.A, t), Mix(a.R, b.R, t), Mix(a.G, b.G, t), Mix(a.B, b.B, t));
    }

    static void EnsureAnimating(FloatScheduleAdaptiveText item)
    {
        if (!_animating.Contains(item)) _animating.Add(item);
        if (_transitionTimer == null)
        {
            _transitionTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(TransitionFrameMs), DispatcherPriority.Render,
                (_, _) => OnTransitionTick());
        }
        if (!_transitionTimer.IsEnabled) _transitionTimer.Start();
    }

    static void OnTransitionTick()
    {
        double now = NowMs();
        for (int i = _animating.Count - 1; i >= 0; i--)
        {
            var item = _animating[i];
            if (TopLevel.GetTopLevel(item._block) == null || !item.Step(now))
                _animating.RemoveAt(i);
        }
        if (_animating.Count == 0) _transitionTimer?.Stop();   // 全部收敛即停，避免空转占 CPU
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