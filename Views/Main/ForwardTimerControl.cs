using System;
using AdvancedTimeIsland.ViewModels.Main;
using AdvancedTimeIsland.Services;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Helpers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;

namespace AdvancedTimeIsland.Views.Main;

[ComponentInfo(
    "66778899-0011-2233-4455-667788990011",
    "正向计时器（ATI）",
    "\uE4C4",
    "显示从开始时间到现在已过的时间"
)]
public class ForwardTimerControl : ComponentBase<ForwardTimerSettings>
{
    private ForwardTimerViewModel vm;
    private TextBlock tbText1;
    private TextBlock tbName;
    private TextBlock tbText3;
    private TextBlock tbTime;
    private TextBlock tbText4;
    private Border rootBorder;
    private StackPanel contentPanel;
    private readonly TimeBaseService _timeBaseService;

    public ForwardTimerControl(TimeBaseService tbs)
    {
        _timeBaseService = tbs;
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        rootBorder = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        contentPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };

        tbText1 = new TextBlock { Text = "", VerticalAlignment = VerticalAlignment.Center };
        tbName = new TextBlock { Text = "", VerticalAlignment = VerticalAlignment.Center };
        tbText3 = new TextBlock { Text = "已过", VerticalAlignment = VerticalAlignment.Center };
        tbTime = new TextBlock { Text = "Loading...", VerticalAlignment = VerticalAlignment.Center };
        tbText4 = new TextBlock { Text = "", VerticalAlignment = VerticalAlignment.Center };

        contentPanel.Children.Add(tbText1);
        contentPanel.Children.Add(tbName);
        contentPanel.Children.Add(tbText3);
        contentPanel.Children.Add(tbTime);
        contentPanel.Children.Add(tbText4);

        rootBorder.Child = contentPanel;
        Content = rootBorder;
    }

    private void UpdateText1Style(string colorStr, double fontSize)
    {
        UpdateTextBlockStyle(tbText1, colorStr, fontSize, Settings.Text1EnableCustomFontColor, Settings.Text1FontFamily, Settings.Text1EnableCustomFontFamily, Settings.Text1FontWeight, Settings.Text1EnableCustomFontWeight);
    }

    private void UpdateNameStyle(string colorStr, double fontSize)
    {
        UpdateTextBlockStyle(tbName, colorStr, fontSize, Settings.NameEnableCustomFontColor, Settings.NameFontFamily, Settings.NameEnableCustomFontFamily, Settings.NameFontWeight, Settings.NameEnableCustomFontWeight);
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

    // 文案为空时隐藏对应 TextBlock，避免简化模式下 StackPanel 产生多余间距
    private static void SetText(TextBlock tb, string text)
    {
        tb.Text = text;
        tb.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        UpdateText1Style(Settings.Text1FontColor, Settings.Text1EnableCustomFontSize ? Settings.Text1FontSize : 0);
        UpdateNameStyle(Settings.NameFontColor, Settings.NameEnableCustomFontSize ? Settings.NameFontSize : 0);
        UpdateText3Style(Settings.Text3FontColor, Settings.Text3EnableCustomFontSize ? Settings.Text3FontSize : 0);
        UpdateTimeStyle(Settings.TimeFontColor, Settings.TimeEnableCustomFontSize ? Settings.TimeFontSize : 0);
        UpdateText4Style(Settings.Text4FontColor, Settings.Text4EnableCustomFontSize ? Settings.Text4FontSize : 0);
    }

    private void OnBodyFontSizeChanged(object? sender, EventArgs e)
    {
        UpdateText1Style(Settings.Text1FontColor, Settings.Text1EnableCustomFontSize ? Settings.Text1FontSize : 0);
        UpdateNameStyle(Settings.NameFontColor, Settings.NameEnableCustomFontSize ? Settings.NameFontSize : 0);
        UpdateText3Style(Settings.Text3FontColor, Settings.Text3EnableCustomFontSize ? Settings.Text3FontSize : 0);
        UpdateTimeStyle(Settings.TimeFontColor, Settings.TimeEnableCustomFontSize ? Settings.TimeFontSize : 0);
        UpdateText4Style(Settings.Text4FontColor, Settings.Text4EnableCustomFontSize ? Settings.Text4FontSize : 0);
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged += OnThemeVariantChanged;
        }
        FontFamilyHelper.BodyFontSizeChanged += OnBodyFontSizeChanged;
        vm = new ForwardTimerViewModel(_timeBaseService, Settings,
            UpdateText1Style, UpdateNameStyle, UpdateText3Style, UpdateTimeStyle, UpdateText4Style);
        DataContext = vm;

        vm.PropertyChanged += OnVmPropertyChanged;

        Settings.PropertyChanged += OnSettingsChanged;

        // VM 在构造函数里就算好了文案，而订阅发生在其后，收不到那次通知；
        // 这里同步推一次初始状态，避免首帧停在 "Loading..." 直到第一次时钟 tick。
        if (vm.IsNotStarted)
        {
            SetText(tbText1, "");
            SetText(tbName, "");
            SetText(tbText3, "正向计时器未开始");
            SetText(tbTime, "");
            SetText(tbText4, "");
        }
        else
        {
            SetText(tbText1, vm.Text1Display);
            SetText(tbName, vm.NameDisplay);
            SetText(tbText3, vm.Text3Display);
            SetText(tbTime, vm.TimeDisplay);
            SetText(tbText4, vm.Text4Display);
        }

        UpdateText1Style(Settings.Text1FontColor, Settings.Text1EnableCustomFontSize ? Settings.Text1FontSize : 0);
        UpdateNameStyle(Settings.NameFontColor, Settings.NameEnableCustomFontSize ? Settings.NameFontSize : 0);
        UpdateText3Style(Settings.Text3FontColor, Settings.Text3EnableCustomFontSize ? Settings.Text3FontSize : 0);
        UpdateTimeStyle(Settings.TimeFontColor, Settings.TimeEnableCustomFontSize ? Settings.TimeFontSize : 0);
        UpdateText4Style(Settings.Text4FontColor, Settings.Text4EnableCustomFontSize ? Settings.Text4FontSize : 0);
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Settings.Text1FontWeight):
            case nameof(Settings.Text1EnableCustomFontWeight):
                UpdateText1Style(Settings.Text1FontColor, Settings.Text1EnableCustomFontSize ? Settings.Text1FontSize : 0);
                break;
            case nameof(Settings.NameFontWeight):
            case nameof(Settings.NameEnableCustomFontWeight):
                UpdateNameStyle(Settings.NameFontColor, Settings.NameEnableCustomFontSize ? Settings.NameFontSize : 0);
                break;
            case nameof(Settings.Text3FontWeight):
            case nameof(Settings.Text3EnableCustomFontWeight):
                UpdateText3Style(Settings.Text3FontColor, Settings.Text3EnableCustomFontSize ? Settings.Text3FontSize : 0);
                break;
            case nameof(Settings.TimeFontWeight):
            case nameof(Settings.TimeEnableCustomFontWeight):
                UpdateTimeStyle(Settings.TimeFontColor, Settings.TimeEnableCustomFontSize ? Settings.TimeFontSize : 0);
                break;
            case nameof(Settings.Text4FontWeight):
            case nameof(Settings.Text4EnableCustomFontWeight):
                UpdateText4Style(Settings.Text4FontColor, Settings.Text4EnableCustomFontSize ? Settings.Text4FontSize : 0);
                break;
        }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(vm.Text1Display):
                SetText(tbText1, vm.Text1Display);
                break;
            case nameof(vm.NameDisplay):
                SetText(tbName, vm.NameDisplay);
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
            case nameof(vm.IsNotStarted):
                if (vm.IsNotStarted)
                {
                    SetText(tbText1, "");
                    SetText(tbName, "");
                    SetText(tbText3, "正向计时器未开始");
                    SetText(tbTime, "");
                    SetText(tbText4, "");
                }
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
        (vm as IDisposable)?.Dispose();
    }
}


