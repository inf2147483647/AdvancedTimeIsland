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

    ID3D11Texture2D? _staging;
    int _w, _h;

    /// <summary>最近一次取帧是否真的读到了新合成（false = 桌面没变化，没有可拷贝的新帧）。</summary>
    public bool LastCallGotNewFrame { get; private set; }

    FloatScheduleDesktopDuplication(ID3D11Device device, ID3D11DeviceContext context, IDXGIOutputDuplication duplication)
    {
        _device = device;
        _context = context;
        _duplication = duplication;
    }

    /// <summary>
    /// 建立会话。失败不是异常情况（锁屏 / 被占用 / 远程会话都属正常），返回 null 并给出原因。
    /// </summary>
    public static FloatScheduleDesktopDuplication? TryCreate(out string? error)
    {
        error = null;
        Result create = D3D11CreateDevice(IntPtr.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport, null!,
            out ID3D11Device? device, out ID3D11DeviceContext? context);
        if (create.Failure || device == null || context == null)
        {
            error = $"D3D11CreateDevice 失败: {create.Code}";
            return null;
        }

        try
        {
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            adapter.EnumOutputs(0, out IDXGIOutput? output);
            if (output == null)
            {
                error = "该适配器没有可用输出";
                device.Dispose();
                context.Dispose();
                return null;
            }
            using (output)
            {
                using var output1 = output.QueryInterface<IDXGIOutput1>();
                var duplication = output1.DuplicateOutput(device);
                return new FloatScheduleDesktopDuplication(device, context, duplication);
            }
        }
        catch (Exception ex)
        {
            // 预期内的失败：写进 error 交给调用方回退 GDI
            error = ex.Message.Trim();
            device.Dispose();
            context.Dispose();
            return null;
        }
    }

    /// <summary>
    /// 取一块区域到 <paramref name="dst"/>（BGRA，top-down，长度 = w*h*4）。
    /// 返回 true 表示 dst 里是"可用于本帧的内容"；false 表示本次没有新合成帧，调用方应跳过本帧
    /// （桌面静止时这是常态：不发新帧不代表失败，玻璃保持上一帧内容即可）。
    /// </summary>
    public bool TryCaptureRegion(int x, int y, int w, int h, byte[] dst)
    {
        LastCallGotNewFrame = false;
        if (w <= 0 || h <= 0 || dst.Length < w * h * 4) return false;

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
            if (_staging == null || _w != w || _h != h)
            {
                _staging?.Dispose();
                var desc = texture.Description;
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
                _w = w; _h = h;
            }

            _context.CopySubresourceRegion(_staging, 0, 0, 0, 0, texture, 0,
                new Vortice.Mathematics.Box(x, y, 0, x + w, y + h, 1));

            var mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                if (mapped.DataPointer == IntPtr.Zero || mapped.RowPitch < (uint)(w * 4)) return false;
                for (int row = 0; row < h; row++)
                    Marshal.Copy(mapped.DataPointer + row * (int)mapped.RowPitch, dst, row * w * 4, w * 4);
            }
            finally { _context.Unmap(_staging, 0); }

            LastCallGotNewFrame = true;
            return true;
        }
        finally
        {
            resource?.Dispose();
            _duplication.ReleaseFrame();
        }
    }

    public void Dispose()
    {
        _staging?.Dispose();
        _duplication.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
