// 真实悬浮窗"背景采样"：透明窗口拿不到 DWM 合成的桌面像素，唯一现实来源是屏幕捕获。
//
// 【完整桌面采样时临时排除自身】要拍到"所有下方窗口 + 壁纸"，同时不能把悬浮窗自己拍进去：
//   采样前把悬浮窗临时设为 WDA_EXCLUDEFROMCAPTURE，抓完立刻恢复原亲和性（只持续一次抓帧）。
//   远程会话（SM_REMOTESESSION）不走这条路——排除自身会让远端看不到悬浮窗，
//   由调用方改用"下方窗口"单窗口采样。
//
// 只允许 System / Avalonia（DllImport 属于 System），与主项目、子进程同源编译。
using System;
using System.Runtime.InteropServices;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

public static class FloatScheduleScreenCapture
{
    const int SRCCOPY = 0x00CC0020;
    const int CAPTUREBLT = 0x40000000;   // 必须叠加：否则 BitBlt 会跳过 WS_EX_LAYERED 窗口

    const uint WDA_NONE = 0x00000000;
    const uint WDA_MONITOR = 0x00000001;
    const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    const int SM_REMOTESESSION = 0x1000;
    const int VK_LBUTTON = 0x01;
    const int SM_XVIRTUALSCREEN = 0x4C;
    const int SM_YVIRTUALSCREEN = 0x4D;
    const int SM_CXVIRTUALSCREEN = 0x4E;
    const int SM_CYVIRTUALSCREEN = 0x4F;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public uint[] bmiColors;
    }


    /// <summary>
    /// GDI 抓帧资源缓存：内存 DC + 兼容位图 + BITMAPINFO 按尺寸复用。
    /// 【为什么必须复用】抓帧跑在采样循环里（最高 120Hz），逐帧 CreateCompatibleDC/Bitmap 会让 GDI 句柄
    ///   与 GC 压力随帧率线性增长，偶发的一次 Gen0 回收就是几十毫秒掉帧（表现为背景"卡一下"）。
    /// 【线程约定】非线程安全：同一时刻只允许一次抓帧（宿主用 busy 标志串行化）。
    /// </summary>
    public sealed class CaptureSession : IDisposable
    {
        internal IntPtr _memDc, _bmp, _oldBmp;
        internal int _w, _h;
        internal BITMAPINFO _bmi = new() { bmiColors = new uint[4] };

        public void Dispose()
        {
            try
            {
                if (_memDc != IntPtr.Zero && _bmp != IntPtr.Zero) SelectObject(_memDc, _oldBmp);
                if (_bmp != IntPtr.Zero) DeleteObject(_bmp);
                if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
            }
            catch { }
            _memDc = _bmp = _oldBmp = IntPtr.Zero;
            _w = _h = 0;
        }
    }

    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint pdwAffinity);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    // 【DPI 150% 命中】GetCursorPos 在"非 per-monitor DPI 感知"的进程里返回的是按系统 DPI 虚拟化过的
    //   逻辑坐标（150% 下 = 物理/1.5），而窗口 Position / GetWindowRect 都是物理像素 → 位移被缩小 1.5 倍，
    //   表现为拖动严重滞后/瞬移。GetPhysicalCursorPos 恒定返回物理像素，与 DPI 感知模式无关。
    [DllImport("user32.dll")] static extern bool GetPhysicalCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFO bi, uint usage);


    /// <summary>取窗口"客户区/窗口矩形"的屏幕物理像素原点（抓帧区域左上角）。</summary>
    public static bool TryGetWindowOrigin(IntPtr hwnd, out int x, out int y)
    {
        x = y = 0;
        if (hwnd == IntPtr.Zero) return false;
        if (!GetWindowRect(hwnd, out RECT r)) return false;
        x = r.Left;
        y = r.Top;
        return true;
    }

    /// <summary>取窗口矩形的屏幕物理像素尺寸（宽 / 高）。</summary>
    public static bool TryGetWindowSize(IntPtr hwnd, out int w, out int h)
    {
        w = h = 0;
        if (hwnd == IntPtr.Zero) return false;
        if (!GetWindowRect(hwnd, out RECT r)) return false;
        w = r.Right - r.Left;
        h = r.Bottom - r.Top;
        return w > 0 && h > 0;
    }

    /// <summary>
    /// 该屏幕区域是否**完整**落在虚拟桌面内。
    /// 【为什么必须校验】隐藏/显示过渡动画会把窗口整体滑到屏幕顶端之外（贴边滑出也一样），此时窗口矩形
    /// 有一部分在屏幕外，GDI BitBlt 对越界部分只会留空 —— 抓回来的帧于是带一整条纯黑边，
    /// 而且这种"只黑一部分"的帧能通过全黑判定，会被当成正常背景提交上去（用户看到的"采样异常"）。
    /// 取不到虚拟桌面尺寸时放行（不阻断采样）。
    /// </summary>
    public static bool IsRegionFullyOnScreen(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return false;
        if (!TryGetVirtualScreenBounds(out int vx, out int vy, out int vw, out int vh)) return true;
        return x >= vx && y >= vy && x + w <= vx + vw && y + h <= vy + vh;
    }

    /// <summary>虚拟桌面（所有显示器并集）的屏幕坐标范围。取不到时返回 false。</summary>
    public static bool TryGetVirtualScreenBounds(out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;
        try
        {
            x = GetSystemMetrics(SM_XVIRTUALSCREEN);
            y = GetSystemMetrics(SM_YVIRTUALSCREEN);
            w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        }
        catch { return false; }
        return w > 0 && h > 0;
    }

    /// <summary>
    /// 本次采样期间把窗口排除出捕获（WDA_EXCLUDEFROMCAPTURE），并返回原始亲和性供抓完后恢复。
    /// 若窗口本来就已排除（用户的"防截图"开启），直接返回 true（无需恢复，恢复也是同一个值）。
    /// </summary>
    public static bool TryExcludeFromCapture(IntPtr hwnd, out uint originalAffinity)
    {
        originalAffinity = WDA_NONE;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (!GetWindowDisplayAffinity(hwnd, out originalAffinity)) originalAffinity = WDA_NONE;
            if (originalAffinity == WDA_EXCLUDEFROMCAPTURE) return true;
            if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) return true;
            if (SetWindowDisplayAffinity(hwnd, WDA_MONITOR)) return true;   // Win10 2004 之前的回退
        }
        catch { }
        return false;
    }

    /// <summary>窗口当前是否已被系统排除出捕获（WDA_MONITOR / WDA_EXCLUDEFROMCAPTURE）。</summary>
    public static bool IsProtectedFromCapture(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try { return GetWindowDisplayAffinity(hwnd, out uint a) && a != WDA_NONE; } catch { return false; }
    }

    /// <summary>恢复采样前的捕获亲和性（WDA_NONE / WDA_MONITOR / WDA_EXCLUDEFROMCAPTURE）。</summary>
    public static void RestoreCaptureAffinity(IntPtr hwnd, uint affinity)
    {
        if (hwnd == IntPtr.Zero) return;
        try { SetWindowDisplayAffinity(hwnd, affinity); } catch { }
    }

    /// <summary>当前是否为远程会话（RDP）。远程会话下不做"排除自身"，否则远端看不到悬浮窗。</summary>
    public static bool IsRemoteSession()
    {
        try { return GetSystemMetrics(SM_REMOTESESSION) != 0; } catch { return false; }
    }

    /// <summary>
    /// 系统光标位置（**屏幕物理像素**）。非 Windows 返回 false —— 调用方据此不画指针效果。
    /// 优先用 <c>GetPhysicalCursorPos</c>：它不受调用进程 DPI 感知模式影响，
    /// 在 150% 缩放下与窗口 Position / GetWindowRect 保持同一坐标系（GetCursorPos 可能已被虚拟化）。
    /// </summary>
    public static bool TryGetCursorPosition(out int x, out int y)
    {
        x = y = 0;
        if (!OperatingSystem.IsWindows()) return false;
        if (GetPhysicalCursorPos(out POINT pt) || GetCursorPos(out pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        return false;
    }

    /// <summary>窗口 DPI（96 的倍数 = 该窗口所在显示器的缩放百分比）。取不到返回 0。</summary>
    public static uint TryGetWindowDpi(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return 0;
        try { return GetDpiForWindow(hwnd); } catch { return 0; }
    }

    /// <summary>鼠标左键当前是否按下（异步键盘状态，不需要窗口有焦点）。非 Windows 恒为 false。</summary>
    public static bool IsLeftButtonDown()
    {
        if (!OperatingSystem.IsWindows()) return false;
        return (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
    }

    /// <summary>等待 DWM 完成一次合成：让刚设置的捕获亲和性真正反映到桌面合成帧上。</summary>
    public static void WaitForComposition()
    {
        try { DwmFlush(); } catch { }
    }

    /// <summary>
    /// 抓屏幕上任意区域到 dst（BGRA，top-down，stride = w*4，长度需 ≥ w*h*4）。
    /// 这是 GDI 路径（BitBlt + GetDIBits）—— 单次毫秒级，仅抓卡片那一小块区域。
    /// 不做任何捕获亲和性切换（见文件头说明）；GDI 资源由 <paramref name="session"/> 复用。
    /// </summary>
    public static bool TryCaptureScreenRegion(CaptureSession session, int x, int y, int w, int h, byte[] dst)
    {
        if (session == null || w <= 0 || h <= 0 || dst.Length < w * h * 4) return false;
        return CaptureRegion(session, x, y, w, h, dst);
    }

    static bool CaptureRegion(CaptureSession s, int x, int y, int w, int h, byte[] dst)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;
        try
        {
            if (s._memDc == IntPtr.Zero) s._memDc = CreateCompatibleDC(screen);
            if (s._memDc == IntPtr.Zero) return false;
            // 尺寸变化才重建位图（采样尺寸稳定时全程复用同一套 GDI 对象）
            if (s._bmp == IntPtr.Zero || s._w != w || s._h != h)
            {
                if (s._bmp != IntPtr.Zero) { SelectObject(s._memDc, s._oldBmp); DeleteObject(s._bmp); s._bmp = IntPtr.Zero; }
                s._bmp = CreateCompatibleBitmap(screen, w, h);
                if (s._bmp == IntPtr.Zero) { s._w = s._h = 0; return false; }
                s._oldBmp = SelectObject(s._memDc, s._bmp);
                s._w = w; s._h = h;
            }
            if (!BitBlt(s._memDc, 0, 0, w, h, screen, x, y, SRCCOPY | CAPTUREBLT)) return false;

            s._bmi.bmiHeader = new BITMAPINFOHEADER
            {
                biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32,
                biCompression = 0, biSizeImage = w * h * 4,
            };
            // 直接写进调用方的复用缓冲：不再分配临时数组、不再多一次整幅拷贝
            return GetDIBits(s._memDc, s._bmp, 0, (uint)h, dst, ref s._bmi, 0) > 0;
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    /// <summary>在任意线程上做纯计算：把已抓到的背景缓冲折射成卡片背景（不碰 UI 对象）。</summary>
    public static void RefractForCard(byte[] src, byte[] dst, int w, int h, double cornerPx)
        => RefractForCard(src, dst, w, h, cornerPx, 0, 0, w, h, false);

    /// <summary>
    /// 带"卡片在缓冲内的偏移"的折射：缓冲 w×h 可比卡片 cardW×cardH 大（外扩区），
    /// 卡片位于 (cardOffsetX, cardOffsetY)。band/amount 按**卡片**尺寸计算，与卡片铺满缓冲时完全一致。
    /// keepOutsidePixels=true 时卡片圆角形状之外保持源图原样（供"外扩缓冲 + 取样矩形平移"：
    /// 平移露出的外扩区必须显示真实桌面，否则卡片边缘出现透明空洞；圆角由承载 Border 负责）。
    /// 默认重载即 offset=0、card=w×h、keepOutsidePixels=false（与旧行为逐字节一致）。
    /// </summary>
    public static void RefractForCard(byte[] src, byte[] dst, int w, int h, double cornerPx,
        int cardOffsetX, int cardOffsetY, int cardW, int cardH, bool keepOutsidePixels,
        bool transparentCenter = false)
    {
        GetRefractionMetrics(cardW, cardH, out double band, out double amount);
        FloatScheduleRefraction.Refract(src, dst, w, h, cornerPx, band, amount,
            // depthEffect 必须为 false：叠加"由中心指向该点"的径向分量会让位移朝中心收束，
            // 呈现星芒状放射（与预期不符）。只用 SDF 梯度（边缘外法线）→ 透镜效应局限在贴边一带，
            // 卡片中部不变形、四角沿圆角弧心呈扇形发散（上游 Kyant 通用 lens() 的默认值也是 false）。
            depthEffect: false, chromaticAberration: ChromaticAberration, highlightStrength: 0.35, highlightAngleDeg: 45, highlightFalloff: 4.0,
            cardOffsetX: cardOffsetX, cardOffsetY: cardOffsetY, cardW: cardW, cardH: cardH,
            keepOutsidePixels: keepOutsidePixels, transparentCenter: transparentCenter);
    }

    /// <summary>
    /// 折光参数（真机抓帧与设置页预览共用，改一处必须同步另一处）：
    ///   band   = 折射带高度（玻璃"厚度"），≈13% 短边，钳制 7~18px —— 带越窄，边缘那道折射光带越细；
    ///   amount = 最大位移量（折光"强度"），≈22% 短边。
    /// 【位移方向恒为"向内"】折射内核取 <c>d = -circleMap(1 - depth/rh) * amount</c>，d 为负、梯度朝外，
    ///   于是取样点朝卡片中心移动：depth→0（最贴边）偏移最大 = amount，带的内边界处衰减到 0。
    ///   也就是说"最靠边的像素看到的是卡片内部更深处的内容"，边缘由此呈透镜压缩。
    /// </summary>
    public static void GetRefractionMetrics(int cardW, int cardH, out double band, out double amount)
    {
        band = Math.Clamp(Math.Min(cardW, cardH) * 0.13, 7.0, 18.0);
        amount = Math.Min(cardW, cardH) * 0.22;
    }

    /// <summary>折射内核使用的色散强度（`GetRefractionPadding` 依赖它，改这里即两处同步）。</summary>
    public const double ChromaticAberration = 0.10;

    /// <summary>
    /// 外扩采样边距：位移方向是向内的，唯一会把取样点推向外侧的是 7 抽样色散
    /// （offset 再叠加 <c>d · chromaticAberration</c>，正向抽样最多外移 ≈ amount·0.10），再给 2px 余量。
    /// 因此这里的边距只与 amount 有关、与 band 无关 —— 不要沿用 "band + amount" 那种按带宽估算的写法。
    /// </summary>
    public static int GetRefractionPadding(int cardW, int cardH)
    {
        GetRefractionMetrics(cardW, cardH, out _, out double amount);
        return (int)Math.Ceiling(amount * ChromaticAberration + 2);
    }
}
