using System;
using System.Threading;
using System.Threading.Tasks;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Shared.FloatingSchedule;
using Avalonia.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdvancedTimeIsland.Services;

/// <summary>
/// 宿主窗口防隐藏：把悬浮窗那套"被外部隐藏 → 恢复"的保护套用到 ClassIsland 主窗口。
///
/// 边界（有意为之）：
///   - 不恢复用户主动最小化（<see cref="FloatScheduleHideGuard"/> 构造时 restoreMinimized=false），
///     否则用户会"无法最小化主窗口"；
///   - 不拦截关闭：无法可靠区分"外部 WM_CLOSE"与"用户退出/更新重启"，拦截会把用户锁死在宿主里，
///     且宿主被 TerminateProcess 强杀时同进程插件一起结束，拦不拦结果相同；
///   - 宿主把主界面隐藏的方式是内容根 GridRoot 不可见（不是窗口级 SW_HIDE），本服务不干预；
///   - 启动期 Splash 窗口不在保护范围内，主窗口重建时自动重新绑定 HWND。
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
        });
        return Task.CompletedTask;
    }

    void Tick()
    {
#if WINDOWS
        try
        {
            if (!_settings.FloatingScheduleProtectHostWindow)
            {
                _guard = null;
                _boundHandle = IntPtr.Zero;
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
