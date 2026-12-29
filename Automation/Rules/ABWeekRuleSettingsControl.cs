using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Styling;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Controls;

namespace AdvancedTimeIsland.Automation.Rules;

/// <summary>
/// 「AB 周」条件的设置界面，沿用宿主原「是否日出/日落」的 Tab 切换按钮样式。
/// </summary>
public class ABWeekRuleSettingsControl : RuleSettingsControlBase<ABWeekRuleSettings>
{
    private readonly TabStrip _tabStrip;
    private readonly AnimatedIconButton _aWeekButton;
    private readonly AnimatedIconButton _bWeekButton;

    public ABWeekRuleSettingsControl()
    {
        _aWeekButton = new AnimatedIconButton
        {
            Glyph = "\u0041", // A
            Text = "单周"
        };
        _aWeekButton.Classes.Add("display-role");

        _bWeekButton = new AnimatedIconButton
        {
            Glyph = "\u0042", // B
            Text = "双周"
        };
        _bWeekButton.Classes.Add("display-role");

        _tabStrip = new TabStrip
        {
            Margin = new Thickness(0, 0, 1, 0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        _tabStrip.Classes.Add("compact");
        _tabStrip.Classes.Add("toggle");
        _tabStrip.Items.Add(new TabStripItem { Content = _aWeekButton });
        _tabStrip.Items.Add(new TabStripItem { Content = _bWeekButton });
        _tabStrip.SelectionChanged += OnSelectionChanged;

        Content = _tabStrip;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (this.TryFindResource("TabStripStyle", out var theme) && theme is ControlTheme controlTheme)
        {
            _tabStrip.Theme = controlTheme;
        }

        _tabStrip.SelectedIndex = Settings.ExpectAWeek ? 0 : 1;
        UpdateExpansion();
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        Settings.ExpectAWeek = _tabStrip.SelectedIndex == 0;
        UpdateExpansion();
    }

    private void UpdateExpansion()
    {
        _aWeekButton.IsKeepingExpanded = _tabStrip.SelectedIndex == 0;
        _bWeekButton.IsKeepingExpanded = _tabStrip.SelectedIndex == 1;
    }
}