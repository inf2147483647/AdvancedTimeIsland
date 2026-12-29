// 【进程退出效果助手】一次性模式：
//  - --dissolve-snapshot <dir>：宿主进程即将退出时（ClassIsland 的 App.Stop 不等待 Host.StopAsync，窗口会被立即销毁），
//    插件把悬浮窗快照像素 + 屏幕几何写入临时目录并拉起本 exe；这里在原位置把卡片快照"复活"出来，
//    再调用共享的 FloatScheduleDissolveOverlay 播完向左上粒子消散。
//  - --fireworks-exit x,y,w,h,scale：独立播放退出烟花覆盖窗（FloatScheduleFireworksOverlay），与消散互不依赖。
// 两者可同时传入，各自播完后关闭窗口并退出。
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AdvancedTimeIsland.Shared.FloatingSchedule;

namespace AdvancedTimeIsland.FloatScheduleChild;

internal sealed class DissolveSnapshotWindow : Window
{
    private readonly string _dir;
    private readonly Panel _root;
    private readonly double _radius;
    private FloatScheduleDissolveOverlay? _overlay;

    // 退出烟花（独立于消散）
    private readonly bool _hasFireworks;
    private readonly PixelRect _fireworksRect;
    private readonly double _fireworksScale;
    private FloatScheduleFireworksOverlay? _fireworksOverlay;

    private int _attempts;
    private int _fireworksAttempts;
    private bool _dissolveDone;
    private bool _fireworksDone;

    public DissolveSnapshotWindow(string dir, string fireworksArg = "")
    {
        _dir = dir ?? "";

        // 解析 --fireworks-exit "x,y,w,h,scale"
        if (!string.IsNullOrWhiteSpace(fireworksArg))
        {
            try
            {
                var parts = fireworksArg.Split(',');
                var inv = CultureInfo.InvariantCulture;
                if (parts.Length >= 5
                    && int.TryParse(parts[0], NumberStyles.Integer, inv, out int fx)
                    && int.TryParse(parts[1], NumberStyles.Integer, inv, out int fy)
                    && int.TryParse(parts[2], NumberStyles.Integer, inv, out int fw)
                    && int.TryParse(parts[3], NumberStyles.Integer, inv, out int fh)
                    && double.TryParse(parts[4], NumberStyles.Float, inv, out double fs)
                    && fw >= 8 && fh >= 8 && fs > 0.1)
                {
                    _hasFireworks = true;
                    _fireworksRect = new PixelRect(fx, fy, fw, fh);
                    _fireworksScale = fs;
                }
            }
            catch { }
        }
        if (!_hasFireworks) _fireworksDone = true;

        int pxW = 0, pxH = 0, x = 0, y = 0;
        double dipW = 0, dipH = 0, radius = 0;
        if (!string.IsNullOrEmpty(_dir))
        {
            var inv = CultureInfo.InvariantCulture;
            foreach (var raw in File.ReadAllLines(Path.Combine(_dir, "meta.txt")))
            {
                var line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var k = line[..eq];
                var v = line[(eq + 1)..];
                switch (k)
                {
                    case "pxW": int.TryParse(v, NumberStyles.Integer, inv, out pxW); break;
                    case "pxH": int.TryParse(v, NumberStyles.Integer, inv, out pxH); break;
                    case "x": int.TryParse(v, NumberStyles.Integer, inv, out x); break;
                    case "y": int.TryParse(v, NumberStyles.Integer, inv, out y); break;
                    case "dipW": double.TryParse(v, NumberStyles.Float, inv, out dipW); break;
                    case "dipH": double.TryParse(v, NumberStyles.Float, inv, out dipH); break;
                    case "radius": double.TryParse(v, NumberStyles.Float, inv, out radius); break;
                }
            }
            if (pxW < 8 || pxH < 8 || dipW < 8 || dipH < 8)
                throw new InvalidDataException("ATI dissolve snapshot: bad meta");
            _radius = radius;
            var bytes = File.ReadAllBytes(Path.Combine(_dir, "snapshot.bgra"));
            if (bytes.Length != pxW * pxH * 4)
                throw new InvalidDataException("ATI dissolve snapshot: bad pixel size");
            var dpi = new Vector(96.0 * pxW / dipW, 96.0 * pxH / dipH);
            var bmp = new WriteableBitmap(new PixelSize(pxW, pxH), dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = bmp.Lock())
            {
                unsafe
                {
                    byte* dstBase = (byte*)fb.Address;
                    fixed (byte* srcBase = bytes)
                    {
                        int rowBytes = pxW * 4;
                        for (int row = 0; row < pxH; row++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + (long)row * rowBytes,
                                dstBase + (long)row * fb.RowBytes,
                                fb.RowBytes,
                                rowBytes);
                        }
                    }
                }
            }
            _root = new Panel { Width = dipW, Height = dipH, IsHitTestVisible = false };
            // 不能用 Avalonia 自带 Image 控件：它内部的两参数 DrawImage 在高 DPI 下会把 DIP 尺寸当像素源矩形，
            // 只取快照左上角 1/scale 的区域拉伸铺满（用户看到"放大到左上角一块"）。改用自绘控件显式传像素源矩形。
            _root.Children.Add(new SnapshotImageView(bmp)
            {
                Width = dipW,
                Height = dipH,
                IsHitTestVisible = false,
            });
        }
        else
        {
            // 仅烟花模式：宿主窗口用 1x1 透明不可见窗（只为给覆盖窗提供 Avalonia 窗口环境与消息循环）
            dipW = dipH = 1;
            _root = new Panel { Width = 1, Height = 1, IsHitTestVisible = false };
        }

        Title = "";
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        SizeToContent = SizeToContent.Manual;
        Width = dipW;
        Height = dipH;
        MinWidth = 0;
        MinHeight = 0;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(x, y);
        Background = Brushes.Transparent;
        Topmost = !string.IsNullOrEmpty(_dir);
        IsHitTestVisible = false;
        TransparencyLevelHint = new[]
        {
            WindowTransparencyLevel.Transparent,
            WindowTransparencyLevel.None,
        };
#if NET10_0_OR_GREATER
        WindowDecorations = WindowDecorations.None;
#else
        SystemDecorations = SystemDecorations.None;
#endif
        Content = _root;
        Opened += (_, _) => DispatcherTimer.RunOnce(TryStartOnce, TimeSpan.FromMilliseconds(40));
    }

    private bool AllDone => (string.IsNullOrEmpty(_dir) || _dissolveDone) && (!_hasFireworks || _fireworksDone);

    private void TryStartOnce()
    {
        bool retry = false;

        // ---- 消散（独立） ----
        if (!string.IsNullOrEmpty(_dir) && !_dissolveDone && _overlay == null)
        {
            try
            {
                _overlay = FloatScheduleDissolveOverlay.TryStart(
                    this,
                    _root,
                    () => { try { Hide(); } catch { } },
                    () => { _dissolveDone = true; TryFinishOrSchedule(); },
                    cornerRadiusDip: _radius);
            }
            catch { _overlay = null; }
            if (_overlay == null)
            {
                if (Interlocked.Increment(ref _attempts) < 6) retry = true;
                else _dissolveDone = true;
            }
        }

        // ---- 退出烟花（独立） ----
        if (_hasFireworks && !_fireworksDone && _fireworksOverlay == null)
        {
            try
            {
                _fireworksOverlay = FloatScheduleFireworksOverlay.TryStartAtRect(
                    _fireworksRect,
                    _fireworksScale,
                    () => { _fireworksDone = true; TryFinishOrSchedule(); });
            }
            catch { _fireworksOverlay = null; }
            if (_fireworksOverlay == null)
            {
                if (Interlocked.Increment(ref _fireworksAttempts) < 6) retry = true;
                else _fireworksDone = true;
            }
        }

        if (AllDone)
        {
            FinishAndShutdown();
            return;
        }
        if (retry)
            DispatcherTimer.RunOnce(TryStartOnce, TimeSpan.FromMilliseconds(120));
    }

    private void TryFinishOrSchedule()
    {
        if (AllDone)
        {
            FinishAndShutdown();
            return;
        }
        // 另一项还在启动重试中没有？由它自己的重试计时器负责；这里无需额外动作
    }

    private void FinishAndShutdown()
    {
        try { _overlay?.Cancel(); } catch { }
        try { _fireworksOverlay?.Cancel(); } catch { }
        if (!string.IsNullOrEmpty(_dir))
        {
            try { Directory.Delete(_dir, true); } catch { }
        }
        if (Application.Current?.ApplicationLifetime is ClassicDesktopStyleApplicationLifetime desktop)
        {
            try { desktop.Shutdown(); return; } catch { }
        }
        Environment.Exit(0);
    }
}

/// <summary>按像素源矩形 1:1 铺满显示快照位图（绕开 Avalonia Image 控件在高 DPI 下的源矩形 bug）。</summary>
internal sealed class SnapshotImageView : Control
{
    private readonly WriteableBitmap _bitmap;

    public SnapshotImageView(WriteableBitmap bitmap) => _bitmap = bitmap;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var srcPx = new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
        context.DrawImage(_bitmap, srcPx, new Rect(0, 0, Bounds.Width, Bounds.Height));
    }
}