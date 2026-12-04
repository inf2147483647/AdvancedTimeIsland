// 液态玻璃"真折射"背景的持有者（共享层，纯 System/Avalonia）。
//
// 【为什么要单独抽出来】早先的写法是：每 500ms 抓完帧就 RenderModel(_lastModel)/PublishModelAv(_lastModelAv)
//   重套材质 —— 等于每 500ms 把整棵可视树（内容 + 所有装饰图层）推倒重建，动画被打断、布局全程重跑，
//   卡片于是只剩采样频率那点帧率（用户报的"时间表看起来只有 2fps"）。
// 正确形态：**采样只换背景，绝不碰内容树**——位图与缓冲按尺寸缓存复用，刷新只做
//   "抓帧 → 折射 → 原位写回同一张 WriteableBitmap → 就地换该 Border 的 Background"，
//   文字/进度条/分隔线等全部保持全帧率渲染。
//
// 【延迟目标：1 帧】理论下界是"桌面在第 N 次合成时的内容，在第 N+1 次合成时出现在玻璃里"。
//   实测（Tools/GlassVerify）：单次 BitBlt 恒为 ≈16.7ms，且与抓取区域大小无关 —— **GDI 抓屏自身
//   就与 DWM 合成同步**，返回的永远是"刚合成完"的那一帧。因此采样链路不需要、也不应再前置
//   DwmFlush（实测叠加后会多等整整一帧）。真正能省掉的是下面两处额外帧：
//   ① 丢帧：以前抓帧/折射全程持锁，UI 的 Commit 抢不到锁就丢掉这一帧 → 白等一个采样周期。
//      → 现在折射缓冲走三重槽位，UI 只做一次指针交换（微秒级），永不丢帧。
//   ② 提交时机：以前由采样线程 Post(Commit, Render) 抢调度，队列顺序不保证落在本帧渲染之前，
//      晚到几毫秒就要多等一整帧。→ 现在拖动期间只置"待换图"标记，由渲染帧钩子
//      （FloatScheduleRenderFrameSync，渲染之前同步回调）在当前渲染帧里拉取最新一帧，与窗口位置同帧上屏。
//
// 【采样来源】只有一种：GDI BitBlt 抓**整屏**（所有下方窗口 + 壁纸）。采样期间持续把悬浮窗
//   排除出捕获（WDA_EXCLUDEFROMCAPTURE），因此抓到的就是自己正下方的合成画面，不会拍到自己。
//   DXGI Desktop Duplication / 仅下方窗口（WGC / PrintWindow）/ 完整桌面等方案已按需求删除，
//   连同 Vortice 依赖一起去掉。
//
// 【不再有"拖动位移补偿"】此前为了拖动跟手，会抓"卡片外扩一圈"的缓冲、拖动期间只做 GPU 取样矩形平移，
//   仅在累计位移超阈值时后台重烘焙。外扩取材导致**折射边缘不跟随窗口移动**（边缘按旧烘焙基准走），
//   现已整体移除：每次采样都按**窗口当前所在区域**抓帧并整幅折射，折射边缘与窗口严格对齐；
//   拖动期间照常按采样率抓帧，代价是背景内容有采样周期级的延迟（不再有外扩缓冲与后台重烘焙线程）。
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

public sealed class FloatScheduleGlassBackdrop
{
    /// <summary>帧槽锁：**只保护指针交换**（几纳秒），绝不在锁内做抓帧 / 折射 / 位图上传。</summary>
    readonly object _frameLock = new();

    // ===== 采样期间的"持续排除自身"状态 =====
    // 逐帧"排除→抓→恢复"会让 DWM 来不及合成，必须每帧 DwmFlush（16~60ms），这是延迟主因。
    // 改为采样期间持续排除：只在开始采样时 flush 一次；停止采样（无调用）400ms 后自动恢复。
    readonly object _affinityLock = new();
    IntPtr _excludedHwnd;
    uint _originalAffinity;
    long _blackRecoveryTick;   // 上次因"抓到纯黑"而归还捕获排除的节拍（限频用）
    int _blackStreak;          // 连续黑帧计数（用于判断捕获排除是否卡死）

    // ===== 帧槽（三重缓冲）=====
    // _ready  ：刚折射完、等待 UI 线程取走的帧（唯一跨线程共享的槽位）
    // _spare  ：UI 线程用完归还的缓冲，供采样线程复用（避免每帧 new 一个 w*h*4）
    // _capBuf ：采样线程独占的抓帧缓冲
    // _workBuf：采样线程独占的折射输出缓冲（折射完就交给 _ready）
    byte[]? _ready;
    int _readyW, _readyH;
    byte[]? _spare;
    int _spareW, _spareH;
    byte[]? _capBuf;
    int _capW, _capH;
    byte[]? _workBuf;
    int _workW, _workH;
    readonly FloatScheduleScreenCapture.CaptureSession _session = new();

    WriteableBitmap? _bmp;           // 卡片背景位图（按尺寸缓存复用，不逐帧新建）
    ImageBrush? _brush;              // 背景画笔（整幅位图直接铺满卡片）
    Border? _layer;                  // 最近一次 Apply 挂进可视树的那个 Border（刷新时就地换 Background）

    /// <summary>用户"阻止截图"是否开启（由宿主 / 子进程在每次采样前同步）。</summary>
    public bool PreventCapture { get; set; }

    /// <summary>已有可用折射内容。【UI 线程读取，无锁】：_brush 只由 UI 线程的 Commit 写入。</summary>
    public bool HasContent => _brush != null;

    /// <summary>首次拿到内容、需要宿主重套一次材质（仅这一次；之后刷新不再重建内容树）。</summary>
    public bool NeedsApply { get; private set; }

    public void ClearNeedsApply() => NeedsApply = false;

    /// <summary>
    /// 【UI 线程】作废当前折射内容：HasContent 变 false、未提交的帧一并丢弃。
    /// 隐藏 / 恢复显示后旧帧的位置与尺寸都可能已经失效（显示出来就是放大 / 错位 / 黑块），
    /// 宿主应先作废并回退到近似玻璃层，等新的采样帧提交后再重套满血折射。
    /// </summary>
    public void InvalidateContent()
    {
        _brush = null;
        _layer = null;
        lock (_frameLock)
        {
            // 未提交的帧直接回收给采样线程复用（尺寸不符时 EnsureBuffers 会自行丢弃）
            if (_ready != null && _spare == null) { _spare = _ready; _spareW = _readyW; _spareH = _readyH; }
            _ready = null;
        }
    }

    /// <summary>
    /// 取"卡片背景层"。每次 Apply 都返回**新的** Border（但底层位图/画笔复用），
    /// 避免同一个控件被反复 re-parent 造成异常；返回 null 表示暂无内容（材质层回退近似边缘光）。
    /// Border 的 CornerRadius 负责圆角裁剪。
    /// </summary>
    public Border? TakeLayer(double cornerRadius)
    {
        // 【UI 线程调用，无锁】_brush 只由 UI 线程的 Commit 写入
        var brush = _brush;
        if (brush == null) return null;
        _layer = new Border
        {
            CornerRadius = new CornerRadius(cornerRadius),
            IsHitTestVisible = false,
            Background = brush,
        };
        return _layer;
    }

    /// <summary>当前是否正持有采样期间的"排除捕获"（方案2 经典采集）。宿主周期重设防截图时应避免把它覆盖掉。</summary>
    public bool IsCaptureExclusionActive
    {
        get { lock (_affinityLock) return _excludedHwnd != IntPtr.Zero; }
    }

    /// <summary>
    /// 立即恢复采样期间对窗口设置的捕获排除（把窗口还给截图/录屏）。
    /// 宿主在切换材质/关闭玻璃采样时调用（对齐 cf78b44 的 RestoreAffinity 语义）。
    /// </summary>
    public void ReleaseCaptureExclusion()
    {
        lock (_affinityLock)
        {
            if (_excludedHwnd == IntPtr.Zero) return;
            RestoreExclusionLocked();
        }
    }

    void RestoreExclusionLocked()
    {
        FloatScheduleScreenCapture.RestoreCaptureAffinity(_excludedHwnd, _originalAffinity);
        _excludedHwnd = IntPtr.Zero;
    }

    // 确保窗口处于"排除捕获"态（对齐 cf78b44 的 EnsureExcludedFromCapture）：
    // 只设置、不释放，采样期间持续保持；停止采样由宿主显式 Release。
    bool EnsureCaptureExclusion(IntPtr hwnd)
    {
        lock (_affinityLock)
        {
            if (_excludedHwnd == hwnd) return true;
            if (_excludedHwnd != IntPtr.Zero) RestoreExclusionLocked();
            if (!FloatScheduleScreenCapture.TryExcludeFromCapture(hwnd, out uint original)) return false;
            _excludedHwnd = hwnd;
            _originalAffinity = original;
            return true;
        }
    }

    public string? LastRejectReason { get; private set; }

    /// <summary>
    /// 【后台线程】用 GDI BitBlt 抓卡片背后的整屏画面 → 折射，结果留在 _ready 槽位等 UI 线程取走。
    /// 采样期间持续把悬浮窗排除出捕获，停止采样 400ms 后自动恢复。
    /// </summary>
    public bool CaptureAndRefract(IntPtr hwnd, int w, int h, double cornerPx)
    {
        // 【以窗口矩形的真实尺寸为准】缓存尺寸可能滞后于 SizeToContent 的尺寸变化（隐藏期间内容变了）。
        //   这里绝不"尺寸不一致就拒帧"——那样会形成永久死循环（拒帧 → 不提交 → 采样参数永不更新 →
        //   永远抓不到帧，表现为恢复显示后玻璃整块丢折射）。宽高不一致最多让位图被轻微拉伸，肉眼不可见。
        if (!FloatScheduleScreenCapture.TryGetWindowSize(hwnd, out int rectW, out int rectH))
        {
            LastRejectReason = "取窗口矩形失败（句柄可能已失效）";
            return false;
        }
        w = rectW; h = rectH;
        if (w < 4 || h < 4) { LastRejectReason = $"窗口尺寸过小 {w}x{h}"; return false; }
        if (!FloatScheduleScreenCapture.TryGetWindowOrigin(hwnd, out int ox, out int oy))
        {
            LastRejectReason = "取窗口原点失败";
            return false;
        }
        // 抓帧区域必须完整落在虚拟桌面内：隐藏/显示过渡与贴边滑出时窗口在屏幕外，
        // 越界部分 BitBlt 只会给出纯黑，这种帧没有意义（等窗口回到屏内自然会恢复采样）。
        if (!FloatScheduleScreenCapture.IsRegionFullyOnScreen(ox, oy, w, h))
        {
            LastRejectReason = $"抓帧区域越出屏幕 ({ox},{oy}) {w}x{h}";
            return false;
        }

        // GDI 抓屏前确保自身已排除出捕获：BitBlt 抓到的就是"自己正下方的合成画面"。
        // 【必须在耗时的抓帧之外】首次设置排除后要等 DWM 合成一帧，持锁会把 UI 线程的 Commit 卡住。
        // 远程会话同样排除：不排除会把自己（含上一帧玻璃内容）一起抓进来，形成自我递归。
        EnsureCaptureExclusion(hwnd);

        // 【不要在这里加 DwmFlush】GDI 抓屏（GetDC(0) + BitBlt）本身就会阻塞到下一次 DWM 合成，
        //   返回的是刚合成完的那一帧（实测单帧恒为 ≈16.7ms，与区域大小无关）。
        //   再前置一次 DwmFlush 会叠加成两帧等待（实测 ≈33ms），反而把延迟翻倍。

        EnsureBuffers(w, h);

        if (!FloatScheduleScreenCapture.TryCaptureScreenRegion(_session, ox, oy, w, h, _capBuf!))
        {
            LastRejectReason = "BitBlt / GetDIBits 抓帧失败";
            return false;
        }

        // 【纯黑防御 + 排除失效自愈】自身被排除出捕获时，DWM 有时会把窗口区域返回为纯黑：
        //   窗口隐藏-显示后、或截图工具重配捕获会话后，此前设置的捕获亲和性在 DWM 侧会失效/错配，
        //   于是一路抓到纯黑 → 每帧都被丢弃 → 玻璃整块丢折射且永不恢复。
        //   这里主动归还一次排除，下一帧的 EnsureCaptureExclusion 会重新设置，绝大多数情况下即可恢复抓帧。
        if (IsNearlyAllBlack(_capBuf!, w, h))
        {
            LastRejectReason = "抓到纯黑帧（捕获排除可能失效）";
            // 连续黑帧达到阈值才归还捕获排除（重新设置排除后的头一两帧本来就可能是黑的，
            // 若每帧都归还就会变成"设置了排除→黑→归还→再设置→黑"的死循环）。
            if (++_blackStreak >= 8)
            {
                long nowTick = Environment.TickCount64;
                if (nowTick - _blackRecoveryTick > 500)
                {
                    _blackRecoveryTick = nowTick;
                    _blackStreak = 0;
                    ReleaseCaptureExclusion();
                }
            }
            return false;
        }
        _blackStreak = 0;

        // cf78b44：pad=0、卡片铺满整幅；keepOutsidePixels=true 让圆角外的像素保持抓到的桌面
        // （圆角裁剪由承载 Border 的 CornerRadius 负责）。
        // transparentCenter=true：鸿蒙风格 —— 只有贴边一带折射，中部全透明，直接露出真实桌面。
        FloatScheduleScreenCapture.RefractForCard(_capBuf!, _workBuf!, w, h, cornerPx, 0, 0, w, h, true, transparentCenter: true);
        PublishFrame(w, h);
        return true;
    }

    // 采样线程独占的缓冲：按尺寸缓存复用；折射输出优先从 UI 归还的 _spare 取，避免每帧 new。
    void EnsureBuffers(int w, int h)
    {
        if (_capBuf == null || _capW != w || _capH != h)
        {
            _capBuf = new byte[w * h * 4];
            _capW = w; _capH = h;
        }
        if (_workBuf != null && _workW == w && _workH == h) return;
        byte[]? recycled = null;
        lock (_frameLock)
        {
            if (_spare != null && _spareW == w && _spareH == h) { recycled = _spare; _spare = null; }
        }
        _workBuf = recycled ?? new byte[w * h * 4];
        _workW = w; _workH = h;
    }

    // 把折射结果放进 _ready 槽位（锁内只做指针交换）。旧 ready 若还没被取走就回收——只展示最新一帧。
    void PublishFrame(int w, int h)
    {
        lock (_frameLock)
        {
            if (_ready != null) { _spare = _ready; _spareW = _readyW; _spareH = _readyH; }
            _ready = _workBuf;
            _readyW = w;
            _readyH = h;
        }
        _workBuf = null;   // 已交出，下一帧从 _spare 取或新分配
    }

    // 判断抓到的帧是否几乎全黑（自身被排除出捕获时，屏幕采集会把窗口区域返回为纯黑）。
    static bool IsNearlyAllBlack(byte[] bgra, int w, int h)
    {
        if (bgra == null || w <= 0 || h <= 0) return false;
        int count = w * h;
        int step = Math.Max(1, count / 4096);   // 最多采样约 4096 个点
        int total = 0, black = 0;
        for (int i = 0; i < count; i += step)
        {
            int o = i * 4;
            total++;
            if (bgra[o] < 8 && bgra[o + 1] < 8 && bgra[o + 2] < 8) black++;
        }
        return total > 0 && black >= total * 0.9;
    }

    /// <summary>
    /// 【UI 线程】把 _ready 里的最新一帧写回位图并就地刷新背景（不触碰内容树）。
    /// 返回 true 表示本次确实换了一帧；没有新帧时立即返回（可直接挂在渲染帧钩子里每帧调用）。
    /// 第一次就绪时置 NeedsApply。
    /// </summary>
    public bool Commit()
    {
        byte[]? buf;
        int bw, bh;
        // 只交换指针：采样线程此刻可能正在 BitBlt/折射（不持此锁），绝不会把 UI 卡住。
        lock (_frameLock)
        {
            buf = _ready;
            bw = _readyW; bh = _readyH;
            _ready = null;
        }
        if (buf == null || bw < 4 || bh < 4) return false;

        if (_bmp == null || _bmp.PixelSize.Width != bw || _bmp.PixelSize.Height != bh)
            _bmp = new WriteableBitmap(new PixelSize(bw, bh), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = _bmp.Lock())
        {
            if (fb.RowBytes == bw * 4)
            {
                Marshal.Copy(buf, 0, fb.Address, bw * bh * 4);
            }
            else
            {
                for (int y = 0; y < bh; y++) Marshal.Copy(buf, y * bw * 4, fb.Address + y * fb.RowBytes, bw * 4);
            }
        }
        // 重建画笔（同一张位图）→ 保证 Background 变更触发重绘，且不需要任何内容树重建。
        // 位图尺寸 == 卡片区域 → 不需要 SourceRect，整幅铺满即可（Border 的 CornerRadius 负责圆角）。
        _brush = new ImageBrush(_bmp) { Stretch = Stretch.Fill };
        if (_layer != null) _layer.Background = _brush;   // 就地换背景
        else NeedsApply = true;                            // 还没有挂载的层 → 让宿主重套一次材质

        // 缓冲归还采样线程复用（此时上传已完成，双方不再同时触碰这块内存）
        lock (_frameLock) { _spare = buf; _spareW = bw; _spareH = bh; }
        return true;
    }
}
