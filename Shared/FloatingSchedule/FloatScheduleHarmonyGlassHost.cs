// 鸿蒙（HarmonyOS NEXT / OpenHarmony）上的"液态玻璃"直接使用官方「沉浸光感」系统材质
// （`@ohos.arkui.uiMaterial` 的 `ImmersiveMaterial`，API 26 / HarmonyOS 7 起），
// 与 macOS 26+ 直接使用 Apple Liquid Glass（见 FloatScheduleMacGlassHost）完全同构：
// 材质由系统合成器在合成时采样同帧背景并绘制（模糊 + 折射 + 边缘光 + 阴影），
// 卡片侧不再叠任何自绘玻璃层，也不再抓屏 —— 鸿蒙没有 GDI BitBlt / DXGI 桌面复制，抓屏折射那条管线在那里根本不存在。
//
// 【官方规格（developer.huawei.com：沉浸光感 / @ohos.arkui.uiMaterial / 开启沉浸光感）】
//   - 组件级入口是通用属性 `systemMaterial(new uiMaterial.ImmersiveMaterial({...}))`；
//   - 生效前提：targetSdkVersion ≥ 26.0.0，且应用级 metadata `ohos.arkui.UIMaterial.state = enable`
//     （default 时只有弹窗类组件默认带材质，enable 时标题栏 / 悬浮页签等也默认带，且材质优先级高于组件自身背景）；
//   - ImmersiveMaterial 参数：`style`（ULTRA_THIN / THIN / REGULAR）、`colorInvert`（自动反色，仅 THIN / ULTRA_THIN 生效）、
//     `interactive`（交互形变）、`applyShadow`（系统阴影）、`materialColor`（**必须带透明度**，纯色会把材质盖掉）；
//   - 材质自带模糊，官方明确禁止再叠 `backgroundBlurStyle` / `backgroundEffect`（我们也确实不叠）。
//
// 【为什么是"桥接"而不是 P/Invoke】`systemMaterial` 只存在于 ArkTS 声明式 UI 层，NDK（libace_ndk.z.so）
//   没有对应的 C 接口，.NET / Avalonia 进程无法直接调用。因此本类定义
//   <see cref="IFloatScheduleHarmonyGlassBridge"/>：由鸿蒙侧宿主（ArkTS 外壳 / OHOS 的 Avalonia 后端）注册实现，
//   把请求映射成 `systemMaterial`。没有桥接（Windows / macOS / 普通 Linux）时 <see cref="IsSupported"/> 为 false，
//   <see cref="TryAttach"/> 立即返回 false，调用方回退自绘折射管线，其它平台零行为变化。
//
// 共享层约束：只用 System / Avalonia（同一份源码编入主项目与浮窗子进程）。
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>一次"挂载 / 就地更新系统液态玻璃"的请求，字段与 `uiMaterial.ImmersiveMaterial` 一一对应。</summary>
public readonly struct FloatScheduleHarmonyGlassRequest
{
    /// <summary>ArkUI 组件（Image / Surface）所依附的原生窗口句柄；桥接侧据此找到承载视图。</summary>
    public IntPtr Surface { get; init; }

    /// <summary>圆角半径（DIP），对齐 `borderRadius`（官方要求材质渲染区域与可视区域一致）。</summary>
    public double CornerRadius { get; init; }

    /// <summary>材质色（0xAARRGGBB，**已按官方要求带透明度**，对应 `materialColor`）。</summary>
    public uint MaterialColorArgb { get; init; }

    /// <summary>材质档位：0 ULTRA_THIN / 1 THIN / 2 REGULAR（对应 `ImmersiveStyle`）。</summary>
    public int Style { get; init; }

    /// <summary>深浅色自适应反色（对应 `colorInvert`；仅 THIN / ULTRA_THIN 生效）。</summary>
    public bool ColorInvert { get; init; }

    /// <summary>交互形变（对应 `interactive`）：按压 / 点击时由系统给出光晕与形变。</summary>
    public bool Interactive { get; init; }

    /// <summary>系统阴影（对应 `applyShadow`）。</summary>
    public bool ApplyShadow { get; init; }
}

/// <summary>
/// 鸿蒙侧材质桥接：把 <see cref="FloatScheduleHarmonyGlassRequest"/> 映射到 ArkUI 的
/// `systemMaterial(new uiMaterial.ImmersiveMaterial(...))`。由鸿蒙宿主实现并注册。
/// </summary>
public interface IFloatScheduleHarmonyGlassBridge
{
    /// <summary>对应官方能力查询 `uiMaterial.isImmersiveMaterialSupported()`（低算力设备可能为 false）。</summary>
    bool IsImmersiveMaterialSupported();

    /// <summary>挂载或就地更新材质；返回 true 表示系统材质已接管该区域（调用方不再叠自绘玻璃层）。</summary>
    bool Attach(in FloatScheduleHarmonyGlassRequest request);

    /// <summary>移除系统材质（切到其它材质 / 窗口销毁时调用）。</summary>
    void Detach();
}

/// <summary>
/// 鸿蒙系统液态玻璃（官方「沉浸光感」系统材质）宿主。
/// 非鸿蒙 / 未注册桥接 / 设备不支持时 <see cref="IsSupported"/> 为 false，所有方法立即返回，不产生任何调用。
/// </summary>
public static class FloatScheduleHarmonyGlassHost
{
    /// <summary>官方「沉浸光感」起始版本（API 26.0.0 / HarmonyOS 7）。</summary>
    public const int MinApiLevel = 26;

    /// <summary>当前系统是否鸿蒙（HarmonyOS NEXT / OpenHarmony）。</summary>
    public static bool IsHarmonyOS { get; } = DetectHarmonyOS();

    /// <summary>系统 API 等级（读不到时为 0 = 未知）。</summary>
    public static int ApiLevel { get; } = ReadApiLevel();

    /// <summary>当前系统能否用官方「沉浸光感」材质绘制液态玻璃。</summary>
    public static bool IsSupported => _supported ??= DetectSupported();

    /// <summary>最近一次不可用 / 挂载失败的原因（诊断用）。</summary>
    public static string? LastError { get; private set; }

    static bool? _supported;
    static IFloatScheduleHarmonyGlassBridge? _bridge;
    static bool _bridgeProbed;
    static IntPtr _surface;

    /// <summary>注册鸿蒙侧桥接（鸿蒙宿主启动时调用；重复注册以后者为准）。</summary>
    public static void RegisterBridge(IFloatScheduleHarmonyGlassBridge? bridge)
    {
        _bridge = bridge;
        _bridgeProbed = bridge != null;
        _supported = null;   // 能力重新判定
        LastError = null;
    }

    static IFloatScheduleHarmonyGlassBridge? Bridge
    {
        get
        {
            if (_bridge != null) return _bridge;
            if (_bridgeProbed) return null;
            _bridgeProbed = true;
            _bridge = DiscoverBridge();
            return _bridge;
        }
    }

    // 桥接没显式注册时，扫"已加载程序集"里实现该接口的类型（鸿蒙侧宿主以插件依赖 / 后端程序集形式随包分发）。
    static IFloatScheduleHarmonyGlassBridge? DiscoverBridge()
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
            catch (Exception ex) { LastError = "GetTypes(" + asm.GetName().Name + "): " + ex.Message; continue; }
            foreach (var t in types)
            {
                if (t == null || t.IsAbstract || t.IsInterface) continue;
                if (!typeof(IFloatScheduleHarmonyGlassBridge).IsAssignableFrom(t)) continue;
                if (t.GetConstructor(Type.EmptyTypes) == null) continue;
                try
                {
                    if (Activator.CreateInstance(t) is IFloatScheduleHarmonyGlassBridge b) return b;
                }
                catch (Exception ex) { LastError = "CreateInstance(" + t.FullName + "): " + ex.Message; }
            }
        }
        return null;
    }

    static bool DetectSupported()
    {
        if (!IsHarmonyOS) return false;
        var bridge = Bridge;
        if (bridge == null)
        {
            LastError = "未注册鸿蒙材质桥接（IFloatScheduleHarmonyGlassBridge），无法调用 ArkUI 的 systemMaterial";
            return false;
        }
        if (ApiLevel > 0 && ApiLevel < MinApiLevel)
        {
            LastError = $"系统 API 等级 {ApiLevel} 低于沉浸光感起始版本 {MinApiLevel}";
            return false;
        }
        try
        {
            if (!bridge.IsImmersiveMaterialSupported())
            {
                LastError = "设备不支持沉浸光感（uiMaterial.isImmersiveMaterialSupported() = false）";
                return false;
            }
            return true;
        }
        catch (Exception ex) { LastError = "IsImmersiveMaterialSupported: " + ex.Message; return false; }
    }

    /// <summary>
    /// 【UI 线程】把悬浮窗卡片交给系统「沉浸光感」材质绘制。
    /// 返回 true 表示已挂上（调用方不再叠任何自绘玻璃层）；false 表示不可用，调用方回退自绘折射。
    /// </summary>
    public static bool TryAttach(Border card, double cornerRadius, uint tintArgb, double intensity, bool dark)
    {
        if (!IsSupported) return false;
        var bridge = _bridge;
        if (bridge == null) return false;
        var top = TopLevel.GetTopLevel(card);
        if (top == null) return false;
        var handle = top.TryGetPlatformHandle();
        if (handle == null || handle.Handle == IntPtr.Zero) return false;

        // 官方档位：UltraThin 最通透、Regular 最实；由"效果强度"映射。
        double it = Math.Clamp(intensity, 0, 1);
        int style = it < 0.34 ? 0 : it < 0.67 ? 1 : 2;
        // materialColor 必须带透明度（官方：纯色会把材质盖掉）；取向与 macOS 一致——极低 tint，靠折射而不是着色膜。
        double a = 0.08 + 0.14 * it;
        byte alpha = (byte)Math.Round(Math.Clamp(a, 0, 1) * 255);
        uint argb = ((uint)alpha << 24) | (tintArgb & 0x00FFFFFFu);

        var request = new FloatScheduleHarmonyGlassRequest
        {
            Surface = handle.Handle,
            CornerRadius = Math.Max(0, cornerRadius),
            MaterialColorArgb = argb,
            Style = style,
            // colorInvert 官方只在 THIN / ULTRA_THIN 生效：REGULAR 下为 false，避免"设了却不生效"的误解。
            ColorInvert = style != 2,
            Interactive = true,
            ApplyShadow = true,
        };
        try
        {
            if (!bridge.Attach(request)) { LastError = "桥接拒绝挂载系统材质"; return false; }
            _surface = handle.Handle;
            LastError = null;
            return true;
        }
        catch (Exception ex) { LastError = "Attach: " + ex.Message; return false; }
    }

    /// <summary>【UI 线程】移除系统材质并还原（切到其它材质 / 窗口销毁时调用）。幂等。</summary>
    public static void Detach()
    {
        if (!IsHarmonyOS || _surface == IntPtr.Zero) return;
        _surface = IntPtr.Zero;
        try { _bridge?.Detach(); }
        catch (Exception ex) { LastError = "Detach: " + ex.Message; }
    }

    // ===== 系统识别 =====

    static bool DetectHarmonyOS()
    {
        try
        {
            string desc = RuntimeInformation.OSDescription ?? string.Empty;
            if (desc.IndexOf("HarmonyOS", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (desc.IndexOf("OpenHarmony", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (desc.IndexOf("ohos", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        catch { /* 忽略 */ }
        if (!OperatingSystem.IsLinux()) return false;
        // ArkUI 引擎（libace_engine / libace_napi）与系统参数目录是鸿蒙必带、普通 Linux 与 Android 都没有。
        foreach (var p in new[]
                 {
                     "/system/lib64/libace_engine.z.so",
                     "/system/lib64/libace_napi.z.so",
                     "/system/lib/arm64/libace_engine.z.so",
                     "/system/etc/param/ohos.para",
                 })
        {
            try { if (File.Exists(p)) return true; } catch { /* 忽略 */ }
        }
        return false;
    }

    // 官方系统参数（init 参数库 libbegetutil.z.so）：hw_sc.build.os.apiversion 形如 "26"。
    static int ReadApiLevel()
    {
        if (!IsHarmonyOS) return 0;
        int v = ReadSysParamInt("hw_sc.build.os.apiversion");
        if (v > 0) return v;
        return ReadSysParamInt("const.product.os.apiversion");
    }

    static int ReadSysParamInt(string key)
    {
        try
        {
            var buf = new byte[64];
            int n = SysParam.GetParameter(key, "0", buf, (uint)buf.Length);
            if (n <= 0) return 0;
            string s = Encoding.UTF8.GetString(buf, 0, Math.Min(n, buf.Length)).TrimEnd('\0').Trim();
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
        }
        catch { return 0; }
    }

    // 只在鸿蒙上被调用（ReadApiLevel 已按 IsHarmonyOS 短路），其它平台不会触发加载。
    static class SysParam
    {
        [DllImport("libbegetutil.z.so", EntryPoint = "GetParameter")]
        internal static extern int GetParameter(string key, string def, byte[] value, uint len);
    }
}
