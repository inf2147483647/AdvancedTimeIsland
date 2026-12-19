// 悬浮窗"桌面图标层"宿主（共享层：进程内悬浮窗 + 独立进程子进程共用同一份源码）。
//
// 目标：把悬浮窗 SetParent 到"承载桌面图标列表（SHELLDLL_DefView）"的那个顶层窗口，
//   让它与桌面图标同处一层 —— 不遮挡普通窗口、不会被 Win+D / 显示桌面隐藏、也不会被应用窗口盖住。
//   这是"置底(HWND_BOTTOM)"做不到的：HWND_BOTTOM 只压到普通窗口之下，仍在桌面 Shell 之上，会遮住桌面图标。
//
// 宿主窗口的判定（与动态壁纸类工具一致）：
//   1) 常规 Win10 / Win11：Progman 直接挂着 SHELLDLL_DefView；
//   2) 被 0x052C 拆分过桌面的 Win10：图标列表被移到某个顶层 WorkerW（内含 SHELLDLL_DefView）；
//   3) Win11 24H2：WorkerW 变成 Progman 的子窗口，DefView 可能藏在其内部 → 兜底仍用 Progman
//      （Progman 本身就是桌面顶层窗口，挂上去依然处于图标同层）。
//   千万不要用"壁纸层"WorkerW：那在图标之下，会遮住壁纸（动态壁纸工具的目标，不是这里的目标）。
//
// 已知限制（改动前务必阅读）：
//   * 宿主属于 explorer.exe：explorer 重启会连带销毁其子窗口 → 悬浮窗随之消失，需要重建；
//   * 跨进程 SetParent 会让系统"强制重置"本进程的 DPI 感知模式（Win10 1703+ 文档行为）；
//   * 子窗口坐标相对宿主**客户区**：宿主只覆盖主显示器，落在其它显示器上的部分会被裁剪
//     （调用方用 ClampIntoHost 把窗口拉回宿主范围内）；
//   * 子窗口没有 DWM 投影/圆角，窗口级云母 / 亚克力等背板可能失效。
#if WINDOWS
using System;
using System.Runtime.InteropServices;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 桌面宿主：发现 / 挂接 / 摘除 <c>SHELLDLL_DefView</c> 所在的桌面窗口（Progman / WorkerW）。
/// 两种层级：图标层（Progman 或含图标列表的 WorkerW）与更靠底的壁纸层（图标宿主之后、不含
/// <c>SHELLDLL_DefView</c> 的 WorkerW，挂上去会盖住壁纸）。
/// 全部方法幂等、无异常抛出（失败通过返回值 + failure 文案表达）。
/// </summary>
public static class FloatScheduleDesktopHost
{
    const int GWL_STYLE = -16;
    const int WS_CHILD = 0x40000000;
    const int WS_POPUP = unchecked((int)0x80000000);

    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOZORDER = 0x0004;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;

    // 0x052C：未文档化的桌面拆分消息。发给 Progman 后系统会把"壁纸"与"图标"拆到两个 WorkerW，
    // Wallpaper Engine / Lively 都靠它拿到位于图标之下的那层 WorkerW。
    const uint WM_SPAWN_WORKER = 0x052C;
    const uint SMTO_NORMAL = 0x0000;

    static readonly IntPtr HWND_TOP = IntPtr.Zero;

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);
    [DllImport("user32.dll")]
    static extern IntPtr GetParent(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    // 进入桌面层前的原始窗口样式：摘除时精确还原（否则窗口会永久带着 WS_CHILD 回不到顶层）
    static IntPtr _styleHwnd;
    static int _savedStyle;
    // 上次向 Progman 发 0x052C 的节拍（限频：该消息会重构桌面窗口树）
    static long _lastWorkerSpawnTick;

    // EnumWindows 期间的结果（同步回调，静态字段足够），委托单独持有防 GC 回收
    static IntPtr _enumFound;
    static readonly EnumWindowsProc _enumProc = EnumCallback;

    /// <summary>当前平台是否支持（仅 Windows）。</summary>
    public static bool IsSupported => true;

    /// <summary>窗口是否已挂在桌面图标宿主下。</summary>
    public static bool IsAttached(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var parent = GetParent(hwnd);
        if (parent == IntPtr.Zero) return false;
        return GetClassNameOf(parent) is "Progman" or "WorkerW";
    }

    /// <summary>
    /// 把窗口挂到桌面图标宿主下（幂等）。
    /// 保持屏幕矩形不变：SetParent 只改相对坐标 → 这里按宿主客户区原点补偿一次偏移。
    /// </summary>
    public static bool TryAttach(IntPtr hwnd, out string failure)
    {
        failure = "";
        if (hwnd == IntPtr.Zero) { failure = "窗口句柄无效"; return false; }

        var host = FindIconHost();
        if (host == IntPtr.Zero) { failure = "未找到桌面图标宿主窗口（Progman / WorkerW）"; return false; }
        return AttachTo(hwnd, host, out failure);
    }

    /// <summary>是否已挂接到**指定**层级（false=图标层，true=壁纸层）。两层宿主都是 Progman/WorkerW，必须区分。</summary>
    public static bool IsAttachedToLevel(IntPtr hwnd, bool wallpaperLevel)
        => wallpaperLevel ? IsAttachedWallpaperLevel(hwnd) : IsAttached(hwnd) && !IsAttachedWallpaperLevel(hwnd);

    /// <summary>
    /// 窗口是否已挂在「壁纸层」（图标之下、壁纸之上）：宿主是**不含**图标列表的 WorkerW。
    /// 挂到 Progman（Win11 24H2 兜底）时算作图标层，不算壁纸层。
    /// </summary>
    public static bool IsAttachedWallpaperLevel(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var parent = GetParent(hwnd);
        if (parent == IntPtr.Zero) return false;
        return GetClassNameOf(parent) == "WorkerW" && !HasDefView(parent);
    }

    /// <summary>
    /// 把窗口挂到「壁纸层」（比桌面图标层更靠底：会盖住壁纸，也永不遮挡图标与任何应用窗口）。
    /// 做法同 Wallpaper Engine / Lively：先向 Progman 发 <c>0x052C</c> 让系统把壁纸与图标拆成
    /// 两个 WorkerW，再挂到图标宿主之后那个（不含 SHELLDLL_DefView 的）WorkerW 下。
    /// 该层之下只有壁纸，因此液态玻璃的折射源同样取壁纸位图。
    /// </summary>
    public static bool TryAttachWallpaperLevel(IntPtr hwnd, out string failure)
    {
        failure = "";
        if (hwnd == IntPtr.Zero) { failure = "窗口句柄无效"; return false; }

        var host = FindWallpaperHost();
        if (host == IntPtr.Zero)
        {
            failure = "未找到壁纸层宿主窗口（WorkerW，桌面壁纸与图标可能未拆分）";
            return false;
        }
        return AttachTo(hwnd, host, out failure);
    }

    /// <summary>把窗口挂到指定宿主（保持屏幕矩形不变；幂等）。</summary>
    static bool AttachTo(IntPtr hwnd, IntPtr host, out string failure)
    {
        failure = "";
        if (GetParent(hwnd) == host) return true;

        // GetWindowRect 对子窗口同样返回**屏幕坐标**，可直接作为补偿基准
        if (!GetWindowRect(hwnd, out var rect)) { failure = "GetWindowRect 失败"; return false; }

        int style = (int)(long)GetWindowLong(hwnd, GWL_STYLE);
        if (_styleHwnd != hwnd || (style & WS_CHILD) == 0)
        {
            _styleHwnd = hwnd;
            _savedStyle = style;
        }

        SetWindowLong(hwnd, GWL_STYLE, (IntPtr)((style & ~WS_POPUP) | WS_CHILD));
        SetParent(hwnd, host);
        if (GetParent(hwnd) != host)
        {
            failure = "SetParent 失败（err=" + Marshal.GetLastWin32Error() + "）";
            RestoreStyle(hwnd);
            return false;
        }

        // 屏幕坐标 → 宿主客户区相对坐标（宿主客户区原点一般是 (0,0)，但不要假设）
        var origin = new POINT { X = 0, Y = 0 };
        ClientToScreen(host, ref origin);
        SetWindowPos(hwnd, IntPtr.Zero, rect.Left - origin.X, rect.Top - origin.Y, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

        // 重挂进来的窗口默认落在同级 z 序之外（会被 SHELLDLL_DefView 盖住）→ 显式提到同级最上层
        SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        return true;
    }

    /// <summary>摘除桌面图标层：恢复为顶层窗口（WS_CHILD → 原样式）并保持屏幕矩形不变。幂等。</summary>
    public static void Detach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (GetParent(hwnd) == IntPtr.Zero) return;   // 本来就没嵌入

        GetWindowRect(hwnd, out var rect);            // 屏幕坐标（子窗口语义一致）
        SetParent(hwnd, IntPtr.Zero);
        RestoreStyle(hwnd);
        SetWindowPos(hwnd, IntPtr.Zero, rect.Left, rect.Top, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// 取窗口左上角的屏幕坐标（物理像素）。子窗口的 GetWindowRect 语义同样是屏幕坐标。
    /// </summary>
    public static bool TryGetWindowScreenTopLeft(IntPtr hwnd, out int x, out int y)
    {
        x = y = 0;
        if (hwnd == IntPtr.Zero) return false;
        if (!GetWindowRect(hwnd, out var rect)) return false;
        x = rect.Left;
        y = rect.Top;
        return true;
    }

    /// <summary>
    /// 把窗口移动到指定屏幕坐标（物理像素）。嵌入桌面/壁纸层后窗口是 WS_CHILD，
    /// SetWindowPos 的 x/y 是相对父窗口客户区的坐标：这里先按父客户区原点换算，
    /// 避免直接写入屏幕坐标导致位移偏移、位置回报错乱（"嵌入后无法记忆位置"的根因）。
    /// </summary>
    public static bool TrySetWindowScreenTopLeft(IntPtr hwnd, int screenX, int screenY)
    {
        if (hwnd == IntPtr.Zero) return false;
        int x = screenX, y = screenY;
        var parent = GetParent(hwnd);
        if (parent != IntPtr.Zero)
        {
            var pt = new POINT { X = screenX, Y = screenY };
            if (!ScreenToClient(parent, ref pt)) return false;
            x = pt.X;
            y = pt.Y;
        }
        return SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// 把窗口拉回宿主客户区范围内（桌面宿主只覆盖主显示器，越界部分会被裁剪成不可见）。
    /// 返回 true 表示发生过位移。
    /// </summary>
    public static bool ClampIntoHost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var host = GetParent(hwnd);
        if (host == IntPtr.Zero) return false;
        if (!GetClientRect(host, out var client)) return false;
        if (!GetWindowRect(hwnd, out var wr)) return false;

        var origin = new POINT { X = 0, Y = 0 };
        ClientToScreen(host, ref origin);

        // 宿主客户区比窗口还小时不做任何拉动：壁纸层宿主（WorkerW）有些环境只有一小块或尚未布局，
        // 此时 clamp 会把窗口硬顶到 (0,0)，比"暂时越界"更糟。
        int winW = wr.Right - wr.Left, winH = wr.Bottom - wr.Top;
        if (client.Right < winW || client.Bottom < winH) return false;

        int relLeft = wr.Left - origin.X;
        int relTop = wr.Top - origin.Y;
        int maxX = Math.Max(0, client.Right - winW);
        int maxY = Math.Max(0, client.Bottom - winH);
        int nx = Math.Clamp(relLeft, 0, maxX);
        int ny = Math.Clamp(relTop, 0, maxY);
        if (nx == relLeft && ny == relTop) return false;

        SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        return true;
    }

    static void RestoreStyle(IntPtr hwnd)
    {
        if (_styleHwnd != hwnd) return;
        SetWindowLong(hwnd, GWL_STYLE, (IntPtr)_savedStyle);
        _styleHwnd = IntPtr.Zero;
    }

    /// <summary>找承载桌面图标列表的顶层窗口（见文件头的三种形态）。</summary>
    static IntPtr FindIconHost()
    {
        var progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero && HasDefView(progman)) return progman;

        _enumFound = IntPtr.Zero;
        EnumWindows(_enumProc, IntPtr.Zero);
        if (_enumFound != IntPtr.Zero) return _enumFound;

        // 24H2 兜底：WorkerW 已下移到 Progman 内部，EnumWindows 看不到宿主，Progman 本身仍是桌面顶层窗口
        return progman;
    }

    static bool EnumCallback(IntPtr hwnd, IntPtr lParam)
    {
        if (FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
        {
            _enumFound = hwnd;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 找「壁纸层」宿主：图标宿主之后那个不含图标列表的顶层 WorkerW（壁纸由它绘制）。
    /// 找不到时先发一次 0x052C 触发桌面拆分再找；24H2 的 WorkerW 已下移进 Progman 内部，
    /// 故最后退化为枚举 Progman 的直接子窗口。
    /// </summary>
    static IntPtr FindWallpaperHost()
    {
        long now = Environment.TickCount64;
        var progman = FindWindow("Progman", null);
        // 0x052C 会改变桌面结构（拆分壁纸与图标），只在"没找到宿主"时限频补发（10s 一次），
        // 否则挂接失败重试（2 次/秒）会把 shell 刷爆。
        if (progman != IntPtr.Zero && now - _lastWorkerSpawnTick > 10_000)
        {
            _lastWorkerSpawnTick = now;
            // 拆分桌面：wParam=0xD/lParam=0x1 是 Lively 实测可用的参数，随后再补一次全零调用兼容旧系统
            SendMessageTimeout(progman, WM_SPAWN_WORKER, new IntPtr(0xD), new IntPtr(0x1),
                SMTO_NORMAL, 200, out _);
            SendMessageTimeout(progman, WM_SPAWN_WORKER, IntPtr.Zero, IntPtr.Zero,
                SMTO_NORMAL, 200, out _);
        }

        // 1) 常规形态：图标宿主（含 SHELLDLL_DefView）之后的同级 WorkerW 即壁纸层
        var iconHost = FindIconHost();
        if (iconHost != IntPtr.Zero)
        {
            var next = FindWindowEx(IntPtr.Zero, iconHost, "WorkerW", null);
            if (next != IntPtr.Zero && !HasDefView(next)) return next;
        }

        // 2) 24H2：WorkerW 是 Progman 的子窗口，取第一个不含图标列表的那个
        if (progman != IntPtr.Zero)
        {
            var child = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            while (child != IntPtr.Zero)
            {
                if (!HasDefView(child)) return child;
                child = FindWindowEx(progman, child, "WorkerW", null);
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>该窗口内（含一层子窗口，兼容 24H2 的 WorkerW 嵌套）是否存在桌面图标列表。</summary>
    static bool HasDefView(IntPtr hwnd)
    {
        if (FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return true;
        var child = IntPtr.Zero;
        while ((child = FindWindowEx(hwnd, child, null, null)) != IntPtr.Zero)
            if (FindWindowEx(child, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return true;
        return false;
    }

    static string GetClassNameOf(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(64);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }
}
#else
using System;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>非 Windows 平台的空实现（桌面图标层仅 Windows 可用）。</summary>
public static class FloatScheduleDesktopHost
{
    public static bool IsSupported => false;

    public static bool IsAttached(IntPtr hwnd) => false;

    public static bool IsAttachedToLevel(IntPtr hwnd, bool wallpaperLevel) => false;

    public static bool IsAttachedWallpaperLevel(IntPtr hwnd) => false;

    public static bool TryAttachWallpaperLevel(IntPtr hwnd, out string failure)
    {
        failure = "壁纸层仅支持 Windows";
        return false;
    }

    public static bool TryAttach(IntPtr hwnd, out string failure)
    {
        failure = "桌面图标层仅支持 Windows";
        return false;
    }

    public static void Detach(IntPtr hwnd) { }

    public static bool ClampIntoHost(IntPtr hwnd) => false;
}
#endif
