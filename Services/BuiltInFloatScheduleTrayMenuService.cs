using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AdvancedTimeIsland.Helpers;
using AdvancedTimeIsland.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdvancedTimeIsland.Services;

/// <summary>
/// 内置悬浮窗状态下的宿主托盘快捷入口。
///
/// 独立悬浮窗模式（AdvancedTimeIslandFloatSchedule.exe）自带托盘图标和右键菜单；
/// 内置悬浮窗（进程内渲染）没有自己的托盘图标，用户找不到快速改层级 / 隐藏 / 复位 / 打开设置的入口。
/// 本服务在内置悬浮窗运行时，向 ClassIsland 宿主托盘菜单顶层插入「AdvancedTimeIsland」子菜单
/// （结构对齐独立悬浮窗托盘菜单）；切到独立进程模式或关闭总开关后该入口隐藏。
///
/// 实现要点：
///  - 宿主托盘菜单对象（MainTaskBarIcon.Menu）在 MainWindow.PostInit（ApplicationIdle）才赋值，
///    而插件 IHostedService.StartAsync 早于 MainWindow 创建，故在后台轮询等待菜单就绪后再插入；
///  - Avalonia 11/12 在 Windows 上的托盘菜单都是自绘的 MenuFlyoutPresenter，菜单项通过绑定直接读
///    NativeMenuItem 的 Header / IsChecked / IsVisible 属性，因此只需在状态变化时更新这些属性
///    （右键弹出时不会触发 NativeMenu.NeedsUpdate，不能依赖它在弹出前刷新）；
///  - ToggleType 的枚举名在 Avalonia 11（NativeMenuItemToggleType）和 12（MenuItemToggleType）不同，
///    不能直接引用任一枚举，统一反射按名称设置为 CheckBox。
/// </summary>
public sealed class BuiltInFloatScheduleTrayMenuService : IHostedService, IDisposable
{
    private const string SettingsPageId = "AdvancedTimeIslandFloatingSchedule";
    private const string RootHeader = "AdvancedTimeIsland";

    private readonly ITaskBarIconService _taskBarIconService;
    private readonly FloatingScheduleService _floating;
    private readonly FloatScheduleHostProcessService _hostProcess;
    private readonly PluginSettings _settings;
    private readonly ILogger<BuiltInFloatScheduleTrayMenuService> _logger;

    private readonly CancellationTokenSource _cts = new();

    private NativeMenu? _attachedMenu;
    private NativeMenuItem? _rootItem;
    private NativeMenuItem? _layerTopmostItem;
    private NativeMenuItem? _layerBottomItem;
    private NativeMenuItem? _layerDesktopItem;
    private NativeMenuItem? _layerWallpaperItem;
    private NativeMenuItem? _toggleHiddenItem;
    private NativeMenuItem? _switchIndependentItem;

    public BuiltInFloatScheduleTrayMenuService(
        ITaskBarIconService taskBarIconService,
        FloatingScheduleService floating,
        FloatScheduleHostProcessService hostProcess,
        PluginSettings settings,
        ILogger<BuiltInFloatScheduleTrayMenuService> logger)
    {
        _taskBarIconService = taskBarIconService;
        _floating = floating;
        _hostProcess = hostProcess;
        _settings = settings;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        _hostProcess.StatusChanged += OnHostProcessStatusChanged;
        try
        {
            _taskBarIconService.MainTaskBarIcon.PropertyChanged += OnTrayIconPropertyChanged;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "订阅宿主托盘图标事件失败（忽略）");
        }
        _ = Task.Run(AttachLoopAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // ===================== 挂载到宿主托盘菜单 =====================

    private async Task AttachLoopAsync()
    {
        var deadline = Environment.TickCount64 + 30_000;
        try
        {
            while (!_cts.IsCancellationRequested && Environment.TickCount64 < deadline)
            {
                bool attached = await Dispatcher.UIThread.InvokeAsync(TryAttach);
                if (attached) return;
                await Task.Delay(200, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "内置悬浮窗宿主托盘菜单挂载失败（忽略）");
        }
    }

    /// <summary>在 UI 线程把「AdvancedTimeIsland」项插入当前宿主托盘菜单（幂等）。返回是否已找到并挂上菜单。</summary>
    private bool TryAttach()
    {
        var tray = _taskBarIconService.MainTaskBarIcon;
        var menu = tray?.Menu;
        if (menu == null) return false;

        EnsureMenuItems();

        if (!ReferenceEquals(_attachedMenu, menu))
        {
            if (_attachedMenu != null && _rootItem != null)
            {
                try { _attachedMenu.Items.Remove(_rootItem); } catch { }
            }
            InsertRootItem(menu);
            _attachedMenu = menu;
        }
        else if (_rootItem != null && !menu.Items.Contains(_rootItem))
        {
            InsertRootItem(menu);
        }

        RefreshState();
        return true;
    }

    private void InsertRootItem(NativeMenu menu)
    {
        if (_rootItem == null || menu.Items.Contains(_rootItem)) return;

        // 紧跟宿主自带的「更多选项…」之后（找不到则追加到菜单末尾），保持宿主原有菜单顺序不被拆分。
        int index = menu.Items.Count;
        for (int i = 0; i < menu.Items.Count; i++)
        {
            if (menu.Items[i] is NativeMenuItem mi &&
                !string.IsNullOrEmpty(mi.Header) &&
                mi.Header!.Contains("更多选项", StringComparison.Ordinal))
            {
                index = i + 1;
                break;
            }
        }
        menu.Items.Insert(index, _rootItem);
        _logger.LogInformation("内置悬浮窗宿主托盘菜单入口已插入：「{Header}」（位置 {Index}/{Count}）",
            RootHeader, index, menu.Items.Count);
    }

    // ===================== 菜单结构 =====================

    /// <summary>创建菜单项（仅 UI 线程首次挂载时调用一次）。</summary>
    private void EnsureMenuItems()
    {
        if (_rootItem != null) return;

        var subMenu = new NativeMenu();

        AddItem(subMenu, "打开悬浮窗设置",
            () => FluentAvaloniaCompatibilityHelper.NavigateToSettingsPage(null, SettingsPageId));
        AddItem(subMenu, "打开悬浮窗高级设置",
            () => Views.Settings.FloatingScheduleAdvancedAppearanceWindow.ShowWindow(_settings, null));

        subMenu.Items.Add(new NativeMenuItemSeparator());

        var layerMenu = new NativeMenu();
        _layerTopmostItem = AddCheckItem(layerMenu, "置顶", () => SetLayer(FloatingScheduleWindowLayer.Topmost));
        _layerBottomItem = AddCheckItem(layerMenu, "置底", () => SetLayer(FloatingScheduleWindowLayer.Bottom));
        _layerDesktopItem = AddCheckItem(layerMenu, "嵌入桌面", () => SetLayer(FloatingScheduleWindowLayer.Desktop));
        _layerWallpaperItem = AddCheckItem(layerMenu, "嵌入壁纸", () => SetLayer(FloatingScheduleWindowLayer.Wallpaper));
        subMenu.Items.Add(new NativeMenuItem("层级") { Menu = layerMenu });

        subMenu.Items.Add(new NativeMenuItemSeparator());

        // 隐藏悬浮窗 / 显示悬浮窗：Header 随手动隐藏状态动态切换（与独立悬浮窗托盘菜单一致）
        _toggleHiddenItem = new NativeMenuItem("隐藏悬浮窗");
        _toggleHiddenItem.Click += (_, _) =>
            RunAction(() => _floating.SetBuiltInUserHidden(!_floating.IsBuiltInUserHidden));
        subMenu.Items.Add(_toggleHiddenItem);

        AddItem(subMenu, "复位窗口", () => _floating.ResetWindowPositionToDefault());

        subMenu.Items.Add(new NativeMenuItemSeparator());

        // 独立悬浮窗托盘菜单里的「退出至内置悬浮窗」反向入口：内置 → 独立（仅 Windows 支持独立进程）
        _switchIndependentItem = AddItem(subMenu, "切换到独立悬浮窗", () =>
        {
            if (OperatingSystem.IsWindows())
            {
                _settings.FloatingScheduleIndependentProcess = true;
            }
        });

        _rootItem = new NativeMenuItem(RootHeader) { Menu = subMenu };
    }

    private NativeMenuItem AddItem(NativeMenu menu, string header, Action action)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => RunAction(action);
        menu.Items.Add(item);
        return item;
    }

    private NativeMenuItem AddCheckItem(NativeMenu menu, string header, Action action)
    {
        var item = AddItem(menu, header, action);
        SetCheckToggle(item);
        return item;
    }

    /// <summary>
    /// 把菜单项设为可勾选（勾选标记依赖 ToggleType != None）。
    /// Avalonia 11 的枚举叫 NativeMenuItemToggleType，Avalonia 12 更名为 MenuItemToggleType，
    /// 双目标框架不能直接引用任一枚举，故通过反射按名称设置 CheckBox。
    /// </summary>
    private static void SetCheckToggle(NativeMenuItem item)
    {
        try
        {
            var prop = item.GetType().GetProperty("ToggleType", BindingFlags.Instance | BindingFlags.Public);
            if (prop?.PropertyType.IsEnum == true)
            {
                prop.SetValue(item, Enum.Parse(prop.PropertyType, "CheckBox"));
            }
        }
        catch
        {
            // 反射失败时退化为无勾选样式，菜单仍可正常切换层级
        }
    }

    private void SetLayer(FloatingScheduleWindowLayer layer)
    {
        _settings.FloatingScheduleWindowLayer = layer;
    }

    private void RunAction(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "内置悬浮窗宿主托盘菜单操作失败");
        }
        RefreshOnUi();
    }

    // ===================== 状态同步 =====================

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshOnUi();

    private void OnHostProcessStatusChanged() => RefreshOnUi();

    private void OnTrayIconPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // 宿主重设 Menu（如主窗口重建 / 弹窗禁用后恢复）时重新挂载，避免我们插入的项丢失。
        if (e.Property == TrayIcon.MenuProperty)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { TryAttach(); } catch { }
            });
        }
    }

    private void RefreshOnUi()
    {
        if (Dispatcher.UIThread.CheckAccess()) RefreshState();
        else Dispatcher.UIThread.Post(RefreshState);
    }

    private void RefreshState()
    {
        if (_rootItem == null) return;

        // 仅在「内置悬浮窗运行中」显示（总开关开启且未被独立进程模式接管）
        _rootItem.IsVisible = _floating.IsBuiltInFloatScheduleActive;

        var layer = _settings.FloatingScheduleWindowLayer;
        if (_layerTopmostItem != null) _layerTopmostItem.IsChecked = layer == FloatingScheduleWindowLayer.Topmost;
        if (_layerBottomItem != null) _layerBottomItem.IsChecked = layer == FloatingScheduleWindowLayer.Bottom;
        if (_layerDesktopItem != null) _layerDesktopItem.IsChecked = layer == FloatingScheduleWindowLayer.Desktop;
        if (_layerWallpaperItem != null) _layerWallpaperItem.IsChecked = layer == FloatingScheduleWindowLayer.Wallpaper;

        if (_toggleHiddenItem != null)
            _toggleHiddenItem.Header = _floating.IsBuiltInUserHidden ? "显示悬浮窗" : "隐藏悬浮窗";

        if (_switchIndependentItem != null)
            _switchIndependentItem.IsVisible = OperatingSystem.IsWindows();
    }

    // ===================== 清理 =====================

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _settings.PropertyChanged -= OnSettingsPropertyChanged;
        _hostProcess.StatusChanged -= OnHostProcessStatusChanged;
        try { _taskBarIconService.MainTaskBarIcon.PropertyChanged -= OnTrayIconPropertyChanged; } catch { }
        try
        {
            if (_attachedMenu != null && _rootItem != null && _attachedMenu.Items.Contains(_rootItem))
                _attachedMenu.Items.Remove(_rootItem);
        }
        catch { }
        try { _cts.Dispose(); } catch { }
    }
}