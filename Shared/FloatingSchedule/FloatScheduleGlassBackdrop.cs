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
using System.Collections.Generic;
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
    long _exclusionQuietUntil; // 归还捕获排除后的静默期截止节拍（期间抓到的帧含自身，必须丢弃）

    // ===== 帧槽（三重缓冲）=====
    // _ready  ：刚折射完、等待 UI 线程取走的帧（唯一跨线程共享的槽位）
    // _spare  ：UI 线程用完归还的缓冲，供采样线程复用（避免每帧 new 一个 w*h*4）
    // _capBuf ：采样线程独占的抓帧缓冲
    // _workBuf：采样线程独占的折射输出缓冲（折射完就交给 _ready）
    byte[]? _ready;
    int _readyW, _readyH;
    // 缓冲内的卡片子矩形（外扩采样区在四边各 pad 像素，提交时只取这块）
    int _readyPadX, _readyPadY, _readyCardW, _readyCardH;
    byte[]? _spare;
    int _spareW, _spareH;
    byte[]? _capBuf;
    int _capW, _capH;
    byte[]? _workBuf;
    int _workW, _workH;
    readonly FloatScheduleScreenCapture.CaptureSession _session = new();

    // ===== 采集预测（按显示器物理帧，帧数可配置 0~10，0=禁用）=====
    // 采集 → 折射 → 提交 → 合成 的管线延迟会让拖动时背景落后于窗口：
    // 屏幕静态而窗口在动，抓到的还是"窗口过去所在位置"的背景，显示时窗口已经走到新位置。
    // 这里按窗口拖动速度固定外推 3 个**显示器物理帧**后的窗口位置，直接抓取/折射那个"未来位置"的背景，
    // 等帧真正上屏时窗口正好走到那里，从而抵消管线延迟。
    // 【按物理帧】帧间隔取自悬浮窗所在显示器的实际刷新率（FloatScheduleDisplayRefresh）：
    //   240Hz 一帧 ≈4.17ms，若按固定 60Hz 折算成 2 帧 ≈33ms 会把预测放大近 5 倍（"预测过多"）。
    long _physicalFrameMsMicro = 16667;    // 所在显示器物理帧间隔 ×1000（微秒：60Hz=16667，120Hz=8333，240Hz=4167）
    volatile int _capturePredictionFrames = 1; // 采集预测帧数（显示器物理帧，0~10 整数，默认 1，0=禁用）

    /// <summary>采集预测帧数（显示器物理帧，0~10 整数，0=禁用）。UI/宿主线程写入，采样线程读取。</summary>
    public int CapturePredictionFrames
    {
        get => Math.Clamp(_capturePredictionFrames, 0, 10);
        set => _capturePredictionFrames = Math.Clamp(value, 0, 10);
    }
    IntPtr _refreshHwnd;                   // 物理帧间隔对应的窗口句柄
    IntPtr _refreshMonitor;                // 上次查询时窗口所在显示器句柄（跨屏立即刷新）
    long _refreshNextTick;                 // 下次重新查询刷新率的时刻（限频，避免每帧 EnumDisplaySettings）
    // 速度估计用"位置真正发生变化"的相邻两次采样：拖动位置按渲染帧阶跃更新，
    // 若用每次采样的差值，两次位置更新之间的原地点会被当成速度 0，平滑后速度偏小且抖动；
    // 按两次位置变化的时间差算瞬时速度再平滑，方向与大小更稳定准确。
    int _lastOriginX, _lastOriginY;
    double _lastOriginTimeMs;             // 高精度时间（Stopwatch，毫秒）：TickCount64 在 Windows 上约 15.6ms 粒度，
    double _lastMoveObservedTimeMs;       //   16ms 级采样会频繁出现 dt=0，导致速度被误判成 0（预测永远不生效）
    double _dragVelX, _dragVelY;           // 窗口速度（物理像素/毫秒），指数平滑
    bool _hasOriginSample;

    static double NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    // 【指针光晕 / 粒子不在这里】它们与屏幕内容无关，曾烘焙进折射位图，导致窗口拖动时位置换算
    //   落后于窗口实际位置（抓帧→折射→提交要走一到几个采样周期）而抖动。现已移到独立渲染层
    //   <see cref="FloatSchedulePointerGlow"/>（渲染时取光标与窗口位置，0 延迟）。
    // 抓屏后端：DDA 会话（null = 当前不可用，每 2 秒重试一次）
    FloatScheduleDesktopDuplication? _dda;
    long _ddaRetryTick;
    string? _ddaUnavailableReason;
    // 最近一次**已发布**抓帧使用的屏幕矩形（采样线程写；RequestBackendReset/InvalidateContent 重置）。
    // DDA 在桌面静止时不产新帧，但窗口/预测位置变了以后旧帧对应的屏幕区域已经错了：
    // 必须区分“区域没变，复用上一帧”和“区域变了，要用 GDI 重抓”，否则拖动时背景冻结、采集预测永远无效。
    int _lastCapX = int.MinValue, _lastCapY = int.MinValue, _lastCapW, _lastCapH;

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
        // 作废“上一帧已覆盖的屏幕矩形”签名，下次必须重新抓帧，不能按静止复用旧帧。
        _lastCapX = int.MinValue; _lastCapY = int.MinValue; _lastCapW = 0; _lastCapH = 0;
        // 桌面层：作废"静止画面签名"，下次采样必须重新折射一次（显示出来后尺寸/位置可能已变）
        _wallpaperGeneration = -1;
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
        // 撤销排除后，DWM 需要一个合成周期才把窗口重新画回捕获画面；这段窗口期里抓到的帧含自身，
        // 一旦被当成背景提交就是自指递归。因此无论谁归还（隐藏 / 切材质 / 停止采样），都先挂静默期。
        Interlocked.Exchange(ref _exclusionQuietUntil, Environment.TickCount64 + 150);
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

    /// <summary>优先 DDA、不可用时回退 GDI 的抓帧入口。返回 true 表示 _capBuf 里是可用内容。</summary>
    bool CaptureWithPreferredBackend(int x, int y, int w, int h, out bool noNewFrame)
    {
        noNewFrame = false;
        long now = Environment.TickCount64;
        if (_dda == null && now >= _ddaRetryTick)
        {
            _dda = FloatScheduleDesktopDuplication.TryCreate(out string? error);
            _ddaUnavailableReason = error;
            if (_dda == null)
            {
                _ddaRetryTick = now + 2000;
            }
        }

        if (_dda != null)
        {
            try
            {
                if (_dda.TryCaptureRegion(x, y, w, h, _capBuf!)) return true;
                // DDA 超时 = 桌面图像本身没有新合成帧。
                // 但如果请求的矩形已经变了（窗口拖动 / 采集预测平移），上一帧只覆盖旧屏幕位置，
                // 继续复用会让玻璃背景停在旧位置、采集预测偏移完全看不到效果。
                // 这种"桌面静止但窗口在动"的情况必须落到下面用 GDI 抓新位置。
                if (x == _lastCapX && y == _lastCapY && w == _lastCapW && h == _lastCapH)
                {
                    LastRejectReason = "桌面复制暂无新帧（桌面静止且抓帧区域未变）";
                    noNewFrame = true;
                    return false;
                }
            }
            catch (Exception ex)
            {
                // ACCESS_LOST / 分辨率或桌面重配：丢弃会话、本帧回退 GDI、2 秒后重建
                LastRejectReason = $"桌面复制中断，回退 GDI: {ex.Message}";
                _dda.Dispose();
                _dda = null;
                _ddaRetryTick = now + 2000;
            }
        }

        // DDA 不可用、超时但抓帧区域已变化（或 DDA 中途中断）→ GDI 抓当前矩形。
        // 桌面静止且窗口不动时上面已 idle 早退，不会白白吃 GDI 的一个合成周期等待。
        if (FloatScheduleScreenCapture.TryCaptureScreenRegion(_session, x, y, w, h, _capBuf!)) return true;
        LastRejectReason = "BitBlt / GetDIBits 抓帧失败";
        return false;
    }

    /// <summary>
    /// 【后台线程】用 GDI BitBlt 抓卡片背后的整屏画面 → 折射，结果留在 _ready 槽位等 UI 线程取走。
    /// 采样期间持续把悬浮窗排除出捕获，停止采样 400ms 后自动恢复。
    /// </summary>
    public bool CaptureAndRefract(IntPtr hwnd, int w, int h, double cornerPx)
        => CaptureAndRefract(hwnd, w, h, cornerPx, out _);

    /// <param name="idle">
    /// 返回 false 时进一步区分「桌面真的静止」：DDA 没有新合成帧属于正常空闲（保持上一帧即可），
    /// 不是采样失败——调用方不能据此报错或触发参数重同步，否则日志会被"失败"刷屏。
    /// </param>
    public bool CaptureAndRefract(IntPtr hwnd, int w, int h, double cornerPx, out bool idle)
    {
        idle = false;
        // 物理帧间隔按窗口所在显示器刷新率取值（换屏 / 定时刷新；高刷屏一帧远短于 16.7ms）
        UpdatePhysicalFrameMs(hwnd);
        // 层级切换后丢弃失效的桌面复制会话（见 RequestBackendReset；_dda 归本线程独占）
        if (Interlocked.Exchange(ref _backendResetPending, 0) != 0)
        {
            _dda?.Dispose();
            _dda = null;
            _ddaRetryTick = 0;
        }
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

        // 按配置的物理帧数预测窗口位置（0=禁用：偏移为 0；静止时速度为 0 → 预测偏移为 0），后面按预测位置抓取/折射。
        PredictOrigin(ox, oy, w, h, out int capOx, out int capOy);

        // 【桌面图标层：抓屏路线必然失效，改用壁纸位图折射】
        //   SetParent 之后本窗口是桌面宿主的**子窗口**，而 SetWindowDisplayAffinity 只对顶层窗口有效
        //   → 排除捕获恒失败 → 下面每帧都会被拒（表现为玻璃冻结/空白）。该层级因此改以桌面壁纸
        //   作为折射源：不抓屏、不需要排除，代价是折射内容不随下方窗口变化（该层级固有取舍）。
        //   判定以"此刻是否真的挂在桌面宿主下"为准：explorer 重启期间回退置底，会自动回到抓屏路线。
        if (FloatScheduleDesktopHost.IsAttached(hwnd))
            return CaptureAndRefractWallpaper(ox, oy, capOx, capOy, w, h, cornerPx, out idle);

        // GDI 抓屏前确保自身已排除出捕获：BitBlt 抓到的就是"自己正下方的合成画面"。
        // 【必须在耗时的抓帧之外】首次设置排除后要等 DWM 合成一帧，持锁会把 UI 线程的 Commit 卡住。
        // 远程会话同样排除：不排除会把自己（含上一帧玻璃内容）一起抓进来，形成自我递归。
        // 【必须检查返回值】某些环境（虚拟机里的显示驱动、被安全软件拦截）两种亲和性都设不上，
        //   此时抓屏一定会把自己的上一帧玻璃拍进来；继续采样就是把自己折射进自己，必须放弃本帧。
        if (!EnsureCaptureExclusion(hwnd))
        {
            LastRejectReason = "无法把悬浮窗排除出捕获，跳过采样（否则会拍到自己）";
            return false;
        }

        // 归还排除后的静默期：撤销排除的那一帧起，DWM 要重新合成才会把窗口画回捕获画面，
        //   这期间抓到的是"含自己玻璃"的脏帧。必须丢弃，否则一旦提交就是自指递归。
        if (Environment.TickCount64 < Interlocked.Read(ref _exclusionQuietUntil))
        {
            LastRejectReason = "捕获排除重新同步中";
            return false;
        }

        // 【不要在这里加 DwmFlush】GDI 抓屏（GetDC(0) + BitBlt）本身就会阻塞到下一次 DWM 合成，
        //   返回的是刚合成完的那一帧（实测单帧恒为 ≈16.7ms，与区域大小无关）。
        //   再前置一次 DwmFlush 会叠加成两帧等待（实测 ≈33ms），反而把延迟翻倍。

        // 【向外扩一圈采样】折射位移本身是**向内**的（沿 SDF 梯度反向，最贴边处偏移最大、向内取卡片深处），
        //   唯一会把取样点推向外侧的是 7 抽样色散（≈ amount·0.10）。所以外扩量很小（个位数~十来像素），
        //   只是为了让色散抽样不撞到缓冲边界被 clamp 成条纹。
        //   四边分别按虚拟桌面可用空间收缩：贴边停靠时外扩区必然越界，而越界部分 BitBlt 给纯黑，
        //   宁可该侧退化为 clamp（等贴边滑出时本来就停采样），也不能整帧拒掉导致玻璃整块消失。
        ComputeSamplingRect(capOx, capOy, w, h, out int padL, out int padT, out int capW, out int capH);

        EnsureBuffers(capW, capH);

        // 【抓屏后端】优先 DXGI 桌面复制：它不阻塞合成周期，抓到的是"刚上屏那一帧"，
        //   240Hz 下取帧成本 1~2ms（GDI 要 4.3ms 且等于一个合成周期）。
        //   锁屏 / 会话被占用 / 远程会话时 DDA 不可用 → 自动回退 GDI，并每 2 秒重试。
        //   桌面静止（DDA 无新帧）或抓帧失败时直接保持上一帧：光晕/粒子已是独立渲染层，
        //   不再需要"复用旧背景重算一遍"来推进它们的动画。
        if (!CaptureWithPreferredBackend(capOx - padL, capOy - padT, capW, capH, out bool noNewFrame))
        {
            idle = noNewFrame;   // 桌面静止：正常的空闲帧，不是失败
            return false;
        }

        // 【黑帧处置】把"卡片矩形内"与"外扩区"分别统计：
        //   ① 两者都黑 = 背景本来就是黑的（黑壁纸 / 全屏黑视频 / 深色虚拟机桌面）。这是**合法结果**，
        //      必须照常折射提交，否则玻璃会一直停在旧画面上。
        //      曾经这里把"纯黑"一律当成"捕获排除失效"并归还排除——撤销之后的那一两帧抓到的是
        //      **含自己上一帧玻璃**的画面（不再全黑，能通过判定），提交后立刻形成自指递归：
        //      卡片边缘映出自身内容，且会一直层层套娃。这是"黑背景下折射自己"的真正原因。
        //   ② 只有卡片矩形黑、外扩区不黑 = 卡片所在矩形被抹成黑块（排除退化成 WDA_MONITOR 的典型表现），
        //      这时丢帧保持上一帧即可，**不要**去归还排除（见下方说明）。
        MeasureBlack(_capBuf!, capW, capH, padL, padT, w, h, out double cardBlack, out double marginBlack);
        if (cardBlack >= 0.9 && marginBlack < 0.9)
        {
            LastRejectReason = "卡片区域被抹成黑块（捕获排除可能退化）";
            // 【这里刻意不归还捕获排除】撤销排除后 DWM 会把窗口重新画回捕获画面，紧接着抓到的帧
            //   必然含自身玻璃内容；一旦提交就是"自己折射自己"的递归，且会层层套娃、越陷越深。
            //   宁可保持上一帧（画面暂时不动），也绝不为了"自愈"制造自指。
            return false;
        }

        // 卡片只是缓冲中的一个子矩形（左/上各偏 padL / padT）；keepOutsidePixels=true 让卡片圆角外
        // 保持抓到的真实桌面（这部分不会被显示，只是给边缘折射当取样源）。
        // transparentCenter=true：鸿蒙风格 —— 只有贴边一带折射，中部全透明，直接露出真实桌面。
        FloatScheduleScreenCapture.RefractForCard(_capBuf!, _workBuf!, capW, capH, cornerPx,
            padL, padT, w, h, true, transparentCenter: true);

        _lastCapX = capOx - padL; _lastCapY = capOy - padT; _lastCapW = capW; _lastCapH = capH;
        PublishFrame(capW, capH, padL, padT, w, h);
        return true;
    }

    /// <summary>
    /// 刷新物理帧间隔缓存：严格按 hwnd 当前所在显示器的实际刷新率取 1000/Hz（不套用拖动节流 60–240Hz 限幅）。
    /// 每 500ms 限频重查以检测刷新率切换；跨显示器时用 MonitorFromWindow 立即识别并刷新，避免预测帧数沿用旧屏帧长。
    /// </summary>
    void UpdatePhysicalFrameMs(IntPtr hwnd)
    {
        long now = Environment.TickCount64;
        IntPtr monitor = FloatScheduleDisplayRefresh.GetMonitorHandle(hwnd);
        bool monitorChanged = monitor != _refreshMonitor;
        if (hwnd == _refreshHwnd && !monitorChanged && now < _refreshNextTick) return;
        _refreshHwnd = hwnd;
        _refreshMonitor = monitor;
        _refreshNextTick = now + (monitorChanged ? 100 : 500);
        try
        {
            double ms = FloatScheduleDisplayRefresh.GetPhysicalFrameIntervalMs(hwnd);
            if (ms < 0.5) return;
            long us = (long)Math.Round(ms * 1000.0);
            long old = Interlocked.Read(ref _physicalFrameMsMicro);
            if (us != old)
            {
                Interlocked.Exchange(ref _physicalFrameMsMicro, us);
                // 物理帧长变了，旧的速度采样时间基准没有意义：重置速度，下一批位置变化按新帧长重新估计
                _hasOriginSample = false;
                _dragVelX = _dragVelY = 0;
            }
        }
        catch { }
    }

    /// <summary>
    /// 按窗口近期移动速度预测可配置个**物理帧**（0~10，0=禁用）后的左上角位置（屏幕物理像素）。桌面/壁纸层在拖动时
    /// 窗口快速移动而屏幕背景静止，预测后的抓帧区域 = 帧上屏时窗口真正所在的位置，用来抵消
    /// 采集 → 折射 → 提交的管线延迟。静止超过 2 个物理帧速度立即归零，避免停手后还继续向前预测；
    /// 预测区域越出屏幕时回退当前位置，避免抓到越界黑像素。
    /// </summary>
    void PredictOrigin(int ox, int oy, int w, int h, out int predX, out int predY)
    {
        double nowMs = NowMs();
        // 帧数口径：1 帧 = 窗口所在显示器的一整个物理刷新周期（1000 / 刷新率 Hz）。
        double frameMs = Math.Max(0.5, Interlocked.Read(ref _physicalFrameMsMicro) / 1000.0);
        if (!_hasOriginSample)
        {
            _lastOriginX = ox; _lastOriginY = oy; _lastOriginTimeMs = nowMs;
            _lastMoveObservedTimeMs = nowMs;
            _hasOriginSample = true;
            _dragVelX = _dragVelY = 0;
        }
        else if (ox != _lastOriginX || oy != _lastOriginY)
        {
            double dt = nowMs - _lastOriginTimeMs;
            double dxPx = ox - _lastOriginX;
            double dyPx = oy - _lastOriginY;
            _lastOriginX = ox; _lastOriginY = oy; _lastOriginTimeMs = nowMs;
            _lastMoveObservedTimeMs = nowMs;
            // 瞬时速度（px/ms）。异常大跳跃（窗口重建/贴边重定位等瞬移）不当作拖动速度。
            if (dt >= 0.5 && dt <= 120.0)
            {
                double instX = dxPx / dt;
                double instY = dyPx / dt;
                if (Math.Abs(instX) <= 12.0 && Math.Abs(instY) <= 12.0)
                {
                    const double alpha = 0.6;
                    _dragVelX += (instX - _dragVelX) * alpha;
                    _dragVelY += (instY - _dragVelY) * alpha;
                }
                else
                {
                    _dragVelX = _dragVelY = 0;
                }
            }
            else
            {
                _dragVelX = _dragVelY = 0;
            }
        }
        else
        {
            // 窗口连续若干次采样都没动（超过 2 个物理帧）→ 已停手，速度立即清零，防止继续向前过冲。
            if (nowMs - _lastMoveObservedTimeMs >= frameMs * 2.0)
                _dragVelX = _dragVelY = 0;
        }

        int predFrames = CapturePredictionFrames;
        // 物理帧语义：提前时间 = 预测帧数 × 该显示器一个物理帧的时长（与采样率/UI 渲染帧率无关）
        double leadMs = predFrames * frameMs;
        // 单帧预测偏移上限 = 按预测帧数与合理速度上限算出的最大位移，防止异常速度造成大幅偏移
        double maxOffset = Math.Max(8.0, Math.Min(96.0, 12.0 * leadMs));
        double dx = Math.Clamp(_dragVelX * leadMs, -maxOffset, maxOffset);
        double dy = Math.Clamp(_dragVelY * leadMs, -maxOffset, maxOffset);
        predX = ox + (int)Math.Round(dx);
        predY = oy + (int)Math.Round(dy);
        if ((predX != ox || predY != oy) &&
            !FloatScheduleScreenCapture.IsRegionFullyOnScreen(predX, predY, w, h))
        {
            predX = ox; predY = oy;
        }
    }

    /// <summary>
    /// 采样矩形 = 卡片矩形四边各外扩 pad 像素（折射色散需要一点点外侧取样源）。
    /// 四边分别按虚拟桌面可用空间收缩：贴边时外扩区必然越界，越界部分抓到的是纯黑，
    /// 宁可该侧退化为 clamp，也不能整帧拒掉导致玻璃整块消失。
    /// </summary>
    static void ComputeSamplingRect(int ox, int oy, int w, int h,
        out int padL, out int padT, out int capW, out int capH)
    {
        int pad = FloatScheduleScreenCapture.GetRefractionPadding(w, h);
        padL = pad; padT = pad;
        int padR = pad, padB = pad;
        if (FloatScheduleScreenCapture.TryGetVirtualScreenBounds(out int vx, out int vy, out int vw, out int vh))
        {
            padL = Math.Clamp(ox - vx, 0, pad);
            padT = Math.Clamp(oy - vy, 0, pad);
            padR = Math.Clamp(vx + vw - (ox + w), 0, pad);
            padB = Math.Clamp(vy + vh - (oy + h), 0, pad);
        }
        capW = w + padL + padR;
        capH = h + padT + padB;
    }

    /// <summary>
    /// 【桌面图标层专用】以桌面壁纸位图作为折射源（代替抓屏）。坐标语义与抓屏路径完全一致：
    /// 屏幕物理像素，采样矩形 = 卡片矩形外扩 pad，折射核心与黑帧判定都不需要（壁纸不会拍到自己）。
    /// 读不到壁纸（动态壁纸 / 纯色桌面 / 解码失败）时返回 false 并置 idle，
    /// 让调用方保持上一帧、且**不要**触发"抓帧失败自愈"（那只会白白刷日志）。
    /// </summary>
    bool CaptureAndRefractWallpaper(int ox, int oy, int capOx, int capOy, int w, int h, double cornerPx, out bool idle)
    {
        idle = true;
        // 已排除出捕获的窗口在变成桌面子窗口后该亲和性已经失效；顺手归还，别让截图/录屏永远拍不到它
        if (IsCaptureExclusionActive) ReleaseCaptureExclusion();

        // 【自校准】必须放在"静止跳过"之前：偏移是"偶发"的（某一帧用错了矩形/映射被烘焙后，
        //   参数再没变化就永远不重采），只能靠周期性拿真实屏幕反推一次。
        CalibrateIfNeeded(ox, oy, w, h);

        // 【静止内容不重算】桌面层之下永远只有壁纸（纯色桌面就是一块纯色），只要
        //   "壁纸版本 + 卡片矩形 + 圆角"没变，折射结果与上一帧逐像素相同 —— 直接保持上一帧，
        //   连行拷贝和折射都省掉。采样线程因此在该层级基本空转，CPU 比抓屏路线低一个量级。
        //   Poll 负责 1 秒粒度地发现"换了壁纸 / 换了填充方式 / 改了显示器布局"，此时版本号会 +1。
        FloatScheduleWallpaperSource.Poll();
        int generation = FloatScheduleWallpaperSource.Generation;
        if (generation == _wallpaperGeneration && capOx == _wallpaperX && capOy == _wallpaperY &&
            w == _wallpaperW && h == _wallpaperH && Math.Abs(cornerPx - _wallpaperCorner) < 0.01)
        {
            LastRejectReason = "桌面层模式：壁纸与窗口均未变化，保持上一帧";
            return false;
        }

        ComputeSamplingRect(capOx, capOy, w, h, out int padL, out int padT, out int capW, out int capH);
        EnsureBuffers(capW, capH);
        if (!FloatScheduleWallpaperSource.TryFillRegion(
                capOx - padL + _alignDx, capOy - padT + _alignDy, capW, capH, _capBuf!))
        {
            LastRejectReason = "桌面层模式：读不到桌面壁纸位图，保持上一帧";
            return false;
        }

        FloatScheduleScreenCapture.RefractForCard(_capBuf!, _workBuf!, capW, capH, cornerPx,
            padL, padT, w, h, true, transparentCenter: true);
        PublishFrame(capW, capH, padL, padT, w, h);
        _wallpaperGeneration = generation;
        _wallpaperX = capOx; _wallpaperY = capOy; _wallpaperW = w; _wallpaperH = h;
        _wallpaperCorner = cornerPx;
        return true;
    }

    /// <summary>
    /// 壁纸画布与真实桌面的像素偏移自校准（只在桌面系层级用）。
    /// 偶发偏移的成因是"某一帧带着错误的窗口矩形/映射被烘焙进去"，而静止跳过让参数不再变化 →
    /// 一错就错到重新切层为止。这里每 3 秒用**卡片外一圈真实屏幕像素**反推一次映射：
    /// 卡片范围内拍到的是我们自己，必须跳过；圈外是纯桌面，足够比对。
    /// 找到一致的平移偏差就记下来（采样时补偿）并强制重采一次。
    /// </summary>
    void CalibrateIfNeeded(int ox, int oy, int w, int h)
    {
        long now = Environment.TickCount64;
        if (now < _nextAlignCheckTick) return;
        _nextAlignCheckTick = now + 3000;

        const int ring = 48;
        int px = ox - ring, py = oy - ring;
        int pw = w + ring * 2, ph = h + ring * 2;
        if (pw <= 0 || ph <= 0) return;
        // 圈内必须完整落在屏幕里，否则比对区域本身就不完整
        if (!FloatScheduleScreenCapture.IsRegionFullyOnScreen(px, py, pw, ph)) return;

        if (_calScreen == null || _calScreen.Length < pw * ph * 4)
        {
            _calScreen = new byte[pw * ph * 4];
            _calWall = new byte[pw * ph * 4];
        }
        if (!FloatScheduleWallpaperSource.TryFillRegion(px, py, pw, ph, _calWall!)) return;
        // 圈外是纯桌面；圈内拍到的是我们自己（含上一帧玻璃），只取环带
        if (!FloatScheduleScreenCapture.TryCaptureScreenRegion(_session, px, py, pw, ph, _calScreen!)) return;

        int bestDx = 0, bestDy = 0;
        long baseHits = 0, bestHits = 0, samples = 1;
        const int maxShift = 40, tol = 6;

        // 两阶段搜索（先纵后横）代替 65x65 全量：全量一圈约 1000 万次比较，这里降到百万级
        samples = CountRingHits(0, 0, pw, ph, ring, w, h, tol, out baseHits);
        bestDy = FindBestShift(pw, ph, ring, w, h, tol, true, 0, maxShift, out long dyHits);
        bestDx = FindBestShift(pw, ph, ring, w, h, tol, false, bestDy, maxShift, out long dxHits);
        bestHits = Math.Max(dyHits, dxHits);

        // 样本太少（圈外几乎全被窗口盖住）或匹配率太低：不做任何结论，避免把噪音当偏移
        if (samples < 200 || bestHits * 100 / samples < 25) return;
        if (bestDx == _alignDx && bestDy == _alignDy) return;

        _alignDx = bestDx;
        _alignDy = bestDy;
        // 强制下一帧重采（静止签名作废），让修正立即生效
        _wallpaperGeneration = -1;
        LastRejectReason = $"桌面层模式：自校准修正偏移 ({_alignDx},{_alignDy})";
    }

    /// <summary>统计"画布平移 (dx,dy) 后与真实屏幕在环带上逐像素相符"的数量。</summary>
    long CountRingHits(int dx, int dy, int pw, int ph, int ring, int w, int h, int tol, out long hits)
    {
        long n = 0;
        hits = 0;
        for (int y = 0; y < ph; y += 4)
        {
            if (y > ring - 4 && y < ring + h + 4) continue;   // 卡片范围内拍到的是我们自己
            for (int x = 0; x < pw; x += 4)
            {
                if (x > ring - 4 && x < ring + w + 4) continue;
                int sx = x + dx, sy = y + dy;
                if (sx < 0 || sx >= pw || sy < 0 || sy >= ph) continue;
                int i = (y * pw + x) * 4, j = (sy * pw + sx) * 4;
                n++;
                if (Math.Abs(_calWall![j] - _calScreen![i]) <= tol &&
                    Math.Abs(_calWall[j + 1] - _calScreen[i + 1]) <= tol &&
                    Math.Abs(_calWall[j + 2] - _calScreen[i + 2]) <= tol) hits++;
            }
        }
        return n;
    }

    /// <summary>沿单一轴搜索最佳平移量（另一轴固定为 <paramref name="fixedOther"/>）。</summary>
    int FindBestShift(int pw, int ph, int ring, int w, int h, int tol, bool vertical, int fixedOther,
        int maxShift, out long bestHits)
    {
        int best = 0;
        bestHits = 0;
        for (int d = -maxShift; d <= maxShift; d++)
        {
            long hits;
            if (vertical) CountRingHits(fixedOther, d, pw, ph, ring, w, h, tol, out hits);
            else CountRingHits(d, fixedOther, pw, ph, ring, w, h, tol, out hits);
            if (hits > bestHits) { bestHits = hits; best = d; }
        }
        return best;
    }

    // 壁纸画布与真实桌面的固定偏移补偿（自校准得出；重新切层时清零）
    int _alignDx, _alignDy;
    long _nextAlignCheckTick;
    byte[]? _calScreen, _calWall;

    /// <summary>
    /// 【UI 线程】层级切换（尤其进出桌面系层级）后重置抓屏后端。
    /// 为什么必须做：桌面系层级期间窗口被 SetParent 成桌面子窗口（壁纸层还会发 0x052C 重构桌面窗口树），
    /// 回到顶层后 **DDA（Desktop Duplication）会话会静默失效**：不抛异常、也不再有"新合成帧"，
    /// 采样于是永远走 idle 早退 → 背景冻结在旧的壁纸/折射画面上，也就是"抓屏瘫痪"。
    /// 这里只置标记 + 作废旧帧；真正的清理（丢 DDA 会话，它归采样线程独占）在采样线程上下次采样时执行。
    /// </summary>
    public void RequestBackendReset()
    {
        InvalidateContent();
        ReleaseCaptureExclusion();
        // 重新切层时把自校准结果清零：偏移是在"上一次层级/显示器状态"下测出来的，不能带进新状态
        _alignDx = _alignDy = 0;
        _nextAlignCheckTick = 0;
        _hasOriginSample = false;
        _dragVelX = _dragVelY = 0;
        _lastCapX = int.MinValue; _lastCapY = int.MinValue; _lastCapW = 0; _lastCapH = 0;
        Interlocked.Exchange(ref _backendResetPending, 1);
    }

    int _backendResetPending;

    /// <summary>桌面层"静止画面"签名：版本号来自 FloatScheduleWallpaperSource（壁纸/布局变化时 +1）</summary>
    int _wallpaperGeneration = -1;
    int _wallpaperX, _wallpaperY, _wallpaperW, _wallpaperH;
    double _wallpaperCorner = -1;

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
    // 缓冲比卡片大（四边外扩 pad），因此把卡片子矩形的偏移/尺寸一起交给 UI 线程，提交时按行抽取。
    void PublishFrame(int w, int h, int padX, int padY, int cardW, int cardH)
    {
        lock (_frameLock)
        {
            if (_ready != null) { _spare = _ready; _spareW = _readyW; _spareH = _readyH; }
            _ready = _workBuf;
            _readyW = w;
            _readyH = h;
            _readyPadX = padX; _readyPadY = padY;
            _readyCardW = cardW; _readyCardH = cardH;
        }
        _workBuf = null;   // 已交出，下一帧从 _spare 取或新分配
    }

    // 分别统计"卡片矩形内"与"外扩区"的黑色占比。
    // 【为什么要分开】黑背景（黑壁纸 / 黑视频）会让两者都黑，这是合法画面；
    //   只有"卡片内黑、外扩区不黑"才说明是卡片那块矩形被捕获排除抹成了黑块。
    //   混在一起统计会把黑背景误判成"排除故障"，进而归还排除 → 抓到含自身的画面 → 自指递归。
    static void MeasureBlack(byte[] bgra, int w, int h, int cardX, int cardY, int cardW, int cardH,
        out double cardRatio, out double marginRatio)
    {
        cardRatio = 1; marginRatio = 1;   // 取不到时按"全黑"处理（即不触发自愈，宁可不动亲和性）
        if (bgra == null || w <= 0 || h <= 0 || cardW <= 0 || cardH <= 0) return;
        int count = w * h;
        int step = Math.Max(1, count / 4096);   // 最多采样约 4096 个点
        int cardTotal = 0, cardBlack = 0, marginTotal = 0, marginBlack = 0;
        for (int i = 0; i < count; i += step)
        {
            int x = i % w, y = i / w;
            int o = i * 4;
            bool black = bgra[o] < 8 && bgra[o + 1] < 8 && bgra[o + 2] < 8;
            if (x >= cardX && x < cardX + cardW && y >= cardY && y < cardY + cardH)
            { cardTotal++; if (black) cardBlack++; }
            else
            { marginTotal++; if (black) marginBlack++; }
        }
        // 没有外扩区（pad=0）时按"同样黑"处理 —— 无法区分，就不要触发自愈
        cardRatio = cardTotal > 0 ? (double)cardBlack / cardTotal : 1;
        marginRatio = marginTotal > 0 ? (double)marginBlack / marginTotal : 1;
    }

    /// <summary>
    /// 【UI 线程】把 _ready 里的最新一帧写回位图并就地刷新背景（不触碰内容树）。
    /// 返回 true 表示本次确实换了一帧；没有新帧时立即返回（可直接挂在渲染帧钩子里每帧调用）。
    /// 第一次就绪时置 NeedsApply。
    /// </summary>
    public bool Commit()
    {
        byte[]? buf;
        int bw, bh, padX, padY, cardW, cardH;
        // 只交换指针：采样线程此刻可能正在 BitBlt/折射（不持此锁），绝不会把 UI 卡住。
        lock (_frameLock)
        {
            buf = _ready;
            bw = _readyW; bh = _readyH;
            padX = _readyPadX; padY = _readyPadY;
            cardW = _readyCardW; cardH = _readyCardH;
            _ready = null;
        }
        if (buf == null || bw < 4 || bh < 4) return false;
        // 几何兜底：尺寸异常时按"缓冲 == 卡片"处理，宁可少一层外扩也不要错位
        if (cardW < 4 || cardH < 4 || padX < 0 || padY < 0 || padX + cardW > bw || padY + cardH > bh)
        { padX = padY = 0; cardW = bw; cardH = bh; }

        // 位图只保留卡片尺寸（外扩区不显示也不上传）：提交时按行把卡片子矩形抽出来。
        if (_bmp == null || _bmp.PixelSize.Width != cardW || _bmp.PixelSize.Height != cardH)
            _bmp = new WriteableBitmap(new PixelSize(cardW, cardH), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = _bmp.Lock())
        {
            if (padX == 0 && padY == 0 && cardW == bw && cardH == bh && fb.RowBytes == bw * 4)
            {
                Marshal.Copy(buf, 0, fb.Address, bw * bh * 4);
            }
            else
            {
                for (int y = 0; y < cardH; y++)
                    Marshal.Copy(buf, ((padY + y) * bw + padX) * 4, fb.Address + y * fb.RowBytes, cardW * 4);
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
