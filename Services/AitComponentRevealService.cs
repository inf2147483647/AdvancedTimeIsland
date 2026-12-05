using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Controls;
using Microsoft.Extensions.Hosting;

namespace AdvancedTimeIsland.Services;

/// <summary>
/// ATI 主界面组件的"同帧揭示"修正（只作用于本插件自己的组件，不改宿主组件的行为）。
/// </summary>
/// <remarks>
/// 宿主 <see cref="ComponentPresenter.UpdateContent"/> 对**每个**组件单独 <c>Dispatcher.UIThread.InvokeAsync</c>
/// 去设置 <see cref="Shimmer.IsContentLoaded"/>；每次设置都会让占位边框可见性变化 → 触发一轮布局 + 渲染，
/// 而渲染优先级高于这个回调所在的优先级，于是呈现"每帧只揭示一个组件"的级联。
/// 主界面上一行里越靠后的组件淡入越晚：实测 120Hz 下约 8ms/个，组件多时肉眼可辨，
/// ATI 组件（以及排在它后面的组件）因此"慢半拍"。
/// 本服务在宿主把主界面组件全部创建完成的那一刻（MainWindow.StartupCompleted，仍在同一轮 UI 任务内）
/// 同步把**仅属于本插件**的组件标记为已加载：它们的淡入因此落在第一帧，不必在级联队列里排队。
/// 宿主自己组件、以及宿主原有的揭示流程都保持原样（随后宿主排队的回调因值未变化而不再触发布局）。
/// </remarks>
public class AitComponentRevealService : IHostedService
{
    private Window? _hookedWindow;
    private Delegate? _handler;
    private DispatcherTimer? _pollTimer;
    private int _attempt;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Host.StartAsync 在后台线程调用，挂事件必须回到 UI 线程。
        if (Dispatcher.UIThread.CheckAccess())
        {
            BeginHook();
        }
        else
        {
            Dispatcher.UIThread.Post(BeginHook);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unhook();
        return Task.CompletedTask;
    }

    private void BeginHook()
    {
        TryHook();
        if (_hookedWindow != null)
        {
            return;
        }

        // 主窗口尚未创建：用 Background 优先级的低频轮询等待，避免和宿主启动抢 UI 线程。
        _pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) =>
        {
            if (++_attempt > 600)
            {
                _pollTimer?.Stop();
                return;
            }

            TryHook();
            if (_hookedWindow != null)
            {
                _pollTimer?.Stop();
            }
        });
        _pollTimer.Start();
    }

    private void TryHook()
    {
        var window = Plugin.ResolveHostMainWindow();
        if (window == null || ReferenceEquals(window, _hookedWindow))
        {
            return;
        }

        var startupCompleted = window.GetType().GetEvent("StartupCompleted");
        if (startupCompleted?.EventHandlerType == null)
        {
            return;
        }

        _handler = Delegate.CreateDelegate(
            startupCompleted.EventHandlerType,
            this,
            nameof(OnStartupCompleted),
            ignoreCase: false,
            throwOnBindFailure: false);
        if (_handler == null)
        {
            return;
        }

        startupCompleted.AddEventHandler(window, _handler);
        _hookedWindow = window;
    }

    private void Unhook()
    {
        if (_hookedWindow == null || _handler == null)
        {
            return;
        }

        try
        {
            _hookedWindow.GetType().GetEvent("StartupCompleted")?.RemoveEventHandler(_hookedWindow, _handler);
        }
        catch
        {
            // 窗口已销毁时退订失败与功能无关
        }

        _hookedWindow = null;
        _handler = null;
    }

    /// <summary>宿主主界面初始化完成（组件已全部创建）时执行：只揭示本插件的组件。</summary>
    private void OnStartupCompleted(object? sender, EventArgs e)
    {
        try
        {
            if (sender is not Window window)
            {
                return;
            }

            var pluginAssembly = typeof(Plugin).Assembly;
            foreach (var presenter in window.GetVisualDescendants().OfType<ComponentPresenter>())
            {
                // 只处理 ATI 自己的组件：宿主组件仍走宿主原本的逐组件揭示流程。
                var content = presenter.PresentingContent;
                if (content == null || content.GetType().Assembly != pluginAssembly)
                {
                    continue;
                }

                // Shimmer 在组件模板内部；模板尚未应用时交给宿主原本的揭示逻辑。
                var shimmer = presenter.GetVisualDescendants().OfType<Shimmer>().FirstOrDefault();
                if (shimmer != null)
                {
                    shimmer.IsContentLoaded = true;
                }
            }
        }
        catch
        {
            // 宿主内部结构变化时静默降级为宿主原本的揭示节奏。
        }
        finally
        {
            Unhook();
            _pollTimer?.Stop();
        }
    }
}
