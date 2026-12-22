// 悬浮窗关闭・向左上粒子消散（仅“液态玻璃 + 光感效果”开启时使用）
//
// 参考 Alan-CRL/Inkeys 的“画布清空消散”（Draw3.LaserParticles + inkPixelShader）：
//   1) 关闭瞬间把悬浮窗卡片拍成一张快照（RenderTargetBitmap，含折射玻璃 / 文本 / 光晕）；
//   2) 快照按逐像素哈希噪声在约 0.5s 内碎裂消失（CrumbleMidpoint=0.25、NoiseAmplitude=0.5、EdgeHalfWidth=0.06，总时长 900ms）；
//   3) 每个像素消失的瞬间，从该像素随机“生出”同色粒子，并随 210°（屏幕坐标：向左上）风场吹走；
//      采样按整张卡片的圆角范围均匀铺满（长、宽方向粒子数各为 Inkeys 规格的 1/2：密度 0.5/4 = 0.125 粒子/DIP²，上限 10500）：
//      液态玻璃背景在快照里通常是透明/低 alpha（真实折射位图不参与 RenderTargetBitmap 或低于墨迹阈值），
//      若仍只按 α≥48 筛墨迹，粒子会只跟着文字集中在字多的位置（实测只剩右侧时间和下半区）；
//      因此 α≥48 的文字/描边仍取原色，其余卡面像素取淡蓝白“玻璃尘埃”粒子，使粒子云完整覆盖整张卡片。
//      粒子带阵风变化、蜿蜒、出生散开与寿命衰减：风速 140 DIP/s（0.40~1.25 倍随机）、阻力 1.4/s
//      （±15% 抖动 + 0.55 阵风）、蜿蜒 22 DIP、出生散开 1~8 DIP、半径 0.35~1.6 DIP（2.8 次幂分布，
//      寿命末缩到 0.5 倍）、寿命 1100~2500ms、透明度 0.96×(1-life²)；
//   4) 动画全程在独立的置顶、鼠标穿透覆盖窗里完成，原悬浮窗在覆盖窗首帧后即可隐藏/关闭。
//
// 性能门控：播放前采样系统 CPU 与 GPU 占用率（Windows：GetSystemTimes + PDH “GPU Engine(*)\Utilization Percentage”），
// 任一超过 75% 则完全不播放（调用方直接关闭悬浮窗，不播上滑淡出过渡）。
#if WINDOWS
using System.Runtime.InteropServices;
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>系统 CPU / GPU 占用率采样结果（百分比，0~100）。</summary>
public readonly struct FloatSchedulePerformanceSample
{
    public double CpuPercent { get; }
    public double GpuPercent { get; }

    public FloatSchedulePerformanceSample(double cpuPercent, double gpuPercent)
    {
        CpuPercent = cpuPercent;
        GpuPercent = gpuPercent;
    }

    /// <summary>CPU 或 GPU 任一超过 75% 即视为负载过高，不播放动画。</summary>
    public bool IsOverloaded =>
        CpuPercent > FloatScheduleLoadGuard.MaxLoadPercent ||
        GpuPercent > FloatScheduleLoadGuard.MaxLoadPercent;
}

/// <summary>
/// 关闭消散动画前的系统负载门控：窗口创建/开启光感时调用 <see cref="Warmup"/> 在后台预热 PDH 计数器
/// （Windows 首次打开 “GPU Engine” 计数器要数秒，不能在关闭瞬间才加载），
/// 关闭时在窗口线程外调用 <see cref="TrySampleNow"/>（约 100ms；预热未就绪则返回 false，调用方直接关闭）。
/// </summary>
public static class FloatScheduleLoadGuard
{
    public const double MaxLoadPercent = 75.0;

    public static bool IsSupported => OperatingSystem.IsWindows();

#if WINDOWS
    private static readonly object Sync = new();
    private static int _warmupStarted;
    private static bool _warmDone;
    private static IntPtr _query;
    private static IntPtr _gpuCounter;

    /// <summary>后台预热（进程内只执行一次；首次加载 GPU 计数器较慢，完成后关闭时采样仅约 100ms）。</summary>
    public static void Warmup()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (Interlocked.Exchange(ref _warmupStarted, 1) != 0) return;
        Task.Run(() =>
        {
            try
            {
                lock (Sync)
                {
                    if (_warmDone) return;
                    try
                    {
                        EnsureQueryLocked();
                        SampleLocked(); // 跑通一次完整采样，触发 GPU 计数提供程序首次加载
                    }
                    catch { }
                    _warmDone = true;
                }
            }
            catch { }
        });
    }

    /// <summary>
    /// 立即采样一次 CPU / GPU 占用率（阻塞约 100ms；请放到后台线程调用）。
    /// 返回 false 表示预热还没完成或正在被其他采样占用（不等待，调用方应跳过动画直接关闭）。
    /// CPU / GPU 计数器不可用时按 0 处理；异常时返回 true + 0。
    /// </summary>
    public static bool TrySampleNow(out FloatSchedulePerformanceSample sample)
    {
        sample = new FloatSchedulePerformanceSample(0, 0);
        if (!OperatingSystem.IsWindows()) return true;
        if (!Monitor.TryEnter(Sync, 10)) return false;
        try
        {
            if (!_warmDone) return false;
            sample = SampleLocked();
            return true;
        }
        catch
        {
            sample = new FloatSchedulePerformanceSample(0, 0);
            return true;
        }
        finally
        {
            Monitor.Exit(Sync);
        }
    }

    private static void EnsureQueryLocked()
    {
        if (_query != IntPtr.Zero) return;
        if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query) != 0 || query == IntPtr.Zero)
            return;
        if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out IntPtr counter) != 0 || counter == IntPtr.Zero)
        {
            try { PdhCloseQuery(query); } catch { }
            return;
        }
        _query = query;
        _gpuCounter = counter;
    }

    private static FloatSchedulePerformanceSample SampleLocked()
    {
        double cpu = 0;
        double gpu = 0;
        bool hasGpu = _query != IntPtr.Zero && _gpuCounter != IntPtr.Zero;
        if (hasGpu) PdhCollectQueryData(_query); // 第一次采集建立速率基准
        bool cpuOk = GetSystemTimes(out var idle0, out var kernel0, out var user0);
        Thread.Sleep(100);
        if (hasGpu)
        {
            PdhCollectQueryData(_query);
            gpu = ReadGpuPercent(_gpuCounter);
        }
        if (cpuOk && GetSystemTimes(out var idle1, out var kernel1, out var user1))
        {
            ulong idle = ToUInt64(idle1) - ToUInt64(idle0);
            ulong kernel = ToUInt64(kernel1) - ToUInt64(kernel0); // 含 idle
            ulong user = ToUInt64(user1) - ToUInt64(user0);
            ulong total = kernel + user;
            if (total > 0)
            {
                double used = 1.0 - (double)idle / total;
                cpu = Math.Clamp(used * 100.0, 0.0, 100.0);
            }
        }
        return new FloatSchedulePerformanceSample(cpu, gpu);
    }
#else
    public static void Warmup() { }

    public static bool TrySampleNow(out FloatSchedulePerformanceSample sample)
    {
        sample = new FloatSchedulePerformanceSample(0, 0);
        return true;
    }
#endif

#if WINDOWS
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemFileTime
    {
        public uint Low;
        public uint High;
    }

    private static ulong ToUInt64(SystemFileTime ft) => ((ulong)ft.High << 32) | ft.Low;

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr Name;
        public PdhFmtCounterValue Value;
    }

    private const uint PdhFmtDouble = 0x00000200;
    private const int PdhMoreData = unchecked((int)0x800007D2);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out SystemFileTime idleTime, out SystemFileTime kernelTime, out SystemFileTime userTime);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr buffer);

    private static double ReadGpuPercent(IntPtr counter)
    {
        uint bufferSize = 0;
        uint itemCount = 0;
        int status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, IntPtr.Zero);
        if ((status != PdhMoreData && status != 0) || bufferSize == 0)
            return 0;

        IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
            if (status != 0 || itemCount == 0)
                return 0;

            int itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
            var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            double maxSingle = 0;
            for (uint i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(buffer + (int)(i * (uint)itemSize));
                // PDH_CSTATUS_VALID_DATA = 0，PDH_CSTATUS_NEW_DATA = 1
                if (item.Value.CStatus != 0 && item.Value.CStatus != 1)
                    continue;
                double v = item.Value.DoubleValue;
                if (double.IsNaN(v) || double.IsInfinity(v) || v <= 0)
                    continue;
                if (v > maxSingle) maxSingle = v;
                string? name = item.Name == IntPtr.Zero ? null : Marshal.PtrToStringUni(item.Name);
                string key = MakeEngineKey(name);
                byEngine.TryGetValue(key, out double sum);
                byEngine[key] = sum + v;
            }

            // 与任务管理器一致：同一引擎（同一 LUID/物理引擎/引擎类型）跨进程求和，再取占用最高的引擎；
            // 若实例名解析失败则退回单项最大值。超过 100% 截到 100%。
            double max = 0;
            foreach (var kv in byEngine)
            {
                if (kv.Value > max) max = kv.Value;
            }
            if (byEngine.Count == 0)
                max = maxSingle;
            return Math.Clamp(max, 0.0, 100.0);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string MakeEngineKey(string? instanceName)
    {
        if (string.IsNullOrEmpty(instanceName))
            return "";
        // 实例名形如 pid_1234_luid_0x00000000_0x0000D0E5_phys_0_eng_0_engtype_3D，去掉 pid 前缀聚合
        int idx = instanceName!.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? instanceName.Substring(idx) : instanceName;
    }
#endif
}

/// <summary>
/// 悬浮窗关闭时的粒子消散覆盖窗：置顶、透明、鼠标穿透，原悬浮窗在首帧后由回调隐藏。
/// 所有方法需在 Avalonia UI 线程调用（<see cref="TryStart"/> / <see cref="Cancel"/>）。
/// </summary>
public sealed class FloatScheduleDissolveOverlay
{
    // ---- Inkeys 画布清空消散参数（DIP / 毫秒 / 弧度制角度）----
    private const double WindAngleDegrees = 210.0; // 屏幕坐标（y 向下）：cos=-0.866（左）、sin=-0.5（上）→ 向左上
    private const double DissolveDurationMs = 900.0;
    private const float CrumbleMidpoint = 0.25f;
    private const float NoiseAmplitude = 0.50f;
    private const float EdgeHalfWidth = 0.06f;
    private const float CrumbleEndProgress = EdgeHalfWidth * 2f + (1f - EdgeHalfWidth * 2f) * 0.5f; // 0.56 → 504ms
    private const float WindSpeedDipPerSecond = 140f;
    private const float MinimumWindSpeedFraction = 0.40f;
    private const float MaximumWindSpeedFraction = 1.25f;
    private const float AccelerationPerSecond = 1.4f;
    private const float GustVariation = 0.55f;
    private const float AccelerationJitter = 0.15f;
    private const float MeanderDip = 22f;
    private const float MinimumBurstDip = 1.0f;
    private const float MaximumBurstDip = 8.0f;
    private const float MinimumRadiusDip = 0.35f;
    private const float MaximumRadiusDip = 1.6f;
    private const float RadiusDistributionExponent = 2.8f;
    private const float EndRadiusScale = 0.5f;
    private const uint MinimumLifetimeMs = 1100;
    private const uint MaximumLifetimeMs = 2500;
    private const int MinimumInkAlpha = 48;

    // 覆盖窗向卡片左/上方留出的漂移空间（最大位移约 275 DIP），右/下少量留白
    private const double MarginLeftDip = 320.0;
    private const double MarginTopDip = 320.0;
    private const double MarginRightDip = 16.0;
    private const double MarginBottomDip = 16.0;

    // 与 Inkeys 画布清空消散一致：每 DIP² 0.5 个粒子（Inkeys CanvasClearParticleParameters.seedsPerSquareDip）。
    // 用户反馈粒子太密：在原 3.5 万粒子（0.5 粒子/DIP²）基础上，长、宽两个方向的粒子数量各减到 1/2（即 1/2 × 1/2），面密度与上下限整体除以 4：
    // 0.5/4 = 0.125 粒子/DIP²，参考悬浮窗 195×358 DIP 约 8750 粒子；上限 42000/4=10500、下限 420/4=105。
    private const int MaxParticles = 10500;
    private const int MinParticlesTarget = 105;
    private const double ParticleDensityPerDipSquare = 0.500 / 4.0;

    // 覆盖窗首帧出现后延迟一点再隐藏原窗，保证覆盖窗已经显示在屏幕上、不闪桌面
    private const long HideSourceDelayMs = 40;

    private static int _seedCounter;

    private static readonly float WindX = (float)Math.Cos(WindAngleDegrees * Math.PI / 180.0);
    private static readonly float WindY = (float)Math.Sin(WindAngleDegrees * Math.PI / 180.0);

    private readonly Window _window;
    private readonly DissolveCanvas _canvas;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly Action _onSourceHidden;
    private readonly Action? _onFinished;
    private readonly long _maxEndMs;
    private bool _finished;
    private bool _canceled;
    private bool _cleaned;
    private bool _sourceHiddenNotified;
    private bool _clockStarted;

    private FloatScheduleDissolveOverlay(
        Window window,
        DissolveCanvas canvas,
        Action onSourceHidden,
        Action? onFinished,
        long maxEndMs)
    {
        _window = window;
        _canvas = canvas;
        _onSourceHidden = onSourceHidden;
        _onFinished = onFinished;
        _maxEndMs = maxEndMs;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            // 高密度粒子云（≥1.2 万）按 60fps 推进，避免 8ms 节拍让 UI 线程持续追帧；小卡片保持 8ms。
            Interval = TimeSpan.FromMilliseconds(canvas.ParticleCount >= 12000 ? 16 : 8),
        };
        _timer.Tick += OnTick;
        _window.Opened += OnWindowOpened;
        _window.Closed += OnWindowClosed;
    }

    /// <summary>
    /// 尝试截取 <paramref name="captureVisual"/> 快照并启动消散覆盖窗。
    /// 成功返回实例；返回 null 表示截屏/建窗失败（调用方应直接关闭悬浮窗）。
    /// <paramref name="onSourceHidden"/> 在覆盖窗首帧显示后调用（隐藏原悬浮窗）；<paramref name="onFinished"/> 在动画自然结束时调用。
    /// </summary>
    private static bool DebugEnabled() =>
            Environment.GetEnvironmentVariable("ATI_DEBUG_DISSOLVE") == "1";

        private static void DebugLog(string message)
        {
            try
            {
                if (!DebugEnabled()) return;
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "ati_dissolve_debug.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>
    /// 【进程即将退出 · 外部接力】把捕获视觉当前的快照像素与屏幕几何写入 dir（snapshot.bgra + meta.txt），
    /// 供独立助手进程（子进程 exe --dissolve-snapshot 模式）在原位重放消散。不创建任何窗口。
    /// </summary>
    public static bool TryExportSnapshot(Window sourceWindow, Visual captureVisual, double cornerRadiusDip, string dir)
    {
        try
        {
            double dipW = captureVisual.Bounds.Width;
            double dipH = captureVisual.Bounds.Height;
            if (dipW < 8 || dipH < 8)
                return false;
            double renderScale = 1.0;
            try { renderScale = sourceWindow.RenderScaling; } catch { }
            if (renderScale <= 0.1) renderScale = 1.0;
            int pxW = 0, pxH = 0, originX = 0, originY = 0;
            bool gotVisualRect = false;
            try
            {
                var topLeft = captureVisual.PointToScreen(new Point(0, 0));
                var bottomRight = captureVisual.PointToScreen(new Point(dipW, dipH));
                originX = topLeft.X;
                originY = topLeft.Y;
                pxW = bottomRight.X - topLeft.X;
                pxH = bottomRight.Y - topLeft.Y;
                gotVisualRect = pxW >= 8 && pxH >= 8;
            }
            catch { }
            if (!gotVisualRect)
            {
                pxW = Math.Max(1, (int)Math.Round(dipW * renderScale));
                pxH = Math.Max(1, (int)Math.Round(dipH * renderScale));
                originX = sourceWindow.Position.X;
                originY = sourceWindow.Position.Y;
            }
            if (pxW < 8 || pxH < 8)
                return false;
            if (!FloatScheduleScreenCapture.IsRegionFullyOnScreen(originX, originY, pxW, pxH))
                return false;
            if (!TryCapturePixels(captureVisual, pxW, pxH, out byte[] sourcePixels))
                return false;
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "snapshot.bgra"), sourcePixels);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var meta = string.Join("\n", new[]
            {
                "v=1",
                "pxW=" + pxW.ToString(inv),
                "pxH=" + pxH.ToString(inv),
                "dipW=" + dipW.ToString("R", inv),
                "dipH=" + dipH.ToString("R", inv),
                "x=" + originX.ToString(inv),
                "y=" + originY.ToString(inv),
                "radius=" + cornerRadiusDip.ToString("R", inv),
            });
            File.WriteAllText(Path.Combine(dir, "meta.txt"), meta);
            return true;
        }
        catch { return false; }
    }

    public static FloatScheduleDissolveOverlay? TryStart(
        Window sourceWindow,
        Visual captureVisual,
        Action onSourceHidden,
        Action? onFinished = null,
        double cornerRadiusDip = 0)
    {
        try
        {
            double dipW = captureVisual.Bounds.Width;
            double dipH = captureVisual.Bounds.Height;
            if (dipW < 8 || dipH < 8)
                return null;

            IntPtr hwnd = IntPtr.Zero;
            try { hwnd = sourceWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero; } catch { }

            // 以捕获视觉（卡片内容）在屏幕上的物理矩形为准，而不是 GetWindowRect：带标题栏/边框的窗口外框比内容大，
            // 直接用外框会把快照缩放比算错；悬浮窗通常无边框两者一致，这里按内容矩形计算对两种窗口都正确。
            double renderScale = 1.0;
            try { renderScale = sourceWindow.RenderScaling; } catch { }
            if (renderScale <= 0.1) renderScale = 1.0;
            int pxW = 0, pxH = 0, originX = 0, originY = 0;
            bool gotVisualRect = false;
            try
            {
                var topLeft = captureVisual.PointToScreen(new Point(0, 0));
                var bottomRight = captureVisual.PointToScreen(new Point(dipW, dipH));
                originX = topLeft.X;
                originY = topLeft.Y;
                pxW = bottomRight.X - topLeft.X;
                pxH = bottomRight.Y - topLeft.Y;
                gotVisualRect = pxW >= 8 && pxH >= 8;
            }
            catch { }
            if (!gotVisualRect)
            {
                pxW = Math.Max(1, (int)Math.Round(dipW * renderScale));
                pxH = Math.Max(1, (int)Math.Round(dipH * renderScale));
                bool gotOrigin = hwnd != IntPtr.Zero
                    && FloatScheduleScreenCapture.TryGetWindowOrigin(hwnd, out originX, out originY);
                if (!gotOrigin)
                {
                    originX = sourceWindow.Position.X;
                    originY = sourceWindow.Position.Y;
                }
            }
            if (pxW < 8 || pxH < 8)
                return null;
            // 防止窗口已隐藏 / 已滑出屏外时截到黑块或把动画播到屏幕外
            if (!FloatScheduleScreenCapture.IsRegionFullyOnScreen(originX, originY, pxW, pxH))
                return null;

            if (!TryCapturePixels(captureVisual, pxW, pxH, out byte[] sourcePixels))
                return null;

            BuildOverlayWindow(
                sourceWindow, captureVisual, pxW, pxH, dipW, dipH, originX, originY, sourcePixels,
                cornerRadiusDip, out Window overlayWindow, out DissolveCanvas canvas, out long maxEndMs);
            var overlay = new FloatScheduleDissolveOverlay(overlayWindow, canvas, onSourceHidden, onFinished, maxEndMs);
            try
            {
                overlay._window.Show();
                if (!overlay._clockStarted)
                {
                    // Opened 未触发时兜底启动（正常不会走到）
                    overlay._clockStarted = true;
                    overlay._clock.Restart();
                    overlay._timer.Start();
                }
            }
            catch
            {
                overlay._canceled = true;
                overlay.Cleanup(closeWindow: true);
                return null;
            }
            return overlay;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>取消播放（用户迅速重新打开悬浮窗 / 退出应用时）：关闭覆盖窗，不再回调 onFinished。</summary>
    public void Cancel()
    {
        if (_finished || _canceled)
            return;
        _canceled = true;
        Cleanup(closeWindow: true);
    }

    private static void BuildOverlayWindow(
        Window sourceWindow,
        Visual captureVisual,
        int pxW,
        int pxH,
        double dipW,
        double dipH,
        int originX,
        int originY,
        byte[] sourcePixels,
        double cornerRadiusDip,
        out Window window,
        out DissolveCanvas canvas,
        out long maxEndMs)
    {
        double scaleX = pxW / dipW;
        double scaleY = pxH / dipH;
        if (scaleX <= 0.1) scaleX = 1.0;
        if (scaleY <= 0.1) scaleY = 1.0;

        int marginLeftPx = (int)Math.Ceiling(MarginLeftDip * scaleX);
        int marginTopPx = (int)Math.Ceiling(MarginTopDip * scaleY);
        int marginRightPx = (int)Math.Ceiling(MarginRightDip * scaleX);
        int marginBottomPx = (int)Math.Ceiling(MarginBottomDip * scaleY);
        int overlayPxW = pxW + marginLeftPx + marginRightPx;
        int overlayPxH = pxH + marginTopPx + marginBottomPx;

        // 以物理像素向左上扩展覆盖窗；Avalonia 的宽高是 DIP，除回同一比例保证 1:1 对齐卡片
        double overlayDipW = overlayPxW / scaleX;
        double overlayDipH = overlayPxH / scaleY;
        var cardRectDip = new Rect(marginLeftPx / scaleX, marginTopPx / scaleY, dipW, dipH);

        window = new Window
        {
            Title = "",
            ShowInTaskbar = false,
            ShowActivated = false,
            CanResize = false,
            SizeToContent = SizeToContent.Manual,
            Width = overlayDipW,
            Height = overlayDipH,
            MinWidth = 0,
            MinHeight = 0,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(originX - marginLeftPx, originY - marginTopPx),
            Background = Brushes.Transparent,
            Topmost = true,
            IsHitTestVisible = false,
            TransparencyLevelHint = new[]
            {
                WindowTransparencyLevel.Transparent,
                WindowTransparencyLevel.None,
            },
        };
#if NET10_0_OR_GREATER
        window.WindowDecorations = WindowDecorations.None;
#else
        window.SystemDecorations = SystemDecorations.None;
#endif
        canvas = new DissolveCanvas(
            sourcePixels, pxW, pxH, dipW, dipH,
            overlayPxW, overlayPxH, overlayDipW, overlayDipH,
            scaleX, scaleY, cardRectDip, cornerRadiusDip);
        maxEndMs = canvas.MaxEndMs;
        window.Content = canvas;

        // 覆盖窗不抢焦点、不接收鼠标（Windows 额外加 WS_EX_TRANSPARENT 等扩展样式）
        var openedWindow = window;
        window.Opened += (_, _) => ApplyClickThrough(openedWindow);
    }

    private static bool TryCapturePixels(Visual visual, int pxW, int pxH, out byte[] pixels)
    {
        pixels = Array.Empty<byte>();
        double dipW = visual.Bounds.Width;
        double dipH = visual.Bounds.Height;
        if (dipW <= 0 || dipH <= 0)
            return false;
        var dpi = new Vector(96.0 * pxW / dipW, 96.0 * pxH / dipH);
        using var bitmap = new RenderTargetBitmap(new PixelSize(pxW, pxH), dpi);
        bitmap.Render(visual);
        var buffer = new byte[pxW * pxH * 4];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, pxW, pxH), handle.AddrOfPinnedObject(), buffer.Length, pxW * 4);
        }
        finally
        {
            handle.Free();
        }
        pixels = buffer;
        if (DebugEnabled())
        {
            DebugLog($"snapshot px={pxW}x{pxH} dip={dipW:F1}x{dipH:F1}");
            File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "ati_debug_snapshot.bgra"), buffer);
        }
        return true;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_clockStarted)
            return;
        _clockStarted = true;
        _clock.Restart();
        _timer.Start();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_cleaned)
            return;
        _canceled = true;
        _finished = true;
        Cleanup(closeWindow: false);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_finished || _canceled)
            return;
        long elapsedMs = (long)_clock.Elapsed.TotalMilliseconds;
        if (!_sourceHiddenNotified && elapsedMs >= HideSourceDelayMs)
        {
            _sourceHiddenNotified = true;
            try { _onSourceHidden?.Invoke(); } catch { }
        }
        if (elapsedMs >= _maxEndMs)
        {
            Finish();
            return;
        }
        try
        {
            _canvas.Update(elapsedMs);
            _canvas.InvalidateVisual();
        }
        catch
        {
            Finish();
        }
    }

    private void Finish()
    {
        if (_finished || _canceled)
            return;
        _finished = true;
        if (!_sourceHiddenNotified)
        {
            // 异常提前收尾时也要把原悬浮窗隐藏掉，避免关闭流程被吞掉
            _sourceHiddenNotified = true;
            try { _onSourceHidden?.Invoke(); } catch { }
        }
        Cleanup(closeWindow: true);
        try { _onFinished?.Invoke(); } catch { }
    }

    private void Cleanup(bool closeWindow)
    {
        if (_cleaned)
            return;
        _cleaned = true;
        try { _timer.Stop(); } catch { }
        try { _timer.Tick -= OnTick; } catch { }
        try { _window.Opened -= OnWindowOpened; } catch { }
        try { _window.Closed -= OnWindowClosed; } catch { }
        if (closeWindow)
        {
            try { _window.Close(); } catch { }
        }
        try { _canvas.Dispose(); } catch { }
    }

#if WINDOWS
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

    private static void ApplyClickThrough(Window window)
    {
        try
        {
            IntPtr hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero)
                return;
            int ex = GetWindowLongW(hwnd, GwlExStyle);
            ex |= WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate;
            SetWindowLongW(hwnd, GwlExStyle, ex);
        }
        catch { }
    }
#else
    private static void ApplyClickThrough(Window window) { }
#endif

    // ====================== 消散画布（快照碎裂遮罩 + 粒子光栅化） ======================

    private sealed class DissolveCanvas : Control, IDisposable
    {
        private readonly byte[] _source;
        private readonly float[] _edgeCenter;
        private readonly int _cardPxW;
        private readonly int _cardPxH;
        private readonly double _dipW;
        private readonly double _dipH;
        private readonly int _overlayPxW;
        private readonly int _overlayPxH;
        private readonly double _overlayDipW;
        private readonly double _overlayDipH;
        private readonly double _scaleX;
        private readonly double _scaleY;
        private readonly double _cardOffsetXDip;
        private readonly double _cardOffsetYDip;
        private readonly Rect _cardRectDip;
        private readonly WriteableBitmap _masked;
        private readonly WriteableBitmap _particleLayer;
        private readonly ParticleSeed[] _particles;
        private readonly float[] _windLutFx;
        private readonly float[] _windLutFy;
        private readonly float _windLutMinAlong;
        private readonly float _windLutMinAcross;
        private readonly int _windLutW;
        private readonly int _windLutH;
        private const float WindFieldLutStepDip = 4f;
        private const float InvWindFieldLutStepDip = 1f / WindFieldLutStepDip;
        private double _lastMaskProgress = -1;
        private bool _disposed;

        public long MaxEndMs { get; }
        public int ParticleCount => _particles.Length;

        public DissolveCanvas(
            byte[] sourcePixels,
            int cardPxW,
            int cardPxH,
            double dipW,
            double dipH,
            int overlayPxW,
            int overlayPxH,
            double overlayDipW,
            double overlayDipH,
            double scaleX,
            double scaleY,
            Rect cardRectDip,
            double cornerRadiusDip)
        {
            _source = sourcePixels;
            _cardPxW = cardPxW;
            _cardPxH = cardPxH;
            _dipW = dipW;
            _dipH = dipH;
            _overlayPxW = overlayPxW;
            _overlayPxH = overlayPxH;
            _overlayDipW = overlayDipW;
            _overlayDipH = overlayDipH;
            _scaleX = scaleX;
            _scaleY = scaleY;
            _cardRectDip = cardRectDip;
            _cardOffsetXDip = cardRectDip.X;
            _cardOffsetYDip = cardRectDip.Y;
            IsHitTestVisible = false;
            ClipToBounds = true;

            _edgeCenter = BuildEdgeCenterMap(cardPxW, cardPxH);
            uint seedBase = unchecked((uint)Interlocked.Increment(ref _seedCounter) * 2654435761u);
            _particles = BuildParticles(
                sourcePixels, cardPxW, cardPxH, scaleX, scaleY, dipW, dipH,
                cardRectDip.X, cardRectDip.Y, cornerRadiusDip, seedBase, out long maxEndMs);
            MaxEndMs = maxEndMs;
            BuildWindFieldLut(dipW, dipH, out _windLutFx, out _windLutFy, out _windLutMinAlong, out _windLutMinAcross,
                out _windLutW, out _windLutH);

            var maskedDpi = new Vector(96.0 * scaleX, 96.0 * scaleY);
            _masked = new WriteableBitmap(
                new PixelSize(cardPxW, cardPxH), maskedDpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
            CopySourceToMasked();

            var overlayDpi = new Vector(96.0 * scaleX, 96.0 * scaleY);
            _particleLayer = new WriteableBitmap(
                new PixelSize(overlayPxW, overlayPxH), overlayDpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (_disposed)
                return;
            // 粒子在快照下方：像素消失的瞬间正好露出同一位置出生的粒子
            // 注意：必须用三参数重载并显式传「像素」源矩形。
            // 两参数 DrawImage(image, destRect) 会用 new Rect(image.Size) 当源矩形，而 Size 是 DIP（= 像素 / 缩放），
            // Skia 却按位图像素解释源矩形 —— 在缩放 >100% 时只会取左上角 1/scale 的像素再放大铺满，粒子/碎裂纹整体挤到右下角。
            var particleSrcPx = new Rect(0, 0, _particleLayer.PixelSize.Width, _particleLayer.PixelSize.Height);
            var maskedSrcPx = new Rect(0, 0, _masked.PixelSize.Width, _masked.PixelSize.Height);
            context.DrawImage(_particleLayer, particleSrcPx, new Rect(0, 0, _overlayDipW, _overlayDipH));
            context.DrawImage(_masked, maskedSrcPx, _cardRectDip);
        }

        public void Update(long elapsedMs)
        {
            if (_disposed)
                return;
            double progress = Math.Min(CrumbleEndProgress, elapsedMs / DissolveDurationMs);
            if (progress != _lastMaskProgress)
            {
                UpdateMask(progress);
                _lastMaskProgress = progress;
            }
            UpdateParticleLayer(elapsedMs);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _masked.Dispose(); } catch { }
            try { _particleLayer.Dispose(); } catch { }
        }

        private float[] BuildEdgeCenterMap(int w, int h)
        {
            var map = new float[w * h];
            float span = 1f - EdgeHalfWidth * 2f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float noise = CrumbleNoise((uint)x, (uint)y);
                    float baseValue = Math.Clamp(CrumbleMidpoint + (noise - 0.5f) * NoiseAmplitude, 0f, 1f);
                    map[y * w + x] = EdgeHalfWidth + span * baseValue;
                }
            }
            return map;
        }

        private void CopySourceToMasked()
        {
            using var fb = _masked.Lock();
            unsafe
            {
                byte* dstBase = (byte*)fb.Address;
                fixed (byte* srcBase = _source)
                {
                    int rowBytes = _cardPxW * 4;
                    for (int y = 0; y < _cardPxH; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + y * rowBytes,
                            dstBase + y * fb.RowBytes,
                            rowBytes, rowBytes);
                    }
                }
            }
        }

        private void UpdateMask(double progress)
        {
            using var fb = _masked.Lock();
            unsafe
            {
                byte* dstBase = (byte*)fb.Address;
                fixed (byte* srcBase = _source)
                fixed (float* centerBase = _edgeCenter)
                {
                    int rowBytes = _cardPxW * 4;
                    for (int y = 0; y < _cardPxH; y++)
                    {
                        byte* srcRow = srcBase + y * rowBytes;
                        byte* dstRow = dstBase + y * fb.RowBytes;
                        float* centerRow = centerBase + y * _cardPxW;
                        for (int x = 0; x < _cardPxW; x++)
                        {
                            int o = x * 4;
                            byte a = srcRow[o + 3];
                            if (a == 0)
                            {
                                *(uint*)(dstRow + o) = 0;
                                continue;
                            }
                            float center = centerRow[x];
                            float t = (float)((progress - (center - EdgeHalfWidth)) / (EdgeHalfWidth * 2f));
                            if (t <= 0f)
                            {
                                *(uint*)(dstRow + o) = *(uint*)(srcRow + o);
                            }
                            else if (t >= 1f)
                            {
                                *(uint*)(dstRow + o) = 0;
                            }
                            else
                            {
                                float cov = 1f - t * t * (3f - 2f * t);
                                dstRow[o + 0] = (byte)(srcRow[o + 0] * cov + 0.5f);
                                dstRow[o + 1] = (byte)(srcRow[o + 1] * cov + 0.5f);
                                dstRow[o + 2] = (byte)(srcRow[o + 2] * cov + 0.5f);
                                dstRow[o + 3] = (byte)(a * cov + 0.5f);
                            }
                        }
                    }
                }
            }
        }

        private void UpdateParticleLayer(long elapsedMs)
        {
            using var fb = _particleLayer.Lock();
            int byteCount = fb.RowBytes * _overlayPxH;
            float ageBurst = elapsedMs * 0.001f;
            float burst = 1f - MathF.Exp(-3f * ageBurst);
            float scaleX = (float)_scaleX;
            float scaleY = (float)_scaleY;
            float cardOffsetXDip = (float)_cardOffsetXDip;
            float cardOffsetYDip = (float)_cardOffsetYDip;
            int overlayPxW = _overlayPxW;
            int overlayPxH = _overlayPxH;
            int rowBytes = fb.RowBytes;
            unsafe
            {
                byte* dstBase = (byte*)fb.Address;
                new Span<byte>(dstBase, byteCount).Clear();

                for (int i = 0; i < _particles.Length; i++)
                {
                    ref readonly ParticleSeed p = ref _particles[i];
                    long since = elapsedMs - p.ReleaseMs;
                    if (since < 0 || since >= p.LifetimeMs)
                        continue;

                    float age = since * 0.001f;
                    float life = since * p.InvLifetimeMs;
                    float expDrag = MathF.Exp(-p.Drag * age);
                    float travel = p.WindSpeed * (age - (1f - expDrag) / p.Drag);
                    float along = p.BornAlongDip + travel;
                    SampleWindField(along, p.BornAcrossDip, out float fx, out float fy);
                    float meanderX = (fx - p.FieldBirthX) * MeanderDip;
                    float meanderY = (fy - p.FieldBirthY) * MeanderDip;
                    float dispX = WindX * (travel + 0.32f * meanderY) - WindY * meanderX + p.BurstX * burst;
                    float dispY = WindY * (travel + 0.32f * meanderY) + WindX * meanderX + p.BurstY * burst;
                    float radiusDip = p.RadiusDip * (1f + (EndRadiusScale - 1f) * life);
                    float opacity = (1f - life * life) * p.SourceAlpha;
                    if (opacity <= 0.002f)
                        continue;

                    float cx = p.BaseCx + dispX * scaleX;
                    float cy = p.BaseCy + dispY * scaleY;
                    float rpx = radiusDip * scaleX;
                    if (cx + rpx < -1f || cx - rpx > overlayPxW + 1f || cy + rpx < -1f || cy - rpx > overlayPxH + 1f)
                        continue;

                    float outer = rpx + 0.625f;
                    float outer2 = outer * outer;
                    float inner = rpx - 0.625f;
                    float inner2 = inner > 0f ? inner * inner : -1f;
                    int py0 = (int)MathF.Ceiling(cy - outer - 0.5f);
                    int py1 = (int)MathF.Floor(cy + outer - 0.5f);
                    if (py0 < 0) py0 = 0;
                    if (py1 >= overlayPxH) py1 = overlayPxH - 1;
                    if (py0 > py1)
                        continue;

                    byte pb = p.Blue, pg = p.Green, pr = p.Red;
                    float alpha255 = 255f * opacity;
                    for (int py = py0; py <= py1; py++)
                    {
                        float dy = (py + 0.5f) - cy;
                        float rem = outer2 - dy * dy;
                        if (rem <= 0f)
                            continue;
                        float halfSpan = MathF.Sqrt(rem);
                        int px0 = (int)MathF.Ceiling(cx - halfSpan - 0.5f);
                        int px1 = (int)MathF.Floor(cx + halfSpan - 0.5f);
                        if (px0 < 0) px0 = 0;
                        if (px1 >= overlayPxW) px1 = overlayPxW - 1;
                        if (px0 > px1)
                            continue;
                        byte* row = dstBase + py * rowBytes;
                        for (int px = px0; px <= px1; px++)
                        {
                            float dx = (px + 0.5f) - cx;
                            float d2 = dx * dx + dy * dy;
                            float coverage;
                            if (d2 <= inner2)
                            {
                                coverage = 1f;
                            }
                            else
                            {
                                float dist = MathF.Sqrt(d2);
                                float edge = (dist - rpx) * 0.8f + 0.5f;
                                if (edge >= 1f)
                                    continue;
                                coverage = 1f - edge * edge * (3f - 2f * edge);
                            }
                            float alpha = opacity * coverage;
                            if (alpha <= 0.002f)
                                continue;
                            int o = px * 4;
                            float inv = 1f - alpha;
                            row[o + 0] = (byte)(row[o + 0] * inv + pb * alpha + 0.5f);
                            row[o + 1] = (byte)(row[o + 1] * inv + pg * alpha + 0.5f);
                            row[o + 2] = (byte)(row[o + 2] * inv + pr * alpha + 0.5f);
                            row[o + 3] = (byte)(row[o + 3] * inv + alpha255 * coverage + 0.5f);
                        }
                    }
                }
            }
        }

        private static ParticleSeed[] BuildParticles(
            byte[] source,
            int w,
            int h,
            double scaleX,
            double scaleY,
            double dipW,
            double dipH,
            double cardOffsetXDip,
            double cardOffsetYDip,
            double cornerRadiusDip,
            uint seedBase,
            out long maxEndMs)
        {
            // 按整张卡片的圆角范围均匀采样，而不是只从 α≥48 的墨迹像素里选：
            // 液态玻璃卡片在 RenderTargetBitmap 快照里的内部底色常是透明/极低 alpha（折射位图来自实时抓屏），
            // 旧实现只扫墨迹像素，粒子于是跟着文字密度走——实测白字大字集中在右侧/下半区，看起来就是“粒子堆在右下角”。
            // 新实现让卡面每个像素都有机会生粒子：α≥48 的文字/描边保留原色，其余像素生成淡蓝白玻璃尘埃粒子。
            float radiusPx = (float)Math.Clamp(cornerRadiusDip * scaleX, 0.0, Math.Min(w, h) * 0.5);
            long candidates = 0;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (InsideRoundedRect(x, y, w, h, radiusPx))
                        candidates++;
                }
            }

            if (candidates <= 0)
            {
                maxEndMs = (long)Math.Ceiling(CrumbleEndProgress * DissolveDurationMs);
                return Array.Empty<ParticleSeed>();
            }

            int target = (int)Math.Round(dipW * dipH * ParticleDensityPerDipSquare);
            target = Math.Clamp(target, MinParticlesTarget, MaxParticles);
            double wanted = Math.Min(candidates, target);
            uint threshold24 = (uint)Math.Min(16777215.0, wanted / candidates * 16777216.0);

            var list = new List<ParticleSeed>(Math.Min(target, (int)Math.Min(candidates, int.MaxValue)));
            long endMs = (long)Math.Ceiling(CrumbleEndProgress * DissolveDurationMs);
            bool debug = DebugEnabled();
            int debugZero = 0, debugLow = 0, debugInk = 0;
            var debugBins = new int[4, 4];
            var debugRel = new int[4];
            for (int y = 0; y < h; y++)
            {
                int rowOffset = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    if (!InsideRoundedRect(x, y, w, h, radiusPx))
                        continue;
                    int o = rowOffset + x * 4;
                    byte a = source[o + 3];
                    if (debug)
                    {
                        if (a == 0) debugZero++;
                        else if (a < MinimumInkAlpha) debugLow++;
                        else debugInk++;
                    }
                    uint pixelSeed = unchecked((uint)x ^ ((uint)y * 0x9E3779B9u));
                    uint random = HashParticleSeed(unchecked(pixelSeed + seedBase));
                    if ((random & 0x00FFFFFFu) >= threshold24)
                        continue;

                    byte r, g, b;
                    float sourceAlpha;
                    float invA = 255f / Math.Max(1, (int)a);
                    var unpremulR = MathF.Min(255f, source[o + 2] * invA);
                    var unpremulG = MathF.Min(255f, source[o + 1] * invA);
                    var unpremulB = MathF.Min(255f, source[o + 0] * invA);
                    if (a >= MinimumInkAlpha && IsVisibleInkPixel(unpremulR, unpremulG, unpremulB))
                    {
                        r = (byte)unpremulR;
                        g = (byte)unpremulG;
                        b = (byte)unpremulB;
                        sourceAlpha = (a / 255f) * 0.96f;
                    }
                    else
                    {
                        // 卡面底色 / 透明玻璃 / 深色文字：统一补明亮的液态玻璃尘埃粒子。
                        // 真实快照的卡片底板并不透明（进程内 _containerBorder.Background、子进程 _card.Background 同为 ≈0xCC 深灰），
                        // 旧实现只按 alpha≥48 判墨迹，会把整块深灰底板也当成墨迹生成暗灰粒子——贴在深色桌面上完全看不见，
                        // 肉眼只剩亮色文字所在位置（右列白色数字/下半区）有粒子，就成了“粒子堆在右下角”。
                        // 因此再按亮度/饱和度区分：只有亮白/彩色文字保留快照原色，其余卡面像素一律生成淡蓝白尘埃（顶部略亮），
                        // 让整张卡片从左到右、从上到下都有可见粒子。
                        float topWeight = 1f - (y + 0.5f) / h;
                        float shade = SampleParticleSeed(unchecked(random ^ 0x7F4A7C15u));
                        float dustMix = SampleParticleSeed(unchecked(random ^ 0x94D049BBu));
                        float baseAlpha = (0.32f + 0.16f * topWeight) * (0.85f + 0.30f * shade);
                        sourceAlpha = baseAlpha * 0.96f;
                        r = (byte)(218 + (int)(26f * dustMix));
                        g = (byte)(234 + (int)(15f * dustMix));
                        b = 255;
                    }

                    // 出生点落在该像素内部（x+0..1, y+0..1），保持逐像素颗粒感
                    float bornX = x + SampleParticleSeed(unchecked(random ^ 0x967A889Bu));
                    float bornY = y + SampleParticleSeed(unchecked(random ^ 0x02E5BE93u));
                    if (bornX > w - 0.001f) bornX = w - 0.001f;
                    if (bornY > h - 0.001f) bornY = h - 0.001f;

                    float bornXDip = (float)(bornX / scaleX);
                    float bornYDip = (float)(bornY / scaleY);

                    // 释放时刻 = 该像素的碎裂阈值 + 半透明边宽（与 inkPixelShader 的阈值公式一致）
                    float releaseProgress = Math.Clamp(CrumbleEdgeCenterAt(bornX, bornY) + EdgeHalfWidth, 0f, 1f);
                    uint releaseMs = (uint)Math.Ceiling(releaseProgress * DissolveDurationMs);

                    float speed = WindSpeedDipPerSecond *
                        Lerp(MinimumWindSpeedFraction, MaximumWindSpeedFraction, SampleParticleSeed(unchecked(random ^ 0xC2B2AE35u)));
                    float radius = Lerp(
                        MinimumRadiusDip,
                        MaximumRadiusDip,
                        MathF.Pow(SampleParticleSeed(unchecked(random ^ 0xA511E9B3u)), RadiusDistributionExponent));

                    float alongDip = bornXDip * WindX + bornYDip * WindY;
                    float acrossDip = bornYDip * WindX - bornXDip * WindY;
                    float gust = 1f + GustVariation *
                        MathF.Sin(0.019f * alongDip + 0.031f * acrossDip + 0.9f) *
                        MathF.Cos(0.027f * acrossDip - 0.011f * alongDip - 0.4f);
                    float drag = AccelerationPerSecond * gust *
                        Lerp(1f - AccelerationJitter, 1f + AccelerationJitter, SampleParticleSeed(unchecked(random ^ 0xD3A2646Cu)));

                    float burstAngle = 2f * MathF.PI * SampleParticleSeed(unchecked(random ^ 0x85EBCA77u));
                    float burstDistance = Lerp(MinimumBurstDip, MaximumBurstDip, SampleParticleSeed(unchecked(random ^ 0x165667B1u)));

                    float lifetime = Lerp(
                        MinimumLifetimeMs,
                        MaximumLifetimeMs,
                        SampleParticleSeed(unchecked(random ^ 0x27D4EB2Fu)));
                    if (lifetime < MinimumLifetimeMs) lifetime = MinimumLifetimeMs;
                    if (lifetime > MaximumLifetimeMs) lifetime = MaximumLifetimeMs;

                    DriftWindField(alongDip, acrossDip, out float fx, out float fy);

                    uint lifeMs = (uint)Math.Round(lifetime);

                    var seed = new ParticleSeed
                    {
                        BornAlongDip = alongDip,
                        BornAcrossDip = acrossDip,
                        BaseCx = (float)((cardOffsetXDip + bornXDip) * scaleX),
                        BaseCy = (float)((cardOffsetYDip + bornYDip) * scaleY),
                        WindSpeed = speed,
                        RadiusDip = radius,
                        Drag = drag,
                        FieldBirthX = fx,
                        FieldBirthY = fy,
                        BurstX = MathF.Cos(burstAngle) * burstDistance,
                        BurstY = MathF.Sin(burstAngle) * burstDistance,
                        ReleaseMs = releaseMs,
                        LifetimeMs = lifeMs,
                        InvLifetimeMs = 1f / lifeMs,
                        Red = r,
                        Green = g,
                        Blue = b,
                        SourceAlpha = sourceAlpha,
                    };
                    list.Add(seed);
                    if (debug)
                    {
                        int bx = Math.Min(3, (int)(bornX / w * 4));
                        int by = Math.Min(3, (int)(bornY / h * 4));
                        debugBins[by, bx]++;
                        int ri = releaseMs < 160 ? 0 : releaseMs < 320 ? 1 : releaseMs < 504 ? 2 : 3;
                        debugRel[ri]++;
                    }
                    long particleEnd = releaseMs + lifeMs;
                    if (particleEnd > endMs)
                        endMs = particleEnd;
                }
            }
            maxEndMs = endMs + 60; // 末尾多留一拍，保证最后一批粒子完全消失
            if (debug)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append($"particles={list.Count} candidates={candidates} alpha0={debugZero} low={debugLow} ink={debugInk}");
                sb.Append(" bins=[");
                for (int by = 0; by < 4; by++)
                {
                    if (by > 0) sb.Append(';');
                    for (int bx = 0; bx < 4; bx++) sb.Append(debugBins[by, bx] + (bx < 3 ? "," : ""));
                }
                sb.Append("] rel=[<160:");
                sb.Append(debugRel[0] + ",160-320:" + debugRel[1] + ",320-504:" + debugRel[2] + ",>504:" + debugRel[3] + "]");
                DebugLog(sb.ToString());
            }
            return list.ToArray();
        }

        private static bool IsVisibleInkPixel(float r, float g, float b)
        {
            float max = MathF.Max(r, MathF.Max(g, b));
            float min = MathF.Min(r, MathF.Min(g, b));
            float luminance = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            // 亮白文字直接保留；彩色学科文字即使亮度一般，只要色相足够区分于灰底也保留。
            return luminance >= 105f || (max - min >= 40f && luminance >= 55f);
        }

        private static bool InsideRoundedRect(int x, int y, int w, int h, float radius)
        {
            if (radius <= 0.5f)
                return true;
            float fx = x + 0.5f;
            float fy = y + 0.5f;
            float cx = fx < radius ? radius : (fx > w - radius ? w - radius : fx);
            float cy = fy < radius ? radius : (fy > h - radius ? h - radius : fy);
            float dx = fx - cx;
            float dy = fy - cy;
            return dx * dx + dy * dy <= radius * radius;
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;

        private static float CrumbleNoise(uint px, uint py)
        {
            uint hash = HashParticleSeed(px ^ (py * 0x9E3779B9u));
            uint second = unchecked((hash ^ 0x68E31DA4u) * 0x9E3779B9u);
            second ^= second >> 16;
            return ((hash & 0x00FFFFFFu) + (second >> 8)) * (1f / 33554432f);
        }

        private static float CrumbleEdgeCenterAt(float x, float y)
        {
            uint px = (uint)Math.Max(0, (int)x);
            uint py = (uint)Math.Max(0, (int)y);
            float noise = CrumbleNoise(px, py);
            float baseValue = Math.Clamp(CrumbleMidpoint + (noise - 0.5f) * NoiseAmplitude, 0f, 1f);
            return EdgeHalfWidth + (1f - EdgeHalfWidth * 2f) * baseValue;
        }

        private static void DriftWindField(float p0, float p1, out float fx, out float fy)
        {
            fx = MathF.Sin(p0 * -0.01376f + p1 * 0.03007f)
                + 0.6f * MathF.Sin(p0 * 0.04706f + p1 * 0.05930f + 1.7f);
            fy = MathF.Sin(p0 * 0.01200f + p1 * 0.04325f + 0.6f);
        }

        private static void BuildWindFieldLut(
            double dipW, double dipH,
            out float[] lutFx, out float[] lutFy,
            out float minAlong, out float minAcross,
            out int width, out int height)
        {
            // 出生点沿风向/垂直风向的投影范围：四个角即可确定
            float w = (float)dipW, h = (float)dipH;
            float minBornAlong = Math.Min(0f, w * WindX) + Math.Min(0f, h * WindY);
            float maxBornAlong = Math.Max(0f, w * WindX) + Math.Max(0f, h * WindY);
            float maxTravel = 430f; // 寿命 2.5s、阻力最小时的漂移上限
            float c0 = 0f, c1 = -w * WindY, c2 = h * WindX, c3 = h * WindX - w * WindY;
            float minA = Math.Min(Math.Min(c0, c1), Math.Min(c2, c3));
            float maxA = Math.Max(Math.Max(c0, c1), Math.Max(c2, c3));
            minAlong = minBornAlong - 24f;
            float maxAlong = maxBornAlong + maxTravel + 24f;
            minAcross = minA - 24f;
            float maxAcross = maxA + 24f;
            width = Math.Max(2, (int)MathF.Ceiling((maxAcross - minAcross) * InvWindFieldLutStepDip) + 1);
            height = Math.Max(2, (int)MathF.Ceiling((maxAlong - minAlong) * InvWindFieldLutStepDip) + 1);
            lutFx = new float[width * height];
            lutFy = new float[width * height];
            for (int ia = 0; ia < height; ia++)
            {
                float along = minAlong + ia * WindFieldLutStepDip;
                int row = ia * width;
                for (int ic = 0; ic < width; ic++)
                {
                    float across = minAcross + ic * WindFieldLutStepDip;
                    DriftWindField(along, across, out float fx, out float fy);
                    lutFx[row + ic] = fx;
                    lutFy[row + ic] = fy;
                }
            }
        }

        private void SampleWindField(float along, float across, out float fx, out float fy)
        {
            float a = (along - _windLutMinAlong) * InvWindFieldLutStepDip;
            float c = (across - _windLutMinAcross) * InvWindFieldLutStepDip;
            int maxA = _windLutH - 2, maxC = _windLutW - 2;
            if (a < 0f) a = 0f; else if (a > maxA) a = maxA;
            if (c < 0f) c = 0f; else if (c > maxC) c = maxC;
            int ia = (int)a;
            int ic = (int)c;
            if (ia > maxA) ia = maxA;
            if (ic > maxC) ic = maxC;
            float ta = a - ia;
            float tc = c - ic;
            int idx = ia * _windLutW + ic;
            int idxNextA = idx + _windLutW;
            float fx00 = _windLutFx[idx], fx01 = _windLutFx[idx + 1];
            float fx10 = _windLutFx[idxNextA], fx11 = _windLutFx[idxNextA + 1];
            float fy00 = _windLutFy[idx], fy01 = _windLutFy[idx + 1];
            float fy10 = _windLutFy[idxNextA], fy11 = _windLutFy[idxNextA + 1];
            float fx0 = fx00 + (fx01 - fx00) * tc;
            float fx1 = fx10 + (fx11 - fx10) * tc;
            float fy0 = fy00 + (fy01 - fy00) * tc;
            float fy1 = fy10 + (fy11 - fy10) * tc;
            fx = fx0 + (fx1 - fx0) * ta;
            fy = fy0 + (fy1 - fy0) * ta;
        }

        private static uint HashParticleSeed(uint value)
        {
            unchecked
            {
                value ^= value >> 16;
                value *= 0x7FEB352Du;
                value ^= value >> 15;
                value *= 0x846CA68Bu;
                return value ^ (value >> 16);
            }
        }

        private static float SampleParticleSeed(uint value)
        {
            return (HashParticleSeed(value) & 0x00FFFFFFu) * (1f / 16777216f);
        }

        private struct ParticleSeed
        {
            public float BornAlongDip;
            public float BornAcrossDip;
            public float BaseCx;
            public float BaseCy;
            public float WindSpeed;
            public float RadiusDip;
            public float Drag;
            public float FieldBirthX;
            public float FieldBirthY;
            public float BurstX;
            public float BurstY;
            public uint ReleaseMs;
            public uint LifetimeMs;
            public float InvLifetimeMs;
            public byte Red;
            public byte Green;
            public byte Blue;
            public float SourceAlpha;
        }
    }
}