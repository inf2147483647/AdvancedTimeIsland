// 悬浮窗触摸 / 数位笔拖动的 Win32 原生兜底钩子（Windows）。
//
// 为什么需要它：
//   部分触摸设备（尤其置底 = WS_EX_NOACTIVATE 的窗口、嵌入桌面/壁纸层的 explorer 子窗口）上，
//   Avalonia 的触摸 PointerCapture / PointerMoved 会在按下后很快丢失，表现为「手指按着一动不动」。
//   实测在 WS_EX_NOACTIVATE 的不可激活窗口上，Windows 不会投递 WM_POINTERDOWN/UPDATE/UP，
//   而是把触摸提升成带 MI_WP_SIGNATURE(0xFF515700) 签名的鼠标消息：
//     WM_LBUTTONDOWN / WM_MOUSEMOVE(MK_LBUTTON) / WM_LBUTTONUP。
//   因此这里在窗口过程最外层同时接管三条原生路径：
//     · 可激活窗口：WM_POINTERDOWN / WM_POINTERUPDATE / WM_POINTERUP（lParam 即物理屏幕坐标，
//       被接管的触点不再交给 Avalonia，返回 0，两套拖动不会打架）；
//     · 不可激活窗口：带触摸签名的提升鼠标消息（lParam 是客户区坐标，ClientToScreen 换算后拖动，
//       同样返回 0 吞掉，不交给 Avalonia）；按下时 SetCapture、收尾时 ReleaseCapture，避免手指移出
//       窗口 / 窗口被夹在屏幕边缘时丢失 MOVE/UP 导致 _active 卡死（之后所有触摸都被忽略）；
//     · 老式触摸消息 WM_TOUCH（Avalonia 在 Win8+ 会忽略它，部分触摸驱动 / 白板仍按这条链路投递）；
//   真实鼠标没有触摸签名，仍完全走 Avalonia 原路径。
//   任何一条路径丢 UP（真机常见）都不能让状态卡死：新的按下会先干净收尾上一次手势再重新起拖，
//   WM_POINTER 拖动中途被系统改以提升鼠标送达时直接接管继续拖（不重新锚定）。
//   WM_POINTER 路径另带 15ms 看门狗：若系统中途不再投递 WM_POINTERUPDATE（捕获被系统改派 /
//   流被取消但手指未抬），用 GetPointerInfo 轮询该 pointerId 的真实位置继续跟手，确认离开接触
//   或查询持续失败后才收尾。提升鼠标路径按下时显式 SetCapture，捕获被改派/取消或收到
//   WM_CANCELMODE 时收尾。
//
// 注意：WM_POINTER* 消息号与 POINTER_INFO 结构布局必须与 winuser.h 完全一致——
//   旧版把 WM_POINTERUPDATE 误写成 0x0247（实际 0x0247 是 WM_POINTERUP），
//   且 POINTER_INFO 多写了不存在的 sourceDeviceHandle / displayId 导致字段错位，
//   是上一轮「WM_POINTER 原生拖动失效」的真正原因；但只接管 WM_POINTER 仍漏掉了
//   不可激活窗口上的触摸提升鼠标消息，所以置底/嵌入层真机触摸依旧拖不动。
using System;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

internal sealed class FloatSchedulePointerDragHook : IDisposable
{
    // winuser.h：WM_POINTERUPDATE 0x0245、WM_POINTERDOWN 0x0246、WM_POINTERUP 0x0247
    const uint WM_POINTERUPDATE = 0x0245;
    const uint WM_POINTERDOWN = 0x0246;
    const uint WM_POINTERUP = 0x0247;
    const uint WM_POINTERCAPTURECHANGED = 0x024C;
    const uint WM_TOUCH = 0x0240;
    const uint WM_MOUSEMOVE = 0x0200;
    const uint WM_LBUTTONDOWN = 0x0201;
    const uint WM_LBUTTONUP = 0x0202;
    const uint WM_LBUTTONDBLCLK = 0x0203;
    const uint WM_CAPTURECHANGED = 0x0215;
    const uint WM_CANCELMODE = 0x001F;
    const int MK_LBUTTON = 0x0001;
    const long TOUCH_PROMOTED_MOUSE_SIGNATURE = 0xFF515700L;
    const long TOUCH_PROMOTED_MOUSE_SIGNATURE_MASK = 0xFFFFFF00L;
    const int GWLP_WNDPROC = -4;

    const uint PT_TOUCH = 2;
    const uint PT_PEN = 3;
    const uint POINTER_FLAG_INCONTACT = 0x00000004;
    const uint POINTER_FLAG_CANCELED = 0x00008000;
    const uint POINTER_FLAG_DOWN = 0x00010000;
    const uint POINTER_FLAG_UP = 0x00040000;

    // WM_TOUCH：老式触摸消息（部分触摸驱动 / 白板仍按这条链路投递，Avalonia 在 Win8+ 会忽略它）
    const uint TOUCHEVENTF_MOVE = 0x0001;
    const uint TOUCHEVENTF_DOWN = 0x0002;
    const uint TOUCHEVENTF_UP = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X;
        public int Y;
    }

    // 与 winuser.h 的 TOUCHINPUT 逐字段对齐（x64 共 48 字节）。x / y 为物理屏幕像素 ×100。
    [StructLayout(LayoutKind.Sequential)]
    struct TOUCHINPUT
    {
        public int x;
        public int y;
        public IntPtr hSource;
        public uint dwID;
        public uint dwFlags;
        public uint dwMask;
        public uint dwTime;
        public IntPtr dwExtraInfo;
        public uint cxContact;
        public uint cyContact;
    }

    // 与 winuser.h 的 POINTER_INFO 逐字段对齐（x64 共 96 字节）。
    // 注意：官方结构里没有 sourceDeviceHandle / displayId，多写这两个字段会让后面所有偏移错位。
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
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>按下：返回 true 表示接管本次拖动（参数为物理屏幕坐标）。</summary>
    public delegate bool DownHandler(int screenX, int screenY);
    public delegate void MoveHandler(int screenX, int screenY);
    public delegate void UpHandler();

    readonly DownHandler _onDown;
    readonly MoveHandler _onMove;
    readonly UpHandler _onUp;

    IntPtr _hwnd;
    IntPtr _oldWndProc;
    WndProcDelegate? _proc;      // 必须持有引用，防止 GC 回收后窗口过程回调悬空
    DispatcherTimer? _watchdog;
    int _pointerId = -1;
    bool _promotedMouseDrag;
    bool _touchDrag;          // 当前拖动由 WM_TOUCH 老式触摸消息驱动
    uint _touchId;            // WM_TOUCH 当前跟踪的触点 id（忽略其余手指）
    bool _captured;           // 提升鼠标路径是否已 SetCapture（收尾时配对 ReleaseCapture）
    bool _active;
    bool _disposed;
    long _lastMessageTick;
    long _fallbackStartTick;
    long _lastPositionChangeTick;
    int _lastX, _lastY;

    public bool IsActive => _active;

    public FloatSchedulePointerDragHook(DownHandler onDown, MoveHandler onMove, UpHandler onUp)
    {
        _onDown = onDown;
        _onMove = onMove;
        _onUp = onUp;
    }

    /// <summary>挂到窗口过程（幂等）。返回是否已在目标窗口上生效。</summary>
    public bool Install(IntPtr hwnd)
    {
        if (_disposed || hwnd == IntPtr.Zero) return false;
        if (_hwnd == hwnd && _proc != null && _oldWndProc != IntPtr.Zero) return true;
        Uninstall();

        var proc = new WndProcDelegate(WndProc);
        var old = SetWndProc(hwnd, Marshal.GetFunctionPointerForDelegate(proc));
        if (old == IntPtr.Zero)
        {
            // 某些窗口样式/平台下 SetWindowLongPtr 失败：保持未安装状态，由 Avalonia 指针路径兜底
            GC.KeepAlive(proc);
            return false;
        }
        _proc = proc;
        _hwnd = hwnd;
        _oldWndProc = old;
        return true;
    }

    /// <summary>外部已结束拖动（例如窗口关闭/设置切换）时清掉内部状态，不回调 UpHandler。</summary>
    public void CancelActive()
    {
        _active = false;
        _pointerId = -1;
        _promotedMouseDrag = false;
        _touchDrag = false;
        _touchId = 0;
        _fallbackStartTick = 0;
        ReleaseCaptureIfHeld();
        StopWatchdog();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelActive();
        Uninstall();
        try { _watchdog?.Stop(); } catch { }
        _watchdog = null;
    }

    void Uninstall()
    {
        try
        {
            if (_hwnd != IntPtr.Zero && _oldWndProc != IntPtr.Zero && IsWindow(_hwnd))
            {
                var mine = _proc != null ? Marshal.GetFunctionPointerForDelegate(_proc) : IntPtr.Zero;
                // 仅当自己仍是最外层窗口过程时才写回；若上面又挂了别的子类（如层级钩子），
                // 交给其 Detach 恢复链路，避免把上层子类直接摘掉。
                if (mine != IntPtr.Zero && GetWndProc(_hwnd) == mine)
                    SetWndProc(_hwnd, _oldWndProc);
            }
        }
        catch { }
        _hwnd = IntPtr.Zero;
        _oldWndProc = IntPtr.Zero;
        _proc = null;
    }

    IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_POINTERDOWN:
                    if (HandleDown(wParam, lParam)) return IntPtr.Zero;
                    break;
                case WM_POINTERUPDATE:
                    if (HandleUpdate(wParam, lParam)) return IntPtr.Zero;
                    break;
                case WM_POINTERUP:
                    if (HandleUp(wParam, lParam)) return IntPtr.Zero;
                    break;
                case WM_POINTERCAPTURECHANGED:
                    if (HandleCaptureChanged(wParam)) return IntPtr.Zero;
                    break;
                // 老式触摸消息：Avalonia 在 Win8+ 会忽略 WM_TOUCH（只走 WM_POINTER），
                // 部分触摸驱动 / 白板仍按这条链路投递，不接管就表现为「触摸完全没反应」。
                case WM_TOUCH:
                    if (HandleTouch(wParam, lParam)) return IntPtr.Zero;
                    break;
                // 非激活窗口（置底 / 嵌入桌面等带 WS_EX_NOACTIVATE 的窗口）上，系统不会投递
                // WM_POINTERDOWN/UPDATE/UP，而是把触摸提升为带触摸签名的鼠标消息。
                case WM_LBUTTONDOWN:
                case WM_LBUTTONDBLCLK:
                    if (HandlePromotedMouseDown(lParam)) return IntPtr.Zero;
                    break;
                case WM_MOUSEMOVE:
                    if (HandlePromotedMouseMove(wParam, lParam)) return IntPtr.Zero;
                    break;
                case WM_LBUTTONUP:
                    if (HandlePromotedMouseUp(lParam)) return IntPtr.Zero;
                    break;
                case WM_CAPTURECHANGED:
                    if (HandleCaptureChanged(wParam)) return IntPtr.Zero;
                    break;
                case WM_CANCELMODE:
                    if (_active && (_promotedMouseDrag || _touchDrag))
                    {
                        Finish();
                        return IntPtr.Zero;
                    }
                    break;
            }
        }
        catch { /* 任何异常都不能打断旧窗口过程 */ }

        try
        {
            return _oldWndProc != IntPtr.Zero
                ? CallWindowProc(_oldWndProc, hWnd, msg, wParam, lParam)
                : DefWindowProc(hWnd, msg, wParam, lParam);
        }
        catch { return IntPtr.Zero; }
    }

    bool HandleDown(IntPtr wParam, IntPtr lParam)
    {
        if (_disposed) return false;
        int id = PointerIdOf(wParam);
        if (id <= 0) return false;
        if (!GetPointerInfo((uint)id, out var info)) return false;
        if (info.pointerType != PT_TOUCH && info.pointerType != PT_PEN) return false;
        // 不同驱动在 WM_POINTERDOWN 上的 pointerFlags 不完全一致：INCONTACT 或 DOWN 任一置位即视为有效按下
        if ((info.pointerFlags & (POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN)) == 0) return false;

        if (_active)
        {
            if (id == _pointerId) return true;                 // 同一指针的重复 DOWN：吞掉
            if (_promotedMouseDrag || _touchDrag)
            {
                // 提升鼠标 / WM_TOUCH 手势可能已经丢了 UP（真机常见），新的按下直接接管
                Finish();
            }
            else
            {
                // 另一个指针按下：旧指针仍在接触中 → 视为第二根手指，不抢拖动；旧指针已抬起/失效 → 收尾后接管
                bool oldAlive = _pointerId > 0 && GetPointerInfo((uint)_pointerId, out var old)
                                && (old.pointerFlags & POINTER_FLAG_INCONTACT) != 0;
                if (oldAlive) return false;
                Finish();
            }
        }

        int x, y;
        if (lParam != IntPtr.Zero) UnpackPoint(lParam, out x, out y);
        else { x = info.ptPixelLocation.X; y = info.ptPixelLocation.Y; }
        return AcceptDown(id, x, y, promotedMouse: false);
    }

    bool AcceptDown(int pointerId, int x, int y, bool promotedMouse)
    {
        bool accepted;
        try { accepted = _onDown(x, y); } catch { accepted = false; }
        if (!accepted) return false;

        _active = true;
        _pointerId = pointerId;
        _promotedMouseDrag = promotedMouse;
        _touchDrag = false;
        long now = Environment.TickCount64;
        _lastMessageTick = now;
        _fallbackStartTick = 0;
        _lastPositionChangeTick = now;
        _lastX = x;
        _lastY = y;
        if (promotedMouse)
        {
            // 提升鼠标路径必须显式 SetCapture：手指移出窗口 / 窗口被 clamp 在屏幕边缘时，
            // 没有捕获的话后续 MOVE / UP 会投递到别的窗口 → 拖动中断且 _active 永久卡死（之后触摸全失效）。
            StopWatchdog();
            CaptureMouse();
        }
        else
        {
            StartWatchdog();
        }
        return true;
    }

    // 非激活窗口（WS_EX_NOACTIVATE）上的触摸会被系统提升成鼠标消息：
    // WM_LBUTTONDOWN / WM_MOUSEMOVE(MK_LBUTTON) / WM_LBUTTONUP，且 GetMessageExtraInfo()
    // 带 MI_WP_SIGNATURE(0xFF515700) 签名。只接管这种带签名的左键拖动，真实鼠标仍交回 Avalonia。
    bool HandlePromotedMouseDown(IntPtr lParam)
    {
        if (_disposed) return false;
        if (!IsTouchPromotedMouseMessage()) return false;
        if (!TryClientToScreen(lParam, out int x, out int y)) return false;

        if (_active)
        {
            if (_promotedMouseDrag)
            {
                // 上一次提升鼠标手势没收到 UP（真机丢消息）→ 先干净收尾，再按本次按下重新起拖，
                // 否则 _active 永远为 true，之后所有触摸都会被忽略（表现为「置底后触摸完全点不动」）。
                Finish();
            }
            else if (!_touchDrag)
            {
                // WM_POINTER 拖动进行中，系统把同一根手指的触摸流改以提升鼠标送达（见小本本）：
                // 不重新锚定，直接接管为提升鼠标路径继续拖。
                AdoptPromotedMouse(x, y);
                return true;
            }
            else
            {
                return false;
            }
        }

        return AcceptDown(-1, x, y, promotedMouse: true);
    }

    void AdoptPromotedMouse(int x, int y)
    {
        _promotedMouseDrag = true;
        _touchDrag = false;
        _pointerId = -1;
        _fallbackStartTick = 0;
        StopWatchdog();
        CaptureMouse();
        _lastX = x;
        _lastY = y;
        try { _onMove(x, y); } catch { }
    }

    bool HandlePromotedMouseMove(IntPtr wParam, IntPtr lParam)
    {
        if (_active && _promotedMouseDrag)
        {
            // 拖动已建立：后续 MOVE 都属于本次手势（个别设备 wParam 不带 MK_LBUTTON，不再据此丢弃）
            if (!TryClientToScreen(lParam, out int x, out int y)) return true;
            ApplyMove(x, y, resetFallback: false);
            return true;
        }
        // 兜底：WM_LBUTTONDOWN 丢失、但带左键的触摸提升 MOVE 已到达 → 以当前位置起拖
        if (!_active && !_disposed
            && (((long)wParam) & MK_LBUTTON) != 0 && IsTouchPromotedMouseMessage())
        {
            if (!TryClientToScreen(lParam, out int x, out int y)) return false;
            return AcceptDown(-1, x, y, promotedMouse: true);
        }
        return false;
    }

    bool HandlePromotedMouseUp(IntPtr lParam)
    {
        if (!_active || !_promotedMouseDrag) return false;
        if (TryClientToScreen(lParam, out int x, out int y))
        {
            try { _onMove(x, y); } catch { }
        }
        Finish();
        return true;
    }

    // WM_TOUCH 老式触摸：wParam 低 16 位为触点数，lParam 为 HTOUCHINPUT。
    // 只跟踪一个触点（首指），其余触点忽略；坐标 x/y 为物理屏幕像素 ×100。
    bool HandleTouch(IntPtr wParam, IntPtr lParam)
    {
        if (_disposed || lParam == IntPtr.Zero) return false;
        int count = (int)((long)wParam & 0xFFFF);
        if (count <= 0) return false;
        bool read;
        var inputs = new TOUCHINPUT[count];
        try
        {
            read = GetTouchInputInfo(lParam, count, inputs, Marshal.SizeOf<TOUCHINPUT>());
        }
        catch { read = false; }
        try { CloseTouchInputHandle(lParam); } catch { }
        if (!read) return false;

        bool handled = false;
        for (int i = 0; i < count; i++)
        {
            var ti = inputs[i];
            int x = (int)Math.Floor(ti.x / 100.0), y = (int)Math.Floor(ti.y / 100.0);
            bool down = (ti.dwFlags & TOUCHEVENTF_DOWN) != 0;
            bool move = (ti.dwFlags & TOUCHEVENTF_MOVE) != 0;
            bool up = (ti.dwFlags & TOUCHEVENTF_UP) != 0;

            // 拖动中只跟踪首指触点：其余手指的按下 / 移动 / 抬起一律忽略（不能因第二根手指抬起就收尾）
            if (_active && _touchDrag && ti.dwID != _touchId)
            {
                handled = true;
                continue;
            }

            if (down && !_active)
            {
                bool accepted;
                try { accepted = _onDown(x, y); } catch { accepted = false; }
                if (accepted)
                {
                    _active = true;
                    _touchDrag = true;
                    _touchId = ti.dwID;
                    _promotedMouseDrag = false;
                    _pointerId = -1;
                    _lastX = x;
                    _lastY = y;
                    StopWatchdog();
                    handled = true;
                }
                continue;
            }
            if (_active && _touchDrag && (move || up))
            {
                if (move || x != _lastX || y != _lastY)
                {
                    _lastX = x;
                    _lastY = y;
                    try { _onMove(x, y); } catch { }
                }
                if (up) Finish();
                handled = true;
            }
            else if (_active && _touchDrag && down)
            {
                handled = true;   // 拖动中第二根手指按下：忽略，不抢拖动
            }
        }
        return handled;
    }

    void CaptureMouse()
    {
        try
        {
            if (_hwnd != IntPtr.Zero && SetCapture(_hwnd) != IntPtr.Zero) _captured = true;
            else if (_hwnd != IntPtr.Zero) _captured = true;   // 没有窗口原先持有捕获时返回 NULL，仍算成功
        }
        catch { }
    }

    void ReleaseCaptureIfHeld()
    {
        if (!_captured) return;
        _captured = false;
        try { ReleaseCapture(); } catch { }
    }

    bool HandleUpdate(IntPtr wParam, IntPtr lParam)
    {
        if (_active && (_promotedMouseDrag || _touchDrag)) return true;   // 拖动已由提升鼠标 / WM_TOUCH 驱动：吞掉同时到达的指针消息
        if (!_active) return false;
        if (PointerIdOf(wParam) != _pointerId) return false;
        UnpackPoint(lParam, out int x, out int y);
        ApplyMove(x, y, resetFallback: true);
        return true;
    }

    void ApplyMove(int x, int y, bool resetFallback)
    {
        long now = Environment.TickCount64;
        _lastMessageTick = now;
        if (resetFallback) _fallbackStartTick = 0;
        if (x != _lastX || y != _lastY)
        {
            _lastX = x;
            _lastY = y;
            _lastPositionChangeTick = now;
        }
        try { _onMove(x, y); } catch { }
    }

    bool HandleUp(IntPtr wParam, IntPtr lParam)
    {
        if (!_active) return false;
        if (_promotedMouseDrag || _touchDrag)
        {
            // 提升鼠标 / WM_TOUCH 拖动中收到指针抬手：说明手势已结束（可能提升流 UP 丢失），直接收尾
            Finish();
            return true;
        }
        if (PointerIdOf(wParam) != _pointerId) return false;
        if (lParam != IntPtr.Zero)
        {
            UnpackPoint(lParam, out int x, out int y);
            try { _onMove(x, y); } catch { }
        }
        Finish();
        return true;
    }

    bool HandleCaptureChanged(IntPtr wParam)
    {
        if (!_active) return false;
        if (_touchDrag) return false;   // WM_TOUCH 路径不持有鼠标捕获
        if (_promotedMouseDrag)
        {
            // 提升鼠标流的捕获被系统改派/取消后不会再收到移动消息，直接收尾。
            Finish();
            return true;
        }
        if (PointerIdOf(wParam) != _pointerId) return false;
        // 捕获丢失 ≠ 抬手：转入 GetPointerInfo 轮询继续跟手；轮询确认离开/取消/失败超时才收尾。
        _lastMessageTick = 0;
        _fallbackStartTick = Environment.TickCount64;
        _lastPositionChangeTick = Environment.TickCount64;
        return true;
    }

    void StartWatchdog()
    {
        if (_disposed) return;
        if (_watchdog == null)
        {
            _watchdog = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Normal,
                (_, _) => OnWatchdogTick());
        }
        _watchdog.Stop();
        _watchdog.Start();
    }

    void StopWatchdog()
    {
        try { _watchdog?.Stop(); } catch { }
    }

    void OnWatchdogTick()
    {
        if (!_active || _disposed || _promotedMouseDrag || _touchDrag || _pointerId <= 0)
        {
            StopWatchdog();
            return;
        }

        long now = Environment.TickCount64;
        // 消息流正常 → 不需要轮询
        if (_lastMessageTick != 0 && now - _lastMessageTick < 45) return;

        if (_fallbackStartTick == 0)
        {
            _fallbackStartTick = now;
            _lastPositionChangeTick = now;
        }

        if (GetPointerInfo((uint)_pointerId, out var info))
        {
            bool ended = (info.pointerFlags & POINTER_FLAG_INCONTACT) == 0
                         || (info.pointerFlags & (POINTER_FLAG_CANCELED | POINTER_FLAG_UP)) != 0;
            if (ended) { Finish(); return; }

            int x = info.ptPixelLocation.X;
            int y = info.ptPixelLocation.Y;
            if (x != _lastX || y != _lastY)
            {
                _lastX = x;
                _lastY = y;
                _lastPositionChangeTick = now;
                try { _onMove(x, y); } catch { }
            }
            else if (now - _lastPositionChangeTick > 3000)
            {
                // 兜底：捕获已丢且 GetPointerInfo 长时间返回同一份陈旧数据（指针实际已消失）
                Finish();
            }
            return;
        }

        // 查询失败：给足 250ms 宽限，连续失败才认定手指已抬手/指针已销毁
        if (now - _fallbackStartTick >= 250) Finish();
    }

    void Finish()
    {
        if (!_active) return;
        _active = false;
        _pointerId = -1;
        _promotedMouseDrag = false;
        _touchDrag = false;
        _touchId = 0;
        _fallbackStartTick = 0;
        StopWatchdog();
        ReleaseCaptureIfHeld();
        try { _onUp(); } catch { }
    }

    static int PointerIdOf(IntPtr wParam) => (int)((long)wParam & 0xFFFF);

    static bool IsTouchPromotedMouseMessage()
    {
        long extra = GetMessageExtraInfo().ToInt64();
        return (extra & TOUCH_PROMOTED_MOUSE_SIGNATURE_MASK) == TOUCH_PROMOTED_MOUSE_SIGNATURE;
    }

    bool TryClientToScreen(IntPtr lParam, out int x, out int y)
    {
        UnpackPoint(lParam, out int cx, out int cy);
        var pt = new POINT { X = cx, Y = cy };
        if (ClientToScreen(_hwnd, ref pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }

    static void UnpackPoint(IntPtr lParam, out int x, out int y)
    {
        long v = lParam.ToInt64();
        x = unchecked((short)(v & 0xFFFF));
        y = unchecked((short)((v >> 16) & 0xFFFF));
    }

    static IntPtr SetWndProc(IntPtr hwnd, IntPtr value)
        => IntPtr.Size == 8
            ? SetWindowLongPtr64(hwnd, GWLP_WNDPROC, value)
            : SetWindowLong32(hwnd, GWLP_WNDPROC, value);

    static IntPtr GetWndProc(IntPtr hwnd)
        => IntPtr.Size == 8
            ? GetWindowLongPtr64(hwnd, GWLP_WNDPROC)
            : GetWindowLong32(hwnd, GWLP_WNDPROC);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO info);

    [DllImport("user32.dll")]
    static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    static extern IntPtr GetMessageExtraInfo();

    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetTouchInputInfo(IntPtr hTouchInput, int cInputs, [Out] TOUCHINPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool CloseTouchInputHandle(IntPtr lParam);
}