// 悬浮窗拖动的 Win32 原生实现（触摸 / 笔）。
//
// 【为什么不用 Avalonia 的指针事件】非置顶层为了不抢焦点、不被系统提升 z 序，窗口带 WS_EX_NOACTIVATE，
//   触摸输入在"激活迁移"时会被系统取消指针流：Avalonia 里的表现是 Moved 事件突然消失、永远等不到
//   PointerReleased —— 于是"按着不动 / 手指拿开了还粘着走 / 点一下别处窗口瞬移"。
//
// 【这里怎么做】直接子类化窗口过程，接管 WM_POINTERDOWN / WM_POINTERUPDATE / WM_POINTERUP：
//   按下时 SetCapture 建立本窗口的指针捕获（这是 Win32 的语义，跟窗口能否激活无关），
//   之后每一帧用 GetPointerInfo 取**手指在屏幕上的物理像素位置**算位移，移动逻辑交给宿主。
//   鼠标拖动仍走 Avalonia 原路径（它一直是好的），这里只吞触摸/笔的消息。
//
// 只允许 System（DllImport 属于 System），与主项目、子进程同源编译。
using System;
using System.Runtime.InteropServices;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

public sealed class FloatScheduleNativeDrag
{
    const int GWLP_WNDPROC = -4;
    const int WM_CAPTURECHANGED = 0x0215;
    const int WM_POINTERDOWN = 0x0246;
    const int WM_POINTERUPDATE = 0x0247;
    const int WM_POINTERUP = 0x0248;
    const int WM_POINTERCAPTURECHANGED = 0x024C;

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int inputState;
        public uint dwKeyStates;
        public ulong performanceCount;
        public int buttonChangeType;
    }

    delegate IntPtr WndProcDelegate(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value);
    [DllImport("user32.dll")] static extern IntPtr CallWindowProc(IntPtr prev, IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO info);

    /// <summary>按下：参数为手指的屏幕物理像素坐标（宿主据此记录拖动锚点）。</summary>
    public Action<int, int>? Begin { get; set; }
    /// <summary>移动：参数为手指的屏幕物理像素坐标。</summary>
    public Action<int, int>? Move { get; set; }
    /// <summary>抬手：宿主据此收尾。</summary>
    public Action? End { get; set; }
    /// <summary>是否允许开始拖动（点击穿透 / 隐藏动画期间应返回 false）。</summary>
    public Func<bool>? CanStart { get; set; }

    IntPtr _hwnd;
    IntPtr _prevProc;
    WndProcDelegate? _proc;      // 必须持有引用，否则会被 GC 回收 → 崩溃
    bool _dragging;

    /// <summary>挂接子类化。重复调用是幂等的。</summary>
    public void Attach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || hwnd == _hwnd) return;
        Detach();
        _proc = WndProc;
        _prevProc = SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));
        _hwnd = hwnd;
    }

    /// <summary>卸下子类化（窗口销毁前调用）。</summary>
    public void Detach()
    {
        if (_hwnd != IntPtr.Zero && _prevProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _prevProc);
        }
        _hwnd = IntPtr.Zero;
        _prevProc = IntPtr.Zero;
        _proc = null;
        _dragging = false;
    }

    IntPtr WndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_POINTERDOWN:
                if (TryGetPointerPosition(wParam, out int x0, out int y0) && (CanStart?.Invoke() ?? true))
                {
                    SetCapture(hWnd);
                    _dragging = true;
                    Begin?.Invoke(x0, y0);
                    return IntPtr.Zero;   // 吞掉：不再交给 Avalonia（避免两套拖动打架）
                }
                break;

            case WM_POINTERUPDATE:
                if (_dragging && TryGetPointerPosition(wParam, out int x1, out int y1))
                {
                    Move?.Invoke(x1, y1);
                    return IntPtr.Zero;
                }
                break;

            case WM_POINTERUP:
            case WM_POINTERCAPTURECHANGED:
            case WM_CAPTURECHANGED:
                if (_dragging)
                {
                    _dragging = false;
                    try { ReleaseCapture(); } catch { }
                    End?.Invoke();
                    if (msg != WM_CAPTURECHANGED) return IntPtr.Zero;
                }
                break;
        }
        return CallWindowProc(_prevProc, hWnd, msg, wParam, lParam);
    }

    /// <summary>从消息参数里取指针 id 并查询它的屏幕像素位置（触摸不会移动系统光标，必须走 GetPointerInfo）。</summary>
    static bool TryGetPointerPosition(IntPtr wParam, out int x, out int y)
    {
        x = y = 0;
        uint id = (uint)((long)wParam & 0xFFFF);
        if (!GetPointerInfo(id, out var info)) return false;
        x = info.ptPixelLocation.X;
        y = info.ptPixelLocation.Y;
        return true;
    }
}
