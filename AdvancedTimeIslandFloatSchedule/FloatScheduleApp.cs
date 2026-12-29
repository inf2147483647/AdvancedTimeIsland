// 子进程 Application：无主题资源（悬浮窗是纯代码控件树，颜色/字体全部由渲染模型显式携带），
// 因此不加载 FluentAvalonia / FluentTheme，最大化跨 Avalonia 代际兼容性。
using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AdvancedTimeIsland.FloatScheduleChild;

internal class FloatScheduleApp : Application
{
    public static FloatScheduleApp? Self { get; private set; }
    public static FloatScheduleChildWindow? MainWindow { get; private set; }

    public override void Initialize()
    {
        Self = this;
        // 子进程不加载任何控件主题：
        //   悬浮窗自身是纯代码控件树，颜色/字体全部由渲染模型显式携带，不依赖主题资源；
        //   托盘图标与右键菜单走原生 Win32 实现（FloatScheduleTrayIcon），同样不需要主题
        //   （宿主 ClassIsland 使用 FluentAvalonia，其依赖图里并不包含 Avalonia.Themes.Fluent，
        //    加载 Avalonia 主题在运行时会失败，故一律不引主题）。
        RequestedThemeVariant = ThemeVariant.Light;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ClassicDesktopStyleApplicationLifetime desktop)
        {
            // 【进程退出效果助手】一次性模式：在原位显示宿主卡片快照播完粒子消散（--dissolve-snapshot），
//   和/或独立播放退出烟花（--fireworks-exit）；两者相互独立，全部播完后退出
            if (!string.IsNullOrEmpty(Program.SnapshotDir) || !string.IsNullOrEmpty(Program.FireworksExit))
            {
                var snap = new DissolveSnapshotWindow(Program.SnapshotDir, Program.FireworksExit);
                desktop.MainWindow = snap;
                snap.Show();
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var w = new FloatScheduleChildWindow();
            MainWindow = w;
            desktop.MainWindow = w;
            // 窗口初始不显示：收到插件 Init（设置+模型）后才 Show，避免空窗闪现
            w.StartWithPipe();
            // 托盘图标**不在此处创建**：Avalonia/Win32 的托盘菜单需要宿主顶层窗口已就绪才可靠弹出，
            //   因此推迟到窗口首次 Show 之后（见 EnsureTrayIcon，由窗口在显示时调用）。
        }
        base.OnFrameworkInitializationCompleted();
    }

    // ===== 托盘图标（与插件图标同源，取自本进程 exe 内嵌图标）=====
    //  实现见 FloatScheduleTrayIcon：原生 Win32（Shell_NotifyIcon + 原生右键菜单），
    //  不依赖 Avalonia 主题（Avalonia 的托盘菜单需要控件样式，而子进程刻意不加载主题）。
    private int _trayIconStarted;

    /// <summary>创建托盘图标（幂等；由窗口在首次显示后调用）。</summary>
    public void EnsureTrayIcon()
    {
        if (Interlocked.Exchange(ref _trayIconStarted, 1) != 0) return;
        FloatScheduleTrayIcon.Show(new FloatScheduleTrayActions
        {
            OpenSettings = () => MainWindow?.RequestOpenSettings(),
            OpenAdvancedSettings = () => MainWindow?.RequestOpenAdvancedSettings(),
            SetLayerTopmost = () => MainWindow?.RequestSetLayerTopmost(),
            SetLayerBottom = () => MainWindow?.RequestSetLayerBottom(),
            SetLayerDesktop = () => MainWindow?.RequestSetLayerDesktop(),
            SetLayerWallpaper = () => MainWindow?.RequestSetLayerWallpaper(),
            ToggleHidden = () => MainWindow?.ToggleTrayHidden(),
            ResetWindow = () => MainWindow?.RequestResetWindow(),
            Restart = () => MainWindow?.RequestRestart(),
            ExitToBuiltIn = () => MainWindow?.RequestExitByUser(),
            IsHostConnected = () => MainWindow?.PipeConnected == true,
            LaunchHost = () => MainWindow?.LaunchClassIsland(),
            Layer = () => MainWindow?.Layer ?? 0,
            IsHidden = () => MainWindow?.IsTrayHidden ?? false,
        });
    }

    /// <summary>管道当前是否连接（看门狗误报守卫：连接中 = 宿主必然存活）。</summary>
    public static bool IsPipeConnectedNow() => MainWindow?.PipeConnected == true;

    /// <summary>是否正在执行「进程即将退出」的粒子消散（宿主看门狗此时不得立即 Shutdown/Exit）。</summary>
    public static bool IsExitDissolveInProgress() => MainWindow?.IsExitDissolveInProgress == true;

    /// <summary>宿主退出：退出前先播粒子消散再退出（不可播则立即优雅退出）。可从后台看门狗线程调用。</summary>
    public static void RequestExitWithDissolve()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (MainWindow != null) { MainWindow.PlayExitDissolveAndExit(); return; }
            }
            catch { }
            RequestExitGracefully();
        });
    }

    /// <summary>宿主退出（跟随启停=开）：优雅关窗退出。可能从后台看门狗线程调用 → 必须切 UI 线程。</summary>
    public static void RequestExitGracefully()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                // 跟随启停 / 宿主退出属于内部退出：先放行关窗（否则"不响应外部关闭"会拦下 Shutdown 的关窗）
                MainWindow?.AllowCloseForExit();
                if (Self?.ApplicationLifetime is ClassicDesktopStyleApplicationLifetime desktop)
                {
                    desktop.Shutdown();
                    return;
                }
            }
            catch { }
            Environment.Exit(0);   // 无生命周期对象/Shutdown 异常时兜底
        });
    }

}
