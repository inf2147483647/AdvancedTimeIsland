// 悬浮窗 FPS 角标统计器（共享层，纯 System + Avalonia.Controls，主项目与独立子进程同源编译）。
//
// 角标语义（规格 FR-29）：左 = 渲染 FPS（实际出帧率），右 = 无等待 FPS（不计垂直同步/等待的理论渲染率），
// 每 500ms 刷新一次，数值均为本窗口本地统计。
//
// 旧实现的问题（"从来没准确过"）：
//   · 进程内：Avalonia 11 的 Tick 事件签名是 Action<TimeSpan> 而旧反射按 EventHandler<TimeSpan> 订阅（静默失败，计数恒 0）；
//     Avalonia 12 的 Tick 是属性不是事件（直接 IsAvailable=false）；"无等待 FPS" 反射找 Renderer/RenderLoop 的 Fps 属性，
//     实际并不存在，只能恒回退成渲染 FPS。
//   · 独立进程：用 16ms DispatcherTimer 数 tick 再 ×2，恒等于 62.5/62.5，和真实出帧毫无关系。
//
// 新实现：
//   1. 用 TopLevel.RequestAnimationFrame 组成连续帧循环（仅角标开启且窗口可见时运行），在渲染前回调里把窗口根 Panel
//      的 Opacity 在 1 与 0.999 之间切换（肉眼不可辨）：产生真实可见变更，让渲染循环保持活动，禁用/空闲时零开销。
//   2. 渲染 FPS：对 Avalonia 渲染节拍（IRenderTimer.Tick，WinUIComposition 下每个 DWM 合成帧一次）计时计数，
//      500ms 内的实际帧数 / 实际耗时；反射不到时退回 rAF 回调计数。
//   3. 无等待 FPS：渲染节拍回调本身的耗时（ServerCompositor/渲染循环处理一帧的忙碌时间，不含等待下一 vblank 的时间），
//      理论帧率 = 1 / 平均忙碌时间；这正好对应"不计垂直同步/等待的理论渲染率"。
//   反射同时兼容 Avalonia 11（Timer.Tick 事件，Action<TimeSpan> 委托字段）与 Avalonia 12（DefaultRenderLoop._tick +
//   Timer.Tick 属性）。反射失败时不会抛异常，退化为 rAF 帧率。
using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 悬浮窗 FPS 角标统计器：驱动真实出帧并通过渲染节拍测量「渲染 FPS / 无等待 FPS」，每 500ms 回调一次。
/// 所有公开方法必须在 UI 线程调用。
/// </summary>
public sealed class FloatScheduleFpsMeter
{
    private const double SampleWindowMs = 500.0;
    private const double MaxDisplayFps = 9999.9;
    private const double IdleOpacity = 0.999;

    private readonly TopLevel _topLevel;
    private readonly Action<double, double> _onSample;

    private Visual? _repaintTarget;
    private double _repaintBaseOpacity = 1.0;

    private bool _active;
    private bool _running;
    private bool _disposed;
    private int _generation;
    private bool _toggle;

    private long _windowStartTimestamp;
    private int _rafFrames;
    private long _baseTickCount;
    private long _baseBusyTimestampDelta;

    private double _lastRenderFps;
    private double _lastNoWaitFps;

    /// <summary>创建统计器；<paramref name="onSample"/> 在 UI 线程回调 (渲染FPS, 无等待FPS)。</summary>
    public FloatScheduleFpsMeter(TopLevel topLevel, Action<double, double> onSample)
    {
        _topLevel = topLevel ?? throw new ArgumentNullException(nameof(topLevel));
        _onSample = onSample ?? throw new ArgumentNullException(nameof(onSample));
        try { _topLevel.PropertyChanged += OnTopLevelPropertyChanged; } catch { }
    }

    public double LastRenderFps => _lastRenderFps;
    public double LastNoWaitFps => _lastNoWaitFps;
    public bool IsRunning => _running;

    /// <summary>设置/更新用于强制出帧的根视觉（通常是承载整张卡片的根 Panel）。</summary>
    public void SetTarget(Visual? target)
    {
        if (ReferenceEquals(_repaintTarget, target)) return;
        RestoreTargetOpacity();
        _repaintTarget = target;
        _repaintBaseOpacity = target?.Opacity ?? 1.0;
    }

    /// <summary>开启/关闭统计（对应设置里的 FPS 角标开关；窗口不可见时自动暂停，可见后自动恢复）。</summary>
    public void SetActive(bool active)
    {
        if (_disposed)
        {
            _active = false;
            return;
        }
        if (_active == active)
        {
            if (active && !_running) TryStartLoop();
            return;
        }
        _active = active;
        if (active) TryStartLoop();
        else StopLoop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _active = false;
        StopLoop();
        try { _topLevel.PropertyChanged -= OnTopLevelPropertyChanged; } catch { }
        RestoreTargetOpacity();
        _repaintTarget = null;
    }

    /// <summary>角标统一文本格式：保留一位小数，不受系统区域小数符号影响。</summary>
    public static string Format(double renderFps, double noWaitFps)
    {
        if (!double.IsFinite(renderFps) || renderFps < 0) renderFps = 0;
        if (!double.IsFinite(noWaitFps) || noWaitFps < 0) noWaitFps = 0;
        return string.Format(CultureInfo.InvariantCulture, "{0:F1}/{1:F1}", renderFps, noWaitFps);
    }

    private void OnTopLevelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        try
        {
            if (e.Property != Visual.IsVisibleProperty) return;
            if (_active && _topLevel.IsVisible) TryStartLoop();
            else if (_running && !_topLevel.IsVisible) StopLoop();
        }
        catch { }
    }

    private void TryStartLoop()
    {
        if (_disposed || !_active || _running) return;
        if (_repaintTarget == null || !_topLevel.IsVisible) return;
        _running = true;
        _generation++;
        int gen = _generation;
        FloatScheduleRenderTickProbe.AddActive();
        try { FloatScheduleRenderTickProbe.EnsureInstalled(_topLevel); } catch { }
        _windowStartTimestamp = Stopwatch.GetTimestamp();
        _rafFrames = 0;
        FloatScheduleRenderTickProbe.Snapshot(out _baseTickCount, out _baseBusyTimestampDelta);
        RequestNext(gen);
    }

    private void StopLoop()
    {
        if (!_running) return;
        _running = false;
        _generation++;
        FloatScheduleRenderTickProbe.RemoveActive();
        RestoreTargetOpacity();
    }

    private void RestoreTargetOpacity()
    {
        try
        {
            if (_repaintTarget != null)
            {
                if (Math.Abs(_repaintTarget.Opacity - _repaintBaseOpacity) > 1e-9)
                    _repaintTarget.Opacity = _repaintBaseOpacity;
            }
        }
        catch { }
    }

    private void RequestNext(int generation)
    {
        if (!_running || _generation != generation) return;
        try { _topLevel.RequestAnimationFrame(ts => OnFrame(ts, generation)); }
        catch
        {
            // 窗口已销毁 / 平台不支持 → 停用，避免抛到调用方
            if (_generation == generation) StopLoop();
        }
    }

    private void OnFrame(TimeSpan _, int generation)
    {
        if (!_running || !_active || _generation != generation || _disposed) return;
        try
        {
            if (!_topLevel.IsVisible)
            {
                StopLoop();
                return;
            }

            // 强制真实出帧：根视觉透明度 1 ↔ 0.999 交替（0.1% 透明度差肉眼不可见），
            // 否则空闲时 Avalonia 渲染循环会休眠，测不到真实帧间隔/忙碌时间。
            var target = _repaintTarget;
            if (target != null)
            {
                _toggle = !_toggle;
                double idle = Math.Min(_repaintBaseOpacity, IdleOpacity);
                target.Opacity = _toggle ? _repaintBaseOpacity : idle;
            }

            _rafFrames++;
            long now = Stopwatch.GetTimestamp();
            double elapsedMs = (now - _windowStartTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs >= SampleWindowMs)
            {
                FloatScheduleRenderTickProbe.Snapshot(out long tickCount, out long busyTimestamp);
                long dTicks = tickCount - _baseTickCount;
                long dBusy = busyTimestamp - _baseBusyTimestampDelta;

                double elapsedSec = elapsedMs / 1000.0;
                double renderFps = dTicks > 0 ? dTicks / elapsedSec : _rafFrames / elapsedSec;
                if (!double.IsFinite(renderFps) || renderFps < 0) renderFps = 0;

                double noWaitFps = renderFps;
                if (dTicks > 0 && dBusy > 0)
                {
                    double busySec = dBusy / (double)Stopwatch.Frequency;
                    if (busySec > 0)
                    {
                        // 每帧平均忙碌时间 = busySec / dTicks；理论帧率 = 1 / 平均忙碌时间 = dTicks / busySec
                        double theoretical = dTicks / busySec;
                        if (double.IsFinite(theoretical) && theoretical > 0)
                            noWaitFps = theoretical;
                    }
                }
                if (noWaitFps < renderFps) noWaitFps = renderFps;
                if (renderFps > MaxDisplayFps) renderFps = MaxDisplayFps;
                if (noWaitFps > MaxDisplayFps) noWaitFps = MaxDisplayFps;

                _windowStartTimestamp = now;
                _rafFrames = 0;
                _baseTickCount = tickCount;
                _baseBusyTimestampDelta = busyTimestamp;
                _lastRenderFps = renderFps;
                _lastNoWaitFps = noWaitFps;

                double rf = renderFps, nw = noWaitFps;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_running || !_active || _generation != generation || _disposed) return;
                    try { _onSample(rf, nw); } catch { }
                }, DispatcherPriority.Background);
            }
        }
        catch
        {
            if (_generation == generation) StopLoop();
            return;
        }

        if (_running && _generation == generation)
            RequestNext(generation);
    }
}

/// <summary>
/// Avalonia 渲染节拍探针（进程级单例包装）：
///   包装 IRenderTimer.Tick 的原始委托，统计"渲染循环 tick 次数"与"每次 tick 回调耗时"（渲染/提交忙碌时间，不含 vblank 等待）。
/// 兼容 Avalonia 11（Timer.Tick 为事件，改写其 Action&lt;TimeSpan&gt;/EventHandler&lt;TimeSpan&gt; 备份字段）
/// 与 Avalonia 12（DefaultRenderLoop._tick 字段 + Timer.Tick 属性）。安装一次后常驻，未采集时仅多一次分支判断。
/// </summary>
internal static class FloatScheduleRenderTickProbe
{
    private static int _installed;
    private static int _installAttempted;
    private static int _activeCount;
    private static int _collecting;

    private static long _tickCount;
    private static long _busyTimestampDelta;

    public static void AddActive()
    {
        Interlocked.Increment(ref _activeCount);
        Interlocked.Exchange(ref _collecting, 1);
    }

    public static void RemoveActive()
    {
        if (Interlocked.Decrement(ref _activeCount) <= 0)
        {
            Interlocked.Exchange(ref _activeCount, 0);
            Interlocked.Exchange(ref _collecting, 0);
        }
    }

    public static void Snapshot(out long tickCount, out long busyTimestampDelta)
    {
        tickCount = Interlocked.Read(ref _tickCount);
        busyTimestampDelta = Interlocked.Read(ref _busyTimestampDelta);
    }

    public static void EnsureInstalled(TopLevel topLevel)
    {
        if (Volatile.Read(ref _installed) != 0) return;
        if (Interlocked.Exchange(ref _installAttempted, 1) != 0) return;

        try
        {
            object? timer = null;
            object? loop = null;

            var baseAsm = typeof(Visual).Assembly;
            var timerType = baseAsm.GetType("Avalonia.Rendering.IRenderTimer");
            var loopType = baseAsm.GetType("Avalonia.Rendering.IRenderLoop");

            var locatorType = Type.GetType("Avalonia.AvaloniaLocator, Avalonia.Base");
            var current = locatorType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (current != null)
            {
                var getService = current.GetType().GetMethod("GetService", new[] { typeof(Type) });
                if (getService != null)
                {
                    if (loopType != null) loop = getService.Invoke(current, new object?[] { loopType });
                    if (timerType != null) timer = getService.Invoke(current, new object?[] { timerType });
                }
            }

            if (loop == null || timer == null)
            {
                try
                {
                    var renderer = typeof(TopLevel).GetProperty("Renderer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(topLevel);
                    if (renderer != null)
                    {
                        loop ??= renderer.GetType().GetProperty("RenderLoop", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(renderer);
                        if (loop != null)
                        {
                            timer ??= loop.GetType().GetProperty("Timer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(loop);
                        }
                    }
                }
                catch { }
            }

            if (timer == null) return;
            var concreteTimerType = timer.GetType();

            // ---- Avalonia 11：Timer.Tick 是事件（编译器生成同名委托字段 Tick），把原委托包一层计时 ----
            var tickEvent = concreteTimerType.GetEvent("Tick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (tickEvent != null)
            {
                var field = concreteTimerType.GetField("Tick", BindingFlags.NonPublic | BindingFlags.Instance)
                            ?? FindDelegateBackingField(concreteTimerType);
                if (field == null) return;
                var existing = field.GetValue(timer) as Delegate;
                if (existing == null) return;   // 渲染循环尚未订阅，等下次活动再装
                Delegate? wrapped = null;
                if (field.FieldType == typeof(Action<TimeSpan>))
                {
                    var orig = (Action<TimeSpan>)existing;
                    wrapped = new Action<TimeSpan>(ts => InvokeTimed(() => orig(ts)));
                }
                else if (field.FieldType == typeof(EventHandler<TimeSpan>))
                {
                    var orig = (EventHandler<TimeSpan>)existing;
                    wrapped = new EventHandler<TimeSpan>((sender, ts) => InvokeTimed(() => orig(sender, ts)));
                }
                if (wrapped == null) return;
                field.SetValue(timer, wrapped);
                Interlocked.Exchange(ref _installed, 1);
                return;
            }

            // ---- Avalonia 12：Timer.Tick 是 Action<TimeSpan> 属性，DefaultRenderLoop 通过私有 _tick 字段在每次唤醒时写入 ----
            var tickProp = concreteTimerType.GetProperty("Tick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (tickProp != null && tickProp.PropertyType == typeof(Action<TimeSpan>) && loop != null)
            {
                var loopTickField = loop.GetType().GetField("_tick", BindingFlags.NonPublic | BindingFlags.Instance);
                if (loopTickField == null || loopTickField.FieldType != typeof(Action<TimeSpan>)) return;
                var orig = loopTickField.GetValue(loop) as Action<TimeSpan>;
                if (orig == null) return;
                Action<TimeSpan> wrapped = ts => InvokeTimed(() => orig(ts));
                loopTickField.SetValue(loop, wrapped);
                try
                {
                    var currentTick = tickProp.GetValue(timer) as Action<TimeSpan>;
                    // 只在渲染循环已经唤醒（非 null）时替换，避免把休眠中的定时器意外唤醒
                    if (currentTick != null) tickProp.SetValue(timer, wrapped);
                }
                catch { }
                Interlocked.Exchange(ref _installed, 1);
            }
        }
        catch
        {
            // 反射安装失败：统计器自动退化为 rAF 计数，不影响角标显示
        }
        finally
        {
            // 允许失败后下次 SetActive 再尝试（例如窗口刚打开时事件字段还没订阅）
            if (Volatile.Read(ref _installed) == 0)
                Interlocked.Exchange(ref _installAttempted, 0);
        }
    }

    private static FieldInfo? FindDelegateBackingField(Type timerType)
    {
        foreach (var f in timerType.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
        {
            if (!typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
            if (f.FieldType == typeof(Action<TimeSpan>) || f.FieldType == typeof(EventHandler<TimeSpan>))
                return f;
        }
        return null;
    }

    private static void InvokeTimed(Action invoke)
    {
        if (Volatile.Read(ref _collecting) == 0)
        {
            invoke();
            return;
        }
        long start = Stopwatch.GetTimestamp();
        try
        {
            invoke();
        }
        finally
        {
            long end = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _tickCount);
            Interlocked.Add(ref _busyTimestampDelta, end - start);
        }
    }
}