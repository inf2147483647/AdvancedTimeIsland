using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 液态玻璃的「指针光晕 + 按住粒子」——独立渲染层（不经过抓屏 / 折射管线）。
///
/// 旧实现把光晕逐像素烘焙进液态玻璃的折射位图里：位置换算用的是"采样那一刻"的窗口矩形，
/// 而抓帧 → 折射 → 提交 → 上传整条链路要走一个到几个采样周期；窗口拖动时这份位置立刻过期，
/// 光晕相对卡片就会前后跳（抖动），粒子同理。光晕本身与屏幕内容无关，没必要挤进抓屏管线。
///
/// 现在改为 Avalonia 自绘控件：
///  · 位置在**渲染时**取系统光标 + 窗口当前位置换算成本地坐标，与窗口合成同一帧上屏（0 延迟）；
///  · 动画状态由 8ms 定时器推进（悬停淡入淡出 / 按下缓动 / 粒子寿命），只调 InvalidateVisual，
///    不触发布局，也不新增可视层的位图开销；
///  · 挂在卡片外层（材质层之外），因此不受卡片内容每 5 秒整表重建的影响；
///  · 圆角裁剪、卡片不透明度（悬停淡化 / 贴边滑出）都跟随卡片。
/// 粒子位置以**屏幕坐标**存储：相对桌面漂移，窗口移动不会拖着粒子走，飘出卡片后只停止绘制。
/// </summary>
public sealed class FloatSchedulePointerGlow : Control
{
    sealed class Particle
    {
        public double X, Y;      // 屏幕物理像素
        public double VX, VY;    // 当前速度向量（每 0.1s 重新指向光标）
        public double Speed;     // 本粒子的漂移速度（10~15 物理像素/秒，创建时随机定死）
        public double RetargetAcc;   // 距下一次"朝光标重新定向"的累计时长
        public double Age;       // 已存活时长（秒）
    }

    // ---- 光晕 ----
    /// <summary>悬停时的指针光晕峰值不透明度（用户指定最高 40%）。</summary>
    const double GlowPeakAlpha = 0.40;
    /// <summary>按住左键时的额外增益：0.40 → 0.65（≈1.625 倍），松开后回落到悬停水平。</summary>
    const double GlowPressGain = 0.625;
    /// <summary>增强 / 回落动画时长（秒），easeOutCubic。</summary>
    const double GlowPressDuration = 1.0;
    /// <summary>光晕半径 = 卡片短边 × 该系数。</summary>
    const double GlowRadiusScale = 0.62;
    /// <summary>悬停淡入淡出的时间常数（秒）。</summary>
    const double GlowLevelTau = 0.12;

    // ---- 粒子 ----
    const double ParticleRate = 32.0;        // 每秒生成数
    const double ParticleLife = 1.0;         // 寿命（秒）
    /// <summary>粒子朝光标漂移的速度区间（屏幕物理像素/秒），创建时每个粒子随机取一个。</summary>
    const double ParticleSpeedMin = 30.0, ParticleSpeedMax = 70.0;
    /// <summary>朝光标重新定向的周期（秒）。</summary>
    const double ParticleRetargetInterval = 0.1;
    const double ParticlePeakAlpha = 0.60;   // 峰值不透明度
    const double ParticleRadiusPx = 2.2;     // 粒子半径（物理像素）
    const double ParticleFieldScale = 0.65;  // 出生圆半径 = 光晕半径 × 该系数
    const int MaxParticles = 64;

    readonly List<Particle> _particles = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(8) };

    double _level;                              // 0~1 悬停强度
    double _press, _pressFrom, _pressTarget;    // 按下增益 0~1（定长缓动）
    double _pressTime;
    double _spawnAcc;
    long _lastTick;
    int _lastCursorX = int.MinValue, _lastCursorY = int.MinValue;
    bool _enabled;
    uint _tintArgb = 0xFFFFFFFF;
    IBrush? _glowBrush;
    Control? _opacitySource;

    // 圆角裁剪几何缓存（尺寸 / 圆角不变时复用）
    double _cornerRadius;
    // 裁剪几何缓存（尺寸 / 圆角不变时复用，避免拖动期间每帧重建几何）
    Size _clipSize;
    double _clipRadius = -1;

    public FloatSchedulePointerGlow()
    {
        IsHitTestVisible = false;
        _timer.Tick += (_, _) => OnTick();
    }

    /// <summary>是否启用光晕（仅液态玻璃材质）。关闭时立即清空粒子与增益。</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (!value)
            {
                _particles.Clear();
                _spawnAcc = 0;
                _press = _pressFrom = _pressTarget = 0;
                _pressTime = GlowPressDuration;
                _lastTick = 0;
            }
            UpdateTimer();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// 光晕 / 粒子的颜色（0xAARRGGBB，只用 RGB 分量，alpha 由各自曲线决定）。
    /// 深色主题保持白色；浅色主题由宿主设为 ClassIsland 强调色（"跟随系统"解析出的浅色同样算浅色）。
    /// </summary>
    public uint TintArgb
    {
        get => _tintArgb;
        set
        {
            if (_tintArgb == value) return;
            _tintArgb = value;
            _glowBrush = null;
            InvalidateVisual();
        }
    }

    /// <summary>卡片圆角（DIP），光晕与粒子按它在卡片矩形内裁剪。</summary>
    public double CornerRadius
    {
        get => _cornerRadius;
        set
        {
            if (Math.Abs(_cornerRadius - value) < 0.001) return;
            _cornerRadius = value;
            UpdateClip(Bounds.Size);   // 已布局时立即生效；未布局则由下一次 Arrange 按 finalSize 设置
            InvalidateVisual();
        }
    }

    /// <summary>不透明度的跟随源（通常是卡片 Border）：悬停淡化 / 贴边滑出时一起变淡。</summary>
    public Control? OpacitySource
    {
        get => _opacitySource;
        set => _opacitySource = value;
    }

    protected override Size MeasureOverride(Size availableSize) => default;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    void UpdateTimer()
    {
        bool shouldRun = _enabled && VisualRoot != null;
        if (shouldRun && !_timer.IsEnabled) { _lastTick = 0; _timer.Start(); }
        else if (!shouldRun && _timer.IsEnabled) _timer.Stop();
    }

    double Scale
    {
        get
        {
            double sc = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            return sc > 0 ? sc : 1.0;
        }
    }

    /// <summary>系统光标位置（屏幕物理像素）。</summary>
    static bool TryGetCursorScreen(out int px, out int py)
        => FloatScheduleScreenCapture.TryGetCursorPosition(out px, out py);

    /// <summary>把系统光标换算成控件本地坐标（DIP）。</summary>
    bool TryGetCursorLocal(out double lx, out double ly) => TryGetCursorLocal(out lx, out ly, out _, out _);

    /// <summary>
    /// 卡片左上角的屏幕物理坐标。直接问平台（ClientToScreen），不读 <c>Window.Position</c> 缓存：
    /// 窗口被外部程序移动 / 恢复（防隐藏守卫、窗口管理工具）时托管缓存可能还没同步，
    /// 那时光晕与粒子会整体错位，甚至在本该不可见的位置继续亮着。
    /// </summary>
    bool TryGetCardOriginPx(out PixelPoint origin)
    {
        origin = default;
        if (VisualRoot == null) return false;
        origin = this.PointToScreen(new Point(0, 0));
        return true;
    }

    /// <summary>同时给出屏幕物理坐标（粒子重新定向要用原始屏幕坐标）。</summary>
    bool TryGetCursorLocal(out double lx, out double ly, out int screenX, out int screenY)
    {
        lx = ly = 0;
        screenX = screenY = 0;
        if (!TryGetCardOriginPx(out var origin)) return false;
        if (!TryGetCursorScreen(out screenX, out screenY)) return false;
        double sc = Scale;
        lx = (screenX - origin.X) / sc;
        ly = (screenY - origin.Y) / sc;
        return true;
    }

    void OnTick()
    {
        if (!_enabled) return;
        // 窗口隐藏 / 贴边滑出过渡期间不推进（与抓屏采样一致）；顺便把状态清干净，
        // 免得外部把窗口藏一会儿再恢复（防隐藏守卫等）之后，残留的粒子与增益凭空出现。
        if (!IsEffectivelyVisible)
        {
            if (_particles.Count > 0) { _particles.Clear(); _spawnAcc = 0; }
            _level = 0;
            _press = _pressFrom = _pressTarget = 0;
            _pressTime = GlowPressDuration;
            return;
        }
        if (_opacitySource != null && Math.Abs(Opacity - _opacitySource.Opacity) > 0.001)
            Opacity = _opacitySource.Opacity;

        long now = Environment.TickCount64;
        double dt = _lastTick == 0 ? 0.016 : Math.Clamp((now - _lastTick) / 1000.0, 0.001, 0.2);
        _lastTick = now;

        bool cursorMoved = false;
        bool inCard = false;
        bool hasCursor = TryGetCursorLocal(out double lx, out double ly, out int cx, out int cy);
        if (hasCursor)
        {
            inCard = lx >= 0 && lx < Bounds.Width && ly >= 0 && ly < Bounds.Height;
            if (cx != _lastCursorX || cy != _lastCursorY)
            {
                _lastCursorX = cx; _lastCursorY = cy;
                cursorMoved = true;
            }
        }

        double levelBefore = _level;
        _level += ((inCard ? 1 : 0) - _level) * (1 - Math.Exp(-dt / GlowLevelTau));

        // 按下增益：左键按住时增强、松开后回落。每条动画固定 1 秒、easeOutCubic（前快后慢、末速为 0）。
        // 用异步键状态而不是指针事件：悬浮窗可能点击穿透、且拖动过程中不保证有 PointerPressed。
        bool pressed = inCard && FloatScheduleScreenCapture.IsLeftButtonDown();
        double pressTarget = pressed ? 1 : 0;
        if (pressTarget != _pressTarget)
        {
            // 中途反向（快速点按）：从当前值重新起算，仍保证整段动画 1 秒、平稳收尾
            _pressFrom = _press;
            _pressTarget = pressTarget;
            _pressTime = 0;
        }
        if (_pressTime < GlowPressDuration)
        {
            _pressTime = Math.Min(GlowPressDuration, _pressTime + dt);
            double t = _pressTime / GlowPressDuration;
            double inv = 1 - t;
            _press = _pressFrom + (_pressTarget - _pressFrom) * (1 - inv * inv * inv);
        }
        else _press = _pressTarget;

        bool particlesAlive = UpdateParticles(dt, pressed, hasCursor, cx, cy);

        if (cursorMoved || particlesAlive || pressed
            || Math.Abs(_level - levelBefore) > 0.002
            || _pressTime < GlowPressDuration)
            InvalidateVisual();
    }

    /// <summary>
    /// 粒子生成与推进：按住时每秒 14 个，出生点均匀落在「光晕半径 × 0.65」的圆内；
    /// 寿命 1 秒（0~0.2s 渐显到 60%、0.2~0.4s 保持、0.4~1.0s 渐隐到 0）；漂移速度每个粒子在 10~15 px/s 间随机，
    /// 方向每 0.1s 重新指向鼠标指针（跟随光标，光标移动时粒子会改变朝向）。
    /// 位置是屏幕坐标，所以窗口移动不会拖着粒子跑。返回是否仍有粒子需要绘制。
    /// </summary>
    bool UpdateParticles(double dt, bool pressed, bool hasCursor, int cursorX, int cursorY)
    {
        if (pressed && hasCursor)
        {
            double radiusPx = Math.Min(Bounds.Width, Bounds.Height) * GlowRadiusScale * Scale;
            double field = radiusPx * ParticleFieldScale;
            _spawnAcc += dt * ParticleRate;
            while (_spawnAcc >= 1.0 && _particles.Count < MaxParticles)
            {
                _spawnAcc -= 1.0;
                // 圆内均匀分布：半径取 sqrt(u)，否则粒子会明显堆在圆心
                double r = field * Math.Sqrt(Random.Shared.NextDouble());
                double ang = Random.Shared.NextDouble() * Math.PI * 2;
                var p = new Particle
                {
                    X = cursorX + Math.Cos(ang) * r,
                    Y = cursorY + Math.Sin(ang) * r,
                    Speed = ParticleSpeedMin + Random.Shared.NextDouble() * (ParticleSpeedMax - ParticleSpeedMin),
                    // 相位打散：不要让所有粒子在同一帧一起转向（那会出现整片同步抖动）
                    RetargetAcc = Random.Shared.NextDouble() * ParticleRetargetInterval,
                };
                AimAtCursor(p, cursorX, cursorY);   // 出生即朝向光标
                _particles.Add(p);
            }
        }
        else _spawnAcc = 0;   // 松开即清空累加，避免下次按下瞬间一次爆出一堆

        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Age += dt;
            if (p.Age >= ParticleLife) { _particles.RemoveAt(i); continue; }
            if (hasCursor)
            {
                p.RetargetAcc += dt;
                while (p.RetargetAcc >= ParticleRetargetInterval)
                {
                    p.RetargetAcc -= ParticleRetargetInterval;
                    AimAtCursor(p, cursorX, cursorY);
                }
            }
            p.X += p.VX * dt;
            p.Y += p.VY * dt;
        }
        return _particles.Count > 0;
    }

    /// <summary>把粒子的速度方向重新指向鼠标指针（速度大小不变）。已压在指针上时保持原方向，避免除零。</summary>
    static void AimAtCursor(Particle p, double cursorX, double cursorY)
    {
        double dx = cursorX - p.X, dy = cursorY - p.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.001) return;
        p.VX = dx / len * p.Speed;
        p.VY = dy / len * p.Speed;
    }

    /// <summary>粒子的透明度曲线：0.2s 渐显到 60% → 0.2s 保持 → 0.6s 渐隐到 0。</summary>
    static double ParticleAlpha(double age)
    {
        const double fadeIn = 0.2, hold = 0.2, fadeOut = 0.6;
        if (age <= 0) return 0;
        if (age < fadeIn) return ParticlePeakAlpha * (age / fadeIn);
        if (age < fadeIn + hold) return ParticlePeakAlpha;
        double t = (age - fadeIn - hold) / fadeOut;
        return t >= 1 ? 0 : ParticlePeakAlpha * (1 - t);
    }

    /// <summary>按卡片的圆角重算裁剪区域（Control.Clip 在两种 Avalonia 版本上都接受圆角矩形几何）。</summary>
    void UpdateClip(Size size)
    {
        double r = size.Width <= 0 || size.Height <= 0
            ? 0
            : Math.Clamp(_cornerRadius, 0, Math.Min(size.Width, size.Height) / 2);
        if (_clipSize == size && Math.Abs(_clipRadius - r) < 0.01) return;   // 拖动时 Arrange 频繁，未变则不重建几何
        _clipSize = size;
        _clipRadius = r;
        if (size.Width <= 0 || size.Height <= 0) { Clip = null; return; }
        Clip = r <= 0.01
            ? new RectangleGeometry(new Rect(size))
            : new RectangleGeometry { Rect = new Rect(size), RadiusX = r, RadiusY = r };
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        // 【必须用 finalSize】ArrangeOverride 执行时控件的 Bounds 还是上一轮的值：
        //   用 Bounds 会让裁剪区永远慢一步（裁剪矩形停留在首次 / 占位时的小尺寸），
        //   表现为光晕与粒子只在卡片靠上的一块区域里出现、下面被一条水平直边切掉。
        UpdateClip(finalSize);
        return result;
    }

    /// <summary>径向光晕画刷：alpha 按 (1 - r²)² 衰减（多个停靠点近似），颜色取 TintArgb。</summary>
    IBrush BuildGlowBrush()
    {
        var c = FloatScheduleRenderer.FromArgb(_tintArgb);
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
        };
        // r 与 (1 - r²)² 的对照：0→1、0.2→0.922、0.4→0.706、0.55→0.487、0.7→0.260、0.85→0.077、1→0
        double[] stops = { 0.0, 0.2, 0.4, 0.55, 0.7, 0.85, 1.0 };
        foreach (double r in stops)
        {
            double f = 1 - r * r;
            byte a = (byte)Math.Round(255 * f * f);
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(a, c.R, c.G, c.B), r));
        }
        return brush;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_enabled) return;
        if (Bounds.Width < 4 || Bounds.Height < 4) return;
        // 原点每帧现取（同一帧内光晕与粒子共用），窗口被外部移动后也不会错位
        if (!TryGetCardOriginPx(out var origin)) return;
        if (!TryGetCursorScreen(out int cursorPx, out int cursorPy)) return;
        double sc = Scale;
        double gx = (cursorPx - origin.X) / sc, gy = (cursorPy - origin.Y) / sc;

        double radius = Math.Min(Bounds.Width, Bounds.Height) * GlowRadiusScale;
        if (radius < 4) return;
        double peak = GlowPeakAlpha * _level * (1 + GlowPressGain * _press);

        if (peak > 0.002)
        {
            var brush = _glowBrush ??= BuildGlowBrush();
            using (context.PushOpacity(peak))
                context.DrawEllipse(brush, null, new Point(gx, gy), radius, radius);
        }

        if (_particles.Count == 0) return;
        var tint = FloatScheduleRenderer.FromArgb(_tintArgb);
        double dot = ParticleRadiusPx / sc;
        if (dot < 0.5) dot = 0.5;
        // 粒子位置是屏幕坐标：绘制时再换算，窗口移动 / 拖动不会让粒子跟着跑
        for (int i = 0; i < _particles.Count; i++)
        {
            var p = _particles[i];
            double a = ParticleAlpha(p.Age);
            if (a <= 0.002) continue;
            double lx = (p.X - origin.X) / sc, ly = (p.Y - origin.Y) / sc;
            if (lx < -dot || ly < -dot || lx > Bounds.Width + dot || ly > Bounds.Height + dot) continue;
            var brush = new ImmutableSolidColorBrush(Color.FromArgb((byte)Math.Round(a * 255), tint.R, tint.G, tint.B));
            context.DrawEllipse(brush, null, new Point(lx, ly), dot, dot);
        }
    }
}
