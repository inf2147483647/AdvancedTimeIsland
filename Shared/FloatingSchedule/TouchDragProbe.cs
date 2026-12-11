// ============================================================================
// 【临时插桩】触摸拖动诊断探针（debug session: touch-drag）
// 目的：在触摸屏真机上采集「触摸消息 → Win32 → Avalonia 事件 → 拖动落位」全链路证据，
//       定位「触摸拖不动」断点在哪一层（见 debug-touch-drag.md 的 H1~H5）。
// 约定：日志写**测试机桌面** ATI-touch-drag.ndjson（AGENTS.md 规则 13），诊断结束后整文件删除。
// 本文件只做记录，不改变任何业务行为。
// ============================================================================
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

internal static class TouchDragProbe
{
    private const string FileHint = "ATI-touch-drag.ndjson";
    private static readonly object Gate = new();
    private static readonly long StartTs = Stopwatch.GetTimestamp();
    private static readonly int Pid = Environment.ProcessId;
    private static string? _logPath;
    private static bool _disabled;

    // 每类事件的记录预算：前 FirstN 条全记，之后每 EveryN 条记 1 条（防高频刷爆）
    private sealed record Budget(int FirstN, int EveryN) { public int Count; }
    private static readonly Dictionary<string, Budget> Budgets = new()
    {
        ["pdown"] = new(300, 1), ["pupdate"] = new(400, 10), ["pup"] = new(300, 1),
        ["pcapchg"] = new(300, 1), ["pleave"] = new(300, 1), ["pactivate"] = new(300, 1),
        ["ncp"] = new(200, 1),
        ["lbtn"] = new(300, 1), ["mmove"] = new(150, 50),
        ["winpos"] = new(250, 20), ["stylechg"] = new(200, 1),
        ["capturechg"] = new(200, 1), ["cancelmode"] = new(200, 1), ["activate"] = new(200, 1),
        ["nchittest"] = new(60, 200),
        // Avalonia / 拖动生命周期（低频，基本全记）
        ["av_press"] = new(400, 10), ["av_move"] = new(400, 50), ["av_release"] = new(400, 10),
        ["av_move_w"] = new(400, 50), ["av_wheel"] = new(100, 20),
        ["av_caplost"] = new(400, 1), ["av_cancel"] = new(400, 1),
        ["drag_press"] = new(300, 1), ["drag_begin"] = new(300, 1), ["drag_move"] = new(400, 50),
        ["drag_apply"] = new(400, 50), ["drag_end"] = new(300, 1), ["drag_skip"] = new(300, 1),
        ["info"] = new(200, 1),
    };

    public static void Log(string src, string evtKey, string? detail = null)
    {
        if (_disabled) return;
        try
        {
            lock (Gate)
            {
                if (!Budgets.TryGetValue(evtKey, out var b)) b = Budgets[evtKey] = new(300, 1);
                b.Count++;
                if (b.Count > b.FirstN && (b.EveryN <= 0 || b.Count % b.EveryN != 0)) return;
                var sb = new StringBuilder(160);
                sb.Append("{\"t\":").Append((Stopwatch.GetTimestamp() - StartTs) * 1000.0 / Stopwatch.Frequency)
                  .Append(",\"pid\":").Append(Pid)
                  .Append(",\"src\":\"").Append(src)
                  .Append("\",\"evt\":\"").Append(evtKey)
                  .Append("\",\"n\":").Append(b.Count);
                if (!string.IsNullOrEmpty(detail))
                {
                    sb.Append(",\"d\":\"");
                    foreach (char c in detail)
                    {
                        if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                        else if (c >= ' ' && c < 0x7f) sb.Append(c);
                        else sb.Append('?');
                    }
                    sb.Append('"');
                }
                sb.Append('}').Append('\n');
                _logPath ??= ResolveLogPath();
                File.AppendAllText(_logPath, sb.ToString());   // 每行一次 append+flush，进程间 FileShare 兼容
            }
        }
        catch
        {
            // 探针自身故障不允许影响宿主：直接停用
            _disabled = true;
        }
    }

    private static string ResolveLogPath()
    {
        try
        {
            var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(desk) && Directory.Exists(desk))
                return Path.Combine(desk, FileHint);
        }
        catch { }
        return Path.Combine(Path.GetTempPath(), FileHint);
    }

    public static string LogPath()
    {
        lock (Gate) { _logPath ??= ResolveLogPath(); return _logPath; }
    }

    // ============================ WndProc 子类化探针 ============================

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect rc);
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WinPt { public int X, Y; }

    private const int GWLP_WNDPROC = -4;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private sealed class Hook
    {
        public IntPtr Hwnd;
        public IntPtr OldProc;
        public WndProcDelegate? Proc;   // 长期持有，防 GC
        public string Src = "";
    }
    private static readonly List<Hook> Hooks = new();

    /// <summary>子类化窗口过程记录指针/鼠标/窗口状态消息。重复安装同一 hwnd 幂等。</summary>
    public static void InstallWndProcHook(IntPtr hwnd, string src)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        lock (Hooks)
        {
            foreach (var h in Hooks) if (h.Hwnd == hwnd) return;
            var hook = new Hook { Hwnd = hwnd, Src = src };
            hook.Proc = (h, msg, wp, lp) => WndProc(hook, h, msg, wp, lp);
            try
            {
                IntPtr fn;
                try { fn = Marshal.GetFunctionPointerForDelegate(hook.Proc); }
                catch { _disabled = true; return; }
                IntPtr old;
                try { old = SetWindowLongPtrW(hwnd, GWLP_WNDPROC, fn); }
                catch (EntryPointNotFoundException) { old = SetWindowLongW(hwnd, GWLP_WNDPROC, fn); }
                if (old == IntPtr.Zero) { Log(src, "info", "wndproc hook install failed"); return; }
                hook.OldProc = old;
                Hooks.Add(hook);
                Log(src, "info", "wndproc hook installed " + DescribeWindow(hwnd));
            }
            catch (Exception ex) { Log(src, "info", "wndproc hook error " + ex.GetType().Name); }
        }
    }

    private static IntPtr WndProc(Hook hook, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case 0x0246: LogPtr(hWnd, hook.Src, "pdown", wParam, lParam, "DOWN"); break;
                case 0x0247: LogPtr(hWnd, hook.Src, "pupdate", wParam, lParam, "UPDATE"); break;
                case 0x0248: LogPtr(hWnd, hook.Src, "pup", wParam, lParam, "UP"); break;
                case 0x0223: LogPtr(hWnd, hook.Src, "pcapchg", wParam, lParam, "CAPTURECHANGED"); break;
                case 0x0222: LogPtr(hWnd, hook.Src, "pleave", wParam, lParam, "LEAVE"); break;
                case 0x022C: Log(hook.Src, "pactivate", "flags=" + (long)wParam); break;
                case 0x0241: case 0x0242: case 0x0243:
                    Log(hook.Src, "ncp", "msg=0x" + msg.ToString("X4") + " id=" + ((int)(long)wParam & 0xFFFF));
                    break;
                case 0x0201: case 0x0202:
                    LogMouse(hook.Src, "lbtn", msg, wParam, lParam); break;
                case 0x0200:
                    LogMouse(hook.Src, "mmove", msg, wParam, lParam); break;
                case 0x0047: // WM_WINDOWPOSCHANGED
                {
                    if (lParam != IntPtr.Zero)
                    {
                        try
                        {
                            int off = IntPtr.Size * 2 + 16;   // WINDOWPOS.flags
                            uint flags = (uint)Marshal.ReadInt32(lParam, off);
                            int x = Marshal.ReadInt32(lParam, IntPtr.Size * 2);
                            int y = Marshal.ReadInt32(lParam, IntPtr.Size * 2 + 4);
                            Log(hook.Src, "winpos", "x=" + x + " y=" + y + " flags=0x" + flags.ToString("X"));
                        }
                        catch { Log(hook.Src, "winpos", "?"); }
                    }
                    break;
                }
                case 0x007D: // WM_STYLECHANGED
                    Log(hook.Src, "stylechg", "index=" + (int)(long)wParam + " new=0x" + ((long)lParam).ToString("X"));
                    break;
                case 0x0215: Log(hook.Src, "capturechg", "lost_to=" + (long)wParam); break;   // WM_CAPTURECHANGED
                case 0x001F: Log(hook.Src, "cancelmode", null); break;                        // WM_CANCELMODE
                case 0x0006: Log(hook.Src, "activate", "code=" + ((long)wParam & 0xFFFF)); break;
                case 0x0084: // WM_NCHITTEST
                {
                    int sx = (short)((long)lParam & 0xFFFF), sy = (short)(((long)lParam >> 16) & 0xFFFF);
                    Log(hook.Src, "nchittest", "sx=" + sx + " sy=" + sy);
                    break;
                }
            }
        }
        catch { /* 探针绝不影响消息流 */ }
        return CallWindowProcW(hook.OldProc, hWnd, msg, wParam, lParam);
    }

    private static void LogPtr(IntPtr hWnd, string src, string key, IntPtr wParam, IntPtr lParam, string tag)
    {
        int id = (int)(long)wParam & 0xFFFF;
        string? pos = null;
        try
        {
            if (GetWindowRect(hWnd, out var rc)) pos = " win=" + rc.Left + "," + rc.Top;
        }
        catch { }
        Log(src, key, tag + " id=" + id + " lp=" + (long)lParam + pos);
    }

    private static void LogMouse(string src, string key, uint msg, IntPtr wParam, IntPtr lParam)
    {
        int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
        Log(src, key, "msg=0x" + msg.ToString("X4") + " wp=" + ((long)wParam & 0xFFFF) + " cx=" + x + " cy=" + y);
    }

    /// <summary>拖动起点等场景记录窗口现场：样式/父窗口/可见性/矩形。</summary>
    public static string DescribeWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "hwnd=0";
        var sb = new StringBuilder();
        try
        {
            sb.Append("hwnd=0x").Append(hwnd.ToInt64().ToString("X"));
            sb.Append(" style=0x").Append(((long)GetWindowLongW(hwnd, GWL_STYLE)).ToString("X"));
            sb.Append(" ex=0x").Append(((long)GetWindowLongW(hwnd, GWL_EXSTYLE)).ToString("X"));
            var p = GetParent(hwnd);
            sb.Append(" parent=0x").Append(p.ToInt64().ToString("X"));
            if (p != IntPtr.Zero)
            {
                var cls = new StringBuilder(128);
                if (GetClassNameW(p, cls, 128) > 0) sb.Append('(').Append(cls).Append(')');
            }
            sb.Append(" vis=").Append(IsWindowVisible(hwnd));
            if (GetWindowRect(hwnd, out var rc)) sb.Append(" rect=").Append(rc.Left).Append(',').Append(rc.Top)
               .Append('x').Append(rc.Right - rc.Left).Append('x').Append(rc.Bottom - rc.Top);
        }
        catch (Exception ex) { sb.Append(" err=").Append(ex.GetType().Name); }
        return sb.ToString();
    }
}
