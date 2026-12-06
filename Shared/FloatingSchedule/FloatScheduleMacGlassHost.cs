// macOS 26+ 的"液态玻璃"直接使用 Apple 官方 Liquid Glass（AppKit `NSGlassEffectView`，macOS 26.0+），
// 不再复用 Windows 那套"GDI 抓屏 → SDF 折射 → 位图作背景"的自绘管线。
//
// 【为什么】Windows 上必须自绘，是因为公有 API 无法让应用侧对"窗口背后的像素"做形变（见《液态玻璃零延迟实现研究报告》）；
//   macOS 26 起系统把这件事收进了 WindowServer：NSGlassEffectView 由系统在合成时采样同帧背景，
//   天然 0 帧、自带镜面高光与边缘折射。自己再抓一遍屏只会更差（macOS 没有 GDI BitBlt，还会多一层延迟）。
//
// 【官方用法（WWDC25-310 / NSGlassEffectView 文档）】
//   - 内容必须放进 `glass.contentView`，官方明确"不要把 NSGlassEffectView 作为兄弟视图放在内容后面"；
//   - 可调项只有 `cornerRadius` / `tintColor` / `style` / `effectIsInteractive`（折射强度等不对外开放）。
//   本项目悬浮窗的卡片 Border 就是窗口内容（`Window.Content = _containerBorder`，Margin=0），
//   因此玻璃直接铺满整个 contentView，再把 Avalonia 原 contentView 挂进 `glass.contentView` 即可，
//   无需自己做矩形换算 / 坐标翻转。
//
// 【实现要点】
//   1. 检测：先读 `NSProcessInfo.operatingSystemVersionString`（真实产品版本，如 "Version 26.0"），
//      再回退 `OperatingSystem.IsMacOSVersionAtLeast(26)` 与 Darwin 主版本 —— .NET 的 macOS 版本号
//      在 Darwin↔macOS 映射上随版本变化，单一口径不可靠（详见 大肥鱼的小本本.md）。
//   2. 挂载：window.contentView 换成玻璃视图，Avalonia 原视图塞进 glass.contentView（官方路径）。
//   3. 任何一步失败都返回 false，调用方回退原有自绘近似路径（macOS 26 以下 / 类不存在 / 拿不到窗口句柄）。
//
// 共享层约束：只用 System / Avalonia（同一份源码编入主项目与浮窗子进程）。
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// macOS 26+ 系统液态玻璃（Apple 官方 Liquid Glass）宿主。
/// 非 macOS / macOS 26 以下 / 系统无 <c>NSGlassEffectView</c> 时 <see cref="IsSupported"/> 为 false，
/// 所有方法立即返回，不产生任何互操作调用（Windows 上零行为变化）。
/// </summary>
public static class FloatScheduleMacGlassHost
{
    static readonly bool _isMac = OperatingSystem.IsMacOS();

    /// <summary>当前系统能否用 Apple 官方 API 绘制液态玻璃（macOS 26+ 且存在 NSGlassEffectView）。</summary>
    public static bool IsSupported { get; } = DetectSupported();

    static bool DetectSupported()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (!IsMacOs26OrNewer()) return false;
        return MacGlass.ClassExists("NSGlassEffectView");
    }

    // 真实 macOS 产品版本（26 起 Apple 改用年份编号，与 Darwin 主版本不再有固定的 -9 关系）。
    [SupportedOSPlatform("macos")]
    static bool IsMacOs26OrNewer()
    {
        string? v = MacGlass.OperatingSystemVersionString();
        if (!string.IsNullOrEmpty(v) && TryParseVersionMajor(v, out int major))
            return major >= 26;
        // 兜底：.NET 自己的判定（.NET 未及时更新 Darwin→macOS 映射时可能为 false，故只作兜底）
        return OperatingSystem.IsMacOSVersionAtLeast(26) || Environment.OSVersion.Version.Major >= 25;
    }

    // "Version 26.0.1 (Build 25A123)" → 26
    static bool TryParseVersionMajor(string s, out int major)
    {
        major = 0;
        int i = s.IndexOf("Version", StringComparison.OrdinalIgnoreCase);
        i = i >= 0 ? i + "Version".Length : 0;
        int start = -1;
        for (; i < s.Length; i++)
        {
            if (char.IsDigit(s[i])) { start = i; break; }
            if (s[i] != ' ') return false;
        }
        if (start < 0) return false;
        int end = start;
        while (end < s.Length && char.IsDigit(s[end])) end++;
        return int.TryParse(s.AsSpan(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out major);
    }

    /// <summary>
    /// 【UI 线程】macOS 上所有材质共用的窗口外观修正：窗口本身透明 + 内容容器按圆角裁剪。
    /// 不能只依赖 <c>Window.TransparencyLevelHint</c>：Avalonia.Native 在 <c>SystemDecorations=None</c>
    /// 或切换材质/透明级别时会把 NSWindow 背景色写回不透明系统色，窗口级模糊（AcrylicBlur →
    /// NSVisualEffectView）又按窗口矩形直角铺满 —— 两者叠加的表现就是"既没有圆角也没有半透明"
    /// （Windows 有 DWM 背板圆角兜底，所以看不出来）。幂等，可反复调用。
    /// </summary>
    public static void ApplyWindowChrome(IntPtr nsWindow, double cornerRadius)
    {
        if (!_isMac || nsWindow == IntPtr.Zero) return;
        MacGlass.MakeWindowTransparent(nsWindow);
        MacGlass.MakeViewTransparent(MacGlass.Send(nsWindow, MacGlass.Sel.contentView));
        MacGlass.ApplyContentCornerRadius(nsWindow, cornerRadius);
    }

    /// <summary>
    /// 【UI 线程】把悬浮窗交给系统液态玻璃绘制。
    /// 返回 true 表示已挂上（调用方不再叠任何自绘玻璃层）；false 表示不可用，调用方回退自绘近似。
    /// </summary>
    public static bool TryAttach(Border card, double cornerRadius, uint tintArgb, double intensity)
    {
        if (!IsSupported || !OperatingSystem.IsMacOS()) return false;
        var top = TopLevel.GetTopLevel(card);
        if (top == null) return false;
        var handle = top.TryGetPlatformHandle();
        if (handle == null || handle.Handle == IntPtr.Zero) return false;
        // Avalonia DIP 在 macOS 上与 AppKit point 1:1，可直接作为 NSView 尺寸
        double w = Math.Max(1, top.ClientSize.Width), h = Math.Max(1, top.ClientSize.Height);
        return Attach(handle.Handle, w, h, Math.Max(0, cornerRadius), tintArgb, intensity);
    }

    // 【UI 线程】挂载或就地更新。
    [SupportedOSPlatform("macos")]
    static bool Attach(IntPtr nsWindow, double w, double h, double corner, uint tintArgb, double intensity)
    {
        try
        {
            if (_glass != IntPtr.Zero && _window == nsWindow && IsStillAttached())
            {
                ApplyAppearance(_glass, corner, tintArgb, intensity);
                return true;
            }

            Detach();
            IntPtr avView = MacGlass.Send(nsWindow, MacGlass.Sel.contentView);
            if (avView == IntPtr.Zero) return false;
            IntPtr glass = MacGlass.NewGlassEffectView(w, h);
            if (glass == IntPtr.Zero) return false;

            // 官方路径：window.contentView = 玻璃视图，原 Avalonia 视图塞进 glass.contentView。
            MacGlass.SendVoid(nsWindow, MacGlass.Sel.setContentView, glass);
            MacGlass.SetAutoresizeToFill(glass);
            MacGlass.SendVoid(glass, MacGlass.Sel.setContentView, avView);
            MacGlass.SetAutoresizeToFill(avView);
            MacGlass.MakeWindowTransparent(nsWindow);

            ApplyAppearance(glass, corner, tintArgb, intensity);
            _window = nsWindow;
            _glass = glass;
            _avView = avView;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 互操作不可用：当作不支持，回退自绘
            return false;
        }
    }

    static void ApplyAppearance(IntPtr glass, double corner, uint tintArgb, double intensity)
    {
        MacGlass.SendVoidDouble(glass, MacGlass.Sel.setCornerRadius, corner);
        double it = Math.Clamp(intensity, 0, 1);
        double a = 0.04 + 0.12 * it;   // 极低 tint：Apple 取向是"透镜"而不是"着色膜"
        double r = ((tintArgb >> 16) & 0xFF) / 255.0;
        double g = ((tintArgb >> 8) & 0xFF) / 255.0;
        double b = (tintArgb & 0xFF) / 255.0;
        IntPtr color = MacGlass.NewSrgbColor(r, g, b, a);
        if (color != IntPtr.Zero) MacGlass.SendVoid(glass, MacGlass.Sel.setTintColor, color);
    }

    /// <summary>【UI 线程】移除系统玻璃并还原窗口 contentView（切到其它材质 / 窗口销毁时调用）。</summary>
    public static void Detach()
    {
        if (!_isMac || _glass == IntPtr.Zero) return;
        try
        {
            IntPtr glass = _glass, avView = _avView, window = _window;
            _glass = IntPtr.Zero; _avView = IntPtr.Zero; _window = IntPtr.Zero;
            if (window == IntPtr.Zero) return;
            if (MacGlass.Send(window, MacGlass.Sel.contentView) == glass)
            {
                if (avView != IntPtr.Zero) MacGlass.SendVoid(window, MacGlass.Sel.setContentView, avView);
                else MacGlass.SendVoid0(glass, MacGlass.Sel.removeFromSuperview);
            }
            else
            {
                MacGlass.SendVoid0(glass, MacGlass.Sel.removeFromSuperview);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    // 玻璃仍是窗口的 contentView（Avalonia 重建 contentView 后这里会变 false → 下次 Apply 重新挂载）
    static bool IsStillAttached()
        => MacGlass.Send(_window, MacGlass.Sel.contentView) == _glass;

    static IntPtr _window;    // NSWindow*
    static IntPtr _glass;     // NSGlassEffectView*
    static IntPtr _avView;    // Avalonia 原 contentView

    // ===== Objective-C 运行时互操作（仅在 macOS 上被调用）=====
    // 懒初始化：选择器放在嵌套静态类里，只有真正进入 macOS 分支才会触发 static ctor。
    static class MacGlass
    {
        const string LibObjC = "/usr/lib/libobjc.A.dylib";

        [StructLayout(LayoutKind.Sequential)]
        internal struct CGRect
        {
            public double X, Y, Width, Height;
            public CGRect(double x, double y, double w, double h) { X = x; Y = y; Width = w; Height = h; }
        }

        [DllImport(LibObjC)] static extern IntPtr objc_getClass(string name);
        [DllImport(LibObjC)] static extern IntPtr sel_registerName(string name);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr receiver, IntPtr sel);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern IntPtr SendPtrRect(IntPtr receiver, IntPtr sel, CGRect rect);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send4Doubles(IntPtr receiver, IntPtr sel, double a, double b, double c, double d);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern void SendVoid(IntPtr receiver, IntPtr sel, IntPtr arg);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern void SendVoid0(IntPtr receiver, IntPtr sel);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern void SendVoidDouble(IntPtr receiver, IntPtr sel, double v);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern void SendVoidNUInt(IntPtr receiver, IntPtr sel, nuint v);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern void SendVoidByte(IntPtr receiver, IntPtr sel, byte v);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern nuint SendNUInt(IntPtr receiver, IntPtr sel);
        [DllImport(LibObjC, EntryPoint = "objc_msgSend")] internal static extern IntPtr SendPtrNUInt(IntPtr receiver, IntPtr sel, nuint index);

        internal static class Sel
        {
            internal static readonly IntPtr alloc = sel_registerName("alloc");
            internal static readonly IntPtr initWithFrame = sel_registerName("initWithFrame:");
            internal static readonly IntPtr contentView = sel_registerName("contentView");
            internal static readonly IntPtr setContentView = sel_registerName("setContentView:");
            internal static readonly IntPtr removeFromSuperview = sel_registerName("removeFromSuperview");
            internal static readonly IntPtr setAutoresizingMask = sel_registerName("setAutoresizingMask:");
            internal static readonly IntPtr setCornerRadius = sel_registerName("setCornerRadius:");
            internal static readonly IntPtr setTintColor = sel_registerName("setTintColor:");
            internal static readonly IntPtr setOpaque = sel_registerName("setOpaque:");
            internal static readonly IntPtr setBackgroundColor = sel_registerName("setBackgroundColor:");
            internal static readonly IntPtr setWantsLayer = sel_registerName("setWantsLayer:");
            internal static readonly IntPtr layer = sel_registerName("layer");
            internal static readonly IntPtr setMasksToBounds = sel_registerName("setMasksToBounds:");
            internal static readonly IntPtr subviews = sel_registerName("subviews");
            internal static readonly IntPtr count = sel_registerName("count");
            internal static readonly IntPtr objectAtIndex = sel_registerName("objectAtIndex:");
            internal static readonly IntPtr clearColor = sel_registerName("clearColor");
            internal static readonly IntPtr colorWithSRGBRed = sel_registerName("colorWithSRGBRed:green:blue:alpha:");
            internal static readonly IntPtr processInfo = sel_registerName("processInfo");
            internal static readonly IntPtr operatingSystemVersionString = sel_registerName("operatingSystemVersionString");
            internal static readonly IntPtr UTF8String = sel_registerName("UTF8String");
        }

        internal static bool ClassExists(string name) => objc_getClass(name) != IntPtr.Zero;

        internal static string? OperatingSystemVersionString()
        {
            IntPtr cls = objc_getClass("NSProcessInfo");
            if (cls == IntPtr.Zero) return null;
            IntPtr info = Send(cls, Sel.processInfo);
            if (info == IntPtr.Zero) return null;
            IntPtr str = Send(info, Sel.operatingSystemVersionString);
            if (str == IntPtr.Zero) return null;
            IntPtr utf8 = Send(str, Sel.UTF8String);
            return utf8 == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8);
        }

        // 作为 window.contentView 后会被窗口自动拉伸到内容区大小（initWithFrame 仍要求合法尺寸）
        internal static IntPtr NewGlassEffectView(double w, double h)
        {
            IntPtr cls = objc_getClass("NSGlassEffectView");
            if (cls == IntPtr.Zero) return IntPtr.Zero;
            IntPtr obj = Send(cls, Sel.alloc);
            if (obj == IntPtr.Zero) return IntPtr.Zero;
            return SendPtrRect(obj, Sel.initWithFrame, new CGRect(0, 0, Math.Max(1, w), Math.Max(1, h)));
        }

        internal static IntPtr NewSrgbColor(double r, double g, double b, double a)
        {
            IntPtr cls = objc_getClass("NSColor");
            if (cls == IntPtr.Zero) return IntPtr.Zero;
            return Send4Doubles(cls, Sel.colorWithSRGBRed, r, g, b, a);
        }

        // NSViewWidthSizable(2) | NSViewHeightSizable(16)：跟随父视图尺寸
        internal static void SetAutoresizeToFill(IntPtr view) => SendVoidNUInt(view, Sel.setAutoresizingMask, 18);

        internal static void MakeWindowTransparent(IntPtr nsWindow)
        {
            SendVoidByte(nsWindow, Sel.setOpaque, 0);
            IntPtr colorCls = objc_getClass("NSColor");
            if (colorCls == IntPtr.Zero) return;
            IntPtr clear = Send(colorCls, Sel.clearColor);
            if (clear != IntPtr.Zero) SendVoid(nsWindow, Sel.setBackgroundColor, clear);
        }

        // 窗口内容容器（AutoFitContentView，切换窗口装饰/透明级别后可能被 Avalonia 换掉）裁成圆角：
        // 窗口级模糊（AcrylicBlur → NSVisualEffectView）是按窗口矩形直角铺满的，不裁剪就永远看不到卡片圆角。
        internal static void ApplyContentCornerRadius(IntPtr nsWindow, double radius)
        {
            IntPtr view = Send(nsWindow, Sel.contentView);
            if (view == IntPtr.Zero) return;
            SendVoidByte(view, Sel.setWantsLayer, 1);
            IntPtr layer = Send(view, Sel.layer);
            if (layer == IntPtr.Zero) return;
            SendVoidDouble(layer, Sel.setCornerRadius, Math.Max(0, radius));
            SendVoidByte(layer, Sel.setMasksToBounds, 1);
        }

        // NSView / CALayer 默认 opaque=YES：合成器会忽略卡片背景那 50% 的 alpha，
        // 把它与黑底混成"不透明的深色"——表现就是"有圆角但完全没有半透明"。
        // 内容容器与它的子视图（Avalonia 的渲染视图 / Metal 层）都要显式放开 alpha 合成。
        internal static void MakeViewTransparent(IntPtr view)
        {
            if (view == IntPtr.Zero) return;
            SendVoidByte(view, Sel.setOpaque, 0);
            SendVoidByte(view, Sel.setWantsLayer, 1);
            IntPtr layer = Send(view, Sel.layer);
            if (layer != IntPtr.Zero) SendVoidByte(layer, Sel.setOpaque, 0);

            IntPtr kids = Send(view, Sel.subviews);
            if (kids == IntPtr.Zero) return;
            nuint n = SendNUInt(kids, Sel.count);
            for (nuint i = 0; i < n; i++)
            {
                IntPtr kid = SendPtrNUInt(kids, Sel.objectAtIndex, i);
                if (kid == IntPtr.Zero) continue;
                SendVoidByte(kid, Sel.setOpaque, 0);
                SendVoidByte(kid, Sel.setWantsLayer, 1);
                IntPtr kidLayer = Send(kid, Sel.layer);
                if (kidLayer != IntPtr.Zero) SendVoidByte(kidLayer, Sel.setOpaque, 0);
            }
        }
    }
}
