// HDR 显示器辅助信息（共享层，纯 System/Win32）。
//
// 【为什么需要】Windows 在 HDR 桌面用 FP16 scRGB（线性 gamma，1.0 = 80 nit）做 DWM 合成，
//   而 SDR 内容的白色会被系统提升到「SDR 参考白电平」（通常约 200 nit，即可调滑块）。
//   桌面复制拿到的 HDR 帧里，普通白窗口的线性值约 = SDR白电平/80（可能 >1），
//   直接 clamp 成 8-bit 会整片过曝发白；必须按该显示器当前的 SDR 白电平归一化后再编码回 sRGB。
//   该值不在 DXGI 里，只能经 DisplayConfig（QueryDisplayConfig + DISPLAYCONFIG_SDR_WHITE_LEVEL）按输出取。
using System;
using System.Runtime.InteropServices;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

internal static class FloatScheduleDisplayHdr
{
    const uint QdcOnlyActivePaths = 0x00000002;
    const uint QdcDatabaseCurrent = 0x00000004;
    const uint DisplayConfigDeviceInfoGetSourceName = 1;
    // DISPLAYCONFIG_DEVICE_INFO_TYPE：GET_SDR_WHITE_LEVEL = 11（不是 27，27 是 SET_HDR_METADATA 那边的槽位）
    const uint DisplayConfigDeviceInfoGetSdrWhiteLevel = 11;

    [StructLayout(LayoutKind.Sequential)]
    struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayConfigDeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayConfigSdrWhiteLevel
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint SdrWhiteLevel;
    }

    [DllImport("user32.dll")]
    static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathElements, out uint numModeElements);

    [DllImport("user32.dll")]
    static extern int QueryDisplayConfig(uint flags, ref uint numPathElements,
        [Out] DisplayConfigPathInfo[] pathInfoArray, ref uint numModeInfoElements, IntPtr modeInfoArray,
        out uint currentTopologyId);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    static extern int DisplayConfigGetDeviceInfoSourceName(ref DisplayConfigSourceDeviceName info);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    static extern int DisplayConfigGetDeviceInfoSdrWhiteLevel(ref DisplayConfigSdrWhiteLevel info);

    /// <summary>
    /// 取指定 DXGI 输出（<c>DeviceName</c>，形如 <c>\\.\DISPLAY2</c>）当前的 SDR 参考白电平（nit）。
    /// 取不到返回 0（调用方退回 80 nit 名义白点，即归一化系数 1）。
    /// </summary>
    public static float TryGetSdrWhiteLevelNits(string? gdiDeviceName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(gdiDeviceName)) return 0f;
        try
        {
            var paths = TryQueryPaths();
            if (paths == null) return 0f;
            for (int i = 0; i < paths.Length; i++)
            {
                var path = paths[i];
                var source = new DisplayConfigSourceDeviceName
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = DisplayConfigDeviceInfoGetSourceName,
                        Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                        AdapterId = path.SourceInfo.AdapterId,
                        Id = path.SourceInfo.Id,
                    },
                    ViewGdiDeviceName = string.Empty,
                };
                if (DisplayConfigGetDeviceInfoSourceName(ref source) != 0) continue;
                if (!string.Equals(source.ViewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;

                var white = new DisplayConfigSdrWhiteLevel
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = DisplayConfigDeviceInfoGetSdrWhiteLevel,
                        Size = (uint)Marshal.SizeOf<DisplayConfigSdrWhiteLevel>(),
                        AdapterId = path.TargetInfo.AdapterId,
                        Id = path.TargetInfo.Id,
                    },
                };
                // SDRWhiteLevel 的单位是 nit × 1000 / 80（1000 = 80 nit，2500 = 200 nit）。
                if (DisplayConfigGetDeviceInfoSdrWhiteLevel(ref white) == 0 && white.SdrWhiteLevel > 0)
                    return white.SdrWhiteLevel * 80f / 1000f;
            }
        }
        catch
        {
            // 查询失败不能影响抓屏：调用方按 80 nit 名义白点回退
        }
        return 0f;
    }

    /// <summary>
    /// 查询当前显示路径。某些会话（远程桌面 / 虚拟显示适配器）上 QDC_ONLY_ACTIVE_PATHS 的
    /// QueryDisplayConfig 会返回 ERROR_INVALID_PARAMETER(87)，此时退回 QDC_DATABASE_CURRENT 取当前拓扑。
    /// </summary>
    static DisplayConfigPathInfo[]? TryQueryPaths()
    {
        uint[] flagsList = { QdcOnlyActivePaths, QdcDatabaseCurrent };
        foreach (uint flags in flagsList)
        {
            if (GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount) != 0 || pathCount == 0) continue;
            var paths = new DisplayConfigPathInfo[pathCount];
            // 只读路径信息，不解析模式信息；但 QueryDisplayConfig 要求传入的缓冲区不小于系统报告的大小，
            // 按固定 64 字节（DISPLAYCONFIG_MODE_INFO 的原生大小）给原始内存即可。
            IntPtr modes = modeCount > 0 ? Marshal.AllocHGlobal((int)modeCount * 64) : IntPtr.Zero;
            try
            {
                int hr = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, out _);
                if (hr == 0) return paths;
            }
            finally
            {
                if (modes != IntPtr.Zero) Marshal.FreeHGlobal(modes);
            }
        }
        return null;
    }
}