// 视频材质的解码核心（共享层：只允许 System / 互操作，不引用 Avalonia / ClassIsland）。
// 实现方式：Windows Media Foundation 的 Source Reader（mfreadwrite.dll / mfplat.dll）——
//   系统自带解码器（H.264 / HEVC(需商店扩展) / WMV / MPEG-4 等由系统决定），逐帧输出 RGB32，
//   再由上层（FloatScheduleVideoMaterial）转成 Avalonia 位图绘制到卡片背景。
// 静音：只选中视频流（SetStreamSelection(ALL,false) + 只开 FIRST_VIDEO_STREAM），音频流不参与解码 → 天然无声。
// 异常处理：文件不存在 / 格式不支持 / 无解码器 / 文件损坏 / 非 Windows 一律返回失败并给出原因，
//   由调用方回退半透明，绝不让异常冒到 UI 线程或后台线程顶部（后台线程未捕获异常会直接结束进程）。
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>视频帧读取结果。</summary>
public enum FloatScheduleVideoReadResult
{
    /// <summary>读到一帧（bgra 有效）。</summary>
    Frame = 0,
    /// <summary>到达文件末尾（调用方可 <see cref="FloatScheduleVideoReader.SeekToStart"/> 循环播放）。</summary>
    EndOfStream = 1,
    /// <summary>解码失败（文件损坏 / 解码器出错）：调用方应停止播放并保留最后一帧。</summary>
    Error = 2,
    /// <summary>本次没有可用帧（时间戳事件等），继续读下一帧即可。</summary>
    NoFrame = 3,
}

/// <summary>基于 Media Foundation Source Reader 的逐帧视频读取器（仅 Windows 有实现）。</summary>
public sealed class FloatScheduleVideoReader : IDisposable
{
    /// <summary>当前平台是否提供 Media Foundation（仅 Windows）。</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    static readonly object MfStartupLock = new();
    static bool _mfStarted;
    static string? _mfStartupError;

    /// <summary>视频帧宽度（像素）。</summary>
    public int Width { get; private set; }

    /// <summary>视频帧高度（像素）。</summary>
    public int Height { get; private set; }

    /// <summary>帧率（由帧间隔中位数估计；0 表示未知，调用方按定时器兜底）。</summary>
    public double FrameRate { get; private set; }

    Mf.IMFSourceReader? _reader;
    bool _disposed;
    bool _bottomUp;          // 解码器输出行序为自底向上（负 stride）时需要翻转
    int _emptyReads;         // 连续"无帧"次数：防止某些源在 EOS 后一直空转

    FloatScheduleVideoReader() { }

    /// <summary>
    /// 打开视频文件并配置为 RGB32 输出（音频流不选中 → 静音）。
    /// 失败时返回 null 并通过 <paramref name="error"/> 给出可读原因（文件不存在 / 格式不支持 / 文件损坏等）。
    /// 注意：这是同步调用（本地文件通常是毫秒级），调用方应只在材质/路径变化时执行一次，不要每次重绘都打开。
    /// </summary>
    public static FloatScheduleVideoReader? TryOpen(string? path, out string? error)
    {
        error = null;
        if (!IsSupported) { error = "当前平台不支持视频材质（视频解码仅 Windows 提供）"; return null; }
        if (string.IsNullOrWhiteSpace(path)) { error = "未选择视频文件"; return null; }

        string full;
        try { full = Path.GetFullPath(path); }
        catch { error = "视频文件路径无效"; return null; }
        if (!File.Exists(full)) { error = "视频文件不存在：" + full; return null; }

        if (!EnsureMfStarted(out var mfError)) { error = mfError; return null; }

        Mf.IMFSourceReader? reader = null;
        try
        {
            int hr = Mf.MFCreateSourceReaderFromURL(full, null, out reader);
            if (hr < 0 || reader == null)
            {
                error = DescribeCreateFailure(hr, full);
                return null;
            }
            // 全部流先关掉，只开视频流 → 音频流不解码，天然静音。
            reader.SetStreamSelection(Mf.MF_SOURCE_READER_ALL_STREAMS, false);
            int hrVideo = reader.SetStreamSelection(Mf.MF_SOURCE_READER_FIRST_VIDEO_STREAM, true);
            if (hrVideo < 0)
            {
                error = "该文件不包含可解码的视频流（或格式不受支持）";
                Release(ref reader);
                return null;
            }
            if (!TryConfigureRgb32(reader, out int width, out int height))
            {
                error = "格式不受支持或文件已损坏：无法输出 RGB32 视频帧（缺少对应解码器 / 媒体类型无效）";
                Release(ref reader);
                return null;
            }
            if (width <= 0 || height <= 0)
            {
                error = "文件损坏：视频帧尺寸无效";
                Release(ref reader);
                return null;
            }
            var r = new FloatScheduleVideoReader { _reader = reader, Width = width, Height = height };
            reader = null;   // 所有权转移
            r._bottomUp = r.ReadStrideNegative();
            return r;
        }
        catch (Exception ex)
        {
            error = "打开视频失败：" + ex.Message;
            Release(ref reader);
            return null;
        }
    }

    static bool EnsureMfStarted(out string? error)
    {
        lock (MfStartupLock)
        {
            if (_mfStarted) { error = null; return true; }
            if (_mfStartupError != null) { error = _mfStartupError; return false; }
            int hr;
            try { hr = Mf.MFStartup(Mf.MF_VERSION, Mf.MFSTARTUP_LITE); }
            catch (Exception ex) { _mfStartupError = "初始化 Media Foundation 失败：" + ex.Message; error = _mfStartupError; return false; }
            if (hr < 0) { _mfStartupError = $"初始化 Media Foundation 失败（HRESULT 0x{hr:X8}）"; error = _mfStartupError; return false; }
            _mfStarted = true;
            error = null;
            return true;
        }
    }

    static string DescribeCreateFailure(int hr, string path)
    {
        // 常见 HRESULT：0x80070002 找不到文件；0xC00D36C4 格式不支持；0x80004002 不支持该接口；
        // 0xC00D36B4 输出类型不受支持；0xC00D3E85 无效请求。
        var ext = "";
        try { ext = Path.GetExtension(path); } catch { }
        return hr switch
        {
            unchecked((int)0xC00D36C4) => $"格式不受支持：{(string.IsNullOrEmpty(ext) ? "该文件" : ext + " 文件")}没有可用的 Media Foundation 解码器",
            unchecked((int)0xC00D36B4) => "格式不受支持：无法协商视频输出类型",
            unchecked((int)0x80070002) => "找不到视频文件：" + path,
            _ => $"打开视频失败（HRESULT 0x{hr:X8}），可能格式不受支持或文件已损坏",
        };
    }

    // 让 Source Reader 输出 RGB32（BGRA 内存序）：先不带帧尺寸协商，失败再把原生帧尺寸复制过来重试
    // （部分源在缺少 MF_MT_FRAME_SIZE 时拒绝协商）。
    static bool TryConfigureRgb32(Mf.IMFSourceReader reader, out int width, out int height)
    {
        width = height = 0;
        if (Mf.MFCreateMediaType(out var mt) < 0 || mt == null) return false;
        try
        {
            mt.SetGUID(Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video);
            mt.SetGUID(Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_RGB32);
            int hr = reader.SetCurrentMediaType(Mf.MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, mt);
            if (hr < 0 && TryGetNativeFrameSize(reader, out int nw, out int nh))
            {
                if (Mf.MFCreateMediaType(out var mt2) >= 0 && mt2 != null)
                {
                    mt2.SetGUID(Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video);
                    mt2.SetGUID(Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_RGB32);
                    mt2.SetUINT64(Mf.MF_MT_FRAME_SIZE, PackedSize(nw, nh));
                    hr = reader.SetCurrentMediaType(Mf.MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, mt2);
                }
            }
            if (hr < 0) return false;
            if (!TryGetOutputFrameSize(reader, out width, out height)) return false;
            return width > 0 && height > 0;
        }
        finally
        {
            Release(ref mt);
        }
    }

    static bool TryGetNativeFrameSize(Mf.IMFSourceReader reader, out int width, out int height)
    {
        width = height = 0;
        Mf.IMFMediaType? native = null;
        try
        {
            if (reader.GetNativeMediaType(Mf.MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, out native) < 0 || native == null) return false;
            if (native.GetUINT64(Mf.MF_MT_FRAME_SIZE, out long packed) < 0) return false;
            width = (int)(packed >> 32);
            height = (int)(packed & 0xFFFFFFFF);
            return width > 0 && height > 0;
        }
        catch { return false; }
        finally { Release(ref native); }
    }

    static bool TryGetOutputFrameSize(Mf.IMFSourceReader reader, out int width, out int height)
    {
        width = height = 0;
        Mf.IMFMediaType? cur = null;
        try
        {
            if (reader.GetCurrentMediaType(Mf.MF_SOURCE_READER_FIRST_VIDEO_STREAM, out cur) < 0 || cur == null) return false;
            if (cur.GetUINT64(Mf.MF_MT_FRAME_SIZE, out long packed) < 0) return false;
            // MF_MT_FRAME_SIZE 是高 32 位=宽、低 32 位=高（PACKED_MTF_2UINT32）。
            width = (int)(packed >> 32);
            height = (int)(packed & 0xFFFFFFFF);
            return width > 0 && height > 0;
        }
        catch { return false; }
        finally { Release(ref cur); }
    }

    bool ReadStrideNegative()
    {
        try
        {
            if (_reader == null) return false;
            if (_reader.GetCurrentMediaType(Mf.MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var cur) >= 0 && cur != null)
            {
                try
                {
                    // MF_MT_DEFAULT_STRIDE 为负 → 行序自底向上（典型于部分 RGB 转换器输出）。
                    if (cur.GetUINT32(Mf.MF_MT_DEFAULT_STRIDE, out int stride) >= 0 && stride < 0) return true;
                }
                finally { Release(ref cur); }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 读下一帧。成功时 <paramref name="bgra"/> 为 Width×Height 的 BGRA 数据（行序已统一为自上而下）。
    /// 到达末尾返回 <see cref="FloatScheduleVideoReadResult.EndOfStream"/>；失败返回 Error（可继续调用，但通常应停止）。
    /// </summary>
    public FloatScheduleVideoReadResult ReadFrame(out byte[]? bgra, out long timestamp100ns)
    {
        bgra = null;
        timestamp100ns = 0;
        if (_disposed || _reader == null) return FloatScheduleVideoReadResult.Error;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            int hr = _reader.ReadSample(Mf.MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0,
                out _, out int flags, out long ts, out var sample);
            timestamp100ns = ts;
            try
            {
                if (hr < 0) return FloatScheduleVideoReadResult.Error;
                if ((flags & Mf.MF_SOURCE_READERF_ERROR) != 0) return FloatScheduleVideoReadResult.Error;
                if ((flags & Mf.MF_SOURCE_READERF_ENDOFSTREAM) != 0) return FloatScheduleVideoReadResult.EndOfStream;
                if ((flags & Mf.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                {
                    // 媒体类型中途变化（分辨率切换）：重新读取尺寸后继续。
                    if (TryGetOutputFrameSize(_reader, out int nw, out int nh) && nw > 0 && nh > 0)
                    {
                        Width = nw; Height = nh;
                        _bottomUp = ReadStrideNegative();
                    }
                    return FloatScheduleVideoReadResult.NoFrame;
                }
                if (sample == null)
                {
                    if (++_emptyReads > 4) return FloatScheduleVideoReadResult.NoFrame;
                    continue;
                }
                _emptyReads = 0;
                var frame = CopyFrame(sample);
                if (frame == null) return FloatScheduleVideoReadResult.Error;
                bgra = frame;
                return FloatScheduleVideoReadResult.Frame;
            }
            finally
            {
                Release(ref sample);
            }
        }
        return FloatScheduleVideoReadResult.NoFrame;
    }

    byte[]? CopyFrame(Mf.IMFSample sample)
    {
        int w = Width, h = Height;
        if (w <= 0 || h <= 0) return null;
        int need = w * h * 4;
        Mf.IMFMediaBuffer? buffer = null;
        try
        {
            if (sample.ConvertToContiguousBuffer(out buffer) < 0 || buffer == null) return null;
            int hr = buffer.Lock(out IntPtr ptr, out _, out int curLen);
            if (hr < 0) return null;
            try
            {
                if (curLen < need) return null;
                var data = new byte[need];
                if (!_bottomUp)
                {
                    Marshal.Copy(ptr, data, 0, need);
                }
                else
                {
                    int row = w * 4;
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(ptr + (h - 1 - y) * row, data, y * row, row);
                }
                return data;
            }
            finally { buffer.Unlock(); }
        }
        catch { return null; }
        finally { Release(ref buffer); }
    }

    /// <summary>回到文件开头（循环播放）。不支持的源返回 false。</summary>
    public bool SeekToStart()
    {
        if (_disposed || _reader == null) return false;
        IntPtr var = Marshal.AllocCoTaskMem(Mf.PropVariantSize);
        try
        {
            // PROPVARIANT 全零 + vt=VT_EMPTY（1）→ Source Reader 约定为"回到流开始"。
            for (int i = 0; i < Mf.PropVariantSize; i++) Marshal.WriteByte(var, i, 0);
            Marshal.WriteInt16(var, 1);
            int hr = _reader.SetCurrentPosition(Guid.Empty, var);
            _emptyReads = 0;
            return hr >= 0;
        }
        catch { return false; }
        finally { Marshal.FreeCoTaskMem(var); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var r = _reader;
        _reader = null;
        if (r != null) ReleaseComObject(r);
    }

    static long PackedSize(int w, int h) => ((long)w << 32) | (uint)h;

    static void Release<T>(ref T? com) where T : class
    {
        var c = com;
        com = null;
        if (c != null) ReleaseComObject(c);
    }

    static void ReleaseComObject(object com)
    {
        try { Marshal.ReleaseComObject(com); } catch { }
    }
}
