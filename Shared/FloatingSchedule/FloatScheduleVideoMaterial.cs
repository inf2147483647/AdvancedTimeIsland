// 视频材质（共享层：System / Avalonia）。材质 6 = 视频：
//   用 FloatScheduleVideoReader（Media Foundation）逐帧解出 BGRA → 写入 Avalonia WriteableBitmap →
//   由 FloatScheduleVideoView 在卡片背景层按 UniformToFill 绘制（圆角裁切与卡片一致）。
// 静音：解码器只选视频流，音频流不参与解码。
// 循环：读到末尾自动回开头继续播放。
// 异常：不支持格式 / 文件损坏 / 无解码器 / 非 Windows → Attach 返回 null，调用方回退半透明；
//   播放中途出错只停在该帧（保留最后一帧），不会把异常抛到 UI 线程。
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>把本地视频作为卡片背景材质播放（附在卡片上的一个绘制层）。</summary>
public static class FloatScheduleVideoMaterial
{
    /// <summary>当前平台是否支持（视频解码依赖 Windows Media Foundation）。</summary>
    public static bool IsSupported => FloatScheduleVideoReader.IsSupported;

    /// <summary>最近一次失败原因（供界面提示 / 日志）；null 表示当前没有错误。</summary>
    public static string? LastError { get; private set; }

    /// <summary>失败通知（宿主可转发到自己的日志）。每次失败都会触发。</summary>
    public static event Action<string>? ErrorReported;

    static readonly ConditionalWeakTable<Border, Session> Sessions = new();

    sealed class Session
    {
        public string Path = "";
        public Player? Player;
        /// <summary>该路径已判定失败：不重复尝试（悬浮窗每 5s 重建一次内容树，避免反复解析坏文件）。</summary>
        public bool Failed;
    }

    /// <summary>
    /// 为卡片附上视频层：成功返回绘制层控件（由调用方叠在内容之下），失败返回 null（调用方回退半透明）。
    /// 同一个卡片 + 同一路径会复用同一个播放器（重建内容树不重新打开文件、不重启播放）。
    /// 打开是同步的（本地文件毫秒级），且只在材质/路径变化时发生一次。
    /// </summary>
    public static Control? Attach(Border card, string? path, double cornerRadius)
    {
        if (!IsSupported)
        {
            ReportError("当前平台不支持视频材质（视频解码仅 Windows 提供），已回退半透明");
            return null;
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            ReportError("未选择视频文件，已回退半透明");
            return null;
        }
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch { ReportError("视频文件路径无效，已回退半透明"); return null; }

        var session = Sessions.GetValue(card, _ => new Session());
        if (!string.Equals(session.Path, full, StringComparison.OrdinalIgnoreCase))
        {
            session.Player?.Dispose();
            session.Player = null;
            session.Path = full;
            session.Failed = false;
        }
        if (session.Player == null)
        {
            if (session.Failed) return null;
            var player = Player.TryCreate(full, out var error);
            if (player == null)
            {
                session.Failed = true;
                ReportError(error ?? "视频加载失败，已回退半透明");
                return null;
            }
            session.Player = player;
            LastError = null;
        }
        return session.Player.CreateView(Math.Max(0, cornerRadius));
    }

    /// <summary>释放该卡片的视频资源（材质切走 / 窗口关闭时调用）。</summary>
    public static void Detach(Border? card)
    {
        if (card == null) return;
        if (!Sessions.TryGetValue(card, out var session)) return;
        session.Player?.Dispose();
        session.Player = null;
        Sessions.Remove(card);
    }

    /// <summary>清除错误状态（切换材质/路径后由调用方重置）。</summary>
    public static void ClearError() => LastError = null;

    static void ReportError(string message)
    {
        LastError = message;
        try { ErrorReported?.Invoke(message); } catch { }
    }

    // ===================== 播放器（解码线程 + 位图提交）=====================

    sealed class Player : IDisposable
    {
        readonly FloatScheduleVideoReader _reader;
        readonly CancellationTokenSource _cts = new();
        readonly ManualResetEventSlim _stopped = new(false);
        readonly object _gate = new();
        byte[]? _pending;
        int _pendingW, _pendingH, _commitQueued;
        WriteableBitmap? _bitmap;
        FloatScheduleVideoView? _view;
        int _disposed;

        Player(FloatScheduleVideoReader reader) => _reader = reader;

        public static Player? TryCreate(string path, out string? error)
        {
            var reader = FloatScheduleVideoReader.TryOpen(path, out error);
            if (reader == null) return null;
            var p = new Player(reader);
            p.Start();
            return p;
        }

        public Control CreateView(double cornerRadius)
        {
            var view = new FloatScheduleVideoView(cornerRadius);
            _view = view;
            var bmp = _bitmap;
            if (bmp != null) view.SetFrame(bmp);
            return view;
        }

        void Start()
        {
            var t = new Thread(Loop) { IsBackground = true, Name = "ATI-VideoMaterial" };
            t.Start();
        }

        /// <summary>解码 + 按帧时间戳节拍（避免解码快于实时导致"快进"）。异常一律收敛为"停在此帧"。</summary>
        void Loop()
        {
            try
            {
                var clock = Stopwatch.StartNew();
                long baseTs = -1;
                while (!_cts.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    var result = _reader.ReadFrame(out var frame, out long ts);
                    if (result == FloatScheduleVideoReadResult.Error)
                    {
                        ReportError("视频解码中断（文件可能已损坏或格式不受支持），已停在最后一帧");
                        break;
                    }
                    if (result == FloatScheduleVideoReadResult.EndOfStream)
                    {
                        if (!_reader.SeekToStart())
                        {
                            break;   // 不支持 seek 的源：播一遍后停在最后一帧
                        }
                        baseTs = -1;
                        clock.Restart();
                        continue;
                    }
                    if (result != FloatScheduleVideoReadResult.Frame || frame == null)
                    {
                        // 无帧（时间戳/类型切换事件）：直接读下一帧，避免空转占满 CPU
                        if (_cts.Token.WaitHandle.WaitOne(1)) break;
                        continue;
                    }
                    if (baseTs < 0) baseTs = ts;
                    double dueMs = (ts - baseTs) / 10000.0;      // 100ns → ms
                    double elapsed = clock.Elapsed.TotalMilliseconds;
                    double wait = dueMs - elapsed;
                    if (wait < -500)
                    {
                        // 解码明显落后（大分辨率 / 慢盘）：重新对齐时间基准，避免越播越慢
                        baseTs = ts;
                        clock.Restart();
                        wait = 0;
                    }
                    if (wait > 1 && _cts.Token.WaitHandle.WaitOne((int)Math.Min(wait, 500))) break;
                    Submit(frame, _reader.Width, _reader.Height);
                }
            }
            catch (Exception ex)
            {
                ReportError("视频播放异常：" + ex.Message);
            }
            finally
            {
                try { _reader.Dispose(); } catch { }
                _stopped.Set();
            }
        }

        // 后台解码线程 → UI 线程：只保留"最新一帧"（UI 忙时自动丢帧，不排队堆积）
        void Submit(byte[] bgra, int w, int h)
        {
            lock (_gate)
            {
                _pending = bgra;
                _pendingW = w;
                _pendingH = h;
                if (_commitQueued == 1) return;
                _commitQueued = 1;
            }
            Dispatcher.UIThread.Post(Commit, DispatcherPriority.Render);
        }

        void Commit()
        {
            byte[]? buf;
            int w, h;
            lock (_gate)
            {
                buf = _pending;
                w = _pendingW;
                h = _pendingH;
                _pending = null;
                _commitQueued = 0;
            }
            if (buf == null || Volatile.Read(ref _disposed) == 1 || w <= 0 || h <= 0) return;
            try
            {
                WriteableBitmap? old = null;
                if (_bitmap == null || _bitmap.PixelSize.Width != w || _bitmap.PixelSize.Height != h)
                {
                    old = _bitmap;
                    _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                }
                using (var fb = _bitmap.Lock())
                {
                    int srcRow = w * 4;
                    unsafe
                    {
                        fixed (byte* src = buf)
                        {
                            for (int y = 0; y < h; y++)
                                Buffer.MemoryCopy(src + y * srcRow, (byte*)fb.Address + y * fb.RowBytes, fb.RowBytes, srcRow);
                            // 视频 RGB32 的 Alpha 通道未定义（常为 0）：强制不透明，否则预乘后整块透明
                            for (int y = 0; y < h; y++)
                            {
                                byte* row = (byte*)fb.Address + y * fb.RowBytes;
                                for (int x = 0; x < w; x++) row[x * 4 + 3] = 255;
                            }
                        }
                    }
                }
                _view?.SetFrame(_bitmap);
                old?.Dispose();   // 分辨率变化时的旧位图（此时已无人引用）才释放
            }
            catch (Exception ex)
            {
                ReportError("视频帧提交失败：" + ex.Message);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try { _cts.Cancel(); } catch { }
            // 不在 UI 线程等解码线程：后台等待它自行释放（读取循环每帧都会检查取消标记）
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { _stopped.Wait(5000); } catch { }
                try { _reader.Dispose(); } catch { }
            });
        }
    }

    // ===================== 绘制层 =====================

    /// <summary>按 UniformToFill 绘制视频帧；圆角裁切与卡片圆角一致。</summary>
    sealed class FloatScheduleVideoView : Control
    {
        readonly double _radius;
        IImage? _frame;

        public FloatScheduleVideoView(double radius)
        {
            _radius = radius;
            ClipToBounds = true;
            IsHitTestVisible = false;   // 视频层不参与命中测试（点击/拖动仍落在卡片上）
            SizeChanged += (_, _) => UpdateClip();
        }

        public void SetFrame(IImage? frame)
        {
            _frame = frame;
            InvalidateVisual();
        }

        void UpdateClip()
        {
            var size = Bounds.Size;
            Clip = size.Width > 0 && size.Height > 0
                ? new RectangleGeometry(new Rect(size), _radius, _radius)
                : null;
        }

        public override void Render(DrawingContext context)
        {
            var frame = _frame;
            var bounds = Bounds;
            if (frame == null || bounds.Width <= 0 || bounds.Height <= 0) return;
            var src = new Rect(frame.Size);
            if (src.Width <= 0 || src.Height <= 0) return;
            double scale = Math.Max(bounds.Width / src.Width, bounds.Height / src.Height);
            double w = src.Width * scale, h = src.Height * scale;
            context.DrawImage(frame, src, new Rect((bounds.Width - w) / 2, (bounds.Height - h) / 2, w, h));
        }
    }
}
