// ATI 高级外观 · 独立编辑器窗口（非 CI 设置页）。
// 三栏：左导航（预设/窗口/文本/表格/主题/调试/其他）+ 中部设置项 + 右侧 1:1 实时预览（可拖动、滚轮缩放）。
// 读写与悬浮窗共用的 PluginSettings；任何改动即时写回（悬浮窗经 INPC 热应用）并刷新预览。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AdvancedTimeIsland.Helpers;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Services;
using AdvancedTimeIsland.Shared.FloatingSchedule;
using AdvancedTimeIsland.Views.Controls;
using ClassIsland.Shared;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AdvancedTimeIsland.Views.Settings;

public sealed class FloatingScheduleAdvancedAppearanceWindow : Window
{
    static FloatingScheduleAdvancedAppearanceWindow? _instance;

    readonly PluginSettings? _settings;
    readonly ContentControl _centerHost = new();
    readonly Border _previewCard = new();
    readonly Canvas _previewCanvas = new();
    // 背景透卡（预览专用）：透出"卡片正下方"那块示例背景并按材质施加不同模糊（云母/亚克力/液态玻璃差异的核心）。
    Border? _previewBackdropLayer;
    // 视频材质状态提示（未选择文件 / 格式不支持 / 文件损坏等）
    TextBlock? _videoStatusText;
    int _previewBackdropMaterial;   // 3=液态玻璃 → 背景层走"真实 SDF 折射"，其余走模糊
    double _bdLeft = double.NaN, _bdTop = double.NaN, _bdW = double.NaN, _bdH = double.NaN, _bdZoom = double.NaN;
    double _zoom = 1.0;
    // 预览拖动状态
    bool _previewDragging;
    double _dragStartX, _dragStartY, _cardStartX, _cardStartY;
    IPointer? _dragPointer;

    // 右侧预览折起（默认折起）与左侧导航选中态
    const double NavExpandedWidth = 283;
    const double NavCompactWidth = 48;
    readonly ColumnDefinition _navColumn = new(new GridLength(NavExpandedWidth));
    readonly ColumnDefinition _previewColumn = new(new GridLength(0));
    CollapsibleContentHost? _previewBodyHost;
    TextBlock? _previewTitleText;
    TextBlock? _previewToggleGlyph;
    Button? _previewToggleButton;
    bool _previewExpanded;
    readonly List<Action<bool>> _navRefresh = new();
    int _selectedPanelIndex;

    // ===== 自制标题栏（宿主禁用「使用系统标题栏」时与宿主窗口完全一致）=====
    const double TitleBarHeight = 32;
    // 宿主是否处于自制标题栏模式：宿主该设置需重启生效，故构造期读取一次即可。
    readonly bool _customChrome = UseCustomTitleBar();
    Panel? _titleBarPanel;
    TextBlock? _titleBarTitle;
    TextBlock? _titleBarVersion;
    IDisposable? _titleBarBackgroundBinding;
    IDisposable? _titleBarForegroundBinding;

    public static void ShowWindow(PluginSettings? settings, Window? owner)
    {
        if (_instance != null)
        {
            BringToFront(_instance);
            return;
        }
        var w = new FloatingScheduleAdvancedAppearanceWindow(settings) { Owner = owner };
        // 同步宿主的云母材质（宿主设置窗口在 Win11 21H2+ 且启用 WinUI 合成时使用 Mica）。
        w.SyncHostWindowMaterial(owner);
        _instance = w;
        w.Closed += (_, _) => _instance = null;
        w.Show();
    }

    /// <summary>把已打开的高级外观窗口拉到前台：最小化时先还原，再激活并获得焦点。
    /// 托盘菜单在独立子进程中弹出，宿主进程此时未必是前台进程，仅 <see cref="Window.Activate"/>
    /// 会被系统的前台锁拦下（表现为任务栏闪烁但窗口不前置），Windows 上再补一次 Win32 SetForegroundWindow。</summary>
    private static void BringToFront(Window window)
    {
        try
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            if (!window.IsVisible) window.Show();   // 隐藏态兜底；正常显示时不动，避免重复 Show
            window.Activate();
            if (OperatingSystem.IsWindows())
            {
                var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (hwnd != IntPtr.Zero)
                {
                    SetForegroundWindow(hwnd);
                    window.Activate();   // 置前后再激活一次，确保键盘焦点落在窗口内
                }
            }
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public FloatingScheduleAdvancedAppearanceWindow(PluginSettings? settings)
    {
        _settings = settings;
        Title = "ATI 高级外观";
        // 初始给一个适中的回退尺寸；Opened 后按实际屏幕工作区校准（构造期 Screens 可能未就绪）。
        Width = 1240; Height = 550;   // 与宿主设置窗口 HostWidth/HostHeight 一致
        MinWidth = 720; MinHeight = 200;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Opened += OnEditorOpened;
        // 宿主禁用系统标题栏时：与宿主 FAAppWindow 一致，把内容延伸到标题栏区域，
        // 系统仍绘制右上角最小化/最大化/关闭按钮，自绘标题栏（图标 + 标题）与宿主保持一致。
        if (_customChrome)
        {
            ExtendClientAreaToDecorationsHint = true;
#if !NET10_0_OR_GREATER
            // Avalonia 11 / FA2：显式要求保留系统标题栏按钮；Avalonia 12 已移除该属性。
            ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome;
#endif
        }

        // 左侧不预留外边距：宿主设置窗口的 NavigationView 从窗口左边缘开始铺满（导航项由控件自身 4px 水平边距定位）。
        var root = new Grid { Margin = new Thickness(0, 0, 12, 12) };
        root.ColumnDefinitions.Add(_navColumn); // 宿主 SettingsWindowNew 的 OpenPaneLength=283；折叠时收窄为 48 图标栏
        root.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
        root.ColumnDefinitions.Add(_previewColumn);
        root.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(36))); // 预览折起按钮独立列：始终可见，不被预览内容遮挡

        // ---- 左导航（样式对齐主设置 NavigationView：图标 + 文案 + 左侧强调条 + 圆角选中底）----
        var nav = BuildNavigationSidebar();
        Grid.SetColumn(nav, 0);
        root.Children.Add(nav);

        // ---- 中部设置区 ----
        var centerScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 12, 0),
        };
        // 内容宿主同样置顶 / 横向拉伸：否则折叠栏折叠后会被 ScrollViewer 垂直居中，悬在设置区中部。
        _centerHost.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _centerHost.VerticalContentAlignment = VerticalAlignment.Top;
        centerScroll.Content = _centerHost;
        Grid.SetColumn(centerScroll, 1);
        root.Children.Add(centerScroll);

        // ---- 右预览（可折起，默认折起）----
        // 预览“桌面”示例背景（彩色 + 网格）：半透明玻璃卡片叠在其上，可看出“透出背后内容”的玻璃感。
        // 说明：编辑器是不透明窗口，系统亚克力（需采样真实桌面）在此不可用，故用示例背景做可视化近似。
        var previewHost = new Border
        {
            Width = 420,
            Background = BuildPreviewWallpaperBrush(),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _previewCanvas.Width = 396; _previewCanvas.Height = 640;
        _previewCard.Margin = new Thickness(0);
        var previewInner = new Panel();
        previewInner.Children.Add(_previewCanvas);
        previewHost.Child = previewInner;
        previewHost.PointerWheelChanged += PreviewHost_PointerWheelChanged;
        // 拖动预览卡片（左键按住卡片或预览区空白均可拖；滚轮缩放保持）
        AttachPreviewDrag(previewHost);
        // 背景透卡几何随卡片位置/尺寸/缩放变化重算（拖动、内容重排、缩放都会触发布局更新）
        _previewCard.LayoutUpdated += (_, _) => UpdatePreviewBackdrop();

        var right = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,*"), ClipToBounds = true };
        _previewTitleText = new TextBlock
        {
            Text = "预览",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeHelper.GetTextBrush(),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            IsVisible = false
        };
        var previewHeader = new Grid { Height = 40 };
        previewHeader.Children.Add(_previewTitleText);
        Grid.SetRow(previewHeader, 0);
        right.Children.Add(previewHeader);

        _previewBodyHost = IntroAnimationHelper.CreateCollapsibleContentHost(previewHost, expanded: false);
        Grid.SetRow(_previewBodyHost, 1);
        right.Children.Add(_previewBodyHost);
        Grid.SetColumn(right, 2);
        root.Children.Add(right);

        // 折起 / 展开按钮放在单独的固定宽度列里：展开后按钮始终位于最右侧可点击，不会被预览内容盖住或随内容一起被裁剪。
        _previewToggleGlyph = new TextBlock
        {
            Text = "‹",
            FontSize = 16,
            Foreground = ThemeHelper.GetTextBrush(),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _previewToggleButton = new Button
        {
            Content = _previewToggleGlyph,
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(_previewToggleButton, "展开预览");
        _previewToggleButton.Click += (_, _) => SetPreviewExpanded(!_previewExpanded);
        var toggleHost = new Grid { Width = 36 };
        toggleHost.Children.Add(_previewToggleButton);
        Grid.SetColumn(toggleHost, 3);
        root.Children.Add(toggleHost);

        var outer = new DockPanel();
        // 顶端提示 InfoBar（FluentAvalonia，经兼容层屏蔽 FA2/FA3 类型名差异；警告级、可关闭、深浅自适应）
        var devWarn = FluentAvaloniaCompatibilityHelper.CreateInfoBar();
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(devWarn, "Severity", FluentAvaloniaCompatibilityHelper.GetInfoBarSeverityWarning());
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(devWarn, "Title", "提示");
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(devWarn, "Message",
            FloatScheduleMaterialApplier.MicaSupported
                ? "部分高级材质仍在完善中，遇到问题欢迎提出 issue"
                : "部分高级材质仍在完善中，遇到问题欢迎提出 issue。当前系统没有云母（Windows 11 专属），云母将以双重亚克力呈现（窗口级系统亚克力 + 卡片级系统亚克力，不新增自定义层）");
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(devWarn, "IsOpen", true);
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(devWarn, "IsClosable", true);
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(devWarn, "Margin", new Thickness(12, 12, 12, 10));
        DockPanel.SetDock(devWarn, Dock.Top);
        outer.Children.Add(devWarn);
        outer.Children.Add(root);

        if (_customChrome)
        {
            // 顶部 32px 标题栏（与宿主 FAAppWindow 的 DefaultTitleBar 同高同内容）+ 原有设置内容
            var shell = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,*") };
            var titleBar = BuildCustomTitleBar();
            Grid.SetRow(titleBar, 0);
            shell.Children.Add(titleBar);
            Grid.SetRow(outer, 1);
            shell.Children.Add(outer);
            Content = shell;
        }
        else
        {
            Content = outer;
        }

        if (_settings != null) _settings.PropertyChanged += (_, _) => Dispatcher.UIThread.Post(RebuildPreview);
        // 视频在后台解码线程打开：失败原因/播放中断可能晚于预览构建到达，这里转发到状态行。
        FloatScheduleVideoMaterial.ErrorReported += OnVideoErrorReported;
        Closed += (_, _) =>
        {
            FloatScheduleVideoMaterial.ErrorReported -= OnVideoErrorReported;
            FloatScheduleVideoMaterial.Detach(_previewCard);   // 关闭窗口：停止预览卡片的视频解码
        };
        _selectedPanelIndex = 0;
        foreach (var refresh in _navRefresh) refresh(false);
        if (_navRefresh.Count > 0) _navRefresh[0](true);
        SwitchPanel(0);
        RebuildPreview();
    }

    /// <summary>构建左侧选项栏：WinUI NavigationView 风格（图标 + 文本，选中项强调条与圆角底色）。</summary>
    Control BuildNavigationSidebar()
    {
        // 使用宿主 Fluent System Icons 字体（AppBase.FluentIconsFontFamily）的字形码位：
        // 窗口/主题/调试直接取宿主设置页注册的字形，文本/表格取同字体的 DocumentTextRegular / TableRegular。
        var entries = new (string Title, string Glyph)[]
        {
            ("预设", "\uF05B"),
            ("窗口", "\uF485"),
            ("文本", "\uE74F"),
            ("表格", "\uF0EB"),
            ("主题", "\uE6AF"),
            ("调试", "\uE2C8"),
            ("其他", "\uEBAC"),
        };
        // 直接复用宿主同款 FluentAvalonia NavigationView（含官方模板的导航项样式与宿主全局资源），
        // OpenPaneLength 与宿主 SettingsWindowNew 保持一致（283），确保高度、图标/文字间距、选中指示条、
        // 选中/悬停底色与宿主应用设置窗口完全一致。
        var nativeNav = FluentAvaloniaCompatibilityHelper.CreateNavigationView(
            entries, _selectedPanelIndex, index => SelectPanel(index), NavExpandedWidth);
        if (nativeNav != null)
        {
            // 原生 NavigationView 的汉堡按钮只改 IsPaneOpen；外层 Grid 的导航列宽要同步收窄 / 恢复，
            // 否则折叠后右侧会残留 235px 空白。
            nativeNav.PropertyChanged += (_, e) =>
            {
                if (e.Property.Name == "IsPaneOpen" && e.NewValue is bool open)
                {
                    _navColumn.Width = new GridLength(open ? NavExpandedWidth : NavCompactWidth);
                }
            };
            return nativeNav;
        }

        bool dark = ThemeHelper.IsDarkTheme();
        var selectedBg = new SolidColorBrush(Color.Parse(dark ? "#22FFFFFF" : "#14000000"));
        var hoverBg = new SolidColorBrush(Color.Parse(dark ? "#14FFFFFF" : "#0A000000"));
        var normalFg = ThemeHelper.GetTextBrush();
        var accent = ThemeHelper.GetLightBlueBrush();

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 8, 8, 0),
            Spacing = 2
        };

        for (int i = 0; i < entries.Length; i++)
        {
            int index = i;
            var indicator = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };
            var icon = new TextBlock
            {
                Text = entries[i].Glyph,
                FontFamily = ClassIsland.Core.AppBase.FluentIconsFontFamily,
                FontSize = 16,
                Foreground = normalFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = entries[i].Title,
                FontSize = 14,
                Foreground = normalFg,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };

            var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("4,32,*") };
            Grid.SetColumn(indicator, 0);
            Grid.SetColumn(icon, 1);
            Grid.SetColumn(label, 2);
            grid.Children.Add(indicator);
            grid.Children.Add(icon);
            grid.Children.Add(label);

            var item = new Border
            {
                Height = 36,
                CornerRadius = new CornerRadius(4),
                Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = grid
            };

            void Refresh(bool selected)
            {
                indicator.IsVisible = selected;
                item.Background = selected ? selectedBg : Brushes.Transparent;
                icon.Foreground = selected ? accent : normalFg;
                label.Foreground = selected ? normalFg : normalFg;
                label.FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal;
            }

            _navRefresh.Add(Refresh);
            item.PointerEntered += (_, _) => { if (_selectedPanelIndex != index) item.Background = hoverBg; };
            item.PointerExited += (_, _) => { if (_selectedPanelIndex != index) item.Background = Brushes.Transparent; };
            item.PointerPressed += (_, e) =>
            {
                SelectPanel(index);
                e.Handled = true;
            };
            panel.Children.Add(item);
        }

        void SelectPanel(int index)
        {
            _selectedPanelIndex = index;
            for (int i = 0; i < _navRefresh.Count; i++) _navRefresh[i](i == index);
            SwitchPanel(index);
        }

        return new Border { Child = panel, Margin = new Thickness(0, 0, 8, 0) };
    }

    /// <summary>展开 / 折起右侧预览栏（默认折起）。折叠态只保留边缘的展开按钮。</summary>
    void SetPreviewExpanded(bool expanded)
    {
        _previewExpanded = expanded;
        _previewColumn.Width = new GridLength(expanded ? 420 : 0);
        if (_previewTitleText != null) _previewTitleText.IsVisible = expanded;
        if (_previewToggleGlyph != null) _previewToggleGlyph.Text = expanded ? "›" : "‹";
        if (_previewToggleButton != null) ToolTip.SetTip(_previewToggleButton, expanded ? "折起预览" : "展开预览");
        if (_previewBodyHost != null)
        {
            // 先恢复可见再展开（隐藏态下没有可用宽度，直接设 IsExpanded 会量不到内容高度）；折起时隐藏避免残影。
            _previewBodyHost.IsVisible = expanded;
            _previewBodyHost.IsExpanded = expanded;
        }
    }

    void OnVideoErrorReported(string message)
    {
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_settings == null || _videoStatusText == null) return;
                if ((int)_s.FloatingScheduleMaterial != 6) return;
                _videoStatusText.Text = "⚠ " + message;
                _videoStatusText.IsVisible = true;
            });
        }
        catch { }
    }

    // ===================== 自制标题栏（宿主「使用系统标题栏」关闭时） =====================
    /// <summary>
    /// 同步宿主窗口的云母（Mica）材质：宿主设置窗口经 <c>MyWindow.EnableMicaWindow</c> 只在
    /// Windows 11 21H2+ 且 Avalonia 使用 WinUI 合成时启用 Mica（Win10 及以下不启用）。
    /// 这里读取宿主窗口实际的透明级别 / 请求级别来判断，做到与宿主同开同关：
    /// 宿主窗口开启 Mica 时本窗口同样启用（背景透明 + Mica 背板），否则保持原不透明外观。
    /// 必须在 <see cref="Window.Show"/> 之前调用，避免窗口先以不透明背景显示后再切换造成闪烁。
    /// </summary>
    internal void SyncHostWindowMaterial(Window? owner)
    {
        if (owner == null) return;
        bool hostUsesMica = owner.ActualTransparencyLevel == WindowTransparencyLevel.Mica
            || owner.TransparencyLevelHint?.Contains(WindowTransparencyLevel.Mica) == true;
        if (!hostUsesMica) return;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Mica };
        Background = Brushes.Transparent;
    }

    /// <summary>宿主是否处于自制标题栏模式：读取 ClassIsland 的 <c>IThemeService.UseNativeTitlebar</c>（反射以兼容各宿主版本）。</summary>
    static bool UseCustomTitleBar()
    {
        var t = FloatingScheduleService.FindHostServiceType("ClassIsland.Core.Abstractions.Services.IThemeService");
        var pi = t?.GetProperty("UseNativeTitlebar", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        return pi?.GetValue(null) is bool useNative && !useNative;
    }

    // 标题栏版本号：与「关于」页同源（插件目录 manifest.yml 的 version），读取失败回退程序集版本。
    static string FormatVersionText()
    {
        var v = AboutPage.TryReadVersionFromManifest();
        if (string.IsNullOrWhiteSpace(v))
            v = typeof(FloatingScheduleAdvancedAppearanceWindow).Assembly.GetName().Version?.ToString();
        return string.IsNullOrWhiteSpace(v) ? "AdvancedTimeIsland" : $"AdvancedTimeIsland: {v}";
    }

    Control BuildCustomTitleBar()
    {
        // 与宿主 FAAppWindow 的 DefaultTitleBar（FluentAvalonia AppWindowStyles.axaml）完全一致：
        // 高 32、背景 TitleBarBackground、前景 TitleBarForeground（窗口失焦用 *Inactive 资源）、
        // 左侧 16×16 图标（左距 8）、标题字号 12（有图标时左距 32）；
        // 右上角最小化/最大化/关闭由系统标题栏按钮绘制（与宿主相同的扩展客户区方案）。
        _titleBarPanel = new Panel
        {
            Height = TitleBarHeight,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var icon = new Image
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(8, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Source = PluginIconHelper.LoadIconBitmap(),
            IsHitTestVisible = false,
        };
        _titleBarPanel.Children.Add(icon);
        _titleBarTitle = new TextBlock
        {
            Text = Title,
            FontSize = 12,
            Margin = new Thickness(32, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _titleBarPanel.Children.Add(_titleBarTitle);
        // 版本号：放在宿主标题栏原先显示 AppVersion 的位置（宿主那里是「版本号 + 更多按钮」，
        // 本窗口不提供「更多」，故保留其空位）。右侧让出最小化/最大化/关闭三个按钮（FA 模板每个 46px）
        // 与宿主「更多」按钮的宽度，避免被窗口按钮遮挡。
        _titleBarVersion = new TextBlock
        {
            Text = FormatVersionText(),
            FontSize = 12,
            Margin = new Thickness(0, 0, 178, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _titleBarVersion.Bind(TextBlock.ForegroundProperty,
            _titleBarVersion.GetResourceObservable("TextFillColorSecondaryBrush"));
        _titleBarPanel.Children.Add(_titleBarVersion);

        ApplyTitleBarColors();
        Activated += (_, _) => ApplyTitleBarColors();
        Deactivated += (_, _) => ApplyTitleBarColors();
#if NET10_0_OR_GREATER
        // Avalonia 12：与 FA3 模板使用同一标题栏元素角色，交系统处理拖动 / 双击最大化 / 右键系统菜单
        Avalonia.Controls.Chrome.WindowDecorationProperties.SetElementRole(
            _titleBarPanel, WindowDecorationsElementRole.TitleBar);
#else
        // Avalonia 11 无标题栏角色 API：自行处理拖动与双击最大化
        _titleBarPanel.PointerPressed += TitleBar_PointerPressed;
#endif
        return _titleBarPanel;
    }

    /// <summary>标题栏配色直接取宿主同名主题资源，窗口失焦时切到 Inactive 资源（与 FA 模板行为一致）。</summary>
    void ApplyTitleBarColors()
    {
        if (_titleBarPanel == null) return;
        var suffix = IsActive ? "" : "Inactive";
        _titleBarBackgroundBinding?.Dispose();
        _titleBarBackgroundBinding = _titleBarPanel.Bind(
            Panel.BackgroundProperty, _titleBarPanel.GetResourceObservable("TitleBarBackground" + suffix));
        _titleBarForegroundBinding?.Dispose();
        _titleBarForegroundBinding = _titleBarTitle?.Bind(
            TextBlock.ForegroundProperty, _titleBarTitle.GetResourceObservable("TitleBarForeground" + suffix));
    }

#if NET10_0_OR_GREATER
    // Avalonia 12 在「扩展客户区」模式下由系统自绘标题栏（FA 的 WindowDrawnDecorations 模板），默认含
    // 「全屏」按钮与模板标题文字。宿主 FAAppWindow 通过 :noFullScreen 伪类和专属样式把两者隐藏，
    // 由自己的 DefaultTitleBar 绘制图标 + 标题。插件窗口是普通 Window，命中不了这些类型限定样式，
    // 因此在这里按宿主相同的处理方式直接改控件：全屏按钮 Width=0 / Opacity=0 / 不可命中（保留占位，
    // 避免如 FA GH#740 所述的布局问题），模板标题文字隐藏，改由自制标题栏绘制。
    void HideDrawnDecorationsExtras()
    {
        var host = typeof(TopLevel)
            .GetProperty("TopLevelHost", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
            .GetValue(this);
        var decorations = host?.GetType()
            .GetProperty("Decorations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
            .GetValue(host);
        if (decorations?.GetType().GetProperty("Content")?.GetValue(decorations) is not { } content) return;
        if (content.GetType().GetProperty("Overlay")?.GetValue(content) is not Control overlay) return;
        foreach (var visual in overlay.GetVisualDescendants())
        {
            if (visual is Button btn && btn.Name == "PART_FullScreenButton")
            {
                btn.Width = 0;
                btn.Opacity = 0;
                btn.IsHitTestVisible = false;
            }
            else if (visual is TextBlock tb && tb.FindAncestorOfType<Button>() == null)
            {
                // 模板标题文字（FA 模板名为 TitleTextBlock，Avalonia 自带模板无名）；不含按钮内的字形文本
                tb.IsVisible = false;
            }
        }
    }
#endif

#if !NET10_0_OR_GREATER
    void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2 && CanMaximize)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }
        // 触摸指针不走 BeginMoveDrag（其内部异步捕获鼠标在触摸下会抛异常），仅鼠标拖动标题栏
        if (e.Pointer.Type != PointerType.Mouse) return;
        BeginMoveDrag(e);
        e.Handled = true;
    }
#endif

    // 窗口显示后按所在屏幕工作区校准尺寸：高 = 工作区高 × 0.615（旧版 0.82 降低 25%；给标题栏/任务栏留安全余量），
    // 宽同理；夹到最小/最大区间。避免固定尺寸在小屏或 125%/150% DPI 下标题栏溢出屏幕。
    void OnEditorOpened(object? sender, EventArgs e)
    {
        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen == null) return;
            var wa = screen.WorkingArea;
            // 高度系数较旧版 0.82 降低 25% → 0.615；高度下限 200（MinHeight）
            // 宽度与宿主设置窗口一致：最大 1240（HostWidth）；小屏幕按工作区 82% 收缩但不超出工作区
            double maxW = Math.Min(1240, wa.Width);
            double minW = Math.Min(MinWidth, maxW);
            double w = Math.Clamp(Math.Floor(wa.Width * 0.82), minW, maxW);
            double h = Math.Clamp(Math.Floor(wa.Height * 0.615), MinHeight, 720);
            Width = w; Height = h;
        }
        catch { }
#if NET10_0_OR_GREATER
        // 自绘装饰层在窗口显示后才建立：延后到布局完成再隐藏「全屏」按钮与模板标题文字。
        if (_customChrome) Dispatcher.UIThread.Post(HideDrawnDecorationsExtras, DispatcherPriority.Loaded);
#endif
    }

    void SwitchPanel(int idx)
    {
        _centerHost.Content = idx switch
        {
            0 => BuildPresetPanel(),
            1 => BuildWindowPanel(),
            2 => BuildTextPanel(),
            3 => BuildTablePanel(),
            4 => BuildThemePanel(),
            5 => BuildDebugPanel(),
            6 => BuildOtherPanel(),
            _ => new StackPanel(),
        };
    }

    // 分区根容器：直接使用官方 SettingsExpander 样式（CompatSettingsExpander 转发 FA2/FA3 真实控件），
    // 每个分区是一张带标题的官方折叠卡片，展开后条目按 SettingsExpanderItem 排行。
    static CompatSettingsExpander NewExpander(string header) => new()
    {
        Header = header,
        IsExpanded = true,
    };

    // ===================== 各分区 UI =====================
    Control BuildPresetPanel()
    {
        // 预设卡片列表：卡片样式参考宿主「主题」页（328×150 封面图 + 底部渐变遮罩 + 左下角标题）；
        // 点击卡片即应用该预设，当前预设的卡片右下角显示对号。
        var cards = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemHeight = 150,
            Margin = new Thickness(0, 8, 0, 0),
        };
        cards.Children.Add(BuildPresetCard("默认", "Assets/AppearancePresets/default.jpg", IsDefaultAppearance(_s), ApplyDefaultPreset));
        return cards;
    }

    void ApplyDefaultPreset()
    {
        // 切换预设时：悬浮窗非置顶 → 临时置顶 3 秒展示效果，随后由服务恢复当前层级（期间改层级则由新设置接管）。
        try { ClassIsland.Shared.IAppHost.TryGetService<FloatingScheduleService>()?.FlashTemporaryTopmostForPresetSwitch(); }
        catch { }
        ResetAppearanceToDefaults();
    }

    /// <summary>判断当前高级外观设置是否与「默认」预设完全一致（用于在卡片右下角显示当前预设对号；不额外持久化选中状态）。</summary>
    static bool IsDefaultAppearance(PluginSettings s)
    {
        var d = new PluginSettings();
        return s.FloatingScheduleMaterial == d.FloatingScheduleMaterial
            && s.FloatingScheduleJellyEnabled == d.FloatingScheduleJellyEnabled
            && s.FloatingScheduleGlowEnabled == d.FloatingScheduleGlowEnabled
            && s.FloatingScheduleCornerRadius == d.FloatingScheduleCornerRadius
            && s.FloatingScheduleMaterialIntensity == d.FloatingScheduleMaterialIntensity
            && s.FloatingScheduleGlassSampleRateHz == d.FloatingScheduleGlassSampleRateHz
            && s.FloatingScheduleGlassCapturePredictionFrames == d.FloatingScheduleGlassCapturePredictionFrames
            && s.FloatingScheduleGlassCaptureMode == d.FloatingScheduleGlassCaptureMode
            && s.FloatingScheduleGlassVSync == d.FloatingScheduleGlassVSync
            && string.Equals(s.FloatingScheduleCustomBackgroundPath, d.FloatingScheduleCustomBackgroundPath, StringComparison.Ordinal)
            && string.Equals(s.FloatingScheduleCustomVideoPath, d.FloatingScheduleCustomVideoPath, StringComparison.Ordinal)
            && s.FloatingScheduleBorderEnabled == d.FloatingScheduleBorderEnabled
            && s.FloatingScheduleBorderWidth == d.FloatingScheduleBorderWidth
            && s.FloatingScheduleBorderPreset == d.FloatingScheduleBorderPreset
            && s.FloatingScheduleBorderColorEnabled == d.FloatingScheduleBorderColorEnabled
            && s.FloatingScheduleBorderColor == d.FloatingScheduleBorderColor
            && s.FloatingScheduleFontEnabled == d.FloatingScheduleFontEnabled
            && string.Equals(s.FloatingScheduleTextFontFamily, d.FloatingScheduleTextFontFamily, StringComparison.Ordinal)
            && s.FloatingScheduleFontWeightEnabled == d.FloatingScheduleFontWeightEnabled
            && s.FloatingScheduleTextFontWeight == d.FloatingScheduleTextFontWeight
            && s.FloatingScheduleTextColorEnabled == d.FloatingScheduleTextColorEnabled
            && s.FloatingScheduleTextColor == d.FloatingScheduleTextColor
            && s.FloatingScheduleSubjectColorEnabled == d.FloatingScheduleSubjectColorEnabled
            && s.FloatingScheduleSubjectColorMap.Count == d.FloatingScheduleSubjectColorMap.Count
            && s.FloatingScheduleSubjectColorMap.All(kv =>
                d.FloatingScheduleSubjectColorMap.TryGetValue(kv.Key, out var v) && v == kv.Value)
            && s.FloatingScheduleLayoutDirection == d.FloatingScheduleLayoutDirection
            && s.FloatingScheduleZebraStriped == d.FloatingScheduleZebraStriped
            && s.FloatingScheduleRowSpacingFactor == d.FloatingScheduleRowSpacingFactor
            && s.FloatingScheduleColumnSpacingMode == d.FloatingScheduleColumnSpacingMode
            && s.FloatingScheduleColumnSpacing == d.FloatingScheduleColumnSpacing
            && s.FloatingScheduleMarginTop == d.FloatingScheduleMarginTop
            && s.FloatingScheduleMarginBottom == d.FloatingScheduleMarginBottom
            && s.FloatingScheduleMarginLeft == d.FloatingScheduleMarginLeft
            && s.FloatingScheduleMarginRight == d.FloatingScheduleMarginRight
            && s.FloatingScheduleTableColorEnabled == d.FloatingScheduleTableColorEnabled
            && s.FloatingScheduleTableColor == d.FloatingScheduleTableColor
            && s.FloatingScheduleAccentColorEnabled == d.FloatingScheduleAccentColorEnabled
            && s.FloatingScheduleAccentColor == d.FloatingScheduleAccentColor
            && s.FloatingScheduleSeparatorColorEnabled == d.FloatingScheduleSeparatorColorEnabled
            && s.FloatingScheduleSeparatorColor == d.FloatingScheduleSeparatorColor
            && s.FloatingScheduleSeparatorThickness == d.FloatingScheduleSeparatorThickness
            && s.FloatingScheduleShowFps == d.FloatingScheduleShowFps;
    }

    /// <summary>构建一张预设卡片（参考宿主 ThemesSettingsPage 的卡片模板：封面图 UniformToFill + 底部渐变 + 标题；选中态右下角显示对号）。</summary>
    static Control BuildPresetCard(string title, string avaresRelativePath, bool selected, Action onSelect)
    {
        const double cardWidth = 328;
        const double cardHeight = 150;

        var card = new Border
        {
            Width = cardWidth,
            Height = cardHeight,
            Margin = new Thickness(2),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("ControlFillColorSecondaryBrush"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("ControlElevationBorderBrush"));
        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
            onSelect();
            e.Handled = true;
        };

        var root = new Grid { Background = Brushes.Transparent };

        // 封面背景图：内嵌资源，与宿主卡片一致按 UniformToFill 铺满裁切
        var imageHost = new Border
        {
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
        };
        using (var stream = Avalonia.Platform.AssetLoader.Open(
                   new Uri($"avares://AdvancedTimeIsland/{avaresRelativePath}")))
        {
            imageHost.Child = new Image
            {
                Source = new Bitmap(stream),
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
        }
        root.Children.Add(imageHost);

        // 底部渐变遮罩（宿主同款：顶部至 65% 透明，向底部过渡到 SolidBackgroundFillColorBaseBrush），保证标题可读
        var fade = new Border
        {
            CornerRadius = new CornerRadius(4),
            OpacityMask = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
                EndPoint = new RelativePoint(0, cardHeight, RelativeUnit.Absolute),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0),
                    new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.65),
                    new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 1.0),
                }
            }
        };
        fade.Bind(Border.BackgroundProperty, fade.GetResourceObservable("SolidBackgroundFillColorBaseBrush"));
        root.Children.Add(fade);

        // 左下角标题（宿主卡片同款：16px Medium）
        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeight.Medium,
            Foreground = ThemeHelper.GetTextBrush(),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var textGrid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8),
            RowDefinitions = RowDefinitions.Parse("Auto,Auto"),
            ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto"),
        };
        Grid.SetRow(titleText, 0);
        Grid.SetColumn(titleText, 1);
        textGrid.Children.Add(titleText);
        root.Children.Add(textGrid);

        // 当前预设标记：右下角对号（强调色 Fluent 图标）
        if (selected)
        {
            root.Children.Add(new TextBlock
            {
                Text = "\uE424",
                FontFamily = ClassIsland.Core.AppBase.FluentIconsFontFamily,
                FontSize = 18,
                Foreground = ThemeHelper.GetLightBlueBrush(),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 10, 9),
                IsHitTestVisible = false,
            });
        }

        card.Child = root;
        return card;
    }

    Control BuildWindowPanel()
    {
        var p = NewExpander("窗口");
        // 「光感效果」只在液态玻璃下有意义；材质下拉变化时同步它的显隐（此时该行可能尚未创建）
        CompatSettingsExpanderItem? glowRow = null;
        void SyncGlowRow()
        {
            if (glowRow != null)
                glowRow.IsVisible = _s.FloatingScheduleMaterial == FloatingScheduleMaterialType.LiquidGlass;
        }
        // 材质全平台可选：亚克力已改为跨平台实现（Avalonia 画刷 + 窗口 AcrylicBlur）；
        // 液态玻璃在 macOS 26+ 由 Apple 官方 Liquid Glass（NSGlassEffectView）绘制，
        // 在鸿蒙 API 26+ 由官方「沉浸光感」系统材质（uiMaterial.ImmersiveMaterial）绘制。
        bool macGlass = FloatScheduleMacGlassHost.IsSupported;
        bool harmonyGlass = FloatScheduleHarmonyGlassHost.IsSupported;
        p.Items.Add(RowCombo("窗口材质", new[] { "半透明", "云母", "亚克力", "液态玻璃", "古卷（实验性）", "自定义图片", "视频" },
            (int)_s.FloatingScheduleMaterial, i =>
            {
                _s.FloatingScheduleMaterial = (FloatingScheduleMaterialType)i;
                SyncGlowRow();
            },
            out _));
        if (!OperatingSystem.IsWindows())
        {
            p.Items.Add(new TextBlock
            {
                Text = harmonyGlass
                    ? "本机为 HarmonyOS：「液态玻璃」由系统沉浸光感材质（uiMaterial 官方 API）绘制；「亚克力」使用 Avalonia 画刷 + 系统 blur-behind；「云母」依赖 Windows 壁纸采样，在此回退亚克力。"
                    : macGlass
                    ? "本机为 macOS 26+：「液态玻璃」由系统 Liquid Glass（Apple 官方 API）绘制；「亚克力」使用 Avalonia 画刷 + 系统 blur-behind；「云母」依赖 Windows 壁纸采样，在此回退亚克力。"
                    : "「亚克力」使用 Avalonia 画刷 + 系统 blur-behind，在所有 Avalonia 支持的平台可用；「云母」依赖 Windows 壁纸采样，在此回退亚克力。",
                FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });
        }
        p.Items.Add(RowToggle("果冻效果", _s.FloatingScheduleJellyEnabled, v => _s.FloatingScheduleJellyEnabled = v));
        // 光感效果：液态玻璃专属（光晕 / 粒子只在这条折射管线上有意义），选别的材质时整行隐藏
        glowRow = RowToggle("光感效果", _s.FloatingScheduleGlowEnabled, v => _s.FloatingScheduleGlowEnabled = v);
        glowRow.Description = "液态玻璃专属：光标移入卡片时浮现一圈光晕，按住左键时增强并从光标附近飘出粒子；关闭悬浮窗时卡片会向左上碎裂成粒子飘散。关闭后以上效果都不再出现（关闭消散在 CPU 或 GPU 占用超过 75% 时自动跳过并直接关闭）。";
        p.Items.Add(glowRow);
        SyncGlowRow();
        p.Items.Add(RowSlider("圆角程度 (0~10px)", _s.FloatingScheduleCornerRadius, 0, 10, 0.5, v => _s.FloatingScheduleCornerRadius = v, out _));
        p.Items.Add(RowSlider("效果强度 (0~100%)", _s.FloatingScheduleMaterialIntensity * 100, 0, 100, 1, v => _s.FloatingScheduleMaterialIntensity = v / 100.0, out _));
        // 液态玻璃真折射背景的采样率（直接绑定设置，改动即时生效；见设置项 XML 注释）
        p.Items.Add(RowNumeric("液态玻璃采样率 (1~240Hz)", _s.FloatingScheduleGlassSampleRateHz, 1, 240, 0.1, v => _s.FloatingScheduleGlassSampleRateHz = v));
        // 采集预测：按显示器物理帧向前预测窗口位置以抵消采集延迟；0 表示禁用
        // 帧数单位严格为当前显示器的物理刷新周期（60Hz≈16.7ms/帧、120Hz≈8.3ms/帧、240Hz≈4.2ms/帧），与采样率无关
        var capturePredictionRow = RowSlider("采集预测 (0~10 物理帧)", _s.FloatingScheduleGlassCapturePredictionFrames, 0, 10, 1,
            v => _s.FloatingScheduleGlassCapturePredictionFrames = (int)Math.Round(v), out _);
        capturePredictionRow.Description = "单位是悬浮窗当前所在显示器的物理帧：按“预测帧数 × 1000/刷新率(Hz)”提前抓取背景以抵消采集与合成延迟。60Hz 一帧约 16.7ms，120Hz 约 8.3ms，240Hz 约 4.2ms；滑到 0 禁用。";
        p.Items.Add(capturePredictionRow);
        // 采集方案已归中为唯一的 GDI 整屏采集，界面上不再提供切换项。
        // 拖动位移与渲染帧同步：把"窗口位置 + 玻璃背景"放在同一个 Avalonia 渲染帧内提交，消除背景 ±1 帧抖动（代价：固定 1 帧延迟）
        p.Items.Add(RowToggle("拖动位移与渲染帧同步", _s.FloatingScheduleGlassVSync, v => _s.FloatingScheduleGlassVSync = v));
        p.Items.Add(RowButton("选择自定义背景图片…", async (_, _) =>
        {
            try
            {
                var sp = StorageProvider;
                if (sp == null) return;
                var options = new FilePickerOpenOptions
                {
                    Title = "选择背景图片",
                    AllowMultiple = false,
                    FileTypeFilter = new[] { new FilePickerFileType("图片") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp" } } }
                };
                var files = await sp.OpenFilePickerAsync(options);
                if (files is { Count: > 0 })
                {
                    var path = files[0].TryGetLocalPath();
                    if (!string.IsNullOrEmpty(path)) { _s.FloatingScheduleCustomBackgroundPath = path; PersistNow(); }
                }
            }
            catch { }
        }));
        p.Items.Add(new TextBlock { Text = $"当前图片：{(string.IsNullOrWhiteSpace(_s.FloatingScheduleCustomBackgroundPath) ? "（未选择）" : _s.FloatingScheduleCustomBackgroundPath)}", FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        p.Items.Add(RowButton("选择视频文件…", async (_, _) =>
        {
            try
            {
                var sp = StorageProvider;
                if (sp == null) return;
                var options = new FilePickerOpenOptions
                {
                    Title = "选择视频文件",
                    AllowMultiple = false,
                    FileTypeFilter = new[] { new FilePickerFileType("视频") { Patterns = new[] { "*.mp4", "*.m4v", "*.wmv", "*.avi", "*.mkv", "*.mov", "*.webm", "*.mpg", "*.mpeg", "*.ts" } } }
                };
                var files = await sp.OpenFilePickerAsync(options);
                if (files is { Count: > 0 })
                {
                    var path = files[0].TryGetLocalPath();
                    if (!string.IsNullOrEmpty(path))
                    {
                        FloatScheduleVideoMaterial.ClearError();
                        _s.FloatingScheduleCustomVideoPath = path;
                        PersistNow();
                    }
                }
            }
            catch { }
        }));
        p.Items.Add(new TextBlock { Text = $"当前视频：{(string.IsNullOrWhiteSpace(_s.FloatingScheduleCustomVideoPath) ? "（未选择）" : _s.FloatingScheduleCustomVideoPath)}", FontSize = 12, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap });
        p.Items.Add(new TextBlock
        {
            Text = "「视频」材质始终静音播放并自动循环；格式不受支持或文件损坏时自动回退半透明（具体原因见下方状态）。",
            FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        });
        if (!OperatingSystem.IsWindows())
        {
            p.Items.Add(new TextBlock
            {
                Text = "视频材质依赖 Windows Media Foundation，非 Windows 平台不可用（选中后按半透明呈现）。",
                FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });
        }
        _videoStatusText = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        p.Items.Add(_videoStatusText);
        p.Items.Add(RowToggle("窗口边框", _s.FloatingScheduleBorderEnabled, v => _s.FloatingScheduleBorderEnabled = v));
        p.Items.Add(RowSlider("边框宽度 (0.0~8.0px)", _s.FloatingScheduleBorderWidth, 0.0, 8.0, 0.2, v => _s.FloatingScheduleBorderWidth = v, out _));
        // 「边框样式」当前无实际用途：禁用该项（保留设置值兼容旧配置，渲染改由「边框宽度」控制）。
        var borderStyleRow = RowCombo("边框样式", new[] { "画框", "黑板", "Windows 7", "Windows XP", "Windows 10", "Windows 11", "HarmonyOS" },
            (int)_s.FloatingScheduleBorderPreset, i => _s.FloatingScheduleBorderPreset = (FloatingScheduleBorderPreset)i, out _);
        borderStyleRow.IsEnabled = false;
        p.Items.Add(borderStyleRow);
        p.Items.Add(RowToggle("边框自定义颜色", _s.FloatingScheduleBorderColorEnabled, v => _s.FloatingScheduleBorderColorEnabled = v));
        p.Items.Add(RowColor("边框颜色", _s.FloatingScheduleBorderColor, v => _s.FloatingScheduleBorderColor = v));
        return p;
    }

    Control BuildTextPanel()
    {
        var p = NewExpander("文本");
        p.Items.Add(RowToggle("自定义字体", _s.FloatingScheduleFontEnabled, v => _s.FloatingScheduleFontEnabled = v));
        var fonts = new List<string> { "（跟随应用）" };
        try { fonts.AddRange(FontFamilyHelper.GetSystemFontFamilies()); } catch { }
        int fi = 0;
        if (_s.FloatingScheduleFontEnabled && !string.IsNullOrWhiteSpace(_s.FloatingScheduleTextFontFamily))
        { var k = fonts.IndexOf(_s.FloatingScheduleTextFontFamily!); if (k > 0) fi = k; }
        p.Items.Add(RowCombo("字体", fonts.ToArray(), fi, i =>
        {
            if (i <= 0) { _s.FloatingScheduleFontEnabled = false; _s.FloatingScheduleTextFontFamily = null; }
            else { _s.FloatingScheduleFontEnabled = true; _s.FloatingScheduleTextFontFamily = fonts[i]; }
        }, out _));
        p.Items.Add(new TextBlock { Text = "字号：请在「时间表悬浮窗 → 基础外观 → 课程名字号」设置（此处直接绑定）。", FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        p.Items.Add(RowToggle("自定义字重", _s.FloatingScheduleFontWeightEnabled, v => _s.FloatingScheduleFontWeightEnabled = v));
        p.Items.Add(RowCombo("字重", new[] { "Thin(100)", "ExtraLight(200)", "Light(300)", "Normal(400)", "Medium(500)", "SemiBold(600)", "Bold(700)", "ExtraBold(800)", "Black(900)" },
            Math.Clamp(_s.FloatingScheduleTextFontWeight / 100 - 1, 0, 8), i => { _s.FloatingScheduleFontWeightEnabled = true; _s.FloatingScheduleTextFontWeight = (i + 1) * 100; }, out _));
        p.Items.Add(RowToggle("自定义字体颜色", _s.FloatingScheduleTextColorEnabled, v => _s.FloatingScheduleTextColorEnabled = v));
        p.Items.Add(RowColor("全局字体颜色", _s.FloatingScheduleTextColor, v => { _s.FloatingScheduleTextColorEnabled = true; _s.FloatingScheduleTextColor = v; }));
        p.Items.Add(RowToggle("按学科分色", _s.FloatingScheduleSubjectColorEnabled, v => _s.FloatingScheduleSubjectColorEnabled = v));
        p.Items.Add(new TextBlock
        {
            Text = "液态玻璃材质下，未自定义颜色的文本会逐字按玻璃背后画面的深浅自动切换黑色/白色；「自定义字体颜色」选纯黑/纯白时同样参与自动反色，选其他颜色才保持自定义色；命中「按学科分色」的课程名与强调色标题保持原色。",
            FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        });
#if NET10_0_OR_GREATER
        // FA3（ClassIsland 2.1.1.1+）：学科主题色直接复用宿主档案 Subject.ColorHex，插件自有色表体系取消，
        // 此处仅保留开关与跳转宿主「档案 → 学科」编辑页的入口。
        p.Items.Add(new TextBlock
        {
            Text = "学科颜色直接使用 ClassIsland 档案中的学科主题色，请在 ClassIsland 档案设置中编辑。",
            FontSize = 12, Margin = new Thickness(0, 2, 0, 8), TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        });
        p.Items.Add(RowButton("前往 ClassIsland 编辑学科主题色", (_, _) => OpenClassIslandSubjectEditor()));
#else
        // FA2（旧版 ClassIsland 无原生学科主题色）：保留插件端编辑，色表预置/恢复为官方默认学科色。
        // 添加学科：输入科目名 + 添加按钮
        var addName = new TextBox { Watermark = "科目名", Width = 140 };
        var addBtn = new Button { Content = "＋添加学科", Padding = new Thickness(10, 5) };
        addBtn.Click += (_, _) =>
        {
            var nm = addName.Text?.Trim() ?? "";
            if (nm.Length == 0 || _s.FloatingScheduleSubjectColorMap.ContainsKey(nm)) return;
            var defColor = SubjectColorHelper.DefaultSubjectColors.TryGetValue(nm, out var d) ? d : 0xFF7A7A7A;
            var map = new Dictionary<string, uint>(_s.FloatingScheduleSubjectColorMap) { [nm] = defColor };
            _s.FloatingScheduleSubjectColorMap = map;
            RebuildPreview(); SwitchPanel(2); PersistNow();
        };
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2) };
        addRow.Children.Add(addName); addRow.Children.Add(addBtn);
        p.Items.Add(addRow);
        p.Items.Add(RowButton("从课表刷新学科", (_, _) => RefreshSubjects()));
        p.Items.Add(RowButton("恢复学科默认色", (_, _) => { _s.FloatingScheduleSubjectColorMap = SubjectColorHelper.BuildDefaultSubjectColorMap(); RebuildPreview(); SwitchPanel(2); PersistNow(); }));
        foreach (var kv in _s.FloatingScheduleSubjectColorMap)
        {
            var name = kv.Key;
            p.Items.Add(SubjectRow(name, kv.Value,
                v => { var map = new Dictionary<string, uint>(_s.FloatingScheduleSubjectColorMap) { [name] = v }; _s.FloatingScheduleSubjectColorMap = map; },
                () => { var map = new Dictionary<string, uint>(_s.FloatingScheduleSubjectColorMap); map.Remove(name); _s.FloatingScheduleSubjectColorMap = map; RebuildPreview(); SwitchPanel(2); PersistNow(); }));
        }
#endif
        return p;
    }

    // 学科行：科目名 + 颜色(色块+HEX) + 移除按钮。（仅 FA2 编译路径使用：FA3 已改为复用宿主档案学科色）
    Control SubjectRow(string name, uint argb, Action<uint> onColor, Action onRemove)
    {
        var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 2) };
        var lbl = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(lbl, 0); g.Children.Add(lbl);
        var cp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var swatch = new Border { Width = 26, Height = 20, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(FloatScheduleRenderer.FromArgb(argb)), BorderBrush = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), BorderThickness = new Thickness(1) };
        var box = new TextBox { Text = "#" + argb.ToString("X8"), Width = 96 };
        box.LostFocus += (_, _) =>
        {
            try
            {
                var t = box.Text?.Trim().TrimStart('#') ?? "";
                if (t.Length == 8 && uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) { onColor(v); swatch.Background = new SolidColorBrush(FloatScheduleRenderer.FromArgb(v)); RebuildPreview(); PersistNow(); }
            }
            catch { }
        };
        cp.Children.Add(swatch); cp.Children.Add(box);
        Grid.SetColumn(cp, 1); g.Children.Add(cp);
        var rm = new Button { Content = "移除", Padding = new Thickness(8, 3) };
        rm.Click += (_, _) => onRemove();
        Grid.SetColumn(rm, 2); g.Children.Add(rm);
        return g;
    }

    Control BuildTablePanel()
    {
        var p = NewExpander("表格");
        p.Items.Add(RowCombo("布局方向", new[] { "纵向排列（默认）", "横向排列（从左往右）", "横向排列（从右往左，推荐古卷）" },
            (int)_s.FloatingScheduleLayoutDirection, i => _s.FloatingScheduleLayoutDirection = (FloatingScheduleLayoutDir)i, out _));
        p.Items.Add(RowToggle("间色（斑马底）", _s.FloatingScheduleZebraStriped, v => _s.FloatingScheduleZebraStriped = v));
        p.Items.Add(RowSlider("行间距倍率 (0.5~2.0)", _s.FloatingScheduleRowSpacingFactor, 0.5, 2.0, 0.05, v => _s.FloatingScheduleRowSpacingFactor = v, out _));
        p.Items.Add(RowCombo("列间距模式", new[] { "自动适配", "自定义" }, (int)_s.FloatingScheduleColumnSpacingMode, i => _s.FloatingScheduleColumnSpacingMode = (FloatingScheduleColumnSpacingMode)i, out _));
        p.Items.Add(RowSlider("自定义列间距 (50~1000px)", _s.FloatingScheduleColumnSpacing, 50, 1000, 1, v => _s.FloatingScheduleColumnSpacing = v, out _));
        p.Items.Add(RowSlider("上边距 (0~50px)", _s.FloatingScheduleMarginTop, 0, 50, 1, v => _s.FloatingScheduleMarginTop = v, out _));
        p.Items.Add(RowSlider("下边距 (0~50px)", _s.FloatingScheduleMarginBottom, 0, 50, 1, v => _s.FloatingScheduleMarginBottom = v, out _));
        p.Items.Add(RowSlider("左边距 (0~50px)", _s.FloatingScheduleMarginLeft, 0, 50, 1, v => _s.FloatingScheduleMarginLeft = v, out _));
        p.Items.Add(RowSlider("右边距 (0~50px)", _s.FloatingScheduleMarginRight, 0, 50, 1, v => _s.FloatingScheduleMarginRight = v, out _));
        return p;
    }

    Control BuildThemePanel()
    {
        var p = NewExpander("主题");
        p.Items.Add(new TextBlock { Text = "主题色（浅色 / 深色 / 跟随）：请在「时间表悬浮窗 → 基础外观 → 主题色」设置。", FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        p.Items.Add(RowToggle("自定义表格底色", _s.FloatingScheduleTableColorEnabled, v => _s.FloatingScheduleTableColorEnabled = v));
        p.Items.Add(RowColor("表格底色", _s.FloatingScheduleTableColor, v => { _s.FloatingScheduleTableColorEnabled = true; _s.FloatingScheduleTableColor = v; }));
        p.Items.Add(RowToggle("自定义强调色", _s.FloatingScheduleAccentColorEnabled, v => _s.FloatingScheduleAccentColorEnabled = v));
        p.Items.Add(RowColor("强调色", _s.FloatingScheduleAccentColor, v => { _s.FloatingScheduleAccentColorEnabled = true; _s.FloatingScheduleAccentColor = v; }));
        p.Items.Add(RowToggle("自定义分隔线颜色", _s.FloatingScheduleSeparatorColorEnabled, v => _s.FloatingScheduleSeparatorColorEnabled = v));
        p.Items.Add(RowColor("分隔线颜色", _s.FloatingScheduleSeparatorColor, v => { _s.FloatingScheduleSeparatorColorEnabled = true; _s.FloatingScheduleSeparatorColor = v; }));
        p.Items.Add(RowSlider("分隔线粗细 (0~10px)", _s.FloatingScheduleSeparatorThickness, 0, 10, 0.1, v => _s.FloatingScheduleSeparatorThickness = v, out _));
        return p;
    }

    Control BuildDebugPanel()
    {
        var p = NewExpander("调试");
        p.Items.Add(RowToggle("显示 FPS 角标", _s.FloatingScheduleShowFps, v => _s.FloatingScheduleShowFps = v));
        p.Items.Add(new TextBlock { Text = "角标格式：渲染 FPS / 无等待 FPS", FontSize = 12, Margin = new Thickness(0, 0, 0, 8) });
        return p;
    }

    Control BuildOtherPanel()
    {
        var p = NewExpander("其他");
        p.Items.Add(RowButton("恢复默认设置", ResetDefaultsButton_Click));
        return p;
    }

    async void ResetDefaultsButton_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = FluentAvaloniaCompatibilityHelper.CreateContentDialog();
        FluentAvaloniaCompatibilityHelper.SetContentDialogProperty(dialog, "Title", "恢复默认设置");
        FluentAvaloniaCompatibilityHelper.SetContentDialogProperty(dialog, "Content",
            "将把高级外观中的所有设置（窗口、文本、表格、主题、调试）恢复为默认值，此操作不可撤销。是否继续？");
        FluentAvaloniaCompatibilityHelper.SetContentDialogProperty(dialog, "PrimaryButtonText", "恢复默认");
        FluentAvaloniaCompatibilityHelper.SetContentDialogProperty(dialog, "CloseButtonText", "取消");
        FluentAvaloniaCompatibilityHelper.SetContentDialogProperty(dialog, "DefaultButton", FluentAvaloniaCompatibilityHelper.GetContentDialogButtonPrimary());
        var result = await FluentAvaloniaCompatibilityHelper.ShowContentDialogAsync(dialog, this);
        if (FluentAvaloniaCompatibilityHelper.IsContentDialogResultPrimary(result))
            ResetAppearanceToDefaults();
    }

    /// <summary>把高级外观编辑器内的所有设置恢复为默认值（取全新 PluginSettings 的默认字段，逐项写回以触发热应用），并刷新界面与预览、立即落盘。</summary>
    void ResetAppearanceToDefaults()
    {
        var d = new PluginSettings();
        // 窗口
        _s.FloatingScheduleMaterial = d.FloatingScheduleMaterial;
        _s.FloatingScheduleJellyEnabled = d.FloatingScheduleJellyEnabled;
        _s.FloatingScheduleGlowEnabled = d.FloatingScheduleGlowEnabled;
        _s.FloatingScheduleCornerRadius = d.FloatingScheduleCornerRadius;
        _s.FloatingScheduleMaterialIntensity = d.FloatingScheduleMaterialIntensity;
        _s.FloatingScheduleGlassSampleRateHz = d.FloatingScheduleGlassSampleRateHz;
        _s.FloatingScheduleGlassCapturePredictionFrames = d.FloatingScheduleGlassCapturePredictionFrames;
        _s.FloatingScheduleGlassCaptureMode = d.FloatingScheduleGlassCaptureMode;
        _s.FloatingScheduleGlassVSync = d.FloatingScheduleGlassVSync;
        _s.FloatingScheduleCustomBackgroundPath = d.FloatingScheduleCustomBackgroundPath;
        _s.FloatingScheduleCustomVideoPath = d.FloatingScheduleCustomVideoPath;
        _s.FloatingScheduleBorderEnabled = d.FloatingScheduleBorderEnabled;
        _s.FloatingScheduleBorderWidth = d.FloatingScheduleBorderWidth;
        _s.FloatingScheduleBorderPreset = d.FloatingScheduleBorderPreset;
        _s.FloatingScheduleBorderColorEnabled = d.FloatingScheduleBorderColorEnabled;
        _s.FloatingScheduleBorderColor = d.FloatingScheduleBorderColor;
        // 文本
        _s.FloatingScheduleFontEnabled = d.FloatingScheduleFontEnabled;
        _s.FloatingScheduleTextFontFamily = d.FloatingScheduleTextFontFamily;
        _s.FloatingScheduleFontWeightEnabled = d.FloatingScheduleFontWeightEnabled;
        _s.FloatingScheduleTextFontWeight = d.FloatingScheduleTextFontWeight;
        _s.FloatingScheduleTextColorEnabled = d.FloatingScheduleTextColorEnabled;
        _s.FloatingScheduleTextColor = d.FloatingScheduleTextColor;
        _s.FloatingScheduleSubjectColorEnabled = d.FloatingScheduleSubjectColorEnabled;
        _s.FloatingScheduleSubjectColorMap = new Dictionary<string, uint>(d.FloatingScheduleSubjectColorMap);
        // 表格
        _s.FloatingScheduleLayoutDirection = d.FloatingScheduleLayoutDirection;
        _s.FloatingScheduleZebraStriped = d.FloatingScheduleZebraStriped;
        _s.FloatingScheduleRowSpacingFactor = d.FloatingScheduleRowSpacingFactor;
        _s.FloatingScheduleColumnSpacingMode = d.FloatingScheduleColumnSpacingMode;
        _s.FloatingScheduleColumnSpacing = d.FloatingScheduleColumnSpacing;
        _s.FloatingScheduleMarginTop = d.FloatingScheduleMarginTop;
        _s.FloatingScheduleMarginBottom = d.FloatingScheduleMarginBottom;
        _s.FloatingScheduleMarginLeft = d.FloatingScheduleMarginLeft;
        _s.FloatingScheduleMarginRight = d.FloatingScheduleMarginRight;
        // 主题
        _s.FloatingScheduleTableColorEnabled = d.FloatingScheduleTableColorEnabled;
        _s.FloatingScheduleTableColor = d.FloatingScheduleTableColor;
        _s.FloatingScheduleAccentColorEnabled = d.FloatingScheduleAccentColorEnabled;
        _s.FloatingScheduleAccentColor = d.FloatingScheduleAccentColor;
        _s.FloatingScheduleSeparatorColorEnabled = d.FloatingScheduleSeparatorColorEnabled;
        _s.FloatingScheduleSeparatorColor = d.FloatingScheduleSeparatorColor;
        _s.FloatingScheduleSeparatorThickness = d.FloatingScheduleSeparatorThickness;
        // 调试
        _s.FloatingScheduleShowFps = d.FloatingScheduleShowFps;

        SwitchPanel(_selectedPanelIndex);
        RebuildPreview();
        PersistNow();
    }

    void RefreshSubjects()
    {
        // FA2：用官方默认学科色表补充缺失科目（色表复制自 ClassIsland 默认档案 default-subjects.json）。
        try
        {
            var map = new Dictionary<string, uint>(_s.FloatingScheduleSubjectColorMap);
            foreach (var kv in SubjectColorHelper.DefaultSubjectColors)
            {
                if (!map.ContainsKey(kv.Key)) map[kv.Key] = kv.Value;
            }
            _s.FloatingScheduleSubjectColorMap = map;
            SwitchPanel(2); PersistNow();
        }
        catch { }
    }

#if NET10_0_OR_GREATER
    // FA3：前往「档案 → 学科」编辑页（classisland://app/profile/subjects）。
    // 两级尝试：
    //  1) 进程内 Uri 导航——反射宿主 IUriNavigationService / IPublicUriNavigationService（DI 按
    //     接口注册方式在不同版本或有差异，两级类型都找；方法亦按单参 NavigateWrapped/Navigate、
    //     两参 NavigateWrapped(Uri, out _) 依次尝试）；
    //  2) 兜底：用系统协议 URL 前往（宿主已把 classisland:// 注册到 HKCU\Software\Classes，
    //     shell 激活后经 IPC 由运行实例接管导航）。
    const string SubjectEditorUrl = "classisland://app/profile/subjects";
    void OpenClassIslandSubjectEditor()
    {
        // 1) 进程内导航
        try
        {
            if (IAppHost.Host != null)
            {
                var tNav = FloatingScheduleService.FindHostServiceType("ClassIsland.Core.Abstractions.Services.IUriNavigationService")
                        ?? FloatingScheduleService.FindHostServiceType("ClassIsland.Shared.IPC.Abstractions.Services.IPublicUriNavigationService");
                var nav = tNav == null ? null : IAppHost.Host.Services.GetService(tNav);
                if (tNav != null && nav != null)
                {
                    var uri = new Uri(SubjectEditorUrl);
                    var m = tNav.GetMethod("NavigateWrapped", new[] { typeof(Uri) })
                         ?? tNav.GetMethod("Navigate", new[] { typeof(Uri) });
                    if (m != null)
                    {
                        m.Invoke(nav, new object[] { uri });
                        return;
                    }
                    var m2 = tNav.GetMethod("NavigateWrapped", new[] { typeof(Uri), typeof(Exception).MakeByRefType() });
                    if (m2 != null)
                    {
                        m2.Invoke(nav, new[] { (object?)uri, (object?)null });
                        return;
                    }
                }
            }
        }
        catch { }
        // 2) 兜底：系统协议 URL 前往
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = SubjectEditorUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }
#endif

    // ===================== 预览 =====================
    // 预览课表取自"当前实际加载的档案"（与悬浮窗同一数据源）；仅宿主服务未就绪时才回退到这份示例数据。
    static readonly string[] SampleSubjects = { "语文", "数学", "英语", "物理", "化学" };

    void RebuildPreview()
    {
        if (_settings == null) return;
        var model = BuildPreviewModel();
        FloatScheduleRenderer.ApplyCardStyle(_previewCard, model);
        var (root, _) = FloatScheduleRenderer.Build(model);
        // 与真实悬浮窗 FloatingScheduleService.ResolveMaterialAv 保持一致：
        // 亚克力全平台可用（Avalonia 画刷 + 窗口 AcrylicBlur）；云母在不可用平台（非 Windows）回退亚克力；
        // 液态玻璃仅 macOS 26+ / 鸿蒙 API 26+ 走系统官方材质（预览仍用自绘近似）。
        int mat = (int)_s.FloatingScheduleMaterial;
        if (!OperatingSystem.IsWindows())
        {
            if (mat == 1) mat = 2;
            if (mat == 4 || mat == 5 || mat == 6) mat = 0;
            if (mat == 3 && !FloatScheduleMacGlassHost.IsSupported && !FloatScheduleHarmonyGlassHost.IsSupported) mat = 0;
        }
        else if (!_s.EnableExperimentalFeatures && (mat == 4 || mat == 5)) mat = 0;   // 液态玻璃(3) 已转正
        // 背景透卡：云母/亚克力/液态玻璃需要"背后内容"才成立。编辑器是不透明窗口，采不到真实桌面，
        // 故在卡片内裁出"卡片正下方的示例背景"这块，由材质层按材质施加不同模糊（云母轻 / 亚克力中 / 液态玻璃≈0）。
        _previewBackdropMaterial = mat;
        _previewBackdropLayer = (mat >= 1 && mat <= 3) ? BuildPreviewBackdropLayer() : null;
        // 内容内边距内移（材质层铺满整卡，避免非半透明材质出现空心边框）
        FloatScheduleMaterialApplier.Apply(_previewCard, mat, _s.FloatingScheduleMaterialIntensity, _s.FloatingScheduleCornerRadius, model.CardBackgroundArgb, _s.FloatingScheduleCustomBackgroundPath, root, osBackdrop: false,
            contentPadding: new Thickness(_s.FloatingScheduleMarginLeft, _s.FloatingScheduleMarginTop, _s.FloatingScheduleMarginRight, _s.FloatingScheduleMarginBottom),
            backdropLayer: _previewBackdropLayer, backdropIsRefracted: mat == 3,
            videoPath: _s.FloatingScheduleCustomVideoPath);
        bool previewDarkTheme = _s.FloatingScheduleThemeMode == FloatingScheduleThemeMode.Dark
            || (_s.FloatingScheduleThemeMode != FloatingScheduleThemeMode.Light && ThemeHelper.IsDarkTheme());
        FloatScheduleMaterialApplier.ApplyBorder(_previewCard, mat, _s.FloatingScheduleBorderEnabled, _s.FloatingScheduleBorderWidth, _s.FloatingScheduleBorderColorEnabled, _s.FloatingScheduleBorderColor, previewDarkTheme);
        _previewCard.MaxWidth = 360;
        _previewCard.HorizontalAlignment = HorizontalAlignment.Left;
        _previewCard.VerticalAlignment = VerticalAlignment.Top;
        ApplyPreviewTransform();
        if (_previewCanvas.Children.Count == 0) _previewCanvas.Children.Add(_previewCard);
        Canvas.SetLeft(_previewCard, 12); Canvas.SetTop(_previewCard, 12);
        _bdLeft = _bdTop = _bdW = _bdH = _bdZoom = double.NaN;   // 强制下一次重算透卡几何
        UpdatePreviewBackdrop();
        UpdateVideoStatus(mat);
    }

    // 视频材质状态行：未选择文件 / 加载失败（格式不支持、文件损坏）/ 正常播放
    void UpdateVideoStatus(int mat)
    {
        if (_videoStatusText == null) return;
        if (mat != 6)
        {
            _videoStatusText.IsVisible = false;
            return;
        }
        var err = FloatScheduleVideoMaterial.LastError;
        if (err != null)
        {
            _videoStatusText.Text = "⚠ " + err;
        }
        else if (string.IsNullOrWhiteSpace(_s.FloatingScheduleCustomVideoPath))
        {
            _videoStatusText.Text = "⚠ 未选择视频文件";
        }
        else
        {
            _videoStatusText.Text = "视频材质已启用（静音、循环播放）";
        }
        _videoStatusText.IsVisible = true;
    }

    FloatScheduleRenderModel BuildPreviewModel()
    {
        // 预览配色解析（镜像服务侧覆盖逻辑的简化版）
        Color cardBase, textBase, subBase, sepBase, accent;
        bool fl = _s.FloatingScheduleThemeMode == FloatingScheduleThemeMode.Light;
        bool fd = _s.FloatingScheduleThemeMode == FloatingScheduleThemeMode.Dark;
        if (fl) { cardBase = Color.FromRgb(0xFF, 0xFF, 0xFF); textBase = Color.FromRgb(0x1E, 0x1E, 0x1E); subBase = Color.FromRgb(0x5A, 0x5A, 0x5A); sepBase = Color.FromRgb(0xD8, 0xD8, 0xD8); }
        else if (fd) { cardBase = Color.FromRgb(0x2D, 0x2D, 0x30); textBase = Color.FromRgb(0xFF, 0xFF, 0xFF); subBase = Color.FromRgb(0xD3, 0xD3, 0xD3); sepBase = Color.FromRgb(0x55, 0x55, 0x55); }
        else { cardBase = (ThemeHelper.GetCardBackgroundBrush() as ISolidColorBrush)?.Color ?? Color.FromRgb(0x2D, 0x2D, 0x30); textBase = (ThemeHelper.GetTextBrush() as ISolidColorBrush)?.Color ?? Colors.White; subBase = (ThemeHelper.GetSubTextBrush() as ISolidColorBrush)?.Color ?? Color.FromRgb(0xD3, 0xD3, 0xD3); sepBase = (ThemeHelper.GetSeparatorBrush() as ISolidColorBrush)?.Color ?? Color.FromRgb(0x55, 0x55, 0x55); }
        if (_s.FloatingScheduleTableColorEnabled) cardBase = FloatScheduleRenderer.FromArgb(_s.FloatingScheduleTableColor);
        accent = _s.FloatingScheduleAccentColorEnabled ? FloatScheduleRenderer.FromArgb(_s.FloatingScheduleAccentColor) : Color.FromRgb(0x00, 0x78, 0xD4);
        var sepCol = _s.FloatingScheduleSeparatorColorEnabled ? FloatScheduleRenderer.FromArgb(_s.FloatingScheduleSeparatorColor) : sepBase;
        Color textCol, subCol;
        if (_s.FloatingScheduleTextColorEnabled) { var tc = FloatScheduleRenderer.FromArgb(_s.FloatingScheduleTextColor); textCol = tc; subCol = Color.FromArgb((byte)(tc.A * 0.8), tc.R, tc.G, tc.B); }
        else { textCol = textBase; subCol = subBase; }

        byte a = (byte)Math.Round(Math.Clamp(_s.FloatingScheduleOpacity, 0, 1) * 255);
        var m = new FloatScheduleRenderModel
        {
            FontSize = (int)Math.Round(Math.Clamp(_s.FloatingScheduleFontScale, 8, 32)),
            FontFamilySource = _s.FloatingScheduleFontEnabled ? _s.FloatingScheduleTextFontFamily : null,
            AccentArgb = FloatScheduleRenderer.ToArgb(accent),
            CardBackgroundArgb = ((uint)a << 24) | ((uint)cardBase.R << 16) | ((uint)cardBase.G << 8) | cardBase.B,
            BorderArgb = FloatScheduleRenderer.ToArgb(new Color(255, sepBase.R, sepBase.G, sepBase.B)),
            TextArgb = FloatScheduleRenderer.ToArgb(textCol),
            SubTextArgb = FloatScheduleRenderer.ToArgb(subCol),
            HighlightArgb = ((uint)0x66 << 24) | ((uint)accent.R << 16) | ((uint)accent.G << 8) | accent.B,
            BreakRowBackgroundArgb = (fl || (!fd && !ThemeHelper.IsDarkTheme())) ? 0x14000000u : 0x14FFFFFFu,
            SeparatorArgb = FloatScheduleRenderer.ToArgb(sepCol),
            LayoutDirection = (int)_s.FloatingScheduleLayoutDirection,
            RowSpacingFactor = _s.FloatingScheduleRowSpacingFactor,
            ColumnSpacingMode = (int)_s.FloatingScheduleColumnSpacingMode,
            ColumnSpacing = _s.FloatingScheduleColumnSpacingMode == FloatingScheduleColumnSpacingMode.Custom ? _s.FloatingScheduleColumnSpacing : 14,
            ZebraStriped = _s.FloatingScheduleZebraStriped,
            ZebraRowArgb = (fl || (!fd && !ThemeHelper.IsDarkTheme())) ? 0x14000000u : 0x1AFFFFFFu,
            FontWeightCustom = _s.FloatingScheduleFontWeightEnabled ? _s.FloatingScheduleTextFontWeight : 0,
            SeparatorThickness = _s.FloatingScheduleSeparatorThickness,
            ShowFps = _s.FloatingScheduleShowFps,
            CurrentClassIndex = -1,
        };
        // 预览内容 = 当前实际加载档案的时间表（课程/时间/教师/学科色/当前课高亮/课间行/分隔线，
        //   口径与悬浮窗 RefreshSchedule 完全一致）；宿主服务未就绪时返回 false → 回退下方示例数据。
        if (FloatingScheduleService.FillPreviewFromProfile(m, _s)) return m;

        string[] times = { "08:00 - 08:40", "08:50 - 09:30", "09:40 - 10:20", "10:30 - 11:10", "11:20 - 12:00" };
        string[] teachers = { "张老师", "李老师", "王老师", "陈老师", "赵老师" };
        for (int i = 0; i < SampleSubjects.Length; i++)
        {
            uint sc = 0;
            if (_s.FloatingScheduleSubjectColorEnabled)
            {
#if NET10_0_OR_GREATER
                // FA3：插件映射已取消，预览用官方默认学科色表示意宿主档案色效果
                SubjectColorHelper.DefaultSubjectColors.TryGetValue(SampleSubjects[i], out sc);
#else
                _s.FloatingScheduleSubjectColorMap.TryGetValue(SampleSubjects[i], out sc);
#endif
            }
            m.Rows.Add(new FloatScheduleRowModel { Course = SampleSubjects[i], Teacher = teachers[i], TimeText = times[i], SubjectColorArgb = sc });
        }
        m.Break = new FloatScheduleBreakModel { AfterClassIndex = 2, Name = "课间休息", TimeText = "10:20 - 10:30" };
        m.SeparatorAfterClassIndex.Add(3);
        m.CurrentClassIndex = 1;
        m.ClassProgressRatio = 0.45;
        return m;
    }

    void PreviewHost_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        _zoom = Math.Clamp(_zoom + (e.Delta.Y > 0 ? 0.1 : -0.1), 0.4, 2.5);
        ApplyPreviewTransform();
        e.Handled = true;
    }

    void ApplyPreviewTransform()
    {
        _previewCard.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);
        _previewCard.RenderTransform = new ScaleTransform(_zoom, _zoom);
        UpdatePreviewBackdrop();
    }

    // 在预览宿主上按住左键拖动卡片（Canvas 坐标随缩放除回去）。
    void AttachPreviewDrag(Control host)
    {
        host.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(host).Properties.IsLeftButtonPressed) return;
            _previewDragging = true;
            var pos = e.GetPosition(host);
            _dragStartX = pos.X; _dragStartY = pos.Y;
            _cardStartX = Canvas.GetLeft(_previewCard);
            _cardStartY = Canvas.GetTop(_previewCard);
            if (double.IsNaN(_cardStartX)) _cardStartX = 0;
            if (double.IsNaN(_cardStartY)) _cardStartY = 0;
            _dragPointer = e.Pointer;
            try { e.Pointer.Capture(host); } catch { }
            e.Handled = true;
        };
        host.PointerMoved += (_, e) =>
        {
            if (!_previewDragging) return;
            var pos = e.GetPosition(host);
            double dx = (pos.X - _dragStartX) / _zoom;
            double dy = (pos.Y - _dragStartY) / _zoom;
            Canvas.SetLeft(_previewCard, _cardStartX + dx);
            Canvas.SetTop(_previewCard, _cardStartY + dy);
            UpdatePreviewBackdrop();
            e.Handled = true;
        };
        void Release(PointerReleasedEventArgs e)
        {
            if (!_previewDragging) return;
            _previewDragging = false;
            try { _dragPointer?.Capture(null); } catch { }
            _dragPointer = null;
            e.Handled = true;
        }
        host.PointerReleased += (_, e) => Release(e);
        host.PointerCaptureLost += (_, _) => { _previewDragging = false; _dragPointer = null; };
    }

    // ===================== 控件工厂 =====================
    PluginSettings _s => _settings!;

    // 单项设置：官方 SettingsExpanderItem（标题左、控件右、可选说明），由所属分区 Expander 承载。
    static CompatSettingsExpanderItem Row(string label, Control editor, string? description = null) => new()
    {
        Content = label,
        Description = description ?? string.Empty,
        Footer = editor,
    };

    CompatSettingsExpanderItem RowToggle(string label, bool val, Action<bool> set)
    {
        var t = new ToggleSwitch { IsChecked = val };
        t.IsCheckedChanged += (_, _) => { set(t.IsChecked == true); RebuildPreview(); PersistNow(); };
        return Row(label, t);
    }

    CompatSettingsExpanderItem RowCombo(string label, string[] items, int sel, Action<int> set, out ComboBox combo)
    {
        // 先填充 Items 再设 SelectedIndex：空 Items 上设置 SelectedIndex 在新版 Avalonia（FA3/net10）
        // 中不会挂起待 Items 添加后补选，而是直接丢弃 → 重进窗口后下拉框文本丢失（配置本身未丢）。
        var c = new ComboBox { MinWidth = 200 };
        foreach (var it in items) c.Items.Add(it);
        c.SelectedIndex = Math.Clamp(sel, 0, items.Length - 1);
        c.SelectionChanged += (_, _) => { if (c.SelectedIndex < 0) return; set(c.SelectedIndex); RebuildPreview(); PersistNow(); };
        combo = c; return Row(label, c);
    }

    // 数值输入行（NumericUpDown）：范围/步长由参数给定，改动即时写回设置（主进程与子进程都热跟随）
    CompatSettingsExpanderItem RowNumeric(string label, double val, double min, double max, double step, Action<double> set)
    {
        var n = new NumericUpDown
        {
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)step,
            Value = (decimal)Math.Clamp(val, min, max),
            Width = 160,
            FormatString = step < 1 ? "0.0" : "0",
            ClipValueToMinMax = true,
        };
        n.PropertyChanged += (_, e) =>
        {
            if (e.Property != NumericUpDown.ValueProperty) return;
            if (n.Value is not { } v) return;
            set((double)v);
            PersistNow();
        };
        return Row(label, n);
    }

    // 滑块右侧为可输入的文本框（而非只读文本）：可键盘键入数值做精细调控，与滑块双向同步。
    CompatSettingsExpanderItem RowSlider(string label, double val, double min, double max, double step, Action<double> set, out Slider slider)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, MinWidth = 220 };
        var s = new Slider { Minimum = min, Maximum = max, Value = val, Width = 160, TickFrequency = step };
        var box = SliderValueBox.Create(min, max, val, step);
        SliderValueBox.Bind(s, box, step, v => { set(v); RebuildPreview(); PersistNow(); });
        sp.Children.Add(s); sp.Children.Add(box);
        slider = s; return Row(label, sp);
    }

    CompatSettingsExpanderItem RowButton(string label, EventHandler<RoutedEventArgs> handler)
    {
        var b = new Button { Content = label, Padding = new Thickness(12, 5), HorizontalAlignment = HorizontalAlignment.Left };
        b.Click += handler;
        return Row(label, b);
    }

    // 颜色行：使用 Avalonia 官方 ColorPicker（与插件其他设置页一致），支持取色盘 / 色值输入；
    // 颜色变更即时写回设置、刷新预览并落盘。
    CompatSettingsExpanderItem RowColor(string label, uint argb, Action<uint> set)
    {
        var picker = new ColorPicker
        {
            Width = 160,
            Color = FloatScheduleRenderer.FromArgb(argb),
        };
        picker.ColorChanged += (_, _) =>
        {
            set(FloatScheduleRenderer.ToArgb(picker.Color));
            RebuildPreview();
            PersistNow();
        };
        return Row(label, picker);
    }

    // 设置项写回后立即原子落盘（后台线程执行，不阻塞 UI）：
    // 常规路径 PropertyChanged → 500ms 防抖，改动停留在防抖窗口期内时若宿主退出/崩溃会丢失；
    // 高级外观窗口的所有设置项写回后绕过防抖立即保存，Slider 拖动等连续触发的保存请求在 SaveSettings 锁内串行。
    void PersistNow()
    {
        try { Plugin.Instance?.SaveSettingsNow(); } catch { }
    }

    // 预览“桌面”示例背景：彩色渐变 + 直线网格（参考 D:\liquid-glass 的背景层配色）。
    // 用途：编辑器为不透明窗口，系统亚克力无法采样真实桌面；用示例背景承载“背后内容”，
    // 使半透明玻璃卡片能透出色彩与网格，呈现玻璃质感（直线过玻璃最易观察通透度）。
    static DrawingGroup BuildPreviewWallpaperDrawing()
    {
        var full = new Rect(0, 0, 396, 640);
        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing
        {
            Brush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(0x1B, 0x23, 0x44), 0),
                    new GradientStop(Color.FromRgb(0x4D, 0x78, 0xFF), 0.28),
                    new GradientStop(Color.FromRgb(0x98, 0x6E, 0xFF), 0.5),
                    new GradientStop(Color.FromRgb(0xFF, 0x5C, 0x96), 0.72),
                    new GradientStop(Color.FromRgb(0x00, 0xD6, 0xBE), 1),
                }
            },
            Geometry = new RectangleGeometry(full)
        });
        var grid = new DrawingGroup();
        // 细节色块（落在卡片正下方区域）：让"模糊程度"可见——云母/亚克力把细节糊掉，液态玻璃保留清晰。
        dg.Children.Add(new GeometryDrawing
        {
            Brush = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xE2, 0x9A)),
            Geometry = new EllipseGeometry(new Rect(28, 96, 96, 96)),
        });
        dg.Children.Add(new GeometryDrawing
        {
            Brush = new SolidColorBrush(Color.FromArgb(0x73, 0x3A, 0xE2, 0xFF)),
            Geometry = new EllipseGeometry(new Rect(140, 168, 74, 74)),
        });
        grid.Children.Add(new GeometryDrawing { Brush = new SolidColorBrush(Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF)), Geometry = new RectangleGeometry(new Rect(0, 0, 62, 1)) });
        grid.Children.Add(new GeometryDrawing { Brush = new SolidColorBrush(Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF)), Geometry = new RectangleGeometry(new Rect(0, 0, 1, 62)) });
        var gridBrush = new DrawingBrush(grid)
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
            DestinationRect = new RelativeRect(0, 0, 62, 62, RelativeUnit.Absolute),
        };
        dg.Children.Add(new GeometryDrawing { Brush = gridBrush, Geometry = new RectangleGeometry(full) });
        return dg;
    }

    static IBrush BuildPreviewWallpaperBrush() => new DrawingBrush(BuildPreviewWallpaperDrawing())
    {
        Stretch = Stretch.Fill,
        DestinationRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
    };

    // 背景透卡：一张透明层，Background 由 UpdatePreviewBackdrop 按卡片位置从示例背景取像；
    // 模糊半径由材质层（FloatScheduleMaterialApplier.Apply）按材质设置（云母轻 / 亚克力中 / 液态玻璃≈0）。
    Border BuildPreviewBackdropLayer() => new()
    {
        IsHitTestVisible = false,
        CornerRadius = new CornerRadius(_s.FloatingScheduleCornerRadius),
    };

    // 透卡几何：按卡片在示例背景上的位置（Canvas 坐标）与缩放，取"正下方"那块背景并保持 1:1 观感。
    void UpdatePreviewBackdrop()
    {
        var bd = _previewBackdropLayer;
        if (bd == null || _settings == null) return;
        double left = Canvas.GetLeft(_previewCard); if (double.IsNaN(left)) left = 0;
        double top = Canvas.GetTop(_previewCard); if (double.IsNaN(top)) top = 0;
        var size = _previewCard.Bounds.Size;
        if (size.Width < 1 || size.Height < 1) return;
        double z = _zoom <= 0 ? 1 : _zoom;
        if (left == _bdLeft && top == _bdTop && size.Width == _bdW && size.Height == _bdH && z == _bdZoom) return;
        _bdLeft = left; _bdTop = top; _bdW = size.Width; _bdH = size.Height; _bdZoom = z;
        // 圆角裁切：BlurEffect 会外溢到卡片边界之外，用圆角矩形 Clip 收住，避免糊到卡片四角之外
        double r = Math.Max(0, _s.FloatingScheduleCornerRadius);
        bd.Clip = new RectangleGeometry(new Rect(0, 0, size.Width, size.Height), r, r);
        if (_previewBackdropMaterial == 3)
            bd.Background = BuildPreviewRefractedBrush(left, top, z, (int)Math.Round(size.Width), (int)Math.Round(size.Height), r);
        else
            bd.Background = BuildPreviewBackdropBrush(left, top, z);
    }

    // 液态玻璃"真实折射"：解析取样卡片正下方的示例背景 → 走共享折射核心（数学移植自 Kyant/backdrop 的
    // 圆角矩形 SDF 折射：边缘带圆弧剖面位移 + 梯度方向 + 7 抽样色散 + SDF 梯度镜面高光）→ 结果位图。
    static IBrush? BuildPreviewRefractedBrush(double left, double top, double z, int w, int h, double corner)
    {
        if (w < 2 || h < 2) return null;
        // 【外扩一圈采样】与真机抓帧一致：折射位移量大于折射带高度，最贴边的像素会把取样点推到卡片外，
        //   缓冲不扩就会 clamp 成边缘条纹。示例背景是解析生成的，直接连外扩区一起画出来即可。
        int pad = FloatScheduleScreenCapture.GetRefractionPadding(w, h);
        int capW = w + pad * 2, capH = h + pad * 2;
        var src = SamplePreviewWallpaper(left - pad * z, top - pad * z, z, capW, capH);
        var dst = new byte[src.Length];
        FloatScheduleScreenCapture.RefractForCard(src, dst, capW, capH, corner, pad, pad, w, h, true, transparentCenter: true);
        // 只取卡片子矩形做位图（外扩区不显示）
        var card = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(dst, ((pad + y) * capW + pad) * 4, card, y * w * 4, w * 4);
        var bmp = FloatScheduleRefraction.ToBitmap(card, w, h);
        return bmp == null ? null : new ImageBrush(bmp) { Stretch = Stretch.Fill };
    }

    // 示例背景的解析取样（与 BuildPreviewWallpaperDrawing 的绘制顺序/配色一致）：对角渐变 → 两个色块 → 62px 网格。
    // 编辑器是不透明窗口、采不到真实桌面，故用同一份示例背景作为折射需要的"背后内容"。
    static byte[] SamplePreviewWallpaper(double x0, double y0, double z, int w, int h)
    {
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            double gy = y0 + y * z;
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                var c = WallpaperPixelAt(x0 + x * z, gy);
                int o = row + x * 4;
                buf[o] = c.B; buf[o + 1] = c.G; buf[o + 2] = c.R; buf[o + 3] = 0xFF;
            }
        }
        return buf;
    }

    static Color WallpaperPixelAt(double x, double y)
    {
        var c = GradientAt(((x / 396.0) + (y / 640.0)) * 0.5);
        c = Blend(c, Color.FromArgb(0x80, 0xFF, 0xE2, 0x9A), EllipseCover(x, y, 76, 144, 48));
        c = Blend(c, Color.FromArgb(0x73, 0x3A, 0xE2, 0xFF), EllipseCover(x, y, 177, 205, 37));
        if (Fract(x, 62) < 1) c = Blend(c, Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF), 1);
        if (Fract(y, 62) < 1) c = Blend(c, Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF), 1);
        return c;
    }

    static double Fract(double v, double m) { double f = v % m; return f < 0 ? f + m : f; }

    static double EllipseCover(double x, double y, double cx, double cy, double r)
    {
        double dx = x - cx, dy = y - cy;
        return Math.Clamp(r + 0.5 - Math.Sqrt(dx * dx + dy * dy), 0, 1);
    }

    static Color GradientAt(double t)
    {
        (double p, byte r, byte g, byte b)[] stops =
        {
            (0.0, 0x1B, 0x23, 0x44), (0.28, 0x4D, 0x78, 0xFF), (0.5, 0x98, 0x6E, 0xFF),
            (0.72, 0xFF, 0x5C, 0x96), (1.0, 0x00, 0xD6, 0xBE),
        };
        t = Math.Clamp(t, 0, 1);
        for (int i = 0; i < stops.Length - 1; i++)
        {
            if (t > stops[i + 1].p) continue;
            double k = (t - stops[i].p) / Math.Max(1e-6, stops[i + 1].p - stops[i].p);
            return Color.FromRgb(Lerp(stops[i].r, stops[i + 1].r, k), Lerp(stops[i].g, stops[i + 1].g, k), Lerp(stops[i].b, stops[i + 1].b, k));
        }
        var last = stops[stops.Length - 1];
        return Color.FromRgb(last.r, last.g, last.b);
    }

    static byte Lerp(byte a, byte b, double k) => (byte)Math.Clamp(a + (b - a) * k, 0, 255);

    static Color Blend(Color dst, Color src, double cover)
    {
        double sa = src.A / 255.0 * Math.Clamp(cover, 0, 1);
        return Color.FromRgb(
            (byte)Math.Clamp(dst.R * (1 - sa) + src.R * sa, 0, 255),
            (byte)Math.Clamp(dst.G * (1 - sa) + src.G * sa, 0, 255),
            (byte)Math.Clamp(dst.B * (1 - sa) + src.B * sa, 0, 255));
    }

    // 用与示例背景相同的绘制内容，以绝对 DestinationRect 作视口取"卡片正下方"那块：
    // 卡片内是未缩放的布局坐标，故把背景整体平移到 (-left/z, -top/z) 并缩放 1/z。
    static IBrush BuildPreviewBackdropBrush(double left, double top, double z)
    {
        double s = 1.0 / (z <= 0 ? 1 : z);
        return new DrawingBrush(BuildPreviewWallpaperDrawing())
        {
            Stretch = Stretch.Fill,
            TileMode = TileMode.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
            DestinationRect = new RelativeRect(-left * s, -top * s, 396 * s, 640 * s, RelativeUnit.Absolute),
        };
    }
}
