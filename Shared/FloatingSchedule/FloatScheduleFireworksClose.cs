// 悬浮窗退出效果：三发向上的烟花（左/右绽放普通圆形烟花，中间绽放「2027」字样）。
// 左右两发每次随机亮色，中间「2027」固定为黄橙渐变（与上方装饰文本一致）。
// 与「光感效果的粒子消散」（FloatScheduleDissolveClose）完全独立：不依赖材质/光感开关，不拍卡片快照，
// 各自使用独立覆盖窗与生命周期；可单独播放，也可同时播放互不影响。
// 粒子/火箭运动全部按经过时间解析求值（无逐帧累积误差），渲染在透明点击穿透的置顶覆盖窗上。
// 约束：本目录文件只允许 using System / Avalonia（不引用 ClassIsland.* / 插件内部类型）。
using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 悬浮窗退出时的烟花覆盖窗：向上发射 3 发火箭，左/右为普通圆形绽放，中间绽放「2027」文字形状。
/// 所有方法需在 Avalonia UI 线程调用（<see cref="TryStart"/> / <see cref="TryStartAtRect"/> / <see cref="Cancel"/>）。
/// </summary>
public sealed class FloatScheduleFireworksOverlay
{
    // 覆盖窗相对卡片四周的留白（DIP）：满足 250% 绽放半径与 160% 水平间距的前提下尽量收紧（缩小透明窗面积，降低合成/擦除开销）
    private const double MarginSideDip = 310.0;
    private const double MarginTopDip = 270.0;
    private const double MarginBottomDip = 12.0;

    // 手感参数（相对初版的倍率）
    private const double RocketSpeedScale = 0.60;    // 火箭发射速度 60%（飞行时间相应变长）
    private const double BurstRadiusScale = 2.50;    // 左右普通烟花绽放半径 250%
    private const double HorizontalSpreadScale = 1.60; // 三发烟花水平间距 160%
    private const double TextSizeScale = 2.00;       // 中间「2027」字形大小 200%
    private const double ExtraDownwardAccelPxPerSec2 = 5.0; // 圆形绽放粒子额外向下加速度（px/s²，绽放瞬间为 t=0）
    private const double NormalBurstGlowIntensity = 0.40;   // 圆形烟花绽放光晕强度（峰值不透明度）
    private const double NormalBurstGlowRadiusDip = 37.0;   // 圆形烟花绽放光晕半径（DIP）
    private const double NormalBurstGlowDurationSec = 1.5;  // 圆形烟花绽放光晕持续时间（秒）

    // 每发火箭发射错峰（毫秒）：左、右、中依次升空，中间略晚、最高
    private const int DelayLeftMs = 0;
    private const int DelayRightMs = 130;
    private const int DelayCenterMs = 260;

    private readonly Window _window;
    private readonly FireworksCanvas _canvas;
    private readonly DispatcherTimer _timer;
    private readonly System.Diagnostics.Stopwatch _clock = new();
    private readonly Action? _onFinished;
    private bool _finished;
    private bool _canceled;
    private bool _cleaned;
    private bool _clockStarted;

    private FloatScheduleFireworksOverlay(Window window, FireworksCanvas canvas, Action? onFinished)
    {
        _window = window;
        _canvas = canvas;
        _onFinished = onFinished;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _timer.Tick += OnTick;
        _window.Opened += OnWindowOpened;
        _window.Closed += OnWindowClosed;
    }

    /// <summary>取得「卡片主体」在屏幕上的物理像素矩形与渲染缩放；失败返回 false。</summary>
    public static bool TryGetCardRectPx(Window sourceWindow, Visual cardVisual, out PixelRect rectPx, out double renderScale)
    {
        rectPx = default;
        renderScale = 1.0;
        try
        {
            try { renderScale = sourceWindow.RenderScaling; } catch { }
            if (renderScale <= 0.1) renderScale = 1.0;
            double dipW = cardVisual.Bounds.Width;
            double dipH = cardVisual.Bounds.Height;
            if (dipW < 8 || dipH < 8) return false;
            var topLeft = cardVisual.PointToScreen(new Point(0, 0));
            var bottomRight = cardVisual.PointToScreen(new Point(dipW, dipH));
            int pxW = bottomRight.X - topLeft.X;
            int pxH = bottomRight.Y - topLeft.Y;
            if (pxW < 8 || pxH < 8) return false;
            rectPx = new PixelRect(topLeft.X, topLeft.Y, pxW, pxH);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>以悬浮窗内的卡片视觉为基准启动烟花（进程内悬浮窗 / 独立子进程窗口）。</summary>
    public static FloatScheduleFireworksOverlay? TryStart(Window sourceWindow, Visual cardVisual, Action? onFinished = null)
    {
        try
        {
            if (!TryGetCardRectPx(sourceWindow, cardVisual, out var rectPx, out double scale))
                return null;
            double dipW = cardVisual.Bounds.Width;
            double dipH = cardVisual.Bounds.Height;
            double scaleX = rectPx.Width / dipW;
            double scaleY = rectPx.Height / dipH;
            if (scaleX <= 0.1) scaleX = scale;
            if (scaleY <= 0.1) scaleY = scale;
            return Create(rectPx, scaleX, scaleY, onFinished);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按物理像素矩形直接启动烟花（宿主进程退出后的独立助手进程 --fireworks-exit 模式使用）。</summary>
    public static FloatScheduleFireworksOverlay? TryStartAtRect(PixelRect cardRectPx, double renderScale, Action? onFinished = null)
    {
        try
        {
            if (renderScale <= 0.1) renderScale = 1.0;
            if (cardRectPx.Width < 8 || cardRectPx.Height < 8) return null;
            return Create(cardRectPx, renderScale, renderScale, onFinished);
        }
        catch
        {
            return null;
        }
    }

    private static FloatScheduleFireworksOverlay? Create(PixelRect cardRectPx, double scaleX, double scaleY, Action? onFinished)
    {
        // 覆盖窗区域 = 卡片矩形四周留白后与虚拟屏幕求交（屏幕边缘裁掉越界部分，卡片相对覆盖窗位置随之平移）
        int marginSide = (int)Math.Ceiling(MarginSideDip * scaleX);
        int marginTop = (int)Math.Ceiling(MarginTopDip * scaleY);
        int marginBottom = (int)Math.Ceiling(MarginBottomDip * scaleY);
        int left = cardRectPx.X - marginSide;
        int top = cardRectPx.Y - marginTop;
        int right = cardRectPx.Right + marginSide;
        int bottom = cardRectPx.Bottom + marginBottom;
        if (FloatScheduleScreenCapture.TryGetVirtualScreenBounds(out int vx, out int vy, out int vw, out int vh))
        {
            // 至少保留足够放烟花的最小区域，避免极端离屏时覆盖窗为空
            left = Math.Max(left, vx - marginSide / 2);
            top = Math.Max(top, vy);
            right = Math.Min(right, vx + vw + marginSide / 2);
            bottom = Math.Min(bottom, vy + vh + marginBottom);
        }
        int overlayPxW = right - left;
        int overlayPxH = bottom - top;
        if (overlayPxW < 80 || overlayPxH < 80)
            return null;

        double overlayDipW = overlayPxW / scaleX;
        double overlayDipH = overlayPxH / scaleY;
        var cardRectDip = new Rect(
            (cardRectPx.X - left) / scaleX,
            (cardRectPx.Y - top) / scaleY,
            cardRectPx.Width / scaleX,
            cardRectPx.Height / scaleY);

        var window = new Window
        {
            Title = "",
            ShowInTaskbar = false,
            ShowActivated = false,
            CanResize = false,
            SizeToContent = SizeToContent.Manual,
            Width = overlayDipW,
            Height = overlayDipH,
            MinWidth = 0,
            MinHeight = 0,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(left, top),
            Background = Brushes.Transparent,
            Topmost = true,
            IsHitTestVisible = false,
            TransparencyLevelHint = new[]
            {
                WindowTransparencyLevel.Transparent,
                WindowTransparencyLevel.None,
            },
        };
#if NET10_0_OR_GREATER
        window.WindowDecorations = WindowDecorations.None;
#else
        window.SystemDecorations = SystemDecorations.None;
#endif
        var canvas = new FireworksCanvas(overlayDipW, overlayDipH, cardRectDip);
        window.Content = canvas;
        var openedWindow = window;
        window.Opened += (_, _) => ApplyClickThrough(openedWindow);

        var overlay = new FloatScheduleFireworksOverlay(window, canvas, onFinished);
        try
        {
            overlay._window.Show();
            overlay.StartRendering();
            return overlay;
        }
        catch
        {
            overlay._canceled = true;
            overlay.Cleanup(closeWindow: true);
            return null;
        }
    }

    /// <summary>取消播放（重新显示悬浮窗 / 提前退出时）：关闭覆盖窗，不再回调 onFinished。</summary>
    public void Cancel()
    {
        if (_finished || _canceled) return;
        _canceled = true;
        Cleanup(closeWindow: true);
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        StartRendering();
    }

    /// <summary>启动帧循环：优先挂 TopLevel.RequestAnimationFrame 跟随合成器刷新（约 60fps 更稳），
    /// 不支持时回退 DispatcherTimer（16ms）。若 RAF 不可用会抛异常并被捕获。</summary>
    private void StartRendering()
    {
        if (_clockStarted || _finished || _canceled) return;
        _clockStarted = true;
        _clock.Restart();
        if (!TryRequestAnimationFrame())
            _timer.Start();
    }

    private bool TryRequestAnimationFrame()
    {
        try
        {
            _window.RequestAnimationFrame(OnAnimationFrame);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnAnimationFrame(TimeSpan _)
    {
        if (_finished || _canceled) return;
        TickCore();
        if (_finished || _canceled) return;
        if (!TryRequestAnimationFrame())
            _timer.Start();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_cleaned) return;
        _canceled = true;
        _finished = true;
        Cleanup(closeWindow: false);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_finished || _canceled) return;
        TickCore();
    }

    private void TickCore()
    {
        long elapsedMs = (long)_clock.Elapsed.TotalMilliseconds;
        if (elapsedMs >= _canvas.MaxEndMs)
        {
            Finish();
            return;
        }
        try
        {
            _canvas.Update(elapsedMs);
            _canvas.InvalidateVisual();
        }
        catch
        {
            Finish();
        }
    }

    private void Finish()
    {
        if (_finished || _canceled) return;
        _finished = true;
        Cleanup(closeWindow: true);
        try { _onFinished?.Invoke(); } catch { }
    }

    private void Cleanup(bool closeWindow)
    {
        if (_cleaned) return;
        _cleaned = true;
        try { _timer.Stop(); } catch { }
        try { _timer.Tick -= OnTick; } catch { }
        try { _window.Opened -= OnWindowOpened; } catch { }
        try { _window.Closed -= OnWindowClosed; } catch { }
        if (closeWindow)
        {
            try { _window.Close(); } catch { }
        }
    }

#if WINDOWS
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

    private static void ApplyClickThrough(Window window)
    {
        try
        {
            IntPtr hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLongW(hwnd, GwlExStyle);
            ex |= WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate;
            SetWindowLongW(hwnd, GwlExStyle, ex);
        }
        catch { }
    }
#else
    private static void ApplyClickThrough(Window window) { }
#endif

    // ====================== 烟花画布（解析式粒子绘制） ======================

    private sealed class FireworksCanvas : Control
    {
        private readonly Rocket[] _rockets;
        private readonly Burst _leftBurst;
        private readonly Burst _rightBurst;
        private readonly Burst _centerBurst;
        private readonly double _flashRadius;
        private long _timeMs;

        public long MaxEndMs { get; }

        public FireworksCanvas(double dipW, double dipH, Rect cardRect)
        {
            _ = cardRect;
            // 颜色：左右两发随机亮色（同一随机源生成粒子细节）；中间「2027」固定黄橙渐变（基色相取橙黄）
            var rng = new Random(unchecked(Environment.TickCount * 397 ^ (int)DateTime.Now.Ticks));
            double hueLeft = rng.NextDouble() * 360.0;
            double hueRight = WrapHue(hueLeft + 70.0 + rng.NextDouble() * 180.0);   // 尽量与左发错开色相
            double hueCenter = 38.0;   // 橙黄：用于中间火箭/闪光，字形粒子本身按位置取黄橙渐变

            double centerX = cardRect.X + cardRect.Width * 0.5;
            double launchY = cardRect.Bottom - 6.0;
            double launchSpread = Math.Max(26.0, cardRect.Width * 0.32) * HorizontalSpreadScale;
            double launchLeftX = Clamp(centerX - launchSpread, 18, dipW - 18);
            double launchRightX = Clamp(centerX + launchSpread, 18, dipW - 18);
            double launchCenterX = Clamp(centerX, 18, dipW - 18);

            // 绽放高度：降到与悬浮窗窗口顶部（cardRect.Top）齐平；窗口紧贴屏幕顶部时保留最小可见余量
            double burstY = Clamp(cardRect.Top, 24.0, Math.Max(24.0, launchY - 60.0));
            double centerExplodeY = burstY;
            double sideExplodeY = burstY;

            double explodeSpread = Math.Max(64.0, cardRect.Width * 0.36) * HorizontalSpreadScale;
            double leftExplodeX = Clamp(centerX - explodeSpread, 46.0, dipW - 46.0);
            double rightExplodeX = Clamp(centerX + explodeSpread, 46.0, dipW - 46.0);
            double centerExplodeX = Clamp(centerX, 46.0, dipW - 46.0);

            double sideRadius = Clamp(cardRect.Width * 0.30, 52.0, 96.0) * BurstRadiusScale;
            double textWidth = Clamp(cardRect.Width * 0.58, 128.0, 190.0) * TextSizeScale;

            var leftPoint = new Point(leftExplodeX, sideExplodeY);
            var rightPoint = new Point(rightExplodeX, sideExplodeY);
            var centerPoint = new Point(centerExplodeX, centerExplodeY);

            _leftBurst = Burst.CreateNormal(leftPoint, sideRadius, hueLeft, rng);
            _rightBurst = Burst.CreateNormal(rightPoint, sideRadius, hueRight, rng);
            _centerBurst = Burst.CreateText(centerPoint, "2027", textWidth, hueCenter, rng);
            _flashRadius = sideRadius * 0.55;

            _rockets = new[]
            {
                Rocket.Create(new Point(launchLeftX, launchY), leftPoint, DelayLeftMs, hueLeft, rng),
                Rocket.Create(new Point(launchRightX, launchY), rightPoint, DelayRightMs, hueRight, rng),
                Rocket.Create(new Point(launchCenterX, launchY), centerPoint, DelayCenterMs, hueCenter, rng),
            };

            long endMs = 0;
            endMs = Math.Max(endMs, _leftBurst.MaxLifeMs + _rockets[0].ExplodeAtMs);
            endMs = Math.Max(endMs, _rightBurst.MaxLifeMs + _rockets[1].ExplodeAtMs);
            endMs = Math.Max(endMs, _centerBurst.MaxLifeMs + _rockets[2].ExplodeAtMs);
            MaxEndMs = endMs + 120;
        }

        public void Update(long elapsedMs)
        {
            _timeMs = elapsedMs;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            double t = _timeMs;
            // 先画火箭与盛放闪光/粒子；每个烟花独立分层
            DrawRocketAndBurst(context, _rockets[0], _leftBurst, t);
            DrawRocketAndBurst(context, _rockets[1], _rightBurst, t);
            DrawRocketAndBurst(context, _rockets[2], _centerBurst, t);
        }

        private void DrawRocketAndBurst(DrawingContext ctx, Rocket rocket, Burst burst, double tMs)
        {
            if (tMs < rocket.DelayMs) return;

            // ---- 火箭上升阶段：亮头 + 渐隐尾迹 ----
            if (tMs < rocket.ExplodeAtMs)
            {
                double total = rocket.FlightMs;
                var color = HsvToColor(rocket.Hue, 0.55, 1.0);
                var coreColor = Color.FromArgb(255, 255, 252, 236);
                for (int i = 7; i >= 1; i--)
                {
                    double back = i * 16.0 / RocketSpeedScale;
                    double tt = tMs - back;
                    if (tt < rocket.DelayMs) continue;
                    double p0 = EaseRocket((tt - rocket.DelayMs) / total);
                    double p1 = EaseRocket(Math.Min(1.0, (tt + 16.0 / RocketSpeedScale - rocket.DelayMs) / total));
                    if (p1 <= p0) continue;
                    var a = Lerp(rocket.Launch, rocket.Explode, p0);
                    var b = Lerp(rocket.Launch, rocket.Explode, p1);
                    byte alpha = (byte)Math.Clamp(230 * (1.0 - i / 8.0), 0, 255);
                    var trailBrush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
                    var trailPen = new Pen(trailBrush, Math.Max(1.0, 3.6 - i * 0.34));
                    ctx.DrawLine(trailPen, a, b);
                }
                double pr = EaseRocket((tMs - rocket.DelayMs) / total);
                var head = Lerp(rocket.Launch, rocket.Explode, pr);
                double pulse = 1.0 + 0.12 * Math.Sin(tMs * 0.05 + rocket.Hue);
                ctx.DrawEllipse(new SolidColorBrush(Color.FromArgb(100, color.R, color.G, color.B)), null, head, 8.0 * pulse, 8.0 * pulse);
                ctx.DrawEllipse(new SolidColorBrush(color), null, head, 3.2 * pulse, 3.2 * pulse);
                ctx.DrawEllipse(new SolidColorBrush(coreColor), null, head, 1.8, 1.8);
                return;
            }

            // ---- 爆炸瞬间的闪光 ----
            double ageMs = tMs - rocket.ExplodeAtMs;
            if (ageMs < 0) return;
            double ageSec = ageMs / 1000.0;

            // 圆形烟花绽放光晕：强度 0.4、半径 37 DIP、持续 1.5s（从绽放瞬间开始线性衰减）
            if (!burst.IsText && ageSec < NormalBurstGlowDurationSec)
            {
                EnsureGlowBrush(burst);
                double glowFade = 1.0 - Math.Clamp(ageSec / NormalBurstGlowDurationSec, 0.0, 1.0);
                using (ctx.PushOpacity(NormalBurstGlowIntensity * glowFade))
                    ctx.DrawEllipse(burst.GlowBrush, null, rocket.Explode, NormalBurstGlowRadiusDip, NormalBurstGlowRadiusDip);
            }

            if (ageMs < 170)
            {
                double k = ageMs / 170.0;
                double rad = _flashRadius * burst.FlashScale * (0.35 + 0.65 * EaseOutCubic(k));
                byte alpha = (byte)Math.Clamp(80 * (1.0 - k) * (1.0 - k), 0, 255);
                var flash = HsvToColor(burst.BaseHue, 0.35, 1.0);
                ctx.DrawEllipse(new SolidColorBrush(Color.FromArgb(alpha, flash.R, flash.G, flash.B)), null,
                    rocket.Explode, rad, rad);
            }

            if (burst.IsText)
                DrawTextBurst(ctx, rocket.Explode, burst, ageSec, tMs);
            else
                DrawNormalBurst(ctx, rocket.Explode, burst, ageSec, tMs);
        }

        /// <summary>圆形烟花光晕画刷（每发烟花只创建一次，随亮度通过 PushOpacity 调透明度）。</summary>
        private static void EnsureGlowBrush(Burst burst)
        {
            if (burst.GlowBrush != null) return;
            var c = HsvToColor(burst.BaseHue, 0.45, 1.0);
            var brush = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(255, c.R, c.G, c.B), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
            burst.GlowBrush = brush;
        }

        // 拖尾贴图缓存（Skia GPU 缓存友好）：
        // 原实现每帧为每个粒子新建 StreamGeometry + LinearGradientBrush（绝对坐标端点/颜色随亮度变化）→
        // 400 条唯一路径与 400 个唯一样式梯度每帧全部无法命中 GPU 资源缓存，Skia 每帧重新细分/上传渐变资源，实测 30fps 左右；
        // 改为每个烟花在首次绘制时把各粒子颜色的「尾部透明→靠近粒子端 85%」渐变条带预先烘焙进一张图集纹理（约 0.8MB），
        // 之后每帧只做一次纹理图集绘制（PushTransform + DrawImage + PushOpacity），GPU 端纹理只上传一次、全部命中缓存。
        private const int TrailCellW = 32;
        private const int TrailCellH = 8;
        private const int TrailAtlasCols = 8;

        private static void EnsureTrailAtlas(Burst burst)
        {
            if (burst.TrailAtlas != null) return;
            var sparks = burst.Normal!;
            int cols = TrailAtlasCols;
            int rows = Math.Max(1, (sparks.Length + cols - 1) / cols);
            int atlasW = cols * TrailCellW;
            int atlasH = rows * TrailCellH;
            // 直接生成非预乘 RGBA（PNG 像素格式），避免预乘→反预乘精度损失与额外运算
            var buf = new byte[atlasW * atlasH * 4];
            for (int i = 0; i < sparks.Length; i++)
            {
                ref readonly var s = ref sparks[i];
                var c = HsvToColor(WrapHue(s.Hue), s.Sat, 1.0);
                int cellX = (i % cols) * TrailCellW;
                int cellY = (i / cols) * TrailCellH;
                for (int y = 0; y < TrailCellH; y++)
                {
                    // 纵向边缘做亚像素柔化（中间行 100% 覆盖，最外两行 50% 覆盖）
                    double dy = Math.Abs(y - (TrailCellH - 1) * 0.5);
                    double edge = Math.Clamp(TrailCellH * 0.5 - dy, 0.0, 1.0);
                    if (edge <= 0) continue;
                    int rowOffset = (cellY + y) * atlasW + cellX;
                    for (int x = 0; x < TrailCellW; x++)
                    {
                        // 尾部 x=0 完全透明 → 靠近粒子端 x=W-1 为 85% 不透明度（线性渐变）
                        double g = x / (double)(TrailCellW - 1);
                        byte a = (byte)Math.Clamp(255.0 * edge * g * 0.85, 0, 255);
                        if (a == 0) continue;
                        int o = (rowOffset + x) * 4;
                        buf[o] = c.R;
                        buf[o + 1] = c.G;
                        buf[o + 2] = c.B;
                        buf[o + 3] = a;
                    }
                }
            }
            // 烘焙到不可变 Bitmap（经内存 PNG 解码）：Skia 会把不可变位图缓存为 GPU 纹理，只上传一次且长期驻留资源缓存；
            // WriteableBitmap 为可变位图，无法保证长期复用同一 GPU 纹理快照。
            byte[] png = EncodeRgbaToPng(buf, atlasW, atlasH);
            using var ms = new MemoryStream(png, writable: false);
            burst.TrailAtlas = new Bitmap(ms);
        }

        private static byte[] EncodeRgbaToPng(byte[] rgba, int width, int height)
        {
            // 最小 PNG 编码：8bit RGBA、逐行 filter=0、ZLib 压缩（System.IO.Compression 内置，不依赖额外库）
            int rowBytes = width * 4;
            var raw = new byte[(rowBytes + 1) * height];
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(rgba, y * rowBytes, raw, y * (rowBytes + 1) + 1, rowBytes);
            using var zms = new MemoryStream();
            using (var z = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            byte[] idat = zms.ToArray();

            using var png = new MemoryStream();
            png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
            var ihdr = new byte[13];
            WriteBe(ihdr, 0, width); WriteBe(ihdr, 4, height);
            ihdr[8] = 8; ihdr[9] = 6; // 8bit RGBA
            WritePngChunk(png, "IHDR", ihdr, 0, ihdr.Length);
            WritePngChunk(png, "IDAT", idat, 0, idat.Length);
            WritePngChunk(png, "IEND", Array.Empty<byte>(), 0, 0);
            return png.ToArray();
        }

        private static void WriteBe(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }

        private static void WritePngChunk(Stream s, string type, byte[] data, int offset, int count)
        {
            s.WriteByte((byte)(count >> 24)); s.WriteByte((byte)(count >> 16)); s.WriteByte((byte)(count >> 8)); s.WriteByte((byte)count);
            for (int i = 0; i < 4; i++) s.WriteByte((byte)type[i]);
            s.Write(data, offset, count);
            uint crc = 0xFFFFFFFFu;
            crc = PngCrc(crc, type);
            for (int i = 0; i < count; i++) crc = PngCrc(crc, data[offset + i]);
            crc ^= 0xFFFFFFFFu;
            s.WriteByte((byte)(crc >> 24)); s.WriteByte((byte)(crc >> 16)); s.WriteByte((byte)(crc >> 8)); s.WriteByte((byte)crc);
        }

        private static uint PngCrc(uint crc, string str)
        {
            for (int i = 0; i < str.Length; i++) crc = PngCrc(crc, (byte)str[i]);
            return crc;
        }

        private static uint PngCrc(uint crc, byte b)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            return crc;
        }

        private static void DrawNormalBurst(DrawingContext ctx, Point origin, Burst burst, double ageSec, double tMs)
        {
            var sparks = burst.Normal!;
            // 绽放持续时间缩短到 75%：粒子物理/生命周期/闪烁统一按 1/BurstTimeScale 的慢放时间求值
            double animSec = ageSec / Burst.BurstTimeScale;
            double animMs = tMs / Burst.BurstTimeScale;
            // 拖尾时长 0.8 秒（真实时间）→ 换算到慢放后的物理时间
            double trailAnimSec = 0.8 / Burst.BurstTimeScale;
            EnsureTrailAtlas(burst);
            var trailAtlas = burst.TrailAtlas!;
            for (int i = 0; i < sparks.Length; i++)
            {
                ref readonly var s = ref sparks[i];
                if (animSec >= s.LifeSec) continue;
                var pNow = NormalPos(origin, in s, animSec, out _, out _);
                double lifeFrac = animSec / s.LifeSec;
                double fade = lifeFrac < 0.08 ? lifeFrac / 0.08 : Math.Pow(1.0 - (lifeFrac - 0.08) / 0.92, 1.25);
                double twinkle = 0.70 + 0.30 * Math.Sin(animMs * s.TwinkleFreq + s.Phase);
                double brightness = Math.Clamp(fade * twinkle * s.Brightness, 0.0, 1.4);
                byte alpha = (byte)Math.Clamp(255.0 * brightness, 0, 255);
                if (alpha == 0) continue;
                var c = HsvToColor(WrapHue(s.Hue), s.Sat, Math.Min(1.0, 0.80 + 0.35 * brightness));
                double radius = s.Size * (1.0 - 0.30 * lifeFrac);

                // 拖尾：过去 0.8 秒（真实时间）轨迹，线宽 = 粒子直径；不透明度靠近粒子端 85% → 末端 0 的线性渐变。
                // 轨迹在 0.8s 内近似沿径向直线，用预烘焙渐变条带贴图沿头尾方向旋转/缩放绘制（GPU 纹理缓存命中，无逐帧路径/渐变分配）。
                double trailStart = Math.Max(0.0, animSec - trailAnimSec);
                double trailLenAnim = animSec - trailStart;
                if (trailLenAnim > 0.004)
                {
                    var tailPoint = NormalPos(origin, in s, trailStart, out _, out _);
                    double tdx = pNow.X - tailPoint.X;
                    double tdy = pNow.Y - tailPoint.Y;
                    double tlen = Math.Sqrt(tdx * tdx + tdy * tdy);
                    if (tlen > 0.5)
                    {
                        int col = i % TrailAtlasCols;
                        int row = i / TrailAtlasCols;
                        var srcRect = new Rect(col * TrailCellW, row * TrailCellH, TrailCellW, TrailCellH);
                        // 局部坐标：x 0→1 对应 尾部→靠近粒子端；y -0.5→0.5 对应线宽（粒子直径）居中
                        var destRect = new Rect(0, -0.5, 1, 1);
                        var matrix = Matrix.CreateScale(tlen, Math.Max(1.0, radius * 2.0))
                                     * Matrix.CreateRotation(Math.Atan2(tdy, tdx))
                                     * Matrix.CreateTranslation(tailPoint.X, tailPoint.Y);
                        using (ctx.PushOpacity(Math.Clamp(brightness, 0.0, 1.0)))
                        using (ctx.PushTransform(matrix))
                            ctx.DrawImage(trailAtlas, srcRect, destRect);
                    }
                }

                // 性能优化：去掉每个粒子的半透明光晕（大量 overdraw），保留主体亮色 + 大粒子白芯
                ctx.DrawEllipse(new ImmutableSolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)), null, pNow, radius, radius);
                if (s.Size >= 2.0)
                {
                    byte coreAlpha = (byte)Math.Min(255, alpha * 1.1);
                    ctx.DrawEllipse(new ImmutableSolidColorBrush(Color.FromArgb(coreAlpha, 255, 255, 244)), null, pNow, radius * 0.45, radius * 0.45);
                }
            }
        }

        private static void DrawTextBurst(DrawingContext ctx, Point origin, Burst burst, double ageSec, double tMs)
        {
            var sparks = burst.Text!;
            // 绽放持续时间缩短到 75%：字形汇聚/保持/下坠时间线与运动全部按慢放时间求值
            double animSec = ageSec / Burst.BurstTimeScale;
            double animMs = tMs / Burst.BurstTimeScale;
            for (int i = 0; i < sparks.Length; i++)
            {
                ref readonly var s = ref sparks[i];
                if (animSec >= s.TotalLifeSec) continue;
                Point pos;
                double alphaScale;
                double sizeScale = 1.0;

                double assemblyStart = s.DelaySec;
                double assemblyEnd = assemblyStart + s.AssembleSec;
                if (animSec < assemblyStart)
                {
                    // 爆心闪开后迅速射出一小段
                    double k = Math.Clamp(animSec / Math.Max(0.02, assemblyStart), 0.0, 1.0);
                    pos = new Point(origin.X + s.StartOffset.X * EaseOutCubic(k), origin.Y + s.StartOffset.Y * EaseOutCubic(k));
                    alphaScale = 0.85 * k;
                }
                else if (animSec < assemblyEnd)
                {
                    // 向「2027」字形目标点汇聚（缓出）
                    double k = (animSec - assemblyStart) / s.AssembleSec;
                    double e = EaseOutCubic(k);
                    double sx = origin.X + s.StartOffset.X;
                    double sy = origin.Y + s.StartOffset.Y;
                    double tx = origin.X + s.TargetOffset.X;
                    double ty = origin.Y + s.TargetOffset.Y;
                    pos = new Point(Lerp(sx, tx, e), Lerp(sy, ty, e));
                    alphaScale = 0.85 + 0.15 * e;
                }
                else if (animSec < Burst.TextReleaseSec)
                {
                    // 字形保持：轻微闪烁/呼吸（位置基本不动，保证「2027」清晰可读）
                    double jitter = 0.55 * Math.Sin(animMs * s.TwinkleFreq + s.Phase);
                    pos = new Point(
                        origin.X + s.TargetOffset.X + jitter,
                        origin.Y + s.TargetOffset.Y + jitter * 0.6);
                    alphaScale = 0.86 + 0.14 * Math.Sin(animMs * s.TwinkleFreq * 1.3 + s.Phase * 1.7);
                    sizeScale = 1.0 + 0.10 * Math.Sin(animMs * 0.012 + s.Phase);
                }
                else
                {
                    // 字形散开下坠淡出
                    double dt = animSec - Burst.TextReleaseSec;
                    double fadeDuration = s.TotalLifeSec - Burst.TextReleaseSec;
                    if (dt >= fadeDuration) continue;
                    double x = origin.X + s.TargetOffset.X + s.DriftVx * dt;
                    double y = origin.Y + s.TargetOffset.Y + s.DriftVy * dt + 0.5 * 46.0 * dt * dt;
                    pos = new Point(x, y);
                    double k = dt / fadeDuration;
                    alphaScale = Math.Pow(1.0 - k, 1.35);
                    sizeScale = 1.0 - 0.30 * k;
                }

                byte alpha = (byte)Math.Clamp(255.0 * alphaScale, 0, 255);
                if (alpha == 0) continue;
                var c = Color.FromArgb(255, s.R, s.G, s.B);
                double radius = s.Size * sizeScale;

                // 不再为每个散开粒子画尾迹线段（减少消散阶段数百次 DrawLine/Pen 分配）
                // 性能优化：每个粒子只画 1 个主体彩点（去掉光晕与大半径白芯，减少 2/3 绘制调用与 overdraw），颜色清晰的点阵仍完整保留黄橙渐变
                ctx.DrawEllipse(new ImmutableSolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)), null, pos, radius, radius);
            }
        }

        private static Point NormalPos(Point origin, in NormalSpark s, double ageSec, out double vxNow, out double vyNow)
        {
            // 线性阻力解析解：v(t) = v0·e^{-kt} + 重力项；位移 x(t) = v0·(1-e^{-kt})/k + 0.5·g·t²
            double k = s.DragK;
            double decay = Math.Exp(-k * ageSec);
            double dispFactor = (1.0 - decay) / k;
            double vx0 = Math.Cos(s.Angle) * s.Speed;
            double vy0 = Math.Sin(s.Angle) * s.Speed;
            vxNow = vx0 * decay;
            vyNow = vy0 * decay + s.Gravity * ageSec;
            // 额外向下加速度 5 px/s²：t 为距绽放瞬间（t=0）的真实秒数（ageSec 为慢放后物理时间，乘回时间倍率）
            double tSinceBurst = ageSec * Burst.BurstTimeScale;
            double x = origin.X + vx0 * dispFactor;
            double y = origin.Y + vy0 * dispFactor + 0.5 * s.Gravity * ageSec * ageSec
                       + 0.5 * ExtraDownwardAccelPxPerSec2 * tSinceBurst * tSinceBurst;
            return new Point(x, y);
        }

        private static double EaseRocket(double t)
        {
            t = Math.Clamp(t, 0.0, 1.0);
            // 先快后慢地升到顶点，接近绽放点时明显减速
            return 1.0 - Math.Pow(1.0 - t, 2.35);
        }

        private static double EaseOutCubic(double t)
        {
            t = Math.Clamp(t, 0.0, 1.0);
            double inv = 1.0 - t;
            return 1.0 - inv * inv * inv;
        }

        private static Point Lerp(Point a, Point b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        private static double Lerp(double a, double b, double t) => a + (b - a) * t;
        private static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);
        private static double WrapHue(double h) { h %= 360.0; if (h < 0) h += 360.0; return h; }
    }

    private readonly struct Rocket
    {
        public readonly Point Launch;
        public readonly Point Explode;
        public readonly int DelayMs;
        public readonly int FlightMs;
        public readonly double Hue;
        public long ExplodeAtMs => (long)DelayMs + FlightMs;

        private Rocket(Point launch, Point explode, int delayMs, int flightMs, double hue)
        {
            Launch = launch; Explode = explode; DelayMs = delayMs; FlightMs = flightMs; Hue = hue;
        }

        public static Rocket Create(Point launch, Point explode, int delayMs, double hue, Random rng)
        {
            double dist = Math.Sqrt((explode.X - launch.X) * (explode.X - launch.X) + (explode.Y - launch.Y) * (explode.Y - launch.Y));
            // 发射速度 60%：飞行时间 = 原飞行时间 / 0.6（上下限同比放宽，避免被旧上限截短）
            int flight = (int)Math.Clamp(dist / (0.62 * RocketSpeedScale), 460.0 / RocketSpeedScale, 760.0 / RocketSpeedScale);
            return new Rocket(launch, explode, delayMs, flight, hue);
        }
    }

    private sealed class Burst
    {
        public bool IsText;
        public double BaseHue;
        public NormalSpark[]? Normal;
        public TextSpark[]? Text;
        public Bitmap? TrailAtlas;
        public RadialGradientBrush? GlowBrush;
        public double FlashScale = 1.0;
        // 绽放持续时间：初版 250% 的 75% = 187.5%（所有烟花：左右圆形绽放 + 中间「2027」字形）；
        // 粒子时间线在绘制时按 1/BurstTimeScale 慢放，最大时长同步按该倍率计入退出等待
        public const double BurstTimeScale = 1.875;
        public long MaxLifeMs => (long)((IsText ? TextMaxLifeSec : NormalMaxLifeSec) * 1000.0 * BurstTimeScale);
        public double NormalMaxLifeSec;
        public double TextMaxLifeSec;

        // 「2027」字形时间线（秒，自爆炸起算）
        public const double TextAssembleSec = 0.42;
        public const double TextReleaseSec = 1.34;

        public static Burst CreateNormal(Point origin, double radius, double baseHue, Random rng)
        {
            // 粒子数按环长加密，但 1s 拖尾本身会形成放射状实线，160+40 已足够撑满 250% 半径的圆环，兼顾绘制帧率
            const int outer = 160;
            const int inner = 40;
            var sparks = new NormalSpark[outer + inner];
            double maxLife = 0;
            double baseSpeed = radius * 2.2 / (1.0 - Math.Exp(-2.2 * 0.42));   // 0.42s 左右到达目标半径附近
            for (int i = 0; i < sparks.Length; i++)
            {
                bool isInner = i >= outer;
                double angle = i < outer
                    ? i * (Math.PI * 2.0 / outer) + (rng.NextDouble() - 0.5) * 0.07
                    : rng.NextDouble() * Math.PI * 2.0;
                // 外圈接近等速成环（圆形轮廓清晰），内圈稍慢填充层次；sqrt 分布仅用于内圈随机半径
                double speed = isInner
                    ? baseSpeed * (0.44 + 0.20 * Math.Sqrt(rng.NextDouble()))
                    : baseSpeed * (0.94 + 0.12 * rng.NextDouble());
                double life = isInner
                    ? 0.95 + rng.NextDouble() * 0.45
                    : 1.12 + rng.NextDouble() * 0.42;
                // 粒子大小改为原标称尺寸的 35%~100% 随机值（形成大小不一的颗粒层次）
                double baseSize = isInner ? 1.5 + rng.NextDouble() * 1.1 : 1.7 + rng.NextDouble() * 1.2;
                double sizeFactor = 0.35 + rng.NextDouble() * 0.65;
                double size = baseSize * sizeFactor;
                maxLife = Math.Max(maxLife, life);
                double hue = baseHue + (rng.NextDouble() - 0.5) * (isInner ? 46.0 : 26.0);
                sparks[i] = new NormalSpark
                {
                    Angle = angle,
                    Speed = speed,
                    DragK = 2.2 + rng.NextDouble() * 0.35,
                    Gravity = 105.0 + rng.NextDouble() * 25.0,
                    LifeSec = life,
                    Size = size,
                    Hue = hue,
                    Sat = 0.65 + rng.NextDouble() * 0.33,
                    Brightness = 0.85 + rng.NextDouble() * 0.20,
                    TwinkleFreq = isInner ? 0.085 + rng.NextDouble() * 0.04 : 0.045 + rng.NextDouble() * 0.035,
                    Phase = rng.NextDouble() * Math.PI * 2.0,
                };
            }
            return new Burst
            {
                IsText = false,
                BaseHue = baseHue,
                Normal = sparks,
                NormalMaxLifeSec = maxLife,
            };
        }

        public static Burst CreateText(Point origin, string text, double targetWidthDip, double baseHue, Random rng)
        {
            // 组成「2027」的粒子数减半（采样上限 1600 按 50% 抽稀）；200% 字号 + 常规字重下仍保持字形可读
            var offsets = SampleTextShape(text, targetWidthDip, 1600, 0.50);
            if (offsets.Count < 24)
            {
                // 文字采样失败：退回普通圆形烟花，至少保证退出效果可见
                var fallback = CreateNormal(origin, Math.Max(52.0, targetWidthDip * 0.5), baseHue, rng);
                fallback.FlashScale = 0.9;
                return fallback;
            }
            var sparks = new TextSpark[offsets.Count];
            double maxLife = 0;
            double minX = 0, maxX = 1, minY = 0, maxY = 1;
            bool first = true;
            for (int i = 0; i < offsets.Count; i++)
            {
                if (first)
                {
                    minX = maxX = offsets[i].X;
                    minY = maxY = offsets[i].Y;
                    first = false;
                }
                else
                {
                    minX = Math.Min(minX, offsets[i].X);
                    maxX = Math.Max(maxX, offsets[i].X);
                    minY = Math.Min(minY, offsets[i].Y);
                    maxY = Math.Max(maxY, offsets[i].Y);
                }
            }
            double spanX = Math.Max(1.0, maxX - minX);
            double spanY = Math.Max(1.0, maxY - minY);
            for (int i = 0; i < offsets.Count; i++)
            {
                var target = offsets[i];
                double dirAngle = rng.NextDouble() * Math.PI * 2.0;
                double burstDist = 10.0 + rng.NextDouble() * 34.0;
                double nx = maxX > 0.01 ? target.X / maxX : 0;
                double ny = maxY > 0.01 ? target.Y / maxY : 0;
                double delay = rng.NextDouble() * 0.10;
                double totalLife = TextReleaseSec + 0.58 + rng.NextDouble() * 0.12;
                maxLife = Math.Max(maxLife, totalLife);
                // 黄橙渐变：按字形位置从左上亮黄过渡到右下橙色（横向权重更大，竖向略作渐变层次）
                double gx = (target.X - minX) / spanX;
                double gy = (target.Y - minY) / spanY;
                var sparkColor = EvaluateYearGradient(Math.Clamp(gx * 0.82 + gy * 0.18, 0.0, 1.0));
                sparks[i] = new TextSpark
                {
                    TargetOffset = target,
                    StartOffset = new Point(Math.Cos(dirAngle) * burstDist, Math.Sin(dirAngle) * burstDist),
                    DelaySec = delay,
                    AssembleSec = TextAssembleSec - 0.06 + rng.NextDouble() * 0.10,
                    TotalLifeSec = totalLife,
                    DriftVx = nx * (6.0 + rng.NextDouble() * 14.0) + (rng.NextDouble() - 0.5) * 16.0,
                    DriftVy = ny * (4.0 + rng.NextDouble() * 8.0) + (rng.NextDouble() - 0.5) * 10.0 - rng.NextDouble() * 6.0,
                    Size = 1.75 + rng.NextDouble() * 1.35,
                    R = sparkColor.R,
                    G = sparkColor.G,
                    B = sparkColor.B,
                    TwinkleFreq = 0.05 + rng.NextDouble() * 0.06,
                    Phase = rng.NextDouble() * Math.PI * 2.0,
                };
            }
            return new Burst
            {
                IsText = true,
                BaseHue = baseHue,
                Text = sparks,
                FlashScale = 0.85,
                TextMaxLifeSec = maxLife,
            };
        }

        /// <summary>「2027」字形黄橙渐变：0=亮黄 #FFE94A → 0.5=金黄 #FFB31A → 1=橙 #FF7A00（与悬浮窗上方装饰文本一致）。</summary>
        private static double Mix(double a, double b, double t) => a + (b - a) * t;

        private static Color EvaluateYearGradient(double t)
        {
            t = Math.Clamp(t, 0.0, 1.0);
            // 亮黄 #FFE94A → 金黄 #FFB31A → 橙 #FF7A00
            double r, g, b;
            if (t <= 0.5)
            {
                double k = t / 0.5;
                r = Mix(0xFF, 0xFF, k);
                g = Mix(0xE9, 0xB3, k);
                b = Mix(0x4A, 0x1A, k);
            }
            else
            {
                double k = (t - 0.5) / 0.5;
                r = Mix(0xFF, 0xFF, k);
                g = Mix(0xB3, 0x7A, k);
                b = Mix(0x1A, 0x00, k);
            }
            return Color.FromArgb(255,
                (byte)Math.Clamp(Math.Round(r), 0, 255),
                (byte)Math.Clamp(Math.Round(g), 0, 255),
                (byte)Math.Clamp(Math.Round(b), 0, 255));
        }

        /// <summary>把文字转成矢量轮廓几何后按网格采样（Geometry.FillContains），归一化为粒子目标偏移（以文字块中心为原点，单位 DIP）。</summary>
        private static System.Collections.Generic.List<Point> SampleTextShape(string text, double targetWidthDip, int maxPoints, double densityScale = 1.0)
        {
            var result = new System.Collections.Generic.List<Point>();
            try
            {
                Typeface typeface;
                // 字重减小为常规（取消 Bold 合成加粗），配合 200% 字号让字形更修长；同时加密采样保持细笔画清晰
                try
                {
                    typeface = new Typeface(new FontFamily(FloatScheduleYearBanner.ResolveFontFamilySource()), FontStyle.Normal, FontWeight.Normal);
                }
                catch
                {
                    typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
                }
                var formatted = new FormattedText(
                    text,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    132.0,
                    Brushes.White);
                var geometry = formatted.BuildGeometry(new Point(0, 0));
                if (geometry == null) return result;
                var bounds = geometry.Bounds;
                if (bounds.Width < 8 || bounds.Height < 8) return result;

                // 按 2 DIP 网格采样字形轮廓内部点（细体数字笔画较窄，2 DIP 采样可保持 200% 字号下的清晰笔画）
                var raw = new System.Collections.Generic.List<Point>();
                const double step = 2.0;
                for (double y = bounds.Top + step * 0.5; y < bounds.Bottom; y += step)
                {
                    for (double x = bounds.Left + step * 0.5; x < bounds.Right; x += step)
                    {
                        var p = new Point(x, y);
                        if (geometry.FillContains(p))
                            raw.Add(p);
                    }
                }
                if (raw.Count == 0) return result;

                double rawW = Math.Max(1.0, bounds.Width);
                double scale = targetWidthDip / rawW;
                double cx = bounds.Left + bounds.Width * 0.5;
                double cy = bounds.Top + bounds.Height * 0.5;
                // 点数过多时按等间隔均匀抽稀（保证字形轮廓均匀覆盖），并按密度倍率控制最终粒子数
                int baseTake = Math.Min(raw.Count, maxPoints);
                int take = Math.Max(24, (int)Math.Round(baseTake * Math.Clamp(densityScale, 0.05, 1.0)));
                for (int i = 0; i < take; i++)
                {
                    int idx = take == raw.Count ? i : (int)((long)i * raw.Count / take);
                    var p = raw[idx];
                    result.Add(new Point((p.X - cx) * scale, (p.Y - cy) * scale));
                }
            }
            catch
            {
                // 忽略：调用方会回退为普通烟花
            }
            return result;
        }
    }

    private struct NormalSpark
    {
        public double Angle;
        public double Speed;
        public double DragK;
        public double Gravity;
        public double LifeSec;
        public double Size;
        public double Hue;
        public double Sat;
        public double Brightness;
        public double TwinkleFreq;
        public double Phase;
    }

    private struct TextSpark
    {
        public Point TargetOffset;
        public Point StartOffset;
        public double DelaySec;
        public double AssembleSec;
        public double TotalLifeSec;
        public double DriftVx;
        public double DriftVy;
        public double Size;
        public byte R;
        public byte G;
        public byte B;
        public double TwinkleFreq;
        public double Phase;
    }

    /// <summary>HSV（H 0-360，S/V 0-1）转 RGB 亮色；保证 alpha 255。</summary>
    private static Color HsvToColor(double hue, double sat, double val)
    {
        hue = ((hue % 360.0) + 360.0) % 360.0;
        sat = Math.Clamp(sat, 0.0, 1.0);
        val = Math.Clamp(val, 0.0, 1.0);
        double c = val * sat;
        double x = c * (1.0 - Math.Abs((hue / 60.0) % 2.0 - 1.0));
        double m = val - c;
        double r = 0, g = 0, b = 0;
        if (hue < 60) { r = c; g = x; }
        else if (hue < 120) { r = x; g = c; }
        else if (hue < 180) { g = c; b = x; }
        else if (hue < 240) { g = x; b = c; }
        else if (hue < 300) { r = x; b = c; }
        else { r = c; b = x; }
        return Color.FromArgb(255,
            (byte)Math.Clamp((r + m) * 255.0 + 0.5, 0, 255),
            (byte)Math.Clamp((g + m) * 255.0 + 0.5, 0, 255),
            (byte)Math.Clamp((b + m) * 255.0 + 0.5, 0, 255));
    }
}
