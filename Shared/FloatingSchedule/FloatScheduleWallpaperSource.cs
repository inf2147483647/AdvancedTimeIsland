// 液态玻璃"桌面图标层"的折射源：桌面壁纸位图。
//
// 【为什么需要它】抓屏路线依赖"把悬浮窗排除出捕获（WDA_EXCLUDEFROMCAPTURE）"，而该 API
//   只对**顶层窗口**有效。悬浮窗一旦 SetParent 到桌面图标宿主（Progman / WorkerW）就成了子窗口，
//   排除恒失败 → 每帧被 FloatScheduleGlassBackdrop 拒绝 → 玻璃冻结 / 空白。
//   本层级因此改用"桌面壁纸"当折射源：不抓屏、不依赖排除，代价是折射内容不随下方窗口变化
//   （这是该层级的固有取舍 —— 它本来就贴在壁纸之上、图标之下）。
//
// 【取壁纸】优先 IDesktopWallpaper COM（Win8+）：能拿到**每台显示器各自的壁纸 + 桌面矩形 +
//   填充模式（居中/平铺/拉伸/适应/填充/跨屏）**，这正是多屏正确性的来源。
//   拿不到时退化为 SPI_GETDESKWALLPAPER + 注册表 WallpaperStyle/TileWallpaper，
//   并把整个虚拟桌面当成一块画布处理（单屏行为完全一致，多屏仅填充方式略有偏差）。
//
// 【合成策略】每个显示器只在**第一次被采样到**时合成一次"屏幕大小的壁纸位图"（按填充模式
//   双线性缩放/平铺/居中，空白处补桌面背景色），之后每次采样只做一次 1:1 的行拷贝 ——
//   逐帧不做缩放，采样成本与现有抓屏路径同一量级。壁纸 / 填充模式 / 显示器布局变化时
//   （最多 1 秒粒度）整批作废重建。
//
// 【优先用系统预渲染成品】单显示器时直接读 Windows 自己生成的
//   <c>CachedFiles\CachedImage_{W}_{H}_POS*.jpg</c>（= 屏幕上实际显示的那一张，已按契合度缩放裁切好），
//   1:1 贴上即可。只有拿不到成品（多屏 / 24H2 未生成 / 动态壁纸）才回退到上面的几何复算 ——
//   "填充 + 图片比例与屏幕不同"时复算的裁切偏移在不同 Windows 版本上并不完全一致，是错位的主要来源。
//
// 【纯色桌面】壁纸路径为空或解不出图像（纯色背景、动态壁纸）时**不合成任何画布**，
//   直接把桌面背景色填进目标矩形：纯色玻璃一次算完就恒定，配合 Generation 版本号，
//   采样方可以彻底跳过后续重算（该层级本来就是静止的）。
//
// 只允许 System / Avalonia（与其余 Shared/FloatingSchedule/*.cs 同源编入主项目与子进程）。
#if WINDOWS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Win32;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 桌面壁纸位图源：按屏幕物理像素坐标输出"该屏幕当前的壁纸画面"（BGRA，top-down）。
/// 读不到壁纸时输出纯背景色画布；连桌面都描述不出来时返回 false（调用方保持上一帧）。
/// </summary>
public static class FloatScheduleWallpaperSource
{
    /// <summary>桌面壁纸填充方式（与 DESKTOP_WALLPAPER_POSITION 数值一致）。</summary>
    enum PositionMode { Center = 0, Tile = 1, Stretch = 2, Fit = 3, Fill = 4, Span = 5 }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopWallpaper
    {
        // 方法顺序 = vtable 顺序，不能调整（未使用的方法也必须占位）
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID,
            [MarshalAs(UnmanagedType.LPWStr)] string? wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GetMonitorDevicePathAt(uint monitorIndex);
        uint GetMonitorDevicePathCount();
        void GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorID, out RECT displayRect);
        void SetBackgroundColor(uint color);
        uint GetBackgroundColor();
        void SetPosition(int position);
        int GetPosition();
        void SetSlideshow(IntPtr items);
        int GetStatus();
        void Enable(int enable);
    }

    const int SPI_GETDESKWALLPAPER = 0x0073;
    const int SM_XVIRTUALSCREEN = 0x4C;
    const int SM_YVIRTUALSCREEN = 0x4D;
    const int SM_CXVIRTUALSCREEN = 0x4E;
    const int SM_CYVIRTUALSCREEN = 0x4F;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool SystemParametersInfo(int uAction, int uParam, System.Text.StringBuilder lpvParam, int fuWinIni);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);

    /// <summary>一块已合成的"屏幕壁纸画面"（物理像素）。</summary>
    sealed class MonitorCanvas
    {
        public int Left, Top, Width, Height;
        public byte[] Bgra = Array.Empty<byte>();
    }

    /// <summary>一台显示器（或跨屏模式的整块虚拟桌面）的壁纸描述 + 惰性合成缓存。</summary>
    sealed class Entry
    {
        public int X, Y, W, H;
        public string Path = "";
        public int Mode;
        public uint Background;      // COLORREF：0x00BBGGRR
        MonitorCanvas? _canvas;
        bool _solid;                 // 纯色桌面（或壁纸解不出来）：不合成整屏画布，直接按背景色填充

        public bool Contains(int x, int y) => x >= X && x < X + W && y >= Y && y < Y + H;

        /// <summary>
        /// 该区域的壁纸画面。返回 null 表示这里是**纯色**：调用方直接用 <see cref="Background"/> 填充，
        /// 既不合成整屏画布，也不需要任何缩放 / 采样。
        /// </summary>
        public MonitorCanvas? GetCanvas()
        {
            if (_canvas != null || _solid) return _canvas;
            var img = LoadImage(Path);
            if (img == null) { _solid = true; return null; }
            _canvas = Compose(this, img);
            return _canvas;
        }
    }

    /// <summary>解码后的壁纸图像（BGRA，top-down）。</summary>
    sealed class SourceImage
    {
        public byte[] Bgra = Array.Empty<byte>();
        public int Width, Height;
    }

    // 描述缓存：COM / 注册表轮询有成本，1 秒粒度足够（壁纸切换不需要即时生效）
    static readonly object _lock = new();
    static List<Entry>? _entries;
    static string _signature = "";
    static long _nextCheckTick;

    /// <summary>
    /// 桌面描述版本号：壁纸 / 填充方式 / 显示器布局每变一次 +1。
    /// 采样方据此判断"壁纸没变、画面是静态的"，不必逐帧重算折射（纯色桌面同样适用）。
    /// </summary>
    public static int Generation { get; private set; }

    /// <summary>刷新桌面描述（1 秒粒度：不变化时只有一次节拍比较）。采样方在"静止跳过"前调用它，壁纸变化才能被发现。</summary>
    public static void Poll() => EnsureEntries();

    /// <summary>
    /// 把屏幕矩形 (x,y,w,h) 的壁纸画面写进 dst（BGRA，stride = w*4，长度需 ≥ w*h*4）。
    /// 返回 false 表示连桌面都描述不出来（调用方应保持上一帧）。
    /// </summary>
    public static bool TryFillRegion(int x, int y, int w, int h, byte[] dst)
    {
        if (w <= 0 || h <= 0 || dst.Length < w * h * 4) return false;
        var entries = EnsureEntries();
        if (entries.Count == 0) return false;

        int stride = w * 4;

        // 快路径：整个矩形落在同一块壁纸区域里（绝大多数情况）→ 逐行整块拷贝
        foreach (var e in entries)
        {
            if (!e.Contains(x, y) || !e.Contains(x + w - 1, y + h - 1)) continue;
            var canvas = e.GetCanvas();
            // 纯色桌面：整块填背景色即可 —— 不合成整屏画布、不做缩放，颜色改了 ≤1s 自动跟上
            if (canvas == null) { FillBackground(dst, e.Background, w * h * 4); return true; }
            int ox = x - e.X, oy = y - e.Y;
            for (int row = 0; row < h; row++)
                Buffer.BlockCopy(canvas.Bgra, ((oy + row) * canvas.Width + ox) * 4, dst, row * stride, stride);
            return true;
        }

        // 慢路径：跨屏（或刚好压在屏幕接缝上）→ 逐点找所属画布
        bool any = false;
        for (int row = 0; row < h; row++)
        {
            int sy = y + row;
            int o = row * stride;
            Entry? current = null;
            MonitorCanvas? canvas = null;
            for (int col = 0; col < w; col++, o += 4)
            {
                int sx = x + col;
                if (current == null || !current.Contains(sx, sy))
                {
                    current = FindEntry(entries, sx, sy);
                    canvas = current?.GetCanvas();
                }
                if (canvas == null)
                {
                    // 纯色区域用背景色（不是纯黑），否则跨屏接缝处会出现一条黑边
                    if (current == null) { dst[o] = 0; dst[o + 1] = 0; dst[o + 2] = 0; dst[o + 3] = 255; }
                    else { WriteColor(dst, o, current.Background); any = true; }
                    continue;
                }
                any = true;
                int si = ((sy - current!.Y) * canvas.Width + (sx - current.X)) * 4;
                dst[o] = canvas.Bgra[si];
                dst[o + 1] = canvas.Bgra[si + 1];
                dst[o + 2] = canvas.Bgra[si + 2];
                dst[o + 3] = canvas.Bgra[si + 3];
            }
        }
        return any;
    }

    static Entry? FindEntry(List<Entry> entries, int x, int y)
    {
        foreach (var e in entries)
            if (e.Contains(x, y)) return e;
        return null;
    }

    // ==================================== 桌面描述（含变更检测） ====================================

    static List<Entry> EnsureEntries()
    {
        lock (_lock)
        {
            long now = Environment.TickCount64;
            if (_entries != null && now < _nextCheckTick) return _entries;
            _nextCheckTick = now + 1000;

            var fresh = Describe(out string signature);
            if (_entries != null && fresh.Count > 0 && signature == _signature) return _entries;
            _signature = signature;
            _entries = fresh;
            Generation++;
            return _entries;
        }
    }

    /// <summary>
    /// 枚举"每块要采样的壁纸区域"。优先 COM（每屏独立壁纸 + 精确填充模式），
    /// 失败时退回注册表 + 虚拟桌面整体。
    /// </summary>
    static List<Entry> Describe(out string signature)
    {
        signature = "";
        if (TryDescribeWithCom(out var list, out signature)) return list;

        // 兜底：注册表 / SystemParametersInfo。拿不到每屏壁纸与每屏矩形，整块虚拟桌面当一块画布。
        var result = new List<Entry>();
        if (!TryGetVirtualScreenBounds(out int vx, out int vy, out int vw, out int vh)) return result;
        string path = GetFallbackWallpaperPath();
        int mode = (int)GetFallbackPositionMode(out bool tile);
        string cached = FindCachedRender(vw, vh);   // 有系统成品就优先用（与 COM 分支同理）
        result.Add(new Entry
        {
            X = vx, Y = vy, W = vw, H = vh,
            Path = cached.Length > 0 ? cached : path,
            Mode = cached.Length > 0 ? (int)PositionMode.Stretch : (tile ? (int)PositionMode.Tile : mode),
            Background = GetFallbackBackgroundColor(),
        });
        signature = "fallback|" + vx + "," + vy + "," + vw + "," + vh + "|" + mode + "|" + tile + "|" + path + "|" + FileStamp(path) +
            "|cache=" + cached + "," + (cached.Length > 0 ? FileStamp(cached) : "");
        return result;
    }

    static bool TryDescribeWithCom(out List<Entry> entries, out string signature)
    {
        entries = new List<Entry>();
        signature = "";
        IDesktopWallpaper? dw = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD"));
            if (type == null) return false;
            dw = Activator.CreateInstance(type) as IDesktopWallpaper;
            if (dw == null) return false;

            int mode = dw.GetPosition();
            uint bg = dw.GetBackgroundColor();

            if ((PositionMode)mode == PositionMode.Span)
            {
                // 跨屏：一整张图铺满虚拟桌面
                if (!TryGetVirtualScreenBounds(out int vx, out int vy, out int vw, out int vh)) return false;
                string spanPath = dw.GetWallpaper(null) ?? "";
                entries.Add(new Entry
                {
                    X = vx, Y = vy, W = vw, H = vh,
                    Path = spanPath, Mode = mode, Background = bg,
                });
                signature = "com-span|" + vx + "," + vy + "," + vw + "," + vh + "|" + mode + "|" + bg + "|" +
                    spanPath + "|" + FileStamp(spanPath);
                return true;
            }

            uint count = dw.GetMonitorDevicePathCount();
            var sig = new System.Text.StringBuilder("com|" + mode + "|" + bg);
            for (uint i = 0; i < count; i++)
            {
                string id = dw.GetMonitorDevicePathAt(i);
                if (string.IsNullOrEmpty(id)) continue;
                RECT r;
                dw.GetMonitorRECT(id, out r);
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w <= 0 || h <= 0) continue;
                string path = "";
                try { path = dw.GetWallpaper(id) ?? ""; } catch { }
                if (path.Length == 0) path = GetFallbackWallpaperPath();
                entries.Add(new Entry
                {
                    X = r.Left, Y = r.Top, W = w, H = h,
                    Path = path, Mode = mode, Background = bg,
                });
                sig.Append('|').Append(r.Left).Append(',').Append(r.Top).Append(',').Append(w).Append(',').Append(h)
                   .Append(',').Append(path).Append(',').Append(FileStamp(path));
            }

            // 【单显示器优先用系统预渲染成品】见 FindCachedRender 的注释：那是 Windows 实际显示的
            //   那一张（已按当前契合度缩放裁切到屏幕尺寸），1:1 贴上去能彻底避开"自行复算"的偏差
            //   （填充 + 图片比例与屏幕不一致时的裁切偏移、DPI / EXIF / 缩放滤波差异等）。
            if (entries.Count == 1)
            {
                string cached = FindCachedRender(entries[0].W, entries[0].H);
                if (cached.Length > 0)
                {
                    entries[0].Path = cached;
                    entries[0].Mode = (int)PositionMode.Stretch;   // 尺寸已等于屏幕，Stretch = 原样 1:1
                }
                sig.Append("|cache=").Append(cached).Append(',').Append(cached.Length > 0 ? FileStamp(cached) : "");
            }
            else
            {
                // 多显示器：按尺寸各取各的成品；同尺寸会撞名（无法区分是哪块屏），那种情况继续走几何复算
                foreach (var e in entries)
                {
                    string cached = FindCachedRender(e.W, e.H);
                    if (cached.Length == 0) continue;
                    if (entries.Exists(o => !ReferenceEquals(o, e) && o.W == e.W && o.H == e.H)) continue;
                    e.Path = cached;
                    e.Mode = (int)PositionMode.Stretch;
                    sig.Append("|cache=").Append(cached).Append(',').Append(FileStamp(cached));
                }
            }
            signature = sig.ToString();
            return entries.Count > 0;
        }
        catch
        {
            entries.Clear();
            return false;
        }
        finally
        {
            if (dw != null) { try { Marshal.ReleaseComObject(dw); } catch { } }
        }
    }

    /// <summary>
    /// 找 Windows 自己预渲染的壁纸成品：<c>%APPDATA%\Microsoft\Windows\Themes\CachedFiles\CachedImage_{W}_{H}_POS*.jpg</c>。
    /// 它就是系统**实际显示**的那一张（已按当前契合度缩放/裁切到该显示器的物理尺寸），
    /// 因此直接 1:1 贴上去永远与真实桌面逐像素对齐，不需要我们再复算任何缩放规则。
    /// 只在"缓存尺寸与该显示器完全一致"时采用（分辨率变了名字就变了，天然不会误用旧缓存）；
    /// 取最新的一份以跟上换壁纸。找不到则返回空串，调用方回退到几何计算。
    /// </summary>
    static string FindCachedRender(int w, int h)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Themes", "CachedFiles");
            if (!Directory.Exists(dir)) return "";
            string best = "";
            DateTime bestTime = DateTime.MinValue;
            foreach (var file in Directory.EnumerateFiles(dir, "CachedImage_*.jpg"))
            {
                var parts = Path.GetFileNameWithoutExtension(file).Split('_');
                if (parts.Length < 4) continue;
                if (!int.TryParse(parts[1], out int cw) || !int.TryParse(parts[2], out int ch)) continue;
                if (cw != w || ch != h) continue;
                var t = File.GetLastWriteTimeUtc(file);
                if (t > bestTime) { bestTime = t; best = file; }
            }
            return best;
        }
        catch { return ""; }
    }

    /// <summary>壁纸文件的时间戳（用于发现"换壁纸"）；取不到时用空串（此时只靠路径变化判定）。</summary>
    static string FileStamp(string path)
    {
        try { return File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture); }
        catch { return ""; }
    }

    static string GetFallbackWallpaperPath()
    {
        var sb = new System.Text.StringBuilder(1024);
        try
        {
            if (SystemParametersInfo(SPI_GETDESKWALLPAPER, sb.Capacity, sb, 0) && sb.Length > 0) return sb.ToString();
        }
        catch { }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            return key?.GetValue("Wallpaper") as string ?? "";
        }
        catch { }
        return "";
    }

    static PositionMode GetFallbackPositionMode(out bool tile)
    {
        tile = false;
        string style = "", tileValue = "";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            style = key?.GetValue("WallpaperStyle") as string ?? "";
            tileValue = key?.GetValue("TileWallpaper") as string ?? "";
        }
        catch { }
        if (tileValue == "1" && (style.Length == 0 || style == "0")) { tile = true; return PositionMode.Center; }
        return style switch
        {
            "2" => PositionMode.Stretch,
            "6" => PositionMode.Fit,
            "10" => PositionMode.Fill,
            "22" => PositionMode.Span,
            _ => PositionMode.Center,
        };
    }

    static uint GetFallbackBackgroundColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            if (key?.GetValue("Background") is string s)
            {
                var parts = s.Split(' ');
                if (parts.Length >= 3 &&
                    byte.TryParse(parts[0], out byte r) &&
                    byte.TryParse(parts[1], out byte g) &&
                    byte.TryParse(parts[2], out byte b))
                    return (uint)(b << 16 | g << 8 | r);   // COLORREF = 0x00BBGGRR
            }
        }
        catch { }
        return 0;
    }

    static bool TryGetVirtualScreenBounds(out int x, out int y, out int w, out int h)
    {
        x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return w > 0 && h > 0;
    }

    // ==================================== 画布合成（一次性） ====================================

    static MonitorCanvas Compose(Entry e, SourceImage img)
    {
        var canvas = new MonitorCanvas
        {
            Left = e.X, Top = e.Y, Width = e.W, Height = e.H,
            Bgra = new byte[e.W * e.H * 4],
        };
        FillBackground(canvas.Bgra, e.Background, canvas.Bgra.Length);

        switch ((PositionMode)e.Mode)
        {
            case PositionMode.Fill:
            case PositionMode.Span:
                {
                    double s = Math.Max((double)e.W / img.Width, (double)e.H / img.Height);
                    double dw = img.Width * s, dh = img.Height * s;
                    DrawScaled(img, canvas, (e.W - dw) / 2, (e.H - dh) / 2, dw, dh);
                    break;
                }
            case PositionMode.Fit:
                {
                    double s = Math.Min((double)e.W / img.Width, (double)e.H / img.Height);
                    double dw = img.Width * s, dh = img.Height * s;
                    DrawScaled(img, canvas, (e.W - dw) / 2, (e.H - dh) / 2, dw, dh);
                    break;
                }
            case PositionMode.Stretch:
                DrawScaled(img, canvas, 0, 0, e.W, e.H);
                break;
            case PositionMode.Center:
                DrawScaled(img, canvas, (e.W - img.Width) / 2.0, (e.H - img.Height) / 2.0, img.Width, img.Height);
                break;
            case PositionMode.Tile:
                for (int ty = 0; ty < e.H; ty += img.Height)
                    for (int tx = 0; tx < e.W; tx += img.Width)
                        DrawScaled(img, canvas, tx, ty, img.Width, img.Height);
                break;
            default:
                DrawScaled(img, canvas, 0, 0, e.W, e.H);
                break;
        }
        return canvas;
    }

    static void FillBackground(byte[] bgra, uint colorRef, int length)
    {
        byte r = (byte)(colorRef & 0xFF);
        byte g = (byte)((colorRef >> 8) & 0xFF);
        byte b = (byte)((colorRef >> 16) & 0xFF);
        for (int i = 0; i + 3 < length; i += 4)
        {
            bgra[i] = b; bgra[i + 1] = g; bgra[i + 2] = r; bgra[i + 3] = 255;
        }
    }

    /// <summary>把单个像素写成 COLORREF 颜色（BGRA，不透明）。</summary>
    static void WriteColor(byte[] bgra, int offset, uint colorRef)
    {
        bgra[offset] = (byte)(colorRef >> 16);
        bgra[offset + 1] = (byte)((colorRef >> 8) & 0xFF);
        bgra[offset + 2] = (byte)(colorRef & 0xFF);
        bgra[offset + 3] = 255;
    }

    /// <summary>把整张图按双线性缩放画到画布上的 (x0,y0,dw,dh) 矩形（超出画布的部分自动裁剪）。</summary>
    static void DrawScaled(SourceImage img, MonitorCanvas canvas, double x0, double y0, double dw, double dh)
    {
        if (dw <= 0.5 || dh <= 0.5) return;
        int cx0 = Math.Max(0, (int)Math.Floor(x0));
        int cy0 = Math.Max(0, (int)Math.Floor(y0));
        int cx1 = Math.Min(canvas.Width, (int)Math.Ceiling(x0 + dw));
        int cy1 = Math.Min(canvas.Height, (int)Math.Ceiling(y0 + dh));
        if (cx1 <= cx0 || cy1 <= cy0) return;

        double stepX = img.Width / dw, stepY = img.Height / dh;
        var dst = canvas.Bgra;
        int stride = canvas.Width * 4;
        int maxX = img.Width - 1, maxY = img.Height - 1;

        for (int y = cy0; y < cy1; y++)
        {
            double v = (y + 0.5 - y0) * stepY - 0.5;
            int vy0 = (int)Math.Floor(v);
            double fy = v - vy0;
            int y0i = Math.Clamp(vy0, 0, maxY) * img.Width;
            int y1i = Math.Clamp(vy0 + 1, 0, maxY) * img.Width;
            int o = y * stride + cx0 * 4;
            for (int x = cx0; x < cx1; x++, o += 4)
            {
                double u = (x + 0.5 - x0) * stepX - 0.5;
                int vx0 = (int)Math.Floor(u);
                double fx = u - vx0;
                int x0i = Math.Clamp(vx0, 0, maxX);
                int x1i = Math.Clamp(vx0 + 1, 0, maxX);

                int i00 = (y0i + x0i) * 4, i10 = (y0i + x1i) * 4;
                int i01 = (y1i + x0i) * 4, i11 = (y1i + x1i) * 4;
                var src = img.Bgra;
                for (int c = 0; c < 3; c++)
                {
                    double top = src[i00 + c] + (src[i10 + c] - src[i00 + c]) * fx;
                    double bottom = src[i01 + c] + (src[i11 + c] - src[i01 + c]) * fx;
                    dst[o + c] = (byte)Math.Clamp((int)Math.Round(top + (bottom - top) * fy), 0, 255);
                }
                dst[o + 3] = 255;   // 壁纸恒为不透明，避免半透明像素把玻璃带灰
            }
        }
    }

    /// <summary>解码壁纸文件为 BGRA。文件缺失 / 格式不支持（动态壁纸等）返回 null。</summary>
    static SourceImage? LoadImage(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var bmp = new Bitmap(fs);
            int w = bmp.PixelSize.Width, h = bmp.PixelSize.Height;
            if (w <= 0 || h <= 0) return null;

            var buf = new byte[w * h * 4];
            var handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try { bmp.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), buf.Length, w * 4); }
            finally { handle.Free(); }

            // Avalonia 通常解成 Bgra8888；少数解码器给 Rgba8888，需要交换 R/B（否则玻璃整体偏红/偏蓝）
            if (bmp.Format == PixelFormat.Rgba8888)
            {
                for (int i = 0; i + 3 < buf.Length; i += 4)
                {
                    (buf[i], buf[i + 2]) = (buf[i + 2], buf[i]);
                }
            }
            return new SourceImage { Bgra = buf, Width = w, Height = h };
        }
        catch { return null; }
    }
}
#else
using System;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>非 Windows 平台的空实现（壁纸折射源仅 Windows 可用）。</summary>
public static class FloatScheduleWallpaperSource
{
    public static int Generation => 0;

    public static void Poll() { }

    public static bool TryFillRegion(int x, int y, int w, int h, byte[] dst) => false;
}
#endif
