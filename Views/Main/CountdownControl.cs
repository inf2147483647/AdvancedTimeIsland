using System;
using AdvancedTimeIsland.ViewModels.Main;
using AdvancedTimeIsland.Services;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Helpers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;

namespace AdvancedTimeIsland.Views.Main;

[ComponentInfo(
    "44556677-8899-0011-2233-445566778899",
    "多倒计时（ATI）",
    "\uF361",
    "显示多个倒计时，自动排序并切换"
)]
public class CountdownControl : ComponentBase<CountdownSettings>
{
    private CountdownViewModel vm;
    private TextBlock tbText1;
    private TextBlock tbText2;
    private TextBlock tbText3;
    private TextBlock tbTime;
    private TextBlock tbText4;
    private Border rootBorder;
    private StackPanel contentPanel;
    private readonly TimeBaseService _timeBaseService;
    private readonly InSchoolCountdownCalculator _inSchoolCalc;
    private ProgressBar progressBar;
    private Panel circleProgressRoot;
    private Ellipse circleProgressBackground;
    private Avalonia.Controls.Shapes.Path circleProgressPath;
    private IDisposable? _ringAccentBinding;
    private IDisposable? _barAccentBinding;

    public CountdownControl(TimeBaseService tbs, InSchoolCountdownCalculator inSchoolCalc)
    {
        _timeBaseService = tbs;
        _inSchoolCalc = inSchoolCalc;
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        rootBorder = new Border
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var outerGrid = new Grid();

        contentPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        tbText1 = new TextBlock { Text = "距离", VerticalAlignment = VerticalAlignment.Center };
        tbText2 = new TextBlock { Text = "", VerticalAlignment = VerticalAlignment.Center };
        tbText3 = new TextBlock { Text = "还有", VerticalAlignment = VerticalAlignment.Center };
        tbTime = new TextBlock { Text = "Loading...", VerticalAlignment = VerticalAlignment.Center };
        tbText4 = new TextBlock { Text = "", VerticalAlignment = VerticalAlignment.Center };

        contentPanel.Children.Add(tbText1);
        contentPanel.Children.Add(tbText2);
        contentPanel.Children.Add(tbText3);
        contentPanel.Children.Add(tbTime);
        contentPanel.Children.Add(tbText4);

        outerGrid.Children.Add(contentPanel);

        circleProgressRoot = new Panel
        {
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(15, 0, 4, 0)
        };

        circleProgressBackground = new Ellipse
        {
            Width = 21.4,
            Height = 21.4,
            Fill = Brushes.Transparent,
            Stroke = ThemeHelper.GetProgressRingBackgroundBrush(),
            StrokeThickness = 2.6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        circleProgressPath = new Avalonia.Controls.Shapes.Path
        {
            Width = 22,
            Height = 22,
            Fill = Brushes.Transparent,
            Stroke = ThemeHelper.GetLightBlueBrush(),
            StrokeLineCap = PenLineCap.Round,
            StrokeThickness = 3.1,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        circleProgressRoot.Children.Add(circleProgressBackground);
        circleProgressRoot.Children.Add(circleProgressPath);

        contentPanel.Children.Insert(0, circleProgressRoot);

        progressBar = new ProgressBar
        {
            Maximum = 100,
            Minimum = 0,
            MinWidth = 0,
            IsVisible = false,
            Value = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 4
        };

        outerGrid.Children.Add(progressBar);

        rootBorder.Child = outerGrid;
        Content = rootBorder;
    }

    private void UpdateText1Style(string colorStr, double fontSize)
    {
        UpdateTextBlockStyle(tbText1, colorStr, fontSize, Settings.Text1EnableCustomFontColor, Settings.Text1FontFamily, Settings.Text1EnableCustomFontFamily, Settings.Text1FontWeight, Settings.Text1EnableCustomFontWeight);
    }

    private void UpdateText2Style(string colorStr, double fontSize)
    {
        UpdateTextBlockStyle(tbText2, colorStr, fontSize, Settings.Text2EnableCustomFontColor, Settings.Text2FontFamily, Settings.Text2EnableCustomFontFamily, Settings.Text2FontWeight, Settings.Text2EnableCustomFontWeight);
    }

    private void UpdateText3Style(string colorStr, double fontSize)
    {
        UpdateTextBlockStyle(tbText3, colorStr, fontSize, Settings.Text3EnableCustomFontColor, Settings.Text3FontFamily, Settings.Text3EnableCustomFontFamily, Settings.Text3FontWeight, Settings.Text3EnableCustomFontWeight);
    }

    private void UpdateTimeStyle(string colorStr, double fontSize)
    {
        UpdateTextBlockStyle(tbTime, colorStr, fontSize, Settings.TimeEnableCustomFontColor, Settings.TimeFontFamily, Settings.TimeEnableCustomFontFamily, Settings.TimeFontWeight, Settings.TimeEnableCustomFontWeight);
    }

    private void UpdateText4Style(string colorStr, double fontSize)
    {
        UpdateTextBlockStyle(tbText4, colorStr, fontSize, Settings.Text4EnableCustomFontColor, Settings.Text4FontFamily, Settings.Text4EnableCustomFontFamily, Settings.Text4FontWeight, Settings.Text4EnableCustomFontWeight);
    }

    private void UpdateTextBlockStyle(TextBlock tb, string colorStr, double fontSize, bool enableCustomColor, string fontFamily = "", bool enableCustomFontFamily = false, string fontWeight = "", bool enableCustomFontWeight = false)
    {
        if (fontSize > 0)
            tb.FontSize = fontSize;
        else
            tb.FontSize = FontFamilyHelper.GetBodyFontSize(tb);
        tb.Foreground = ThemeHelper.GetColorBrush(colorStr, enableCustomColor);
        if (enableCustomFontFamily)
            tb.FontFamily = FontFamilyHelper.GetFontFamilyOrDefault(fontFamily);
        else
            tb.ClearValue(TextBlock.FontFamilyProperty);
        if (enableCustomFontWeight)
            tb.FontWeight = FontFamilyHelper.GetFontWeightFromString(fontWeight);
        else
            tb.ClearValue(TextBlock.FontWeightProperty);
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        UpdateText1Style(Settings.Text1FontColor, Settings.Text1EnableCustomFontSize ? Settings.Text1FontSize : 0);
        UpdateText2Style(Settings.Text2FontColor, Settings.Text2EnableCustomFontSize ? Settings.Text2FontSize : 0);
        UpdateText3Style(Settings.Text3FontColor, Settings.Text3EnableCustomFontSize ? Settings.Text3FontSize : 0);
        UpdateTimeStyle(Settings.TimeFontColor, Settings.TimeEnableCustomFontSize ? Settings.TimeFontSize : 0);
        UpdateText4Style(Settings.Text4FontColor, Settings.Text4EnableCustomFontSize ? Settings.Text4FontSize : 0);
        UpdateProgressColors();
    }

    private void OnBodyFontSizeChanged(object? sender, EventArgs e)
    {
        UpdateText1Style(Settings.Text1FontColor, Settings.Text1EnableCustomFontSize ? Settings.Text1FontSize : 0);
        UpdateText2Style(Settings.Text2FontColor, Settings.Text2EnableCustomFontSize ? Settings.Text2FontSize : 0);
        UpdateText3Style(Settings.Text3FontColor, Settings.Text3EnableCustomFontSize ? Settings.Text3FontSize : 0);
        UpdateTimeStyle(Settings.TimeFontColor, Settings.TimeEnableCustomFontSize ? Settings.TimeFontSize : 0);
        UpdateText4Style(Settings.Text4FontColor, Settings.Text4EnableCustomFontSize ? Settings.Text4FontSize : 0);
    }

    private void UpdateProgressColors()
    {
        circleProgressBackground.Stroke = ThemeHelper.GetProgressRingBackgroundBrush();

        // 先解除上一次的宿主强调色绑定，避免自定义色与宿主主题色互相覆盖
        _ringAccentBinding?.Dispose();
        _ringAccentBinding = null;
        _barAccentBinding?.Dispose();
        _barAccentBinding = null;

        if (Settings.EnableCustomProgressColor)
        {
            circleProgressPath.Stroke = ThemeHelper.GetColorBrush(Settings.ProgressRingColor, true);
            progressBar.Foreground = ThemeHelper.GetColorBrush(Settings.ProgressBarColor, true);
        }
        else
        {
            // 绑定宿主强调色资源：主题色（如跟随壁纸取色）变化时自动同步，而非初始化时取一次定值
            var ringAccent = ThemeHelper.GetAccentBrushObservable();
            var barAccent = ThemeHelper.GetAccentBrushObservable();
            if (ringAccent != null && barAccent != null)
            {
                circleProgressPath.ClearValue(Shape.StrokeProperty);
                progressBar.ClearValue(ProgressBar.ForegroundProperty);
                _ringAccentBinding = circleProgressPath.Bind(Shape.StrokeProperty, ringAccent);
                _barAccentBinding = progressBar.Bind(ProgressBar.ForegroundProperty, barAccent);
            }
            else
            {
                circleProgressPath.Stroke = ThemeHelper.GetLightBlueBrush();
                progressBar.Foreground = ThemeHelper.GetLightBlueBrush();
            }
        }
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged += OnThemeVariantChanged;
        }
        FontFamilyHelper.BodyFontSizeChanged += OnBodyFontSizeChanged;
        vm = new CountdownViewModel(_timeBaseService, Settings,
            UpdateText1Style, UpdateText2Style, UpdateText3Style, UpdateTimeStyle, UpdateText4Style,
            _inSchoolCalc);
        DataContext = vm;

        UpdateDisplays();

        vm.PropertyChanged += OnVmPropertyChanged;

        Settings.PropertyChanged += OnSettingsChanged;

        UpdateText1Style(Settings.Text1FontColor, Settings.Text1EnableCustomFontSize ? Settings.Text1FontSize : 0);
        UpdateText2Style(Settings.Text2FontColor, Settings.Text2EnableCustomFontSize ? Settings.Text2FontSize : 0);
        UpdateText3Style(Settings.Text3FontColor, Settings.Text3EnableCustomFontSize ? Settings.Text3FontSize : 0);
        UpdateTimeStyle(Settings.TimeFontColor, Settings.TimeEnableCustomFontSize ? Settings.TimeFontSize : 0);
        UpdateText4Style(Settings.Text4FontColor, Settings.Text4EnableCustomFontSize ? Settings.Text4FontSize : 0);
        UpdateProgressDisplayMode();
        UpdateProgressColors();
    }

    private void UpdateDisplays()
    {
        if (vm.IsEmpty)
        {
            SetText(tbText1, "");
            SetText(tbText2, "");
            SetText(tbText3, "当前无倒计时");
            SetText(tbTime, "");
            SetText(tbText4, "");
        }
        else if (vm.IsAllCompleted)
        {
            // 结束状态由 ViewModel 计算（三段式或回退单行），此处直接呈现
            SetText(tbText1, vm.Text1Display);
            SetText(tbText2, vm.Text2Display);
            SetText(tbText3, vm.Text3Display);
            SetText(tbTime, "");
            SetText(tbText4, "");
        }
        else
        {
            SetText(tbText1, vm.Text1Display);
            SetText(tbText2, vm.Text2Display);
            SetText(tbText3, vm.Text3Display);
            SetText(tbTime, vm.TimeDisplay);
            SetText(tbText4, vm.Text4Display);
        }
    }

    // 文案为空时隐藏对应 TextBlock，避免简化模式下 StackPanel 产生多余间距
    private static void SetText(TextBlock tb, string text)
    {
        tb.Text = text;
        tb.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void UpdateProgressDisplayMode()
    {
        switch (Settings.ProgressDisplayMode)
        {
            case ProgressDisplayMode.None:
                circleProgressRoot.IsVisible = false;
                progressBar.IsVisible = false;
                break;
            case ProgressDisplayMode.Bar:
                circleProgressRoot.IsVisible = false;
                progressBar.IsVisible = true;
                break;
            case ProgressDisplayMode.Ring:
                circleProgressRoot.IsVisible = true;
                progressBar.IsVisible = false;
                break;
            case ProgressDisplayMode.Both:
                circleProgressRoot.IsVisible = true;
                progressBar.IsVisible = true;
                break;
        }
    }

    private void UpdateProgressDisplay()
    {
        progressBar.Value = vm.Percent;
        var geometry = PercentToPathGeometry(vm.Percent);
        circleProgressPath.Data = geometry;
        circleProgressBackground.IsVisible = geometry != null;
    }

    private Geometry PercentToPathGeometry(double percentage)
    {
        const double width = 22;
        const double height = 22;
        const double strokeThickness = 3;

        var radius = (width / 2) - (strokeThickness / 2);
        var center = new Point(width / 2, height / 2);

        if (percentage >= 100) percentage = 99.9999;
        if (percentage <= 0) return null;

        var angle = (percentage / 100) * 360;

        var startPoint = new Point(center.X, center.Y - radius);

        var angleRad = (Math.PI / 180.0) * (angle - 90);
        var endPoint = new Point(
            center.X + radius * Math.Cos(angleRad),
            center.Y + radius * Math.Sin(angleRad)
        );

        var segments = new PathSegments
        {
            new ArcSegment
            {
                Point = endPoint,
                Size = new Size(radius, radius),
                IsLargeArc = angle > 180,
                SweepDirection = SweepDirection.Clockwise,
                IsStroked = true
            }
        };

        var figure = new PathFigure
        {
            StartPoint = startPoint,
            Segments = segments,
            IsClosed = false
        };

        var geometry = new PathGeometry();
        geometry.Figures?.Add(figure);

        return geometry;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(vm.Text1Display):
                SetText(tbText1, vm.Text1Display);
                break;
            case nameof(vm.Text2Display):
                SetText(tbText2, vm.Text2Display);
                break;
            case nameof(vm.Text3Display):
                SetText(tbText3, vm.Text3Display);
                break;
            case nameof(vm.TimeDisplay):
                SetText(tbTime, vm.TimeDisplay);
                break;
            case nameof(vm.Text4Display):
                SetText(tbText4, vm.Text4Display);
                break;
            case nameof(vm.Percent):
                UpdateProgressDisplay();
                break;
            case nameof(vm.IsAllCompleted):
            case nameof(vm.IsEmpty):
                UpdateDisplays();
                break;
        }
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged -= OnThemeVariantChanged;
        }
        FontFamilyHelper.BodyFontSizeChanged -= OnBodyFontSizeChanged;
        Settings.PropertyChanged -= OnSettingsChanged;
        vm.PropertyChanged -= OnVmPropertyChanged;
        _ringAccentBinding?.Dispose();
        _ringAccentBinding = null;
        _barAccentBinding?.Dispose();
        _barAccentBinding = null;
        (vm as IDisposable)?.Dispose();
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings.ProgressDisplayMode))
        {
            UpdateProgressDisplayMode();
        }
        else if (e.PropertyName == nameof(Settings.EnableCustomProgressColor) ||
                 e.PropertyName == nameof(Settings.ProgressBarColor) ||
                 e.PropertyName == nameof(Settings.ProgressRingColor))
        {
            UpdateProgressColors();
        }
    }
}


