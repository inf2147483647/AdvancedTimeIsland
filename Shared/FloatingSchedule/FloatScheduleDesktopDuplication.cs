// DXGI 桌面复制（Desktop Duplication）采集 —— 悬浮窗玻璃折射的抓屏后端。
//
// 为什么换掉 GDI：GetDC(0)+BitBlt 必须阻塞一个 DWM 合成周期才能开始拷贝（240Hz 下实测 4.3ms，
// 60Hz 下 16.6ms），而且抓到的永远是"上一帧"；换 DDA 后每次渲染帧前问一句"有新的吗"，
// 有就 1~2ms 取回，没有就用上一帧，延迟从"确定 2 帧"降到"确定 1 帧"。
//
// 可用性硬约束（必须回退 GDI，不能因此丢玻璃）：
//   · 锁屏 / 远程会话断开 → DuplicateOutput 返回 E_ACCESSDENIED，同时 GDI 也抓不到；
//   · 同一输出只允许一个桌面复制会话，别的录屏/采集软件占着时同样 E_ACCESSDENIED；
//   · 分辨率/桌面重配 → 采集途中抛 ACCESS_LOST，需要重建会话。
// 所以调用方要"失败 → 回退 GDI → 每 2 秒重试"。
//
// 【多显示器】DDA 会话绑定某一台输出（HMONITOR），且桌面图像坐标是**相对该输出左上角**的，
//   不是虚拟桌面坐标。因此：按窗口所在显示器枚举所有适配器/输出选中对应 output（不能写死 EnumOutputs(0)），
//   拷贝时减去该输出的 DesktopCoordinates 原点；窗口跨屏后由调用方销毁重建会话。
//   窗口跨两台显示器（采样区越出绑定输出）时本会话不覆盖该区域，调用方直接退回 GDI。
//
// 【HDR】Windows 在 HDR 桌面用 FP16 scRGB（线性 gamma，1.0 = 80 nit）做 DWM 合成，SDR 白色被
//   提升到该显示器的 SDR 参考白电平（通常约 200 nit）。此时桌面复制产出的帧是 R16G16B16A16_FLOAT，
//   按 8-bit BGRA 解读会花屏。本会话按输出自身的色彩空间判断是否启用 HDR：
//     · 输出 ColorSpace 为 G2084_NONE_P2020（或 G10_NONE_P709）→ 判定 HDR 激活，向 DuplicateOutput1
//       请求 R16G16B16A16_FLOAT（回退 B8G8R8A8_UNORM），读到 FP16 后 ÷(SDR白/80) 归一到 SDR 白点，
//       再走 sRGB OETF 编码成 8-bit BGRA；
//     · 非 HDR 显示器（含 HDR 硬件但未启用）→ 只请求 B8G8R8A8_UNORM，HDR 转换路径禁用（按 SDR 原样拷贝）。
//   不同显示器可各自处于 HDR/SDR 状态，判定完全跟随会话绑定的那台输出；
//   运行中切换 HDR 会触发桌面复制 ACCESS_LOST，调用方重建会话后按新状态生效。
using System;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

internal sealed class FloatScheduleDesktopDuplication : IDisposable
{
    readonly ID3D11Device _device;
    readonly ID3D11DeviceContext _context;
    readonly IDXGIOutputDuplication _duplication;
    readonly int _outputLeft, _outputTop, _outputWidth, _outputHeight;
    readonly float _hdrToSdrScale;   // FP16 scRGB → SDR 线性归一化系数（80 / SDR白电平 nit）；非 HDR 输出为 1

    ID3D11Texture2D? _staging;
    Format _stagingFormat;
    int _w, _h;

    /// <summary>最近一次取帧是否真的读到了新合成（false = 桌面没变化，没有可拷贝的新帧）。</summary>
    public bool LastCallGotNewFrame { get; private set; }

    /// <summary>本会话绑定的显示器（HMONITOR）。窗口移到别的显示器后调用方必须重建会话。</summary>
    public IntPtr Monitor { get; }

    /// <summary>绑定的输出当前是否处于 HDR（高级颜色）激活状态。非 HDR 显示器上 HDR 帧转换保持禁用。</summary>
    public bool IsHdr { get; }

    FloatScheduleDesktopDuplication(ID3D11Device device, ID3D11DeviceContext context,
        IDXGIOutputDuplication duplication, IntPtr monitor,
        int outputLeft, int outputTop, int outputWidth, int outputHeight,
        bool isHdr, float hdrToSdrScale)
    {
        _device = device;
        _context = context;
        _duplication = duplication;
        Monitor = monitor;
        _outputLeft = outputLeft;
        _outputTop = outputTop;
        _outputWidth = outputWidth;
        _outputHeight = outputHeight;
        IsHdr = isHdr;
        _hdrToSdrScale = hdrToSdrScale;
    }

    /// <summary>建立会话（不指定显示器：取第一个可用输出，供无窗口场景使用）。</summary>
    public static FloatScheduleDesktopDuplication? TryCreate(out string? error)
        => TryCreate(IntPtr.Zero, out error);

    /// <summary>
    /// 为 <paramref name="monitor"/>（HMONITOR；0 = 第一个可用输出）所在显示器建立会话。
    /// 失败不是异常情况（锁屏 / 被占用 / 远程会话都属正常），返回 null 并给出原因。
    /// </summary>
    public static FloatScheduleDesktopDuplication? TryCreate(IntPtr monitor, out string? error)
    {
        error = null;
        IDXGIFactory1? factory = null;
        IDXGIAdapter1? selectedAdapter = null;
        IDXGIOutput? selectedOutput = null;
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        try
        {
            // 目标显示器在虚拟桌面上的矩形：多适配器 / HMONITOR 比对不上时用坐标兜底匹配
            bool hasTargetRect = false;
            NativeRect targetRect = default;
            if (monitor != IntPtr.Zero)
            {
                var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref mi))
                {
                    targetRect = mi.rcMonitor;
                    hasTargetRect = true;
                }
            }

            factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            if (factory == null)
            {
                error = "创建 DXGI 工厂失败";
                return null;
            }

            // 遍历所有适配器的所有输出，选中窗口所在显示器对应的那一个（多屏 + 混合显卡都适用）。
            for (uint ai = 0; selectedOutput == null; ai++)
            {
                Result ahr = factory.EnumAdapters1(ai, out IDXGIAdapter1? adapter);
                if (ahr.Failure || adapter == null) break;
                for (uint oi = 0; ; oi++)
                {
                    Result ohr = adapter.EnumOutputs(oi, out IDXGIOutput? output);
                    if (ohr.Failure || output == null) break;
                    var desc = output.Description;
                    if (!desc.AttachedToDesktop)
                    {
                        output.Dispose();
                        continue;
                    }
                    var rect = desc.DesktopCoordinates;
                    bool match = monitor == IntPtr.Zero
                        || desc.Monitor == monitor
                        || (hasTargetRect && rect.Left == targetRect.Left && rect.Top == targetRect.Top
                            && rect.Right == targetRect.Right && rect.Bottom == targetRect.Bottom);
                    if (match)
                    {
                        selectedOutput = output;
                        selectedAdapter = adapter;
                        break;
                    }
                    output.Dispose();
                }
                if (selectedOutput == null) adapter.Dispose();
            }

            if (selectedOutput == null || selectedAdapter == null)
            {
                error = monitor == IntPtr.Zero ? "该适配器没有可用输出" : "找不到窗口所在显示器对应的输出";
                return null;
            }

            var outDesc = selectedOutput.Description;
            var outRect = outDesc.DesktopCoordinates;
            int outputLeft = outRect.Left, outputTop = outRect.Top;
            int outputWidth = outRect.Right - outRect.Left;
            int outputHeight = outRect.Bottom - outRect.Top;
            if (outputWidth <= 0 || outputHeight <= 0)
            {
                error = $"显示器输出尺寸无效 {outputWidth}x{outputHeight}";
                return null;
            }

            // 该输出是否正启用 HDR：非 HDR 显示器（含关闭 HDR / 无 HDR 硬件）保持 SDR 路径、禁用 HDR 转换。
            bool isHdr = false;
            string deviceName = outDesc.DeviceName;
            try
            {
                using var output6 = selectedOutput.QueryInterface<IDXGIOutput6>();
                var d1 = output6.Description1;
                if (!string.IsNullOrEmpty(d1.DeviceName)) deviceName = d1.DeviceName;
                isHdr = d1.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020
                        || d1.ColorSpace == ColorSpaceType.RgbFullG10NoneP709;
            }
            catch
            {
                // 旧系统 / 驱动没有 IDXGIOutput6：按 SDR 输出处理
                isHdr = false;
            }
            float hdrToSdrScale = 1f;
            if (isHdr)
            {
                float whiteNits = FloatScheduleDisplayHdr.TryGetSdrWhiteLevelNits(deviceName);
                if (whiteNits > 1f) hdrToSdrScale = 80f / whiteNits;
            }

            // 设备必须建在输出所属的适配器上，否则 DuplicateOutput 会拒绝。
            Result create = D3D11CreateDevice(selectedAdapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                null!, out device, out context);
            if (create.Failure || device == null || context == null)
            {
                error = $"D3D11CreateDevice 失败: {create.Code}";
                return null;
            }

            IDXGIOutputDuplication? duplication = null;
            // HDR 输出：优先请求 FP16（scRGB），系统不支持时退到 BGRA8；SDR 输出只请求 BGRA8。
            try
            {
                using var output5 = selectedOutput.QueryInterface<IDXGIOutput5>();
                Format[] formats = isHdr
                    ? new[] { Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm }
                    : new[] { Format.B8G8R8A8_UNorm };
                duplication = output5.DuplicateOutput1(device, formats);
            }
            catch
            {
                // DuplicateOutput1 在非 Per-Monitor DPI 感知进程 / 旧驱动上可能失败 → 回退旧接口
                duplication = null;
            }
            if (duplication == null)
            {
                using var output1 = selectedOutput.QueryInterface<IDXGIOutput1>();
                duplication = output1.DuplicateOutput(device);
            }

            var session = new FloatScheduleDesktopDuplication(device, context, duplication, outDesc.Monitor,
                outputLeft, outputTop, outputWidth, outputHeight, isHdr, hdrToSdrScale);
            device = null; context = null;   // 所有权移交给会话
            return session;
        }
        catch (Exception ex)
        {
            // 预期内的失败：写进 error 交给调用方回退 GDI
            error = ex.Message.Trim();
            return null;
        }
        finally
        {
            device?.Dispose();
            context?.Dispose();
            selectedOutput?.Dispose();
            selectedAdapter?.Dispose();
            factory?.Dispose();
        }
    }

    /// <summary>采样矩形（虚拟桌面坐标）是否完整落在本会话绑定的输出内。跨屏 / 越界时应退回 GDI。</summary>
    public bool ContainsRegion(int x, int y, int w, int h)
        => w > 0 && h > 0
           && x >= _outputLeft && y >= _outputTop
           && x + w <= _outputLeft + _outputWidth
           && y + h <= _outputTop + _outputHeight;

    /// <summary>
    /// 取一块区域到 <paramref name="dst"/>（BGRA，top-down，长度 = w*h*4）。
    /// 返回 true 表示 dst 里是"可用于本帧的内容"；false 表示本次没有新合成帧，调用方应跳过本帧
    /// （桌面静止时这是常态：不发新帧不代表失败，玻璃保持上一帧内容即可）。
    /// 输入的 (x,y) 是虚拟桌面坐标；内部会换算成相对于该输出左上角的坐标。
    /// </summary>
    public bool TryCaptureRegion(int x, int y, int w, int h, byte[] dst)
    {
        LastCallGotNewFrame = false;
        if (w <= 0 || h <= 0 || dst.Length < w * h * 4) return false;
        if (!ContainsRegion(x, y, w, h)) return false;

        // 不等待：采样线程只在自己需要帧时来问，阻塞等待会把采样节拍交给合成器
        Result acquired = _duplication.AcquireNextFrame(0, out _, out IDXGIResource? resource);
        if (acquired.Failure)
        {
            // WaitTimeout = 桌面没有新内容；其余（ACCESS_LOST 等）交给调用方重建会话
            if (acquired.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code) return false;
            throw new InvalidOperationException($"桌面复制取帧失败: {acquired.Code}");
        }

        // 拿到帧后必须配对 ReleaseFrame，否则下一次 AcquireNextFrame 会一直失败
        try
        {
            if (resource == null) return false;
            using var texture = resource.QueryInterface<ID3D11Texture2D>();
            var desc = texture.Description;
            int lx = x - _outputLeft;
            int ly = y - _outputTop;
            if (lx < 0 || ly < 0 || (long)lx + w > desc.Width || (long)ly + h > desc.Height) return false;

            if (_staging == null || _w != w || _h != h || _stagingFormat != desc.Format)
            {
                _staging?.Dispose();
                _staging = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                });
                _w = w; _h = h; _stagingFormat = desc.Format;
            }

            _context.CopySubresourceRegion(_staging, 0, 0, 0, 0, texture, 0,
                new Vortice.Mathematics.Box(lx, ly, 0, lx + w, ly + h, 1));

            var mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                if (mapped.DataPointer == IntPtr.Zero) return false;
                Format format = desc.Format;
                int bytesPerPixel = BytesPerPixel(format);
                if (bytesPerPixel <= 0 || (long)mapped.RowPitch < (long)w * bytesPerPixel)
                    throw new InvalidOperationException($"不支持的桌面复制帧格式或行跨度: {format} / {mapped.RowPitch}");

                bool hdrFrame = format == Format.R16G16B16A16_Float;
                // 非 HDR 显示器上禁用 HDR 帧处理：正常不会出现 FP16 帧，出现说明会话状态过期，
                // 抛出让调用方销毁会话重建（重建时重新判定该输出的 HDR 状态），本帧回退 GDI。
                if (hdrFrame && !IsHdr)
                    throw new InvalidOperationException("非 HDR 显示器上出现 HDR 桌面复制帧（会话状态过期）");

                unsafe
                {
                    fixed (byte* dstBase = dst)
                    {
                        for (int row = 0; row < h; row++)
                        {
                            byte* srcRow = (byte*)IntPtr.Add(mapped.DataPointer, row * (int)mapped.RowPitch);
                            ConvertRow(srcRow, format, dstBase + row * w * 4, w, hdrFrame ? _hdrToSdrScale : 1f);
                        }
                    }
                }

                LastCallGotNewFrame = true;
                return true;
            }
            finally { _context.Unmap(_staging, 0); }
        }
        finally
        {
            resource?.Dispose();
            _duplication.ReleaseFrame();
        }
    }

    static int BytesPerPixel(Format format) => format switch
    {
        Format.B8G8R8A8_UNorm or Format.B8G8R8X8_UNorm
            or Format.B8G8R8A8_UNorm_SRgb or Format.B8G8R8X8_UNorm_SRgb
            or Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb => 4,
        Format.R16G16B16A16_Float => 8,
        _ => 0,
    };

    /// <summary>把一行原始桌面复制像素转换成 SDR 8-bit BGRA（dst 行内紧凑排列，w*4 字节）。</summary>
    static unsafe void ConvertRow(byte* src, Format format, byte* dst, int w, float hdrToSdrScale)
    {
        switch (format)
        {
            case Format.B8G8R8A8_UNorm:
            case Format.B8G8R8X8_UNorm:
            case Format.B8G8R8A8_UNorm_SRgb:
            case Format.B8G8R8X8_UNorm_SRgb:
                Buffer.MemoryCopy(src, dst, w * 4, w * 4);
                break;
            case Format.R8G8B8A8_UNorm:
            case Format.R8G8B8A8_UNorm_SRgb:
                for (int x = 0; x < w; x++)
                {
                    int o = x * 4;
                    dst[o] = src[o + 2];
                    dst[o + 1] = src[o + 1];
                    dst[o + 2] = src[o];
                    dst[o + 3] = 255;
                }
                break;
            case Format.R16G16B16A16_Float:
            {
                // DWM HDR 合成用 FP16 scRGB（线性）：1.0 = 80 nit，SDR 白被提升到 SDR 白电平。
                // 先 ×(80/SDR白) 归一到 SDR 白点，高光超白点按 SDR 钳位，再查表做 sRGB OETF。
                float scale = hdrToSdrScale;
                for (int x = 0; x < w; x++)
                {
                    ushort* s = (ushort*)src + x * 4;   // R,G,B,A（各 16-bit half）
                    int o = x * 4;
                    dst[o] = LinearToSrgbByte(HalfToFloat(s[2]) * scale);       // B
                    dst[o + 1] = LinearToSrgbByte(HalfToFloat(s[1]) * scale);   // G
                    dst[o + 2] = LinearToSrgbByte(HalfToFloat(s[0]) * scale);   // R
                    dst[o + 3] = 255;
                }
                break;
            }
            default:
                throw new InvalidOperationException($"不支持的桌面复制像素格式: {format}");
        }
    }

    static float HalfToFloat(ushort bits) => (float)BitConverter.UInt16BitsToHalf(bits);

    // sRGB OETF 查表（线性 [0,1] 量化 4096 档 → 8-bit）。逐像素 Math.Pow 在 120/240Hz 采样下开销过大。
    const int SrgbLutSize = 4096;
    static readonly byte[] SrgbLut = BuildSrgbLut();

    static byte[] BuildSrgbLut()
    {
        var lut = new byte[SrgbLutSize + 1];
        for (int i = 0; i <= SrgbLutSize; i++)
        {
            double v = (double)i / SrgbLutSize;
            double s = v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1.0 / 2.4) - 0.055;
            lut[i] = (byte)Math.Clamp((int)Math.Round(s * 255.0), 0, 255);
        }
        return lut;
    }

    static byte LinearToSrgbByte(float linear)
    {
        if (!(linear > 0f)) return 0;     // 含 NaN
        if (linear >= 1f) return 255;
        int idx = (int)(linear * SrgbLutSize + 0.5f);
        return SrgbLut[idx];
    }

    public void Dispose()
    {
        _staging?.Dispose();
        _duplication.Dispose();
        _context.Dispose();
        _device.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);
}