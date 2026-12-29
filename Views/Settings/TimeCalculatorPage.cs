using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using AdvancedTimeIsland.Helpers;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ClassIsland.Core.Controls;
using ClassIsland.Core.Helpers.UI;
using ClassIsland.Core.Models.UI;
// Toast 的 InfoBar 严重级别枚举：FA2 (net8) 叫 InfoBarSeverity，FA3 (net10) 改名 FAInfoBarSeverity
#if NET10_0_OR_GREATER
using FAInfoBarSeverity = FluentAvalonia.UI.Controls.FAInfoBarSeverity;
#else
using FAInfoBarSeverity = FluentAvalonia.UI.Controls.InfoBarSeverity;
#endif

namespace AdvancedTimeIsland.Views.Settings;

public class TimeCalculatorPage : UserControl
{
    private readonly PluginSettings? _pluginSettings;

    private TextBlock? _titleTextBlock;
    private TextBlock? _minuendTitleTextBlock;
    private TextBlock? _subtrahendTitleTextBlock;
    private TextBlock? _resultTitleTextBlock;

    private List<Border>? _sectionBorders;

    private NumericUpDown? _minuendYearTextBox;
    private ComboBox? _minuendMonthComboBox;
    private ComboBox? _minuendDayComboBox;
    private TimePicker? _minuendTimePicker;
    private Button? _minuendNowButton;

    private TabStrip? _subDirectionTabStrip;
    private AnimatedIconButton? _subForwardButton;
    private AnimatedIconButton? _subBackwardButton;
    private TextBox? _subtrahendTextBox;
    private TextBlock? _subtrahendHint;
    private Button? _calculateButton;

    private NumericUpDown? _resultYearTextBox;
    private ComboBox? _resultMonthComboBox;
    private ComboBox? _resultDayComboBox;
    private TimePicker? _resultTimePicker;
    private Button? _diffButton;

    private Button? _clearButton;

    public TimeCalculatorPage() : this(null)
    {
    }

    public TimeCalculatorPage(PluginSettings? pluginSettings)
    {
        _pluginSettings = pluginSettings;
        InitializeComponent();
        IntroAnimationHelper.EnableSmoothScroll(this);
    }

    private void InitializeComponent()
    {
        _sectionBorders = new List<Border>();

        var mainPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(16),
            Spacing = 12
        };

        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12
        };

        _titleTextBlock = new TextBlock
        {
            Text = "时间计算器",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeHelper.GetTextBrush(),
            VerticalAlignment = VerticalAlignment.Center
        };
        headerRow.Children.Add(_titleTextBlock);

        _clearButton = new Button
        {
            Content = "清空",
            Padding = new Thickness(16, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        _clearButton.Click += OnClearButtonClick;
        headerRow.Children.Add(_clearButton);

        mainPanel.Children.Add(headerRow);

        var cardPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 10
        };
        cardPanel.Children.Add(CreateMinuendRow());
        cardPanel.Children.Add(CreateSubtrahendRow());
        cardPanel.Children.Add(CreateResultRow());

        var card = new Border
        {
            Background = ThemeHelper.GetCardBackgroundBrush(),
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            Child = cardPanel,
            BorderBrush = new SolidColorBrush(Color.Parse("#BBBBBB")),
            BorderThickness = new Thickness(2)
        };
        _sectionBorders.Add(card);
        mainPanel.Children.Add(card);

        var scrollViewer = new ScrollViewer
        {
            Content = mainPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BringIntoViewOnFocusChange = false
        };

        Content = scrollViewer;
    }

    private TextBlock CreateRowTitle(string text)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = 16,
            Width = 76,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeHelper.GetTextBrush()
        };
    }

    private Control CreateMinuendRow()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };

        _minuendTitleTextBlock = CreateRowTitle("基准时间");
        row.Children.Add(_minuendTitleTextBlock);

        row.Children.Add(CreateDatePickerRow(out _minuendYearTextBox, out _minuendMonthComboBox, out _minuendDayComboBox));
        row.Children.Add(CreateTimePicker(out _minuendTimePicker));

        _minuendNowButton = new Button
        {
            Content = "选取当前时间",
            Padding = new Thickness(12, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        _minuendNowButton.Click += OnMinuendNowButtonClick;
        row.Children.Add(_minuendNowButton);

        return row;
    }

    private Control CreateSubtrahendRow()
    {
        var container = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 6
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };

        _subtrahendTitleTextBlock = CreateRowTitle("变化量");
        row.Children.Add(_subtrahendTitleTextBlock);

        _subForwardButton = new AnimatedIconButton
        {
            Glyph = "\uE131",
            Text = "往后"
        };
        _subForwardButton.Classes.Add("display-role");

        _subBackwardButton = new AnimatedIconButton
        {
            Glyph = "\uE109",
            Text = "往前"
        };
        _subBackwardButton.Classes.Add("display-role");

        _subDirectionTabStrip = new TabStrip
        {
            Margin = new Thickness(0, 0, 1, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _subDirectionTabStrip.Classes.Add("compact");
        _subDirectionTabStrip.Classes.Add("toggle");
        _subDirectionTabStrip.Items.Add(new TabStripItem { Content = _subForwardButton });
        _subDirectionTabStrip.Items.Add(new TabStripItem { Content = _subBackwardButton });
        _subDirectionTabStrip.SelectedIndex = 0;
        _subDirectionTabStrip.SelectionChanged += OnSubDirectionSelectionChanged;
        _subDirectionTabStrip.Loaded += OnSubDirectionTabStripLoaded;
        row.Children.Add(_subDirectionTabStrip);

        _subtrahendTextBox = new TextBox
        {
            MinWidth = 220,
            VerticalAlignment = VerticalAlignment.Center,
            Watermark = "例如：1d2h3m4s / 1年6个月"
        };
        row.Children.Add(_subtrahendTextBox);

        _calculateButton = new Button
        {
            Content = "是（计算）",
            Padding = new Thickness(12, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        _calculateButton.Click += OnCalculateButtonClick;
        row.Children.Add(_calculateButton);

        container.Children.Add(row);

        _subtrahendHint = new TextBlock
        {
            Text = "格式化规则：D总天数 H总小时 M总分钟 S总秒 X总毫秒 d天 h小时 m分钟 s秒 yy年 YY总年 mo月 MO总月\n支持中文输入：年 个月/月/mo 天 小时 分钟 秒 毫秒，例如 1年6个月、1年3月4天23小时55分钟12秒\n大写小写不共存，大写规则互斥，不能出现3YY6mo的现象",
            FontSize = 11,
            Foreground = ThemeHelper.GetGrayBrush(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(84, 0, 0, 0)
        };
        container.Children.Add(_subtrahendHint);

        return container;
    }

    private Control CreateResultRow()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };

        _resultTitleTextBlock = CreateRowTitle("结果");
        row.Children.Add(_resultTitleTextBlock);

        row.Children.Add(CreateDatePickerRow(out _resultYearTextBox, out _resultMonthComboBox, out _resultDayComboBox));
        row.Children.Add(CreateTimePicker(out _resultTimePicker));

        _diffButton = new Button
        {
            Content = "相差（计算）",
            Padding = new Thickness(12, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        _diffButton.Click += OnDiffButtonClick;
        row.Children.Add(_diffButton);

        return row;
    }

    private void OnSubDirectionTabStripLoaded(object? sender, RoutedEventArgs e)
    {
        if (this.TryFindResource("TabStripStyle", out var theme) && theme is ControlTheme controlTheme)
        {
            _subDirectionTabStrip!.Theme = controlTheme;
        }

        UpdateSubDirectionExpansion();
    }

    private void OnSubDirectionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateSubDirectionExpansion();
    }

    private void UpdateSubDirectionExpansion()
    {
        var isForward = _subDirectionTabStrip?.SelectedIndex == 0;
        if (_subForwardButton != null) _subForwardButton.IsKeepingExpanded = isForward;
        if (_subBackwardButton != null) _subBackwardButton.IsKeepingExpanded = !isForward;
    }

    private void OnClearButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_minuendYearTextBox != null) _minuendYearTextBox.Value = null;
        if (_minuendMonthComboBox != null) _minuendMonthComboBox.SelectedIndex = -1;
        if (_minuendDayComboBox != null) _minuendDayComboBox.SelectedIndex = -1;
        if (_minuendTimePicker != null) _minuendTimePicker.SelectedTime = null;

        if (_subDirectionTabStrip != null) _subDirectionTabStrip.SelectedIndex = 0;
        if (_subtrahendTextBox != null) _subtrahendTextBox.Text = "";

        if (_resultYearTextBox != null) _resultYearTextBox.Value = null;
        if (_resultMonthComboBox != null) _resultMonthComboBox.SelectedIndex = -1;
        if (_resultDayComboBox != null) _resultDayComboBox.SelectedIndex = -1;
        if (_resultTimePicker != null) _resultTimePicker.SelectedTime = null;
    }

    private void OnMinuendNowButtonClick(object? sender, RoutedEventArgs e)
    {
        var now = TimeBaseService.Instance?.GetCurrentTime() ?? DateTime.Now;
        SetDateTimeToControls(now, _minuendYearTextBox, _minuendMonthComboBox, _minuendDayComboBox, _minuendTimePicker);
    }

    private static void SetDateTimeToControls(DateTime dt, NumericUpDown? yearTextBox, ComboBox? monthComboBox, ComboBox? dayComboBox, TimePicker? timePicker)
    {
        if (yearTextBox != null) yearTextBox.Value = dt.Year;
        if (monthComboBox != null) monthComboBox.SelectedItem = $"{dt.Month}月";
        if (dayComboBox != null) dayComboBox.SelectedItem = $"{dt.Day}日";
        if (timePicker != null) timePicker.SelectedTime = new TimeSpan(dt.Hour, dt.Minute, dt.Second);
    }

    private static bool TryGetDateTimeFromControls(NumericUpDown? yearTextBox, ComboBox? monthComboBox, ComboBox? dayComboBox, TimePicker? timePicker, out DateTime result, out List<(Control? Control, string Reason)> invalidFields)
    {
        result = DateTime.MinValue;
        invalidFields = InvalidInputHighlighter.ValidateDateTimeInput(yearTextBox, monthComboBox, dayComboBox, timePicker);
        if (invalidFields.Count > 0)
            return false;

        if (!int.TryParse(monthComboBox!.SelectedItem?.ToString()?.Replace("月", ""), out var month) ||
            !int.TryParse(dayComboBox!.SelectedItem?.ToString()?.Replace("日", ""), out var day))
            return false;

        var time = timePicker!.SelectedTime!.Value;

        try
        {
            result = LunarHelper.CreateSafeDateTime((int)yearTextBox!.Value!.Value, month, day, time.Hours, time.Minutes, time.Seconds);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnCalculateButtonClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!TryGetDateTimeFromControls(_minuendYearTextBox, _minuendMonthComboBox, _minuendDayComboBox, _minuendTimePicker, out var minuend, out var invalidFields))
            {
                ShowInvalidInputToast("请输入有效的日期和时间", invalidFields);
                return;
            }

            var isForward = _subDirectionTabStrip?.SelectedIndex == 0;
            var formatStr = _subtrahendTextBox?.Text ?? "";

            var parsed = ParseTimeFormat(formatStr);

            DateTime result;
            if (isForward)
            {
                result = AddTimeWithGregorianReform(minuend, parsed.Years, parsed.Months, parsed.Milliseconds);
            }
            else
            {
                result = AddTimeWithGregorianReform(minuend, -parsed.Years, -parsed.Months, -parsed.Milliseconds);
            }

            SetDateTimeToControls(result, _resultYearTextBox, _resultMonthComboBox, _resultDayComboBox, _resultTimePicker);
        }
        catch (Exception ex)
        {
            ShowErrorToast($"计算失败: {ex.Message}");
        }
    }

    private void OnDiffButtonClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!TryGetDateTimeFromControls(_minuendYearTextBox, _minuendMonthComboBox, _minuendDayComboBox, _minuendTimePicker, out var minuend, out var invalidFields))
            {
                ShowInvalidInputToast("请输入有效的基准时间", invalidFields);
                return;
            }

            if (!TryGetDateTimeFromControls(_resultYearTextBox, _resultMonthComboBox, _resultDayComboBox, _resultTimePicker, out var result, out var resultInvalidFields))
            {
                ShowInvalidInputToast("请输入有效的结果日期和时间", resultInvalidFields);
                return;
            }

            var isForward = LunarHelper.Compare(result, minuend) >= 0;

            var formatStr = FormatTimeDiff(minuend, result);

            if (_subDirectionTabStrip != null)
                _subDirectionTabStrip.SelectedIndex = isForward ? 0 : 1;

            if (_subtrahendTextBox != null)
                _subtrahendTextBox.Text = formatStr;
        }
        catch (Exception ex)
        {
            ShowErrorToast($"计算失败: {ex.Message}");
        }
    }

    private struct ParsedTime
    {
        public int Years;
        public int Months;
        public BigInteger Milliseconds;
    }

    private static ParsedTime ParseTimeFormat(string input)
    {
        var result = new ParsedTime { Years = 0, Months = 0, Milliseconds = 0 };

        if (string.IsNullOrWhiteSpace(input))
            return result;

        input = input.Trim();

        BigInteger totalMilliseconds = 0;
        int years = 0;
        int months = 0;

        // 大写单位（总量，互斥，支持小数）
        var upperUnits = new (string Pattern, Func<decimal, BigInteger> Converter)[]
        {
            (@"(\d+(?:\.\d+)?)\s*YY(?![a-zA-Z])", v => (BigInteger)(v * 86400000 * 365)),
            (@"(\d+(?:\.\d+)?)\s*MO(?![a-zA-Z])", v => (BigInteger)(v * 86400000 * 30)),
            (@"(\d+(?:\.\d+)?)\s*D(?![a-zA-Z])", v => (BigInteger)(v * 86400000)),
            (@"(\d+(?:\.\d+)?)\s*H(?![a-zA-Z])", v => (BigInteger)(v * 3600000)),
            (@"(\d+(?:\.\d+)?)\s*M(?![a-zA-Z])", v => (BigInteger)(v * 60000)),
            (@"(\d+(?:\.\d+)?)\s*S(?![a-zA-Z])", v => (BigInteger)(v * 1000)),
            (@"(\d+(?:\.\d+)?)\s*X(?![a-zA-Z])", v => (BigInteger)v),
        };

        // 小写单位（整数）与中文单位（整数，按小写规则处理：
        // 年、月按日历加减，其余按固定时长累加；月份支持“月”“个月”“mo”）
        var lowerUnits = new (string Pattern, Action<BigInteger> Setter)[]
        {
            (@"(\d+)\s*yy(?![a-zA-Z])", v => years = (int)v),
            (@"(\d+)\s*mo(?![a-zA-Z])", v => months = (int)v),
            (@"(\d+)\s*d(?![a-zA-Z])", v => totalMilliseconds += v * 86400000),
            (@"(\d+)\s*h(?![a-zA-Z])", v => totalMilliseconds += v * 3600000),
            (@"(\d+)\s*m(?![a-zA-Z])", v => totalMilliseconds += v * 60000),
            (@"(\d+)\s*s(?![a-zA-Z])", v => totalMilliseconds += v * 1000),
            (@"(\d+)\s*x(?![a-zA-Z])", v => totalMilliseconds += v),
            (@"(\d+)\s*年", v => years = (int)v),
            (@"(\d+)\s*(?:个\s*)?月", v => months = (int)v),
            (@"(\d+)\s*天", v => totalMilliseconds += v * 86400000),
            (@"(\d+)\s*小时", v => totalMilliseconds += v * 3600000),
            (@"(\d+)\s*分钟", v => totalMilliseconds += v * 60000),
            (@"(\d+)\s*毫秒", v => totalMilliseconds += v),
            (@"(\d+)\s*秒", v => totalMilliseconds += v * 1000),
        };

        var upperUnitCount = 0;
        foreach (var (pattern, _) in upperUnits)
        {
            if (Regex.IsMatch(input, pattern))
                upperUnitCount++;
        }

        var hasLowerUnit = false;
        foreach (var (pattern, _) in lowerUnits)
        {
            if (Regex.IsMatch(input, pattern))
            {
                hasLowerUnit = true;
                break;
            }
        }

        if (upperUnitCount > 0 && hasLowerUnit)
        {
            throw new ArgumentException("大写和小写格式符不能同时使用");
        }

        if (upperUnitCount > 1)
        {
            throw new ArgumentException("大写格式符互斥，只能使用一个大写单位");
        }

        // 处理大写单位（支持小数）
        foreach (var (pattern, converter) in upperUnits)
        {
            var match = Regex.Match(input, pattern);
            if (match.Success)
            {
                if (decimal.TryParse(match.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
                {
                    totalMilliseconds += converter(value);
                }
            }
        }

        // 处理小写单位与中文单位（整数）
        foreach (var (pattern, setter) in lowerUnits)
        {
            var match = Regex.Match(input, pattern);
            if (match.Success)
            {
                if (BigInteger.TryParse(match.Groups[1].Value, out var value))
                {
                    setter(value);
                }
            }
        }

        result.Years = years;
        result.Months = months;
        result.Milliseconds = totalMilliseconds;

        return result;
    }

    private static string FormatTimeDiff(DateTime start, DateTime end)
    {
        var isForward = LunarHelper.Compare(end, start) >= 0;
        var earlier = isForward ? start : end;
        var later = isForward ? end : start;

        // 使用 BigInteger 精确计算时间差（毫秒）
        var diffMs = BigIntegerUnixTimeHelper.GetTimeDifference(earlier, later);
        
        // 转换为秒
        var totalSeconds = diffMs / 1000;
        var milliseconds = (int)(diffMs % 1000);
        
        var totalDays = totalSeconds / 86400;
        var remainingSeconds = totalSeconds % 86400;
        
        var hours = (int)(remainingSeconds / 3600);
        var minutes = (int)((remainingSeconds % 3600) / 60);
        var seconds = (int)(remainingSeconds % 60);

        var years = 0;
        var months = 0;
        var days = (int)totalDays;

        var tempDate = earlier;
        while (days >= 365)
        {
            var nextYear = LunarHelper.SolarAddYears(tempDate, 1);
            var daysInYear = (int)BigIntegerUnixTimeHelper.DaysBetween(tempDate, nextYear);
            if (days >= daysInYear)
            {
                days -= daysInYear;
                years++;
                tempDate = nextYear;
            }
            else
            {
                break;
            }
        }

        while (days >= 28)
        {
            var nextMonth = LunarHelper.SolarAddMonths(tempDate, 1);
            var daysInMonth = (int)BigIntegerUnixTimeHelper.DaysBetween(tempDate, nextMonth);
            if (days >= daysInMonth)
            {
                days -= daysInMonth;
                months++;
                tempDate = nextMonth;
            }
            else
            {
                break;
            }
        }

        var parts = new List<string>();

        if (years > 0) parts.Add($"{years}年");
        if (months > 0) parts.Add($"{months}个月");
        if (days > 0) parts.Add($"{days}天");
        if (hours > 0) parts.Add($"{hours}小时");
        if (minutes > 0) parts.Add($"{minutes}分钟");
        if (seconds > 0 || parts.Count == 0) parts.Add($"{seconds}秒");

        return string.Join("", parts);
    }

    // ===== 1582年历法改革相关方法已注释掉 =====
    // lunar-csharp 的 Solar 类已处理1582年历法改革（消失的10天），无需手动处理
    public static DateTime AdjustForGregorianReform(DateTime date)
    {
        // if (date.Year == 1582 && date.Month == 10 && date.Day >= 5 && date.Day <= 14)
        // {
        //     return new DateTime(1582, 10, 15, date.Hour, date.Minute, date.Second, date.Millisecond);
        // }
        return date;
    }

    private static DateTime AddTimeWithGregorianReform(DateTime baseDate, int years, int months, BigInteger milliseconds)
    {
        var result = baseDate;

        if (years != 0)
        {
            result = LunarHelper.SolarAddYears(result, years);
        }

        if (months != 0)
        {
            result = LunarHelper.SolarAddMonths(result, months);
        }

        if (milliseconds != 0)
        {
            result = BigIntegerUnixTimeHelper.AddMilliseconds(result, milliseconds);
        }

        return result;
    }

    // 1582年跳过方法已注释掉 - lunar-csharp 已处理
    // private static DateTime SkipGregorianGapForward(DateTime date) { ... }
    // private static DateTime SkipGregorianGapBackward(DateTime date) { ... }

    private static TimeSpan CalculateDifferenceWithGregorianReform(DateTime start, DateTime end)
    {
        // 1582年修正已注释掉 - lunar-csharp 已处理
        // start = AdjustForGregorianReform(start);
        // end = AdjustForGregorianReform(end);

        var earlier = start < end ? start : end;
        var later = start < end ? end : start;

        // 直接计算时间差，无需跳过1582年10月5-14日
        return later - earlier;
    }

    private void ShowErrorToast(string message)
    {
        this.ShowToast(new ToastMessage(message)
        {
            Title = "错误",
            Severity = FAInfoBarSeverity.Error,
            AutoClose = true
        });
    }

    /// <summary>
    /// 输入不合法时提示并把所有出错的控件标红 1.2 秒，指出具体错在哪里。
    /// </summary>
    private void ShowInvalidInputToast(string message, List<(Control? Control, string Reason)> invalidFields)
    {
        if (invalidFields.Count == 0)
        {
            ShowErrorToast(message);
            return;
        }

        ShowErrorToast($"{message}（{string.Join("；", invalidFields.ConvertAll(field => field.Reason))}）");

        foreach (var field in invalidFields)
        {
            InvalidInputHighlighter.Flash(field.Control);
        }
    }

    private StackPanel CreateDatePickerRow(out NumericUpDown yearTextBox, out ComboBox monthComboBox, out ComboBox dayComboBox)
    {
        var datePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        var ytb = new NumericUpDown
        {
            Width = 120,
            CornerRadius = new CornerRadius(4),
            Minimum = 1,
            Maximum = 9999,
            Increment = 1,
            Value = DateTime.Now.Year,
            VerticalAlignment = VerticalAlignment.Center
        };
        yearTextBox = ytb;
        FluentAvaloniaCompatibilityHelper.AddLostFocusHandler(ytb, OnYearTextBoxLostFocus);

        var mcb = new ComboBox
        {
            Width = 72,
            CornerRadius = new CornerRadius(4),
            SelectedIndex = -1,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 1; i <= 12; i++)
        {
            mcb.Items.Add($"{i}月");
        }
        monthComboBox = mcb;

        var dcb = new ComboBox
        {
            Width = 72,
            CornerRadius = new CornerRadius(4),
            SelectedIndex = -1,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 1; i <= 31; i++)
        {
            dcb.Items.Add($"{i}日");
        }
        dayComboBox = dcb;

        FluentAvaloniaCompatibilityHelper.AddLostFocusHandler(ytb, (s, e) => UpdateDayComboBox(ytb, mcb, dcb));
        mcb.SelectionChanged += (s, e) => UpdateDayComboBox(ytb, mcb, dcb);

        datePanel.Children.Add(ytb);
        datePanel.Children.Add(mcb);
        datePanel.Children.Add(dcb);

        return datePanel;
    }

    private static TimePicker CreateTimePicker(out TimePicker timePicker)
    {
        timePicker = new TimePicker
        {
            Width = 250,
            ClockIdentifier = "24HourClock",
            UseSeconds = true,
            VerticalAlignment = VerticalAlignment.Center
        };

        return timePicker;
    }

    private void OnYearTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is NumericUpDown numericUpDown)
        {
            if (numericUpDown.Value != null)
            {
                var year = (int)Math.Round(numericUpDown.Value.Value);
                if (year < 1) year = 1;
                if (year > 9999) year = 9999;
                numericUpDown.Value = year;
            }
        }
    }

    private void UpdateDayComboBox(NumericUpDown yearTextBox, ComboBox monthComboBox, ComboBox dayComboBox)
    {
        if (yearTextBox.Value == null)
            return;
        var year = (int)yearTextBox.Value.Value;
        if (monthComboBox.SelectedItem == null)
            return;
        if (!int.TryParse(monthComboBox.SelectedItem.ToString()?.Replace("月", ""), out var month))
            return;

        var selectedDayText = dayComboBox.SelectedItem?.ToString();
        int? selectedDay = null;
        if (selectedDayText != null && int.TryParse(selectedDayText.Replace("日", ""), out var d))
            selectedDay = d;

        dayComboBox.Items.Clear();

        if (year == 1582 && month == 10)
        {
            for (int i = 1; i <= 4; i++)
            {
                dayComboBox.Items.Add($"{i}日");
            }
            for (int i = 15; i <= 31; i++)
            {
                dayComboBox.Items.Add($"{i}日");
            }
        }
        else
        {
            var daysInMonth = Lunar.Util.SolarUtil.GetDaysOfMonth(year, month);
            for (int i = 1; i <= daysInMonth; i++)
            {
                dayComboBox.Items.Add($"{i}日");
            }
        }

        if (selectedDay.HasValue)
        {
            var daysInMonth = Lunar.Util.SolarUtil.GetDaysOfMonth(year, month);
            var safeDay = Math.Min(selectedDay.Value, daysInMonth);
            if (year == 1582 && month == 10)
            {
                if (safeDay >= 5 && safeDay <= 14)
                    safeDay = 4;
            }
            dayComboBox.SelectedItem = $"{safeDay}日";
        }
        else
        {
            dayComboBox.SelectedIndex = -1;
        }
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged += OnThemeVariantChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged -= OnThemeVariantChanged;
        }
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        UpdateThemeColors();
    }

    private void UpdateThemeColors()
    {
        if (_titleTextBlock != null)
            _titleTextBlock.Foreground = ThemeHelper.GetTextBrush();

        if (_minuendTitleTextBlock != null)
            _minuendTitleTextBlock.Foreground = ThemeHelper.GetTextBrush();

        if (_subtrahendTitleTextBlock != null)
            _subtrahendTitleTextBlock.Foreground = ThemeHelper.GetTextBrush();

        if (_resultTitleTextBlock != null)
            _resultTitleTextBlock.Foreground = ThemeHelper.GetTextBrush();

        if (_subtrahendHint != null)
            _subtrahendHint.Foreground = ThemeHelper.GetGrayBrush();

        if (_sectionBorders != null)
        {
            foreach (var border in _sectionBorders)
            {
                border.Background = ThemeHelper.GetCardBackgroundBrush();
            }
        }
    }
}



