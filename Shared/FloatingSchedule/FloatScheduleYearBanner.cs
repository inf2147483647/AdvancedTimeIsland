// 悬浮窗主体上方的「2 0 2 7」装饰文本（共享层：进程内悬浮窗与独立子进程窗口同源构建）。
// 约束：本目录文件只允许 using System / Avalonia（不引用 ClassIsland.* / 插件内部类型）。
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 悬浮窗顶部「2 0 2 7」装饰文本：黄橙渐变、60px、加粗、Sylfaen 字体。
/// 字体回退链：Sylfaen（系统字体）→ HarmonyOS Sans SC（宿主内嵌字体包，仅进程内可解析）→ 系统已装的
/// HarmonyOS Sans SC → 系统默认字体（Avalonia 对逗号分隔的 FontFamily 按顺序取第一个可用字体族）。
/// </summary>
public static class FloatScheduleYearBanner
{
    public const string Text = "2 0 2 7";
    public const double FontSizePx = 60;
    /// <summary>装饰文本相对布局位置下移的像素数（只做视觉偏移，不影响窗口尺寸/卡片布局）。</summary>
    public const double DownOffsetPx = 18;

    /// <summary>进程内：宿主 ClassIsland 程序集已加载 → 可使用宿主内嵌字体包 avares 资源。</summary>
    private const string FamilyWithHostPack =
        "Sylfaen, avares://ClassIsland/Assets/Fonts/#HarmonyOS Sans SC, HarmonyOS Sans SC";

    /// <summary>独立子进程：宿主程序集未加载，avares 无法解析 → 仅按名称回退。</summary>
    private const string FamilyWithoutHostPack = "Sylfaen, HarmonyOS Sans SC";

    /// <summary>解析字体回退链（进程内带宿主内嵌字体包，独立子进程按名称回退）。烟花「2027」粒子造型共用。</summary>
    public static string ResolveFontFamilySource() => IsHostAssemblyLoaded() ? FamilyWithHostPack : FamilyWithoutHostPack;

    public static TextBlock Create()
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0xFF, 0xE9, 0x4A), 0.0),   // 亮黄
                new GradientStop(Color.FromRgb(0xFF, 0xB3, 0x1A), 0.5),   // 金黄
                new GradientStop(Color.FromRgb(0xFF, 0x7A, 0x00), 1.0),   // 橙
            }
        };

        FontFamily family;
        try
        {
            family = new FontFamily(ResolveFontFamilySource());
        }
        catch
        {
            family = FontFamily.Default;
        }

        return new TextBlock
        {
            Text = Text,
            FontSize = FontSizePx,
            FontWeight = FontWeight.Bold,
            FontFamily = family,
            Foreground = gradient,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
            // 文本整体下移 18px（仅视觉偏移，不改变窗口尺寸与卡片位置；命中测试随变换移动）
            RenderTransform = new TranslateTransform(0, DownOffsetPx),
        };
    }

    /// <summary>宿主 ClassIsland 程序集是否已加载（进程内渲染为 true，独立子进程为 false）。</summary>
    private static bool IsHostAssemblyLoaded()
    {
        try
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "ClassIsland", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }
}