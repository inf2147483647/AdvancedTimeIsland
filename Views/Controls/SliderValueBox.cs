using System;
using System.Globalization;
using AdvancedTimeIsland.Helpers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AdvancedTimeIsland.Views.Controls;

/// <summary>
/// 滑块右侧的数值编辑框：用 TextBox 直接键入数值，做比拖动更精细的调控。
/// 滑块变动同步到文本框；键入范围内的合法数值即时回写滑块并回调 set；
/// 失焦 / 回车时按步长取整、越界截断并规范化显示。两向同步用标志位隔断回环。
/// </summary>
public static class SliderValueBox
{
    /// <summary>创建数值编辑框（初始文本按步长小数位格式化）。</summary>
    public static TextBox Create(double min, double max, double value, double step, double width = 72) => new()
    {
        Text = Format(Math.Clamp(value, min, max), DecimalsForStep(step)),
        Width = width,
        Padding = new Thickness(6, 3),
        TextAlignment = TextAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
    };

    /// <summary>把编辑框与滑块双向绑定；设置写回统一走 <paramref name="set"/>。</summary>
    public static void Bind(Slider slider, TextBox box, double step, Action<double> set)
    {
        var decimals = DecimalsForStep(step);
        var min = slider.Minimum;
        var max = slider.Maximum;
        var current = Math.Round(Math.Clamp(slider.Value, min, max), decimals);
        var syncing = false;

        void Apply(double raw, bool fromSlider)
        {
            if (syncing)
            {
                return;
            }

            var value = Math.Round(Math.Clamp(raw, min, max), decimals);
            syncing = true;
            try
            {
                if (fromSlider)
                {
                    // 滑块 → 文本框
                    box.Text = Format(value, decimals);
                }
                else
                {
                    // 文本框 → 滑块；不回写文本，免得打断用户正在输入的内容
                    slider.Value = value;
                }

                current = value;
            }
            finally
            {
                syncing = false;
            }

            set(value);
        }

        // 失焦 / 回车：把越界值截断、按步长取整，并用规范化的文本覆盖输入
        void Normalize()
        {
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                Apply(parsed, false);
            }

            syncing = true;
            box.Text = Format(current, decimals);
            syncing = false;
        }

        box.Text = Format(current, decimals);

        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty)
            {
                Apply(slider.Value, true);
            }
        };

        box.TextChanged += (_, _) =>
        {
            if (syncing)
            {
                return;
            }

            // 输入过程中只接受范围内的合法值：否则"0.85"打到"0"时会被截成下限，数值来回跳
            if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return;
            }

            if (parsed < min || parsed > max)
            {
                return;
            }

            Apply(parsed, false);
        };

        FluentAvaloniaCompatibilityHelper.AddLostFocusHandler(box, (_, _) => Normalize());
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Normalize();
            }
        };
    }

    /// <summary>按步长决定显示小数位：整数步长不显示小数。</summary>
    public static int DecimalsForStep(double step) => step >= 1 ? 0 : step >= 0.1 ? 1 : step >= 0.01 ? 2 : 3;

    private static string Format(double value, int decimals) =>
        value.ToString(decimals > 0 ? "0." + new string('0', decimals) : "0", CultureInfo.InvariantCulture);
}
