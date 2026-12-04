// 防「隐藏窗口」守卫（对应"规避拦截"里的"防隐藏窗口"开关）。
//
// 背景：弹窗拦截器在关不掉目标窗口时（目标吞掉 WM_CLOSE / SC_CLOSE），常见下一步是"软屏蔽"——
//   ShowWindow(SW_HIDE)、最小化、DWM cloak（DWMWA_CLOAK）、移出屏幕、尺寸归零。
//   这些操作不经过目标进程的关闭逻辑，因此"不响应外部关闭"挡不住它们。
//
// 做法：调用方每 500ms 调一次 CheckAndRestore，用真实 HWND 检查并恢复：
//   1) 被 DWM 遮蔽（cloak）→ 撤销遮蔽；
//   2) 不可见 / 被最小化 → ShowWindow(SW_SHOWNOACTIVATE)（不抢焦点）；
//   3) 矩形完全落在虚拟桌面外 / 宽高非法 → SetWindowPos 回最近一次健康矩形。
//   健康状态时持续记录"最近健康矩形"，恢复时同时还原位置与尺寸。
//
// 不处理（应用层无解的边界）：
//   - 进程被挂起（NtSuspendProcess/NtSuspendThread）→ 需要独立看门狗进程；
//   - TerminateProcess 强杀 → 服务端心跳 / 看门狗兜底；
//   - WS_EX_LAYERED + alpha=0 或 DWM 模糊整窗透明（与悬浮窗自绘透明冲突，贸然重置会破坏材质）；
//   - 被 SetParent 到 message-only 窗口（窗口不在桌面树中，IsWindow 仍为真，但恢复策略需单独设计）。
// 仅允许 System / Avalonia（DllImport 属于 System），与主项目、子进程同源编译。
#if WINDOWS
using System;
using System.Runtime.InteropServices;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 防"隐藏窗口"守卫：周期性检查真实 HWND，发现被外部隐藏/最小化/遮蔽/移出屏幕时自动恢复。
/// 每个窗口持有独立实例（实例内记录最近健康矩形）。
/// </summary>
public sealed class FloatScheduleHideGuard
{
    const int DWMWA_CLOAK = 13;

    const int SW_SHOWNOACTIVATE = 4;

    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOZORDER = 0x0004;
    const uint SWP_NOACTIVATE = 0x0010;

    const int SM_XVIRTUALSCREEN = 0x4C;
    const int SM_YVIRTUALSCREEN = 0x4D;
    const int SM_CXVIRTUALSCREEN = 0x4E;
    const int SM_CYVIRTUALSCREEN = 0x4F;

    // ---- 光敏性癫痫防护（抗频闪）----
    // 拦截器高频隐藏 + 守卫高频恢复会形成"频闪"（每次拦截 = 一次亮/灭）。WCAG 2.3.1 的经验阈值是
    // 任意 1 秒内不超过 3 次闪光，因此这里做得更保守：2 秒内恢复超过 2 次即判定为"高频拦截"，
    // 进入冷却期（10s 起、每次翻倍、上限 60s）——冷却期内不再恢复，让窗口保持消失状态。
    // 稳定地不可见远好于持续频闪；冷却结束后只恢复一次，再被拦截则继续加倍冷却。
    const long RestoreBurstWindowMs = 2000;
    const int RestoreBurstLimit = 2;
    const long CooldownInitialMs = 10000;
    const long CooldownMaxMs = 60000;
    const long HealthyResetMs = 30000;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int value, int size);

    public IntPtr Handle { get; }

    /// <summary>宿主窗口保护时传 false：用户主动最小化属于正常操作，不恢复、也不记为"被隐藏"。</summary>
    readonly bool _restoreMinimized;

    RECT _lastGoodRect;
    bool _hasLastGood;

    // 抗频闪状态
    long _burstWindowStartTick;
    int _burstRestores;
    long _cooldownUntilTick;
    long _cooldownMs = CooldownInitialMs;
    long _lastRestoreTick;
    string _lastDetectedSignature = "";   // 同一次隐藏状态只上报一次，避免 50ms 一条日志刷屏

    public FloatScheduleHideGuard(IntPtr hwnd, bool restoreMinimized = true)
    {
        Handle = hwnd;
        _restoreMinimized = restoreMinimized;
    }

    /// <summary>
    /// 检查并恢复窗口。
    /// <para>detected：本次"新出现"的隐藏方式描述（同一隐藏状态持续期间只返回一次，便于日志去重）；健康时为空。</para>
    /// <para>action：恢复动作（如 show/restore-bounds/antistrobe-cooldown），用于排查。</para>
    /// 返回 true 表示本次做过恢复动作。注意：健康时只更新"最近健康矩形"，不做任何窗口操作，零副作用。
    /// </summary>
    public bool CheckAndRestore(out string detected, out string action)
    {
        detected = "";
        action = "";
        var hwnd = Handle;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;

        long now = Environment.TickCount64;

        // ---------- 1. 先判定"被怎么隐藏"（与是否冷却无关：隐藏方式必须能进日志） ----------
        var parts = new System.Collections.Generic.List<string>(3);
        bool visible = IsWindowVisible(hwnd);
        bool iconic = IsIconic(hwnd);
        bool cloaked = false;

        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAK, out int c, sizeof(int)) == 0 && c != 0)
            {
                cloaked = true;
                parts.Add("DWM 遮蔽（DWMWA_CLOAK）");
            }
        }
        catch { }

        if (!visible) parts.Add("可见性被外部置为隐藏（ShowWindow/SW_HIDE）");
        if (iconic && _restoreMinimized) parts.Add("窗口被最小化（SW_MINIMIZE）");

        bool sizeBad = false;
        bool offscreen = false;
        RECT rect = default;
        bool hasRect = false;
        try { hasRect = GetWindowRect(hwnd, out rect); } catch { }

        if (hasRect && !iconic)   // 最小化时窗口矩形不可信，不做移屏/尺寸判定（宿主保护甚至会直接忽略最小化）
        {
            int rw = rect.Right - rect.Left;
            int rh = rect.Bottom - rect.Top;
            sizeBad = rw < 16 || rh < 16;   // 归零或压到极小（1×1 之类）都算异常
            offscreen = !sizeBad && !IntersectsVirtualScreen(rect);
            if (sizeBad)
                parts.Add($"窗口尺寸被归零/压缩（{rw}×{rh}）");
            else if (offscreen)
            {
                int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
                parts.Add($"被移出虚拟桌面（窗口 {rect.Left},{rect.Top} {rw}×{rh}；虚拟屏 {vx},{vy} {vw}×{vh}）");
            }
        }

        string signature = string.Join(" + ", parts);
        if (signature.Length == 0)
        {
            _lastDetectedSignature = "";
        }
        else if (!string.Equals(signature, _lastDetectedSignature, StringComparison.Ordinal))
        {
            _lastDetectedSignature = signature;
            detected = signature;
        }

        // ---------- 2. 抗频闪冷却：期内只记录隐藏方式，不做恢复 ----------
        if (now < _cooldownUntilTick)
        {
            action = "cooldown";
            return false;
        }

        bool restored = false;

        // 3) DWM 遮蔽：用户看不见，但 IsWindowVisible 仍为 true（虚拟桌面切换同款手法）。
        if (cloaked)
        {
            try
            {
                int off = 0;
                if (DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref off, sizeof(int)) == 0)
                {
                    restored = true;
                    action = "uncloak";
                }
            }
            catch { }
        }

        // 4) 被隐藏 / 被最小化：用 SW_SHOWNOACTIVATE 拉回，不抢焦点。
        if (!visible || (_restoreMinimized && iconic))
        {
            try
            {
                // 注意：ShowWindow 的返回值表示"调用前是否可见"，恢复隐藏窗口时必然为 0，不能当作失败。
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                if (IsWindowVisible(hwnd))
                {
                    restored = true;
                    action = (action.Length > 0 ? action + "+" : "") + "show";
                }
            }
            catch { }
        }

        // 5) 位置/尺寸异常：完全移出虚拟桌面、宽高非正 → 回最近健康矩形。
        try
        {
            if (hasRect)
            {
                if (sizeBad || offscreen)
                {
                    if (_hasLastGood)
                    {
                        var g = _lastGoodRect;
                        int gw = Math.Max(1, g.Right - g.Left);
                        int gh = Math.Max(1, g.Bottom - g.Top);
                        if (SetWindowPos(hwnd, IntPtr.Zero, g.Left, g.Top, gw, gh,
                                SWP_NOZORDER | SWP_NOACTIVATE))
                        {
                            restored = true;
                            action = (action.Length > 0 ? action + "+" : "") + "restore-bounds";
                        }
                    }
                }
                else if (IsWindowVisible(hwnd) && !IsIconic(hwnd))
                {
                    _lastGoodRect = rect;
                    _hasLastGood = true;
                }
            }
        }
        catch { }

        if (restored)
        {
            _lastRestoreTick = now;
            if (now - _burstWindowStartTick >= RestoreBurstWindowMs)
            {
                _burstWindowStartTick = now;
                _burstRestores = 0;
            }
            _burstRestores++;
            // 2 秒内第 3 次恢复 → 判定为高频拦截，进入指数冷却（10s → 20s → 40s → 60s 封顶）。
            if (_burstRestores > RestoreBurstLimit)
            {
                _cooldownUntilTick = now + _cooldownMs;
                _burstRestores = 0;
                _burstWindowStartTick = now;
                action += $"+antistrobe-cooldown({_cooldownMs / 1000}s)";
                // 即使隐藏特征没变，也要让调用方记录这一次"进入冷却"，否则高频场景下看不到任何原因。
                if (detected.Length == 0) detected = signature;
                _cooldownMs = Math.Min(_cooldownMs * 2, CooldownMaxMs);
            }
        }
        else if (now - _lastRestoreTick > HealthyResetMs)
        {
            // 长时间没有被拦截：冷却时长回到初始值。
            _cooldownMs = CooldownInitialMs;
        }

        return restored;
    }

    /// <summary>当前是否处于抗频闪冷却期（仅供调用方记录/展示）。</summary>
    public bool IsCoolingDown => Environment.TickCount64 < _cooldownUntilTick;

    /// <summary>抗频闪冷却剩余毫秒（0 表示未在冷却）。</summary>
    public long CooldownRemainingMs => Math.Max(0, _cooldownUntilTick - Environment.TickCount64);

    static bool IntersectsVirtualScreen(RECT r)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw <= 0 || vh <= 0) return true;   // 取不到虚拟桌面信息时不做移动判定
        return r.Right > vx && r.Left < vx + vw && r.Bottom > vy && r.Top < vy + vh;
    }
}
#endif
