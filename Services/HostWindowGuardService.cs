using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Shared.FloatingSchedule;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdvancedTimeIsland.Services;

/// <summary>
/// 宿主窗口保护：把悬浮窗那套"被外部隐藏 → 恢复"的保护套用到 ClassIsland 主窗口，
/// 并丢弃外部发往主窗口的关闭信号（WM_CLOSE / Alt+F4 触发的 SC_CLOSE）。
///
/// 边界（有意为之）：
///   - 不恢复用户主动最小化（<see cref="FloatScheduleHideGuard"/> 构造时 restoreMinimized=false），
///     否则用户会"无法最小化主窗口"；
///   - 关闭信号：宿主自身发起的退出（菜单 / 托盘 / 更新重启，Avalonia 的 ShutdownRequested）会放行，
///     只有"外部程序直接往主窗口发 WM_CLOSE"与 Alt+F4 会被丢弃；进程挂起与 TerminateProcess 无法防御；
///   - 宿主把主界面隐藏的方式是内容根 GridRoot 不可见（不是窗口级 SW_HIDE），本服务不干预；
///   - 启动期 Splash 窗口不在保护范围内，主窗口重建时自动重新绑定 HWND 并重新子类化。
/// </summary>
public sealed class HostWindowGuardService : IHostedService
{
    static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);

    readonly PluginSettings _settings;
    readonly ILogger<HostWindowGuardService> _logger;

    DispatcherTimer? _timer;
    FloatScheduleHideGuard? _guard;
    IntPtr _boundHandle;
    long _nextResolveTick;

#if WINDOWS
    const int GWLP_WNDPROC = -4;
    const uint WM_CLOSE = 0x0010;
    const uint WM_SYSCOMMAND = 0x0112;
    const int SC_CLOSE = 0xF060;

    // 64 位必须用 SetWindowLongPtrW：SetWindowLongW 的参数是 32 位 LONG，会把窗口过程指针截断。
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowLongPtrW")]
    static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    delegate IntPtr HostWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    IntPtr _subclassedHwnd;
    IntPtr _prevWndProc;
    HostWndProc? _wndProc;              // 保持委托引用，防止 GC 回收后消息循环跳到野指针
    long _lastCloseBlockLogTick;
    /// <summary>用户点击标题栏关闭按钮 / Alt+F4（SC_CLOSE）后，短暂放行系统随后自己发出的 WM_CLOSE。</summary>
    long _allowCloseUntilTick;
    /// <summary>宿主自身发起退出（ShutdownRequested）时置位：之后不再拦截关闭信号。</summary>
    volatile bool _allowHostClose;
#endif

    public HostWindowGuardService(PluginSettings settings, ILogger<HostWindowGuardService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_timer != null) return;
#if WINDOWS
            HookShutdownRequested();
#endif
            _timer = new DispatcherTimer { Interval = TickInterval };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try { _timer?.Stop(); } catch { }
            _timer = null;
            _guard = null;
            _boundHandle = IntPtr.Zero;
#if WINDOWS
            RemoveSubclass();
#endif
        });
        return Task.CompletedTask;
    }

#if WINDOWS
    /// <summary>
    /// 订阅宿主生命周期：宿主自己发起退出（菜单 / 托盘 / 更新重启）时会触发 ShutdownRequested，
    /// 此后不再丢弃关闭信号——否则用户会被自己的保护"锁死"在宿主里。外部程序直接发 WM_CLOSE
    /// 不经过这条路径（在 WndProc 就被吞掉），所以不会误放行。
    /// </summary>
    void HookShutdownRequested()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownRequested += (_, _) => _allowHostClose = true;
            // 兜底：应用已退出时也放行（StopAsync 里还会恢复原 WndProc）
            desktop.Exit += (_, _) => _allowHostClose = true;
        }
    }

    void EnsureSubclassed(IntPtr hwnd)
    {
        if (_subclassedHwnd == hwnd && _prevWndProc != IntPtr.Zero) return;
        RemoveSubclass();
        _wndProc ??= WndProcHook;
        var prev = SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProc));
        if (prev == IntPtr.Zero) return;   // 子类化失败（权限/时序）：不拦截，保持原行为
        _prevWndProc = prev;
        _subclassedHwnd = hwnd;
    }

    void RemoveSubclass()
    {
        if (_subclassedHwnd != IntPtr.Zero && _prevWndProc != IntPtr.Zero)
            SetWindowLongPtr(_subclassedHwnd, GWLP_WNDPROC, _prevWndProc);
        _subclassedHwnd = IntPtr.Zero;
        _prevWndProc = IntPtr.Zero;
    }

    IntPtr WndProcHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_settings.EnableExperimentalFeatures && _settings.FloatingScheduleProtectHostWindow && !_allowHostClose)
            {
                // 用户点标题栏关闭按钮 / Alt+F4 走 SC_CLOSE：放行，并给系统随后自己发出的 WM_CLOSE
                // 开一个短窗口（DefWindowProc 处理 SC_CLOSE 时会再发一次 WM_CLOSE）。
                // 外部拦截器通常直接 PostMessage/SendMessage(WM_CLOSE)，不经过 SC_CLOSE，仍然被丢弃。
                if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_CLOSE)
                    Interlocked.Exchange(ref _allowCloseUntilTick, Environment.TickCount64 + 1000);

                if (msg == WM_CLOSE && Environment.TickCount64 > Interlocked.Read(ref _allowCloseUntilTick))
                {
                    long now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref _lastCloseBlockLogTick) > 5000)   // 限频，避免高频关闭请求刷屏
                    {
                        Interlocked.Exchange(ref _lastCloseBlockLogTick, now);
                        _logger.LogWarning("宿主保护：已丢弃外部关闭信号（WM_CLOSE）；关闭主窗口请点右上角关闭按钮或使用 ClassIsland 自身的退出入口");
                    }
                    return IntPtr.Zero;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "宿主保护：关闭信号拦截失败（忽略，按原流程关闭）");
        }
        return CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam);
    }
#endif

    void Tick()
    {
#if WINDOWS
        try
        {
            if (!_settings.EnableExperimentalFeatures || !_settings.FloatingScheduleProtectHostWindow)
            {
                _guard = null;
                _boundHandle = IntPtr.Zero;
                RemoveSubclass();   // 关闭保护后把窗口过程还原，关闭信号不再被拦截
                return;
            }

            long now = Environment.TickCount64;
            // 已经绑定且未到重新解析时间：直接走守卫（避免每 50ms 做一次反射式窗口解析）。
            if (_guard == null || _boundHandle == IntPtr.Zero || now >= _nextResolveTick)
            {
                _nextResolveTick = now + 1000;
                var host = Plugin.ResolveHostMainWindow();
                if (host == null || host.GetType().Name.Contains("Splash", StringComparison.OrdinalIgnoreCase))
                {
                    _guard = null;
                    _boundHandle = IntPtr.Zero;
                    return;
                }

                var hwnd = host.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (hwnd == IntPtr.Zero) return;

                if (_guard == null || _boundHandle != hwnd)
                {
                    _boundHandle = hwnd;
                    _guard = new FloatScheduleHideGuard(hwnd, restoreMinimized: false);
                }
                EnsureSubclassed(hwnd);   // 丢弃外部关闭信号（内部退出由 ShutdownRequested 放行）
            }

            bool restored = _guard.CheckAndRestore(out var method, out var action);
            if (method.Length == 0) return;

            if (restored && action.IndexOf("antistrobe-cooldown", StringComparison.Ordinal) >= 0)
                _logger.LogWarning("宿主防隐藏：检测到主窗口{Method}，已恢复并进入抗频闪冷却（{Action}）", method, action);
            else if (restored)
                _logger.LogInformation("宿主防隐藏：检测到主窗口{Method}，已恢复（{Action}）", method, action);
            else if (_guard.IsCoolingDown)
                _logger.LogWarning("宿主防隐藏：检测到主窗口{Method}；高频拦截触发抗频闪冷却（剩余 {Sec:F0}s），暂不恢复",
                    method, _guard.CooldownRemainingMs / 1000.0);
            else
                _logger.LogWarning("宿主防隐藏：检测到主窗口{Method}，但恢复失败（{Action}）", method, action);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "宿主防隐藏检测失败（忽略）");
        }
#endif
    }
}
