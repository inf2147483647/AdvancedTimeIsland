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
using System.IO;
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

    // ===== 指针光晕（液态玻璃专属）=====
    // 为什么不另加可视层：① 卡片内容树每 5s 整表重建一次，独立光晕控件要跟着重新挂载/复位；
    //   ② 光晕是逐帧跟随的，用控件就得逐帧做布局/变换。这里的折射位图本来就在按采样率整幅重写，
    //   把光晕直接烘焙进去等于零额外可视层、零额外动画开销。
    // 位置取系统光标（悬浮窗可能处于点击穿透，收不到 PointerMoved/PointerEntered），已烘焙的位图
    // 只覆盖卡片本身，所以光晕也只在光标进入卡片矩形时淡入。
    long _glowTick;
    double _glowLevel;        // 0~1 当前强度（淡入淡出用）
    double _glowPress;        // 0~1 按下增益（按住缓慢增强、松开缓慢回落）
    double _glowX, _glowY;    // 平滑后的光标位置（屏幕物理像素）
    bool _glowTracked;        // 是否已捕捉到过光标

    /// <summary>悬停时的指针光晕峰值不透明度（用户指定最高 40%）。</summary>
    const double GlowPeakAlpha = 0.40;
    /// <summary>按住左键时的额外增益：0.40 → 0.65（≈1.625 倍），松开后缓慢回落到悬停水平。</summary>
    const double GlowPressGain = 0.625;
    // 抓屏后端：DDA 会话（null = 当前不可用，每 2 秒重试一次）
    FloatScheduleDesktopDuplication? _dda;
    long _ddaRetryTick;
    string? _ddaUnavailableReason;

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
    bool CaptureWithPreferredBackend(int x, int y, int w, int h)
    {
        long now = Environment.TickCount64;
        if (_dda == null && now >= _ddaRetryTick)
        {
            _dda = FloatScheduleDesktopDuplication.TryCreate(out string? error);
            _ddaUnavailableReason = error;
            if (_dda == null)
            {
                _ddaRetryTick = now + 2000;
                LogBackendThrottled($"桌面复制不可用，回退 GDI：{error}");
            }
            else LogBackendOnce("桌面复制（DDA）已接管抓屏");
        }

        if (_dda != null)
        {
            try
            {
                if (_dda.TryCaptureRegion(x, y, w, h, _capBuf!)) return true;
                // 没有新合成帧 = 桌面这段时间没变化。此时不能回退 GDI：GDI 会白等一个合成周期，
                // 把"1 帧"的延迟加回成 2 帧；保持上一帧内容更符合观感。
                LastRejectReason = "桌面复制暂无新帧（桌面静止）";
                return false;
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

        if (FloatScheduleScreenCapture.TryCaptureScreenRegion(_session, x, y, w, h, _capBuf!)) return true;
        LastRejectReason = "BitBlt / GetDIBits 抓帧失败";
        return false;
    }

    static long _ddaLogTick;
    static bool _ddaLoggedOnce;

    // 插桩诊断日志放桌面，便于事后清理（AGENTS 约定）
    static void LogBackendOnce(string message)
    {
        if (_ddaLoggedOnce) return;
        _ddaLoggedOnce = true;
        LogBackend(message);
    }

    static void LogBackendThrottled(string message)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _ddaLogTick) < 30_000) return;
        Interlocked.Exchange(ref _ddaLogTick, now);
        LogBackend(message);
    }

    static void LogBackend(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "AdvancedTimeIsland-dda.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}\r\n");
        }
        catch
        {
            // 日志写不进去不能影响抓屏
        }
    }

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
        int pad = FloatScheduleScreenCapture.GetRefractionPadding(w, h);
        int padL = pad, padT = pad, padR = pad, padB = pad;
        if (FloatScheduleScreenCapture.TryGetVirtualScreenBounds(out int vx, out int vy, out int vw, out int vh))
        {
            padL = Math.Clamp(ox - vx, 0, pad);
            padT = Math.Clamp(oy - vy, 0, pad);
            padR = Math.Clamp(vx + vw - (ox + w), 0, pad);
            padB = Math.Clamp(vy + vh - (oy + h), 0, pad);
        }
        int capW = w + padL + padR, capH = h + padT + padB;

        EnsureBuffers(capW, capH);

        // 【抓屏后端】优先 DXGI 桌面复制：它不阻塞合成周期，抓到的是"刚上屏那一帧"，
        //   240Hz 下取帧成本 1~2ms（GDI 要 4.3ms 且等于一个合成周期）。
        //   锁屏 / 会话被占用 / 远程会话时 DDA 不可用 → 自动回退 GDI，并每 2 秒重试。
        if (!CaptureWithPreferredBackend(ox - padL, oy - padT, capW, capH)) return false;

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
            LogBackendThrottled("采样异常：卡片区域被抹成黑块（外扩区正常），保持上一帧并等待排除恢复");
            return false;
        }

        // 卡片只是缓冲中的一个子矩形（左/上各偏 padL / padT）；keepOutsidePixels=true 让卡片圆角外
        // 保持抓到的真实桌面（这部分不会被显示，只是给边缘折射当取样源）。
        // transparentCenter=true：鸿蒙风格 —— 只有贴边一带折射，中部全透明，直接露出真实桌面。
        FloatScheduleScreenCapture.RefractForCard(_capBuf!, _workBuf!, capW, capH, cornerPx,
            padL, padT, w, h, true, transparentCenter: true);

        // 指针光晕：叠在折射结果之上（中部本来就是全透明，不叠的话光晕在那里根本不可见）
        ApplyPointerGlow(_workBuf!, capW, capH, ox - padL, oy - padT, padL, padT, w, h);

        PublishFrame(capW, capH, padL, padT, w, h);
        return true;
    }

    /// <summary>
    /// 把"光标附近一圈白色光晕"烘焙进折射位图（只在卡片子矩形内画，外扩区反正不显示）。
    /// 径向二次衰减：中心 40% 白，到半径处衰减到 0；整体强度随"光标是否在卡片内"淡入淡出，
    /// 位置做低通平滑，避免高回报率鼠标的抖动直接传导到画面。
    /// 混合按 premul 的 over：out = white·A + dst·(1-A)（源是白色、α=A，故 rgb 分量就是 A·255）。
    /// </summary>
    void ApplyPointerGlow(byte[] buf, int bufW, int bufH, int regionX, int regionY,
        int cardX, int cardY, int cardW, int cardH)
    {
        long now = Environment.TickCount64;
        double dt = _glowTick == 0 ? 0.016 : Math.Clamp((now - _glowTick) / 1000.0, 0.001, 0.2);
        _glowTick = now;

        bool inCard = false;
        if (FloatScheduleScreenCapture.TryGetCursorPosition(out int px, out int py))
        {
            int lx = px - regionX, ly = py - regionY;   // 缓冲坐标
            inCard = lx >= cardX && lx < cardX + cardW && ly >= cardY && ly < cardY + cardH;
            if (inCard || !_glowTracked)
            {
                if (!_glowTracked) { _glowX = px; _glowY = py; _glowTracked = true; }
                else
                {
                    double kp = 1 - Math.Exp(-dt / 0.04);   // 位置：40ms 时间常数
                    _glowX += (px - _glowX) * kp;
                    _glowY += (py - _glowY) * kp;
                }
            }
        }
        _glowLevel += ((inCard ? 1 : 0) - _glowLevel) * (1 - Math.Exp(-dt / 0.12));   // 强度：120ms 时间常数
        if (_glowLevel < 0.004 || !_glowTracked) return;

        double gx = _glowX - regionX, gy = _glowY - regionY;
        double radius = Math.Min(cardW, cardH) * 0.62;
        if (radius < 4) return;
        double peak = GlowPeakAlpha * _glowLevel;

        int x0 = Math.Max(cardX, (int)Math.Floor(gx - radius));
        int x1 = Math.Min(cardX + cardW, (int)Math.Ceiling(gx + radius) + 1);
        int y0 = Math.Max(cardY, (int)Math.Floor(gy - radius));
        int y1 = Math.Min(cardY + cardH, (int)Math.Ceiling(gy + radius) + 1);
        if (x0 >= x1 || y0 >= y1) return;
        x1 = Math.Min(x1, bufW);
        y1 = Math.Min(y1, bufH);

        double invR2 = 1.0 / (radius * radius);
        for (int y = y0; y < y1; y++)
        {
            double dy = y + 0.5 - gy;
            int row = y * bufW;
            for (int x = x0; x < x1; x++)
            {
                double dx = x + 0.5 - gx;
                double t2 = (dx * dx + dy * dy) * invR2;
                if (t2 >= 1) continue;
                double f = 1 - t2;
                double a = peak * f * f;   // 二次衰减：中心更集中、边缘更柔
                if (a <= 0.002) continue;
                int o = (row + x) * 4;
                double inv = 1 - a;
                double w255 = 255 * a;
                buf[o] = ClampByte(buf[o] * inv + w255);
                buf[o + 1] = ClampByte(buf[o + 1] * inv + w255);
                buf[o + 2] = ClampByte(buf[o + 2] * inv + w255);
                buf[o + 3] = ClampByte(buf[o + 3] * inv + w255);
            }
        }
    }

    static byte ClampByte(double v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : (int)(v + 0.5));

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
