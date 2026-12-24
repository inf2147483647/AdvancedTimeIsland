using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.Shared.Helpers;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Services;
using AdvancedTimeIsland.Services.NotificationProviders;
using AdvancedTimeIsland.Views.Main;
using AdvancedTimeIsland.ViewModels.Main;
using AdvancedTimeIsland.Automation.Triggers;
using AdvancedTimeIsland.Automation.Rules;
using AdvancedTimeIsland.Automation.Sai;
using AdvancedTimeIsland.Helpers;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Input;
using Avalonia.Threading;
using ClassIsland.Core.Helpers.UI;
using ClassIsland.Core.Models.UI;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;

namespace AdvancedTimeIsland;

[PluginEntrance]
public class Plugin : PluginBase
{
    public static Guid PluginId => new("11223344-5566-7788-9900-aabbccddeeff");

    public static Plugin Instance { get; private set; } = null!;

    /// <summary>
    /// 「女装」彩蛋触发门槛的启动快照：仅当「实验性功能」开关在插件启动（应用重启）时已开启，
    /// 主设置的「女装」彩蛋才可被连点触发。运行中改开关不刷新本快照（改完需重启应用才生效）。
    /// </summary>
    public static bool EasterEggGateEnabled { get; private set; }

    /// <summary>
    /// 「女装」彩蛋的本次运行会话状态（是否已触发/已开启）。
    /// 只存在于内存中：设置页重建、切到别的设置页再回来都不会丢失，重启宿主（ClassIsland）后才复位为未触发。
    /// </summary>
    public static bool EasterEggSessionActive { get; set; }

    /// <summary>
    /// 启动自检结果：插件包与宿主 FluentAvalonia 大版本不匹配时的提示文本（匹配时为 null）。
    /// net8 包只能跑在 FA2（Avalonia 11）宿主，net10 包只能跑在 FA3（Avalonia 12）宿主；
    /// 装错包时 FA2/FA3 的控件类型名不同（如 FontIcon → FAFontIcon），设置页会在初始化阶段报错。
    /// </summary>
    public static string? HostCompatibilityWarning { get; private set; }

    public PluginSettings Settings { get; set; } = new();
    public DebugSettings DebugSettings { get; set; } = new();

    private const string SettingsFileName = "settings.json";
    private const string TempFileSuffix = ".tmp";

    private static readonly object _saveLock = new();

    // 文本框每敲一键就触发 PropertyChanged，若每次都同步 FlushFileBuffers 会产生 1–20ms 的磁盘抖动。
    // 用一次性定时器做防抖：连续修改只在停顿 SaveDebounceMs 后落盘一次。
    private const int SaveDebounceMs = 500;
    private readonly Timer _saveDebounceTimer;

    // GetCurrentFestival 按日记忆化
    private DateTime _festivalCacheDate = DateTime.MinValue;
    private string _festivalCacheName = string.Empty;
    private static readonly JsonSerializerOptions SaveJsonOptions = new()
    {
        WriteIndented = true
    };

    public Plugin()
    {
        Instance = this;
        _saveDebounceTimer = new Timer(_ => SaveSettings());
    }

    private string GetSettingsFilePath()
    {
        return Path.Combine(PluginConfigFolder, SettingsFileName);
    }

    private void LoadSettings()
    {
        try
        {
            var filePath = GetSettingsFilePath();
            if (File.Exists(filePath))
            {
                var json = File.ReadAllText(filePath);
                var loadedContainer = JsonSerializer.Deserialize<SettingsContainer>(json, SaveJsonOptions);
                if (loadedContainer != null)
                {
                    if (loadedContainer.Settings != null)
                    {
                        Settings = loadedContainer.Settings;
                        Settings.PropertyChanged -= OnSettingsPropertyChanged;
                        Settings.PropertyChanged += OnSettingsPropertyChanged;
                    }
                    if (loadedContainer.DebugSettings != null)
                    {
                        DebugSettings = loadedContainer.DebugSettings;
                        DebugSettings.PropertyChanged -= OnDebugSettingsPropertyChanged;
                        DebugSettings.PropertyChanged += OnDebugSettingsPropertyChanged;
                    }
                }
            }
            else
            {
                // 没有配置文件（全新安装）：WelcomeGuideShown 默认即为 false（待展示），无需额外赋值。
                Settings.PropertyChanged -= OnSettingsPropertyChanged;
                Settings.PropertyChanged += OnSettingsPropertyChanged;
                DebugSettings.PropertyChanged -= OnDebugSettingsPropertyChanged;
                DebugSettings.PropertyChanged += OnDebugSettingsPropertyChanged;
            }
        }
        catch
        {
            Settings.PropertyChanged -= OnSettingsPropertyChanged;
            Settings.PropertyChanged += OnSettingsPropertyChanged;
            DebugSettings.PropertyChanged -= OnDebugSettingsPropertyChanged;
            DebugSettings.PropertyChanged += OnDebugSettingsPropertyChanged;
        }

        // 「女装」彩蛋触发门槛快照：只在插件启动（Initialize）时读一次，
        // 运行中改「实验性功能」开关不影响本次会话，重启应用后才生效
        EasterEggGateEnabled = Settings.EnableExperimentalFeatures;
    }

    private void SaveSettings()
    {
        lock (_saveLock)
        {
            try
            {
                var filePath = GetSettingsFilePath();
                var tempPath = filePath + TempFileSuffix;

                var directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var container = new SettingsContainer
                {
                    Settings = Settings,
                    DebugSettings = DebugSettings
                };

                var json = JsonSerializer.Serialize(container, SaveJsonOptions);

                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs))
                {
                    writer.Write(json);
                    writer.Flush();
                    fs.Flush(true);
                }

                if (File.Exists(filePath))
                {
                    File.Replace(tempPath, filePath, null);
                }
                else
                {
                    File.Move(tempPath, filePath);
                }
            }
            catch
            {
                // 如果保存失败，忽略
            }
        }
    }

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ScheduleSave();
    }

    private void OnDebugSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ScheduleSave();
    }

    /// <summary>
    /// 防抖落盘：把连续的属性变更（如文本框逐字输入）合并为停顿后的一次磁盘写入，
    /// 避免每次按键都触发 FlushFileBuffers。回调在线程池上执行，不阻塞 UI 线程。
    /// </summary>
    private void ScheduleSave()
    {
        _saveDebounceTimer.Change(SaveDebounceMs, Timeout.Infinite);
    }

    /// <summary>
    /// 立即触发一次设置原子落盘（在 <see cref="SaveSettings"/> 的锁 + 临时文件 + File.Replace 保护下于后台线程执行），
    /// 绕过防抖延迟。供高级外观等设置窗口在每个设置项写回后调用，避免改动停留在防抖窗口期内因宿主退出/崩溃而丢失。
    /// 连续触发（如 Slider 拖动）时多次保存请求会在锁内串行，不阻塞 UI 线程。
    /// </summary>
    public void SaveSettingsNow()
    {
        _saveDebounceTimer.Change(0, Timeout.Infinite);
    }

    /// <summary>
    /// 悬浮时间表启动兜底：ClassIsland 用 Generic Host 启动，<c>Host.StartAsync()</c> 按 IHostedService 注册顺序
    /// 依次 await，<b>任一服务抛异常即中止后续启动</b>，注册在其后的插件宿主服务全部不会启动。
    /// 实测（2026-09，Windows 8.1 + ClassIsland 2.1.0.1）：MediaIsland 依赖的 Windows.Media.Control 在 Win8.1 上
    /// 不存在（COMException 0x80040111），其启动失败后本插件的两个悬浮窗服务 StartAsync 均永不执行
    /// → 悬浮窗从不创建、独立进程不启动、「独立程序已更新」提示也不发出，且日志中没有任何本插件报错。
    /// 插件加载/注册顺序由 ClassIsland 决定（随安装、更新而变化），故不能依赖顺序：这里延迟检查一次，
    /// 若宿主未启动这两个服务则由兜底补齐（各自幂等，宿主已正常启动时为空操作）。
    /// 顺序必须是 HostProcessService → FloatingScheduleService（与注册顺序一致：管道监听先就绪）。
    /// </summary>
    private static void KickFloatingScheduleStartFallback()
    {
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                // 先确认宿主启动流程已"尘埃落定"，再检查两个服务是否真的没启动。
                // 旧实现固定等 8s：宿主慢启动时会在 Host.StartAsync 尚未走到本服务前抢先兜底，
                // 与宿主启动并发建窗/拉子进程，反而拖慢启动并造成日志中的"误兜底"。
                await WaitForHostStartupSettledAsync().ConfigureAwait(false);

                var hostProcess = ClassIsland.Shared.IAppHost.TryGetService<Services.FloatScheduleHostProcessService>();
                var floating = ClassIsland.Shared.IAppHost.TryGetService<Services.FloatingScheduleService>();
                if (hostProcess == null && floating == null)
                {
                    ClassIsland.Shared.IAppHost.TryGetService<Microsoft.Extensions.Logging.ILogger<Plugin>>()
                        ?.LogDebug("悬浮窗启动兜底：宿主服务不可解析，跳过");
                    return;
                }

                var hostProcessStarted = hostProcess?.IsStarted == true;
                var floatingStarted = floating?.IsStarted == true;
                if (hostProcessStarted && floatingStarted)
                {
                    ClassIsland.Shared.IAppHost.TryGetService<Microsoft.Extensions.Logging.ILogger<Plugin>>()
                        ?.LogDebug("悬浮窗服务已由宿主正常启动，跳过兜底");
                    return;
                }

                // 顺序必须是 HostProcessService → FloatingScheduleService（管道监听先就绪）
                if (!hostProcessStarted) hostProcess?.EnsureStartedFallback();
                if (!floatingStarted) floating?.EnsureStartedFallbackAv();
            }
            catch { /* 兜底失败不影响其它功能（悬浮窗仍需设置开关开启） */ }
        });
    }

    /// <summary>
    /// 等待宿主启动流程结束，尽量只在"确实需要兜底"时才返回：
    ///  1) IHostApplicationLifetime.ApplicationStarted 已触发（宿主成功启动完成）；
    ///  2) 失败场景下该令牌不会触发，退化为"主窗口出现后再宽限 5s"；
    ///  3) 最长 20s，避免异常情况下无限等待。
    /// </summary>
    private static async Task WaitForHostStartupSettledAsync()
    {
        var deadline = TimeSpan.FromSeconds(20);
        var grace = TimeSpan.FromSeconds(5);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? windowSeenAt = null;
        while (sw.Elapsed < deadline)
        {
            if (IsHostApplicationStarted()) return;

            // 两个服务都已由宿主启动 → 无需再等，直接返回让调用方跳过兜底。
            var hp = ClassIsland.Shared.IAppHost.TryGetService<Services.FloatScheduleHostProcessService>();
            var fp = ClassIsland.Shared.IAppHost.TryGetService<Services.FloatingScheduleService>();
            if (hp?.IsStarted == true && fp?.IsStarted == true) return;

            if (windowSeenAt == null)
            {
                bool seen = false;
                try
                {
                    seen = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var w = ResolveHostMainWindow();
                        return w != null && !w.GetType().Name.Contains("Splash", StringComparison.OrdinalIgnoreCase);
                    });
                }
                catch { /* UI 线程尚未就绪：继续等待 */ }
                if (seen) windowSeenAt = sw.Elapsed;
            }
            else if (sw.Elapsed - windowSeenAt.Value >= grace)
            {
                // 主窗口已出现且宽限期已过：即使 Host.StartAsync 因其它插件异常中断，也不会再补启动本服务
                return;
            }

            try { await System.Threading.Tasks.Task.Delay(250).ConfigureAwait(false); }
            catch { return; }
        }
    }

    /// <summary>宿主的 IHostApplicationLifetime 是否已通知启动完成（成功路径的最可靠信号）。</summary>
    private static bool IsHostApplicationStarted()
    {
        try
        {
            if (ClassIsland.Shared.IAppHost.Host?.Services?.GetService(typeof(IHostApplicationLifetime)) is IHostApplicationLifetime lifetime)
                return lifetime.ApplicationStarted.IsCancellationRequested;
        }
        catch { /* 忽略：宿主持久化实现差异 */ }
        return false;
    }

    /// <summary>
    /// 获取当前时间（统一使用 ClassIsland 时间）
    /// </summary>
    public static DateTime GetCurrentTime()
    {
        return TimeBaseService.Instance?.GetCurrentTime() ?? DateTime.Now;
    }

    /// <summary>
    /// 计算地方时
    /// </summary>
    public static DateTime GetLocalSolarTime(DateTime localTime)
    {
        var longitude = Instance?.Settings.Longitude ?? 116.4;
        return GetLocalSolarTime(localTime, longitude);
    }

    /// <summary>
    /// 计算地方时（指定经度）
    /// </summary>
    public static DateTime GetLocalSolarTime(DateTime localTime, double longitude)
    {
        // 使用带夏令时的实际 UTC 偏移，而不是只反映标准时区的 BaseUtcOffset：
        // 有夏令时的地区在夏令时期间 BaseUtcOffset 不变，会导致地方时偏差 1 小时。
        var standardMeridian = TimeZoneInfo.Local.GetUtcOffset(localTime).TotalHours * 15;
        var timeDifferenceMinutes = (longitude - standardMeridian) * 4;
        return localTime.AddMinutes(timeDifferenceMinutes);
    }

    /// <summary>
    /// 计算区时
    /// </summary>
    public static DateTime GetTimeZoneTime(DateTime localTime)
    {
        var timeZoneId = Instance?.Settings.TimeZoneId ?? "China Standard Time";
        return GetTimeZoneTime(localTime, timeZoneId);
    }

    /// <summary>
    /// 计算区时（指定时区）
    /// </summary>
    public static DateTime GetTimeZoneTime(DateTime localTime, string timeZoneId)
    {
        try
        {
            var targetTimeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return TimeZoneInfo.ConvertTime(localTime, targetTimeZone);
        }
        catch
        {
            // 时区 Id 无法识别时退回“本地时间原值”。
            // 不能用 localTime.ToLocalTime()：对 Unspecified 的 DateTime 该方法会按 UTC 解释并加上本地偏移，
            // 导致时间凭空偏移数小时。
            return localTime;
        }
    }

    /// <summary>
    /// 按年/月/日/时/分/秒分量构造日期；分量非法（如非闰年的 2 月 29 日、小月的 31 日）时返回 false，
    /// 供时间范围规则安全求值，避免向宿主抛 <see cref="ArgumentOutOfRangeException"/>。
    /// </summary>
    private static bool TryCreateDate(
        int year, int month, int day, int hour, int minute, int second, out DateTime result)
    {
        result = DateTime.MinValue;
        if (month is < 1 or > 12 || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
        {
            return false;
        }

        if (year is < 1 or > 9999 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        result = new DateTime(year, month, day, hour, minute, second);
        return true;
    }

    /// <summary>
    /// 按分量构造日期，并把超出当月天数的“日”钳制到当月最后一天
    /// （如 31 日在小月 → 该月最后一天、02-29 在非闰年 → 02-28）。
    /// 时/分/秒越界或月份非法时返回 false。
    /// 时间范围规则用此方法，既避免抛异常，也避免把范围错误地顺延到下一个整月。
    /// </summary>
    private static bool TryCreateDateClamped(
        int year, int month, int day, int hour, int minute, int second, out DateTime result)
    {
        result = DateTime.MinValue;
        if (year is < 1 or > 9999 || month is < 1 or > 12 ||
            day < 1 || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
        {
            return false;
        }

        var clampedDay = Math.Min(day, DateTime.DaysInMonth(year, month));
        result = new DateTime(year, month, clampedDay, hour, minute, second);
        return true;
    }

    /// <summary>构造「每年时间范围」的起止日期（日越界时钳制到当月最后一天）。</summary>
    private static bool TryCreateYearlyRange(
        int year,
        int startMonth, int startDay, int startHour, int startMinute, int startSecond,
        int endMonth, int endDay, int endHour, int endMinute, int endSecond,
        out DateTime start, out DateTime end)
    {
        if (!TryCreateDateClamped(year, startMonth, startDay, startHour, startMinute, startSecond, out start))
        {
            end = DateTime.MinValue;
            return false;
        }

        return TryCreateDateClamped(year, endMonth, endDay, endHour, endMinute, endSecond, out end);
    }

    /// <summary>构造「每月时间范围」的起止日期（日越界时钳制到当月最后一天）。</summary>
    private static bool TryCreateMonthlyRange(
        int year, int month,
        int startDay, int startHour, int startMinute, int startSecond,
        int endDay, int endHour, int endMinute, int endSecond,
        out DateTime start, out DateTime end)
    {
        if (!TryCreateDateClamped(year, month, startDay, startHour, startMinute, startSecond, out start))
        {
            end = DateTime.MinValue;
            return false;
        }

        return TryCreateDateClamped(year, month, endDay, endHour, endMinute, endSecond, out end);
    }

    /// <summary>
    /// 启动自检：判断当前插件包（net8 → FA2 / net10 → FA3）与宿主 FluentAvalonia 大版本是否匹配。
    /// 包与宿主不匹配时，FA2/FA3 的控件类型名不同（如 FontIcon → FAFontIcon），设置页会在初始化阶段报错。
    /// 这里记录提示文本，并在宿主主窗口就绪后弹一次 Toast（不可用时退回系统通知）。
    /// </summary>
    private static void VerifyHostCompatibility()
    {
        try
        {
#if NET10_0_OR_GREATER
            const bool builtForFa3 = true;
#else
            const bool builtForFa3 = false;
#endif
            var hostIsFa3 = FluentAvaloniaCompatibilityHelper.IsV3;
            if (builtForFa3 == hostIsFa3)
            {
                return;
            }

            HostCompatibilityWarning = builtForFa3
                ? "当前安装的是 net10（FA3）插件包，但 ClassIsland 宿主使用的是 FluentAvalonia 2.x（Avalonia 11）。\n请卸载本插件后改用 FA2 兼容包（AdvancedTimeIsland-net8.0-compat）。"
                : "当前安装的是 net8（FA2）兼容包，但 ClassIsland 宿主使用的是 FluentAvalonia 3.0（Avalonia 12）。\n请卸载本插件后改用 FA3 包（AdvancedTimeIsland-net10.0）。";

            ShowHostCompatibilityWarningAsync(HostCompatibilityWarning);
        }
        catch
        {
            // 自检失败不影响插件启动
        }
    }

    private static async void ShowHostCompatibilityWarningAsync(string message)
    {
        try
        {
            Window? hostWindow = null;

            // 宿主主窗口可能晚于插件初始化出现（FA3 启动是异步的，且会先出现启动画面）
            for (var i = 0; i < 40 && hostWindow == null; i++)
            {
                await Task.Delay(500);
                hostWindow = ResolveHostMainWindow();
            }

            var shown = false;
            if (hostWindow is { IsVisible: true })
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try
                    {
                        hostWindow.ShowToast(new ToastMessage("AdvancedTimeIsland 插件版本不匹配", message)
                        {
                            AutoClose = false
                        });
                        shown = true;
                    }
                    catch
                    {
                        // Toast 不可用时退回系统通知
                    }
                });
            }

            if (!shown)
            {
                ShowDesktopToast("AdvancedTimeIsland 插件版本不匹配", message);
            }
        }
        catch
        {
            // 提示失败不影响插件运行
        }
    }

    /// <summary>解析宿主主窗口：优先 ClassIsland.Core.AppBase.Current.MainWindow，其次桌面生命周期窗口。</summary>
    internal static Window? ResolveHostMainWindow()
    {
        try
        {
            var appBaseType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("ClassIsland.Core.AppBase"))
                .FirstOrDefault(t => t != null);
            var app = appBaseType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (app?.GetType().GetProperty("MainWindow", BindingFlags.Public | BindingFlags.Instance)?.GetValue(app) is Window mainWindow)
            {
                return mainWindow;
            }
        }
        catch
        {
            // 忽略，继续尝试生命周期主窗口
        }

        try
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // 排除启动画面 SplashWindow 等短命窗口：优先取类型名含 MainWindow 的窗口
                if (desktop.Windows.FirstOrDefault(w => w.GetType().Name.Contains("MainWindow", StringComparison.Ordinal)) is { } main)
                {
                    return main;
                }
                return desktop.MainWindow;
            }
        }
        catch
        {
            // 忽略
        }

        return null;
    }

    /// <summary>退回宿主平台服务发系统通知（主窗口不可见时仍能提示用户）。</summary>
    private static void ShowDesktopToast(string title, string body)
    {
        try
        {
            var servicesType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("ClassIsland.Platforms.Abstraction.PlatformServices"))
                .FirstOrDefault(t => t != null);
            var toast = servicesType?.GetProperty("DesktopToastService", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var method = toast?.GetType().GetMethod("ShowToastAsync", new[] { typeof(string), typeof(string), typeof(Action) });
            method?.Invoke(toast, new object?[] { title, body, null });
        }
        catch
        {
            // 系统通知不可用时静默忽略
        }
    }


    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        // 启动自检：插件包目标 FA 大版本必须与宿主一致，否则提示用户换包（详见 HostCompatibilityWarning）
        VerifyHostCompatibility();

        // 预取「反馈问题」页 GitHub / GitCode 的 Issue 数量徽章：初始化即请求一次，之后每 5 分钟刷新，
        // 进入页面时直接使用缓存位图，避免临时请求带来的延迟与重复请求。
        IssueBadgeHelper.Start();

        // 加载已保存的设置
        LoadSettings();

        // 订阅设置变更事件，自动保存（LoadSettings 中已订阅，此处为双重保险）
        if (Settings != null)
        {
            Settings.PropertyChanged -= OnSettingsPropertyChanged;
            Settings.PropertyChanged += OnSettingsPropertyChanged;
        }

        if (DebugSettings != null)
        {
            DebugSettings.PropertyChanged -= OnDebugSettingsPropertyChanged;
            DebugSettings.PropertyChanged += OnDebugSettingsPropertyChanged;
        }

        // 汉服 Markdown 内容热更新：后台从 GitHub 最新 release 检查并下载，
        // 解压到插件目录的 Markdown 文件夹，不阻塞插件启动与 UI。
        // 【三开关】只有「实验性功能」、「管理启用的功能 → 汉服指南」与宿主的「调试选项」
        // （SettingsService.Settings.IsDebugOptionsEnabled）三者同时开启时才启动；
        // 宿主设置加载晚于插件 Initialize，因此交给 IHostedService 在 Host.StartAsync 阶段判定。
        if (Settings.EnableExperimentalFeatures && Settings.EnableHanfuGuide)
        {
            services.AddHostedService<Services.HanfuMarkdownUpdateHostedService>();
        }

        services.AddSingleton(Settings);

        services.AddSingleton<TimeBaseService>();
        services.AddSingleton<SharedRenderClockService>();
        services.AddSingleton<SemesterStartService>();
        services.AddSingleton<AttendanceCalendarService>();
        // DutyIsland 值日表公共接口适配层（可选依赖 lrs2187.duty）：只做读取/事件转发，未安装时静默降级。
        services.AddSingleton<Services.DutyIslandBridgeService>();
        services.AddHostedService(sp => sp.GetRequiredService<Services.DutyIslandBridgeService>());
        // 「仅计在校时长」倒计时的逐日课表窗口缓存（多组件共享一份，避免重复扫描课表）
        services.AddSingleton<InSchoolCountdownCalculator>();
        services.AddNotificationProvider<CountdownNotificationProvider>();
        services.AddHostedService<Shared.ServicesFetcherService>();
        // 【启动速度】悬浮窗相关服务前置注册：宿主 Host.StartAsync 顺序 await 各 IHostedService，
        //   注册越靠前越早启动（早期它们排在 StartupDelayService 之后，被那 1s 延迟连带推迟）。
        //   两者先后关系仍需保持：HostProcessService 必须先于 FloatingScheduleService
        //   （HostedService 按注册顺序启动 → 管道监听先就绪；逆序停止 → 子进程收尾最后执行）。
        services.AddSingleton<Services.FloatScheduleHostProcessService>();
        services.AddHostedService(sp => sp.GetRequiredService<Services.FloatScheduleHostProcessService>());
        // FloatingScheduleService 同样以"具体类型单例 + 工厂注册 IHostedService"的方式注册，
        //  以便启动兜底能从容器里取到同一个实例（见下方 KickFloatingScheduleStartFallback）。
        services.AddSingleton<Services.FloatingScheduleService>();
        services.AddHostedService(sp => sp.GetRequiredService<Services.FloatingScheduleService>());
        // 内置悬浮窗状态时，向 ClassIsland 宿主托盘菜单顶层插入「AdvancedTimeIsland」快捷入口
        //（独立悬浮窗有子进程自带托盘菜单，内置悬浮窗没有，靠该项提供层级/隐藏/复位/设置等快捷操作）。
        services.AddHostedService<Services.BuiltInFloatScheduleTrayMenuService>();
        // 宿主窗口防隐藏（"规避拦截"里的"保护宿主窗口"）：50ms 自检宿主 HWND，被外部隐藏/移屏时恢复。
        services.AddHostedService<Services.HostWindowGuardService>();
        KickFloatingScheduleStartFallback();
        services.AddHostedService<Services.AitComponentRevealService>();
        services.AddHostedService<StartupDelayService>();
        services.AddHostedService<Services.FontSizeSyncService>();
        services.AddHostedService<Services.SemesterStartService>();
        // 在校统计后台计算：设置页与组件读取缓存，避免进入页面时同步扫描整学期课表。
        services.AddHostedService<Services.AttendanceStatisticsBackgroundService>();

        RegisterButtonPointerCursorStyle();

        services.AddComponent<AdvancedDateControl, AdvancedDateSettingsControl>();
        services.AddComponent<CountdownControl, CountdownSettingsControl>();
        services.AddComponent<ForwardTimerControl, ForwardTimerSettingsControl>();
        services.AddComponent<PeriodicCountdownControl, PeriodicCountdownSettingsControl>();
        services.AddComponent<YearWeekControl, YearWeekSettingsControl>();
        services.AddComponent<SemesterWeekControl, SemesterWeekSettingsControl>();
        services.AddComponent<WeekParityControl, WeekParitySettingsControl>();
        services.AddComponent<AttendanceControl, AttendanceSettingsControl>();

        if (Settings.EnableLunarCalendar)
        {
            services.AddComponent<LunarCountdownControl, LunarCountdownSettingsControl>();
            services.AddComponent<LunarDateControl, LunarDateSettingsControl>();
        }

        if (Settings.EnableLocalSolarTime)
        {
            services.AddComponent<LocalSolarTimeControl, LocalSolarTimeSettingsControl>();
            services.AddComponent<SunriseSunsetControl, SunriseSunsetSettingsControl>();
        }

        if (Settings.EnableTimeZoneTime)
        {
            services.AddComponent<TimeZoneTimeControl, TimeZoneTimeSettingsControl>();
        }

        if (Settings.EnableXingZuo)
        {
            services.AddComponent<XingZuoControl, XingZuoSettingsControl>();
            services.AddComponent<NextXingZuoCountdownControl, NextXingZuoCountdownSettingsControl>();
        }

        if (Settings.EnableJieQi)
        {
            services.AddComponent<JieQiControl, JieQiSettingsControl>();
            services.AddComponent<NextJieQiCountdownControl, NextJieQiCountdownSettingsControl>();
        }

        if (Settings.EnableDayYiJi)
        {
            services.AddComponent<DayYiJiControl, DayYiJiSettingsControl>();
            services.AddComponent<TomorrowYiJiControl, TomorrowYiJiSettingsControl>();
        }

        if (Settings.EnableShengXiao)
        {
            services.AddComponent<ShengXiaoControl, ShengXiaoSettingsControl>();
        }

        if (Settings.EnableFestival)
        {
            services.AddComponent<FestivalControl, FestivalSettingsControl>();
            services.AddComponent<NextFestivalCountdownControl, NextFestivalCountdownSettingsControl>();
        }

        if (Settings.EnableExperimentalFeatures)
        {
            services.AddComponent<SevenSegmentClockControl, SevenSegmentClockSettingsControl>();
            services.AddComponent<FpsMonitorControl, FpsMonitorSettingsControl>();
        }

        services.AddSingleton<ExactTimeTrigger>();

        // ========== 现有条件：时间基准改为插件全局偏移后的时间 ==========

        // 注册规则：精确时间在范围
        services.AddRule<ExactTimeRangeRuleSettings, ExactTimeRangeRuleSettingsControl>(
            "advancedtimeisland.exact_time_range",
            "精确时间在范围",
            "\uE4C4",
            settings =>
            {
                if (settings is not ExactTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                if (!Helpers.UnixTimeHelper.TryParseExactTime(s.StartTime, out var startTime) ||
                    !Helpers.UnixTimeHelper.TryParseExactTime(s.EndTime, out var endTime))
                    return false;

                var currentTime = GetCurrentTime();
                return currentTime >= startTime && currentTime <= endTime;
            }
        );

        // 注册规则：每年时间范围 (MM-DD-hh-mm-ss)
        services.AddRule<YearlyTimeRangeRuleSettings, YearlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.yearly_time_range",
            "每年时间范围",
            "\uE304",
            settings =>
            {
                if (settings is not YearlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 5 || endParts.Length < 5)
                    return false;

                if (!int.TryParse(startParts[0], out int startMonth) ||
                    !int.TryParse(startParts[1], out int startDay) ||
                    !int.TryParse(startParts[2], out int startHour) ||
                    !int.TryParse(startParts[3], out int startMinute) ||
                    !int.TryParse(startParts[4], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endMonth) ||
                    !int.TryParse(endParts[1], out int endDay) ||
                    !int.TryParse(endParts[2], out int endHour) ||
                    !int.TryParse(endParts[3], out int endMinute) ||
                    !int.TryParse(endParts[4], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                if (!TryCreateYearlyRange(now.Year,
                        startMonth, startDay, startHour, startMinute, startSecond,
                        endMonth, endDay, endHour, endMinute, endSecond,
                        out var startTimeThisYear, out var endTimeThisYear))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisYear, endTimeThisYear) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisYear) >= 0)
                        endTimeThisYear = LunarHelper.SolarAddYears(endTimeThisYear, 1);
                    else
                        startTimeThisYear = LunarHelper.SolarAddYears(startTimeThisYear, -1);
                }

                return now >= startTimeThisYear && now <= endTimeThisYear;
            }
        );

        // 注册规则：每月时间范围 (DD-hh-mm-ss)
        services.AddRule<MonthlyTimeRangeRuleSettings, MonthlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.monthly_time_range",
            "每月时间范围",
            "\uE336",
            settings =>
            {
                if (settings is not MonthlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 4 || endParts.Length < 4)
                    return false;

                if (!int.TryParse(startParts[0], out int startDay) ||
                    !int.TryParse(startParts[1], out int startHour) ||
                    !int.TryParse(startParts[2], out int startMinute) ||
                    !int.TryParse(startParts[3], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endDay) ||
                    !int.TryParse(endParts[1], out int endHour) ||
                    !int.TryParse(endParts[2], out int endMinute) ||
                    !int.TryParse(endParts[3], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                if (!TryCreateMonthlyRange(now.Year, now.Month,
                        startDay, startHour, startMinute, startSecond,
                        endDay, endHour, endMinute, endSecond,
                        out var startTimeThisMonth, out var endTimeThisMonth))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisMonth, endTimeThisMonth) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisMonth) >= 0)
                        endTimeThisMonth = LunarHelper.SolarAddMonths(endTimeThisMonth, 1);
                    else
                        startTimeThisMonth = LunarHelper.SolarAddMonths(startTimeThisMonth, -1);
                }

                return now >= startTimeThisMonth && now <= endTimeThisMonth;
            }
        );

        // 注册规则：每天时间范围 (hh-mm-ss)
        services.AddRule<DailyTimeRangeRuleSettings, DailyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.daily_time_range",
            "每天时间范围",
            "\uE322",
            settings =>
            {
                if (settings is not DailyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                if (!TryCreateDate(now.Year, now.Month, now.Day, startHour, startMinute, startSecond, out var startTimeToday) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, endHour, endMinute, endSecond, out var endTimeToday))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeToday, endTimeToday) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeToday) >= 0)
                        endTimeToday = LunarHelper.SolarAddDays(endTimeToday, 1);
                    else
                        startTimeToday = LunarHelper.SolarAddDays(startTimeToday, -1);
                }

                return now >= startTimeToday && now <= endTimeToday;
            }
        );

        // 注册规则：每小时时间范围 (mm-ss)
        services.AddRule<HourlyTimeRangeRuleSettings, HourlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.hourly_time_range",
            "每小时时间范围",
            "\uE4C4",
            settings =>
            {
                if (settings is not HourlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 2 || endParts.Length < 2)
                    return false;

                if (!int.TryParse(startParts[0], out int startMinute) ||
                    !int.TryParse(startParts[1], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endMinute) ||
                    !int.TryParse(endParts[1], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, startMinute, startSecond, out var startTimeThisHour) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, endMinute, endSecond, out var endTimeThisHour))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisHour, endTimeThisHour) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisHour) >= 0)
                        endTimeThisHour = LunarHelper.SolarAddHours(endTimeThisHour, 1);
                    else
                        startTimeThisHour = LunarHelper.SolarAddHours(startTimeThisHour, -1);
                }

                return now >= startTimeThisHour && now <= endTimeThisHour;
            }
        );

        // 注册规则：每分钟时间范围 (ss)
        services.AddRule<MinutelyTimeRangeRuleSettings, MinutelyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.minutely_time_range",
            "每分钟时间范围",
            "\uF361",
            settings =>
            {
                if (settings is not MinutelyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartSecond) || string.IsNullOrWhiteSpace(s.EndSecond))
                    return false;

                if (!int.TryParse(s.StartSecond, out int startSecond) ||
                    !int.TryParse(s.EndSecond, out int endSecond))
                    return false;

                var now = GetCurrentTime();
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, startSecond, out var startTimeThisMinute) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, endSecond, out var endTimeThisMinute))
                {
                    return false;
                }

                if (startTimeThisMinute > endTimeThisMinute)
                {
                    if (now >= startTimeThisMinute)
                        endTimeThisMinute = endTimeThisMinute.AddMinutes(1);
                    else
                        startTimeThisMinute = startTimeThisMinute.AddMinutes(-1);
                }

                return now >= startTimeThisMinute && now <= endTimeThisMinute;
            }
        );

        // 注册规则：在指定时间范围内（周期 + 范围表达式，例如 "1,3-5,7~11"）
        services.AddRule<SpecifiedTimeRangeRuleSettings, SpecifiedTimeRangeRuleSettingsControl>(
            "advancedtimeisland.specified_time_range",
            "在指定时间范围内",
            "\uE33C",
            settings =>
            {
                if (settings is not SpecifiedTimeRangeRuleSettings s)
                    return false;

                return SpecifiedTimeRangeHelper.Matches(s.Expression, s.Period, GetCurrentTime());
            }
        );

        // ========== 地方时条件（6个，带经度设置）==========

        if (Settings.EnableLocalSolarTime)
        {
            // 1. 地方时精确时间在范围
            services.AddRule<LocalSolarExactTimeRuleSettings, LocalSolarExactTimeRuleSettingsControl>(
            "advancedtimeisland.local_solar_exact_time_range",
            "地方时精确时间在范围",
            "\uE4C4",
            settings =>
            {
                if (settings is not LocalSolarExactTimeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                if (!Helpers.UnixTimeHelper.TryParseExactTime(s.StartTime, out var startTime) ||
                    !Helpers.UnixTimeHelper.TryParseExactTime(s.EndTime, out var endTime))
                    return false;

                var currentTime = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                return currentTime >= startTime && currentTime <= endTime;
            }
        );

        // 2. 地方时每年时间范围
        services.AddRule<LocalSolarYearlyTimeRangeRuleSettings, LocalSolarYearlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_yearly_time_range",
            "地方时每年时间范围",
            "\uE304",
            settings =>
            {
                if (settings is not LocalSolarYearlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 5 || endParts.Length < 5)
                    return false;

                if (!int.TryParse(startParts[0], out int startMonth) ||
                    !int.TryParse(startParts[1], out int startDay) ||
                    !int.TryParse(startParts[2], out int startHour) ||
                    !int.TryParse(startParts[3], out int startMinute) ||
                    !int.TryParse(startParts[4], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endMonth) ||
                    !int.TryParse(endParts[1], out int endDay) ||
                    !int.TryParse(endParts[2], out int endHour) ||
                    !int.TryParse(endParts[3], out int endMinute) ||
                    !int.TryParse(endParts[4], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                if (!TryCreateYearlyRange(now.Year,
                        startMonth, startDay, startHour, startMinute, startSecond,
                        endMonth, endDay, endHour, endMinute, endSecond,
                        out var startTimeThisYear, out var endTimeThisYear))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisYear, endTimeThisYear) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisYear) >= 0)
                        endTimeThisYear = LunarHelper.SolarAddYears(endTimeThisYear, 1);
                    else
                        startTimeThisYear = LunarHelper.SolarAddYears(startTimeThisYear, -1);
                }

                return now >= startTimeThisYear && now <= endTimeThisYear;
            }
        );

        // 3. 地方时每月时间范围
        services.AddRule<LocalSolarMonthlyTimeRangeRuleSettings, LocalSolarMonthlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_monthly_time_range",
            "地方时每月时间范围",
            "\uE336",
            settings =>
            {
                if (settings is not LocalSolarMonthlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 4 || endParts.Length < 4)
                    return false;

                if (!int.TryParse(startParts[0], out int startDay) ||
                    !int.TryParse(startParts[1], out int startHour) ||
                    !int.TryParse(startParts[2], out int startMinute) ||
                    !int.TryParse(startParts[3], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endDay) ||
                    !int.TryParse(endParts[1], out int endHour) ||
                    !int.TryParse(endParts[2], out int endMinute) ||
                    !int.TryParse(endParts[3], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                if (!TryCreateMonthlyRange(now.Year, now.Month,
                        startDay, startHour, startMinute, startSecond,
                        endDay, endHour, endMinute, endSecond,
                        out var startTimeThisMonth, out var endTimeThisMonth))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisMonth, endTimeThisMonth) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisMonth) >= 0)
                        endTimeThisMonth = LunarHelper.SolarAddMonths(endTimeThisMonth, 1);
                    else
                        startTimeThisMonth = LunarHelper.SolarAddMonths(startTimeThisMonth, -1);
                }

                return now >= startTimeThisMonth && now <= endTimeThisMonth;
            }
        );

        // 4. 地方时每天时间范围
        services.AddRule<LocalSolarDailyTimeRangeRuleSettings, LocalSolarDailyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_daily_time_range",
            "地方时每天时间范围",
            "\uE322",
            settings =>
            {
                if (settings is not LocalSolarDailyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                if (!TryCreateDate(now.Year, now.Month, now.Day, startHour, startMinute, startSecond, out var startTimeToday) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, endHour, endMinute, endSecond, out var endTimeToday))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeToday, endTimeToday) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeToday) >= 0)
                        endTimeToday = LunarHelper.SolarAddDays(endTimeToday, 1);
                    else
                        startTimeToday = LunarHelper.SolarAddDays(startTimeToday, -1);
                }

                return now >= startTimeToday && now <= endTimeToday;
            }
        );

        // 5. 地方时每小时时间范围
        services.AddRule<LocalSolarHourlyTimeRangeRuleSettings, LocalSolarHourlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_hourly_time_range",
            "地方时每小时时间范围",
            "\uE4C4",
            settings =>
            {
                if (settings is not LocalSolarHourlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 2 || endParts.Length < 2)
                    return false;

                if (!int.TryParse(startParts[0], out int startMinute) ||
                    !int.TryParse(startParts[1], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endMinute) ||
                    !int.TryParse(endParts[1], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, startMinute, startSecond, out var startTimeThisHour) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, endMinute, endSecond, out var endTimeThisHour))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisHour, endTimeThisHour) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisHour) >= 0)
                        endTimeThisHour = LunarHelper.SolarAddHours(endTimeThisHour, 1);
                    else
                        startTimeThisHour = LunarHelper.SolarAddHours(startTimeThisHour, -1);
                }

                return now >= startTimeThisHour && now <= endTimeThisHour;
            }
        );

        // 6. 地方时每分钟时间范围
        services.AddRule<LocalSolarMinutelyTimeRangeRuleSettings, LocalSolarMinutelyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_minutely_time_range",
            "地方时每分钟时间范围",
            "\uF361",
            settings =>
            {
                if (settings is not LocalSolarMinutelyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartSecond) || string.IsNullOrWhiteSpace(s.EndSecond))
                    return false;

                if (!int.TryParse(s.StartSecond, out int startSecond) ||
                    !int.TryParse(s.EndSecond, out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, startSecond, out var startTimeThisMinute) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, endSecond, out var endTimeThisMinute))
                {
                    return false;
                }

                if (startTimeThisMinute > endTimeThisMinute)
                {
                    if (now >= startTimeThisMinute)
                        endTimeThisMinute = endTimeThisMinute.AddMinutes(1);
                    else
                        startTimeThisMinute = startTimeThisMinute.AddMinutes(-1);
                }

                return now >= startTimeThisMinute && now <= endTimeThisMinute;
            }
        );

        // 7. 地方时每周时间范围
        services.AddRule<LocalSolarWeeklyTimeRangeRuleSettings, LocalSolarWeeklyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_weekly_time_range",
            "地方时每周时间范围",
            "\uE362",
            settings =>
            {
                if (settings is not LocalSolarWeeklyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                return WeekNumberHelper.IsInWeeklyRange(
                    now,
                    s.StartDayOfWeek, startHour, startMinute, startSecond,
                    s.EndDayOfWeek, endHour, endMinute, endSecond);
            }
        );
        }

        // ========== 区时条件（5个，带时区设置）==========

        if (Settings.EnableTimeZoneTime)
        {
            // 7. 区时精确时间在范围
        services.AddRule<TimeZoneExactTimeRuleSettings, TimeZoneExactTimeRuleSettingsControl>(
            "advancedtimeisland.time_zone_exact_time_range",
            "区时精确时间在范围",
            "\uE4C4",
            settings =>
            {
                if (settings is not TimeZoneExactTimeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                if (!Helpers.UnixTimeHelper.TryParseExactTime(s.StartTime, out var startTime) ||
                    !Helpers.UnixTimeHelper.TryParseExactTime(s.EndTime, out var endTime))
                    return false;

                var currentTime = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId);
                return currentTime >= startTime && currentTime <= endTime;
            }
        );

        // 8. 区时每年时间范围
        services.AddRule<TimeZoneYearlyTimeRangeRuleSettings, TimeZoneYearlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.time_zone_yearly_time_range",
            "区时每年时间范围",
            "\uE304",
            settings =>
            {
                if (settings is not TimeZoneYearlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 5 || endParts.Length < 5)
                    return false;

                if (!int.TryParse(startParts[0], out int startMonth) ||
                    !int.TryParse(startParts[1], out int startDay) ||
                    !int.TryParse(startParts[2], out int startHour) ||
                    !int.TryParse(startParts[3], out int startMinute) ||
                    !int.TryParse(startParts[4], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endMonth) ||
                    !int.TryParse(endParts[1], out int endDay) ||
                    !int.TryParse(endParts[2], out int endHour) ||
                    !int.TryParse(endParts[3], out int endMinute) ||
                    !int.TryParse(endParts[4], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId);
                if (!TryCreateYearlyRange(now.Year,
                        startMonth, startDay, startHour, startMinute, startSecond,
                        endMonth, endDay, endHour, endMinute, endSecond,
                        out var startTimeThisYear, out var endTimeThisYear))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisYear, endTimeThisYear) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisYear) >= 0)
                        endTimeThisYear = LunarHelper.SolarAddYears(endTimeThisYear, 1);
                    else
                        startTimeThisYear = LunarHelper.SolarAddYears(startTimeThisYear, -1);
                }

                return now >= startTimeThisYear && now <= endTimeThisYear;
            }
        );

        // 9. 区时每月时间范围
        services.AddRule<TimeZoneMonthlyTimeRangeRuleSettings, TimeZoneMonthlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.time_zone_monthly_time_range",
            "区时每月时间范围",
            "\uE336",
            settings =>
            {
                if (settings is not TimeZoneMonthlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 4 || endParts.Length < 4)
                    return false;

                if (!int.TryParse(startParts[0], out int startDay) ||
                    !int.TryParse(startParts[1], out int startHour) ||
                    !int.TryParse(startParts[2], out int startMinute) ||
                    !int.TryParse(startParts[3], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endDay) ||
                    !int.TryParse(endParts[1], out int endHour) ||
                    !int.TryParse(endParts[2], out int endMinute) ||
                    !int.TryParse(endParts[3], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId);
                if (!TryCreateMonthlyRange(now.Year, now.Month,
                        startDay, startHour, startMinute, startSecond,
                        endDay, endHour, endMinute, endSecond,
                        out var startTimeThisMonth, out var endTimeThisMonth))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisMonth, endTimeThisMonth) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisMonth) >= 0)
                        endTimeThisMonth = LunarHelper.SolarAddMonths(endTimeThisMonth, 1);
                    else
                        startTimeThisMonth = LunarHelper.SolarAddMonths(startTimeThisMonth, -1);
                }

                return now >= startTimeThisMonth && now <= endTimeThisMonth;
            }
        );

        // 10. 区时每天时间范围
        services.AddRule<TimeZoneDailyTimeRangeRuleSettings, TimeZoneDailyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.time_zone_daily_time_range",
            "区时每天时间范围",
            "\uE322",
            settings =>
            {
                if (settings is not TimeZoneDailyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId);
                if (!TryCreateDate(now.Year, now.Month, now.Day, startHour, startMinute, startSecond, out var startTimeToday) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, endHour, endMinute, endSecond, out var endTimeToday))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeToday, endTimeToday) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeToday) >= 0)
                        endTimeToday = LunarHelper.SolarAddDays(endTimeToday, 1);
                    else
                        startTimeToday = LunarHelper.SolarAddDays(startTimeToday, -1);
                }

                return now >= startTimeToday && now <= endTimeToday;
            }
        );

        // 11. 区时每小时时间范围
        services.AddRule<TimeZoneHourlyTimeRangeRuleSettings, TimeZoneHourlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.time_zone_hourly_time_range",
            "区时每小时时间范围",
            "\uE4C4",
            settings =>
            {
                if (settings is not TimeZoneHourlyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 2 || endParts.Length < 2)
                    return false;

                if (!int.TryParse(startParts[0], out int startMinute) ||
                    !int.TryParse(startParts[1], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endMinute) ||
                    !int.TryParse(endParts[1], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId);
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, startMinute, startSecond, out var startTimeThisHour) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, endMinute, endSecond, out var endTimeThisHour))
                {
                    return false;
                }

                if (LunarHelper.Compare(startTimeThisHour, endTimeThisHour) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisHour) >= 0)
                        endTimeThisHour = LunarHelper.SolarAddHours(endTimeThisHour, 1);
                    else
                        startTimeThisHour = LunarHelper.SolarAddHours(startTimeThisHour, -1);
                }

                return now >= startTimeThisHour && now <= endTimeThisHour;
            }
        );

        // 12. 区时每周时间范围
        services.AddRule<TimeZoneWeeklyTimeRangeRuleSettings, TimeZoneWeeklyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.time_zone_weekly_time_range",
            "区时每周时间范围",
            "\uE362",
            settings =>
            {
                if (settings is not TimeZoneWeeklyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId);
                return WeekNumberHelper.IsInWeeklyRange(
                    now,
                    s.StartDayOfWeek, startHour, startMinute, startSecond,
                    s.EndDayOfWeek, endHour, endMinute, endSecond);
            }
        );
        }

        // ========== 每周规则 ==========

        // 注册规则：每周时间范围
        services.AddRule<WeeklyTimeRangeRuleSettings, WeeklyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.weekly_time_range",
            "每周时间范围",
            "\uE362",
            settings =>
            {
                if (settings is not WeeklyTimeRangeRuleSettings s)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                return WeekNumberHelper.IsInWeeklyRange(
                    now,
                    s.StartDayOfWeek, startHour, startMinute, startSecond,
                    s.EndDayOfWeek, endHour, endMinute, endSecond);
            }
        );

        // ========== 新增农历时间范围规则（4个）==========

        if (Settings.EnableLunarCalendar)
        {
            // 注册规则：农历精确时间范围
            services.AddRule<LunarExactTimeRangeRuleSettings, LunarExactTimeRangeRuleSettingsControl>(
            "advancedtimeisland.lunar_exact_time_in_range",
            "农历精确时间范围",
            "\uE354",
            settings =>
            {
                if (settings is not LunarExactTimeRangeRuleSettings s)
                    return false;

                if (s.StartLunarYear < 1901 || s.StartLunarYear > 2101 ||
                    s.EndLunarYear < 1901 || s.EndLunarYear > 2101)
                    return false;

                if (s.StartLunarMonth < 1 || s.StartLunarMonth > 12 ||
                    s.EndLunarMonth < 1 || s.EndLunarMonth > 12 ||
                    s.StartLunarDay < 1 || s.StartLunarDay > 30 ||
                    s.EndLunarDay < 1 || s.EndLunarDay > 30)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTargetTime) || string.IsNullOrWhiteSpace(s.EndTargetTime))
                    return false;

                var startParts = s.StartTargetTime.Split('-');
                var endParts = s.EndTargetTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                try
                {
                    var startTime = LunarCalendarHelper.LunarToSolar(
                        s.StartLunarYear, s.StartLunarMonth, s.StartIsLeapMonth, s.StartLunarDay,
                        startHour, startMinute, startSecond);
                    var endTime = LunarCalendarHelper.LunarToSolar(
                        s.EndLunarYear, s.EndLunarMonth, s.EndIsLeapMonth, s.EndLunarDay,
                        endHour, endMinute, endSecond);

                    if (startTime == null || endTime == null)
                        return false;

                    return now >= startTime.Value && now <= endTime.Value;
                }
                catch
                {
                    return false;
                }
            }
        );

        // 注册规则：农历每年时间范围
        services.AddRule<LunarYearlyTimeRangeRuleSettings, LunarYearlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.lunar_yearly_time_in_range",
            "农历每年时间范围",
            "\uE354",
            settings =>
            {
                if (settings is not LunarYearlyTimeRangeRuleSettings s)
                    return false;

                if (s.StartMonth < 1 || s.StartMonth > 12 ||
                    s.EndMonth < 1 || s.EndMonth > 12 ||
                    s.StartDay < 1 || s.StartDay > 30 ||
                    s.EndDay < 1 || s.EndDay > 30)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                try
                {
                    var lunarYear = LunarCalendarHelper.GetLunarYear(now);

                    var startTimeThisYear = LunarCalendarHelper.LunarToSolar(
                        lunarYear, s.StartMonth, s.StartIsLeapMonth, s.StartDay,
                        startHour, startMinute, startSecond);
                    var endTimeThisYear = LunarCalendarHelper.LunarToSolar(
                        lunarYear, s.EndMonth, s.EndIsLeapMonth, s.EndDay,
                        endHour, endMinute, endSecond);

                    if (startTimeThisYear == null || endTimeThisYear == null)
                        return false;

                    if (startTimeThisYear > endTimeThisYear)
                    {
                        if (now >= startTimeThisYear)
                        {
                            var endTimeNextYear = LunarCalendarHelper.LunarToSolar(
                                lunarYear + 1, s.EndMonth, s.EndIsLeapMonth, s.EndDay,
                                endHour, endMinute, endSecond);
                            if (endTimeNextYear == null)
                                return false;
                            endTimeThisYear = endTimeNextYear;
                        }
                        else
                        {
                            var startTimeLastYear = LunarCalendarHelper.LunarToSolar(
                                lunarYear - 1, s.StartMonth, s.StartIsLeapMonth, s.StartDay,
                                startHour, startMinute, startSecond);
                            if (startTimeLastYear == null)
                                return false;
                            startTimeThisYear = startTimeLastYear;
                        }
                    }

                    return now >= startTimeThisYear.Value && now <= endTimeThisYear.Value;
                }
                catch
                {
                    return false;
                }
            }
        );

        // 注册规则：农历每月时间范围
        services.AddRule<LunarMonthlyTimeRangeRuleSettings, LunarMonthlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.lunar_monthly_time_in_range",
            "农历每月时间范围",
            "\uE354",
            settings =>
            {
                if (settings is not LunarMonthlyTimeRangeRuleSettings s)
                    return false;

                if (s.StartDay < 1 || s.StartDay > 30 ||
                    s.EndDay < 1 || s.EndDay > 30)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-');
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3)
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                try
                {
                    var lunarYear = LunarCalendarHelper.GetLunarYear(now);
                    var lunarMonth = LunarCalendarHelper.GetLunarMonth(now);
                    var isLeapMonth = LunarCalendarHelper.IsLeapMonth(now);
                    var daysInMonth = LunarCalendarHelper.GetDaysInLunarMonth(lunarYear, lunarMonth);

                    var startDay = Math.Min(s.StartDay, daysInMonth);
                    var endDay = Math.Min(s.EndDay, daysInMonth);

                    var startTimeThisMonth = LunarCalendarHelper.LunarToSolar(
                        lunarYear, lunarMonth, isLeapMonth, startDay,
                        startHour, startMinute, startSecond);
                    var endTimeThisMonth = LunarCalendarHelper.LunarToSolar(
                        lunarYear, lunarMonth, isLeapMonth, endDay,
                        endHour, endMinute, endSecond);

                    if (startTimeThisMonth == null || endTimeThisMonth == null)
                        return false;

                    if (startTimeThisMonth > endTimeThisMonth)
                    {
                        if (now >= startTimeThisMonth)
                        {
                            int nextMonth = lunarMonth + 1;
                            int nextYear = lunarYear;
                            bool nextIsLeap = false;
                            if (nextMonth > 12)
                            {
                                nextMonth = 1;
                                nextYear++;
                            }

                            var nextEndDay = Math.Min(s.EndDay, LunarCalendarHelper.GetDaysInLunarMonth(nextYear, nextMonth));
                            var endTimeNextMonth = LunarCalendarHelper.LunarToSolar(
                                nextYear, nextMonth, nextIsLeap, nextEndDay,
                                endHour, endMinute, endSecond);
                            if (endTimeNextMonth == null)
                                return false;
                            endTimeThisMonth = endTimeNextMonth;
                        }
                        else
                        {
                            int prevMonth = lunarMonth - 1;
                            int prevYear = lunarYear;
                            bool prevIsLeap = false;
                            if (prevMonth < 1)
                            {
                                prevMonth = 12;
                                prevYear--;
                            }

                            var prevStartDay = Math.Min(s.StartDay, LunarCalendarHelper.GetDaysInLunarMonth(prevYear, prevMonth));
                            var startTimeLastMonth = LunarCalendarHelper.LunarToSolar(
                                prevYear, prevMonth, prevIsLeap, prevStartDay,
                                startHour, startMinute, startSecond);
                            if (startTimeLastMonth == null)
                                return false;
                            startTimeThisMonth = startTimeLastMonth;
                        }
                    }

                    return now >= startTimeThisMonth.Value && now <= endTimeThisMonth.Value;
                }
                catch
                {
                    return false;
                }
            }
        );
        }

        // 注册规则：绝对时间戳范围
        services.AddRule<UnixTimestampRangeRuleSettings, UnixTimestampRangeRuleSettingsControl>(
            "advancedtimeisland.unix_timestamp_range",
            "绝对时间范围",
            "\uE990",
            settings =>
            {
                if (settings is not UnixTimestampRangeRuleSettings s)
                    return false;

                var now = GetCurrentTime();
                var currentTimestamp = UnixTimeHelper.ToUnixTimestampDouble(now);

                return currentTimestamp >= s.StartTimestamp && currentTimestamp <= s.EndTimestamp;
            }
        );

        // ========== 触发器注册 ==========

        services.AddTrigger<ExactTimeTrigger, ExactTimeTriggerSettingsControl>();
        services.AddTrigger<YearlyTimeTrigger, YearlyTimeTriggerSettingsControl>();
        services.AddTrigger<MonthlyTimeTrigger, MonthlyTimeTriggerSettingsControl>();
        services.AddTrigger<WeeklyTimeTrigger, WeeklyTimeTriggerSettingsControl>();
        services.AddTrigger<DailyTimeTrigger, DailyTimeTriggerSettingsControl>();
        services.AddTrigger<HourlyTimeTrigger, HourlyTimeTriggerSettingsControl>();
        services.AddTrigger<MinutelyTimeTrigger, MinutelyTimeTriggerSettingsControl>();
        services.AddTrigger<UnixTimestampTrigger, UnixTimestampTriggerSettingsControl>();
        services.AddTrigger<SunriseTimeTrigger, SunEventTriggerSettingsControl>();
        services.AddTrigger<SunsetTimeTrigger, SunEventTriggerSettingsControl>();

        if (Settings.EnableLunarCalendar)
        {
            services.AddTrigger<LunarExactTimeTrigger, LunarExactTimeTriggerSettingsControl>();
            services.AddTrigger<LunarYearlyTimeTrigger, LunarYearlyTimeTriggerSettingsControl>();
            services.AddTrigger<LunarMonthlyTimeTrigger, LunarMonthlyTimeTriggerSettingsControl>();
            services.AddTrigger<LunarLastDayTimeTrigger, LunarLastDayTimeTriggerSettingsControl>();
        }

        if (Settings.EnableLocalSolarTime)
        {
            services.AddTrigger<LocalSolarExactTimeTrigger, LocalSolarExactTimeTriggerSettingsControl>();
            services.AddTrigger<LocalSolarMonthlyTimeTrigger, LocalSolarMonthlyTimeTriggerSettingsControl>();
            services.AddTrigger<LocalSolarWeeklyTimeTrigger, LocalSolarWeeklyTimeTriggerSettingsControl>();
            services.AddTrigger<LocalSolarDailyTimeTrigger, LocalSolarDailyTimeTriggerSettingsControl>();
            services.AddTrigger<LocalSolarHourlyTimeTrigger, LocalSolarHourlyTimeTriggerSettingsControl>();
            services.AddTrigger<LocalSolarMinutelyTimeTrigger, LocalSolarMinutelyTimeTriggerSettingsControl>();
        }

        if (Settings.EnableTimeZoneTime)
        {
            services.AddTrigger<TimeZoneExactTimeTrigger, TimeZoneExactTimeTriggerSettingsControl>();
            services.AddTrigger<TimeZoneYearlyTimeTrigger, TimeZoneYearlyTimeTriggerSettingsControl>();
            services.AddTrigger<TimeZoneMonthlyTimeTrigger, TimeZoneMonthlyTimeTriggerSettingsControl>();
            services.AddTrigger<TimeZoneWeeklyTimeTrigger, TimeZoneWeeklyTimeTriggerSettingsControl>();
            services.AddTrigger<TimeZoneDailyTimeTrigger, TimeZoneDailyTimeTriggerSettingsControl>();
            services.AddTrigger<TimeZoneHourlyTimeTrigger, TimeZoneHourlyTimeTriggerSettingsControl>();
        }

        // ========== 时间范围间隔触发触发器（已转正，始终注册） ==========
        // 基础时间范围间隔触发
        services.AddTrigger<ExactTimeIntervalTrigger, ExactTimeIntervalTriggerSettingsControl>();
        services.AddTrigger<YearlyTimeIntervalTrigger, YearlyTimeIntervalTriggerSettingsControl>();
        services.AddTrigger<MonthlyTimeIntervalTrigger, MonthlyTimeIntervalTriggerSettingsControl>();
        services.AddTrigger<DailyTimeIntervalTrigger, DailyTimeIntervalTriggerSettingsControl>();
        services.AddTrigger<HourlyTimeIntervalTrigger, HourlyTimeIntervalTriggerSettingsControl>();
        services.AddTrigger<MinutelyTimeIntervalTrigger, MinutelyTimeIntervalTriggerSettingsControl>();
        services.AddTrigger<UnixTimestampIntervalTrigger, UnixTimestampIntervalTriggerSettingsControl>();

        // 地方时时间范围间隔触发
        if (Settings.EnableLocalSolarTime)
        {
            services.AddTrigger<LocalSolarExactTimeIntervalTrigger, LocalSolarExactTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<LocalSolarYearlyTimeIntervalTrigger, LocalSolarYearlyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<LocalSolarMonthlyTimeIntervalTrigger, LocalSolarMonthlyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<LocalSolarDailyTimeIntervalTrigger, LocalSolarDailyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<LocalSolarHourlyTimeIntervalTrigger, LocalSolarHourlyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<LocalSolarMinutelyTimeIntervalTrigger, LocalSolarMinutelyTimeIntervalTriggerSettingsControl>();
        }

        // 区时时间范围间隔触发
        if (Settings.EnableTimeZoneTime)
        {
            services.AddTrigger<TimeZoneExactTimeIntervalTrigger, TimeZoneExactTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<TimeZoneYearlyTimeIntervalTrigger, TimeZoneYearlyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<TimeZoneMonthlyTimeIntervalTrigger, TimeZoneMonthlyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<TimeZoneDailyTimeIntervalTrigger, TimeZoneDailyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<TimeZoneHourlyTimeIntervalTrigger, TimeZoneHourlyTimeIntervalTriggerSettingsControl>();
        }

        // 农历时间范围间隔触发
        if (Settings.EnableLunarCalendar)
        {
            services.AddTrigger<LunarExactTimeIntervalTrigger, LunarExactTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<LunarYearlyTimeIntervalTrigger, LunarYearlyTimeIntervalTriggerSettingsControl>();
            services.AddTrigger<LunarMonthlyTimeIntervalTrigger, LunarMonthlyTimeIntervalTriggerSettingsControl>();
        }

        services.AddSettingsPage<Views.Settings.AboutPage>();
        // 注册 AdvancedTimeIsland 导航分组，使"主设置"与"时间表悬浮窗"等页折叠在同一父节点下（仿 SystemTools）。
        // net8 兼容版 SDK 需 ≥ 2.0.1.1（该版本起 ClassIsland.Core 提供 AddSettingsPageGroup/GroupAttribute）。
        services.AddSettingsPageGroup("advancedtimeisland.main", "\uE06F", "AdvancedTimeIsland");
        services.AddSettingsPage<Views.Settings.FloatingScheduleSettingsPage>();
        // 【管理启用的功能】「小工具」页（时间格式转换 / 时间计算器 / 注释），默认关闭。
        //   是否注册在插件加载时决定，修改开关后需重启 ClassIsland 才能生效。
        if (Settings.EnableUtilities)
        {
            services.AddSettingsPage<Views.Settings.UtilitiesPage>();
        }
        services.AddSettingsPage<Views.Settings.AttendanceCalendarPage>();
        services.AddSettingsPage<Views.Settings.DebugPage>();
        // 幽灵页面：不出现在导航列表（hideDefault），用于取代那些已被删除的页面。
        services.AddSettingsPage<Views.Settings.GhostPage>();
        // 已删除的「女装」页面：保留原页面 ID 占位，导航到该页时显示 Ghost Page。
        services.AddSettingsPage<Views.Settings.WomenswearPage>();
        // 已删除的「女装使用须知」页面：同样占位为 Ghost Page。
        services.AddSettingsPage<Views.Settings.WomenswearNoticePage>();
        services.AddSettingsPage<Views.Settings.HanfuPageTemplate>();
        services.AddSettingsPage<Views.Settings.UsingPointerPage>();
        services.AddSettingsPage<Views.Settings.IssueFeedbackPage>();
        // 已删除的「帧率折线图」/「帧率折线图分析」页面：保留原页面 ID 占位，导航到该页时显示 Ghost Page。
        //   仍需先开启「实验性功能」，并由「帧率折线」开关控制是否注册（默认关闭）。
        if (Settings.EnableExperimentalFeatures && Settings.EnableFpsChart)
        {
            services.AddSettingsPage<Views.Settings.FpsChartPage>();
            services.AddSettingsPage<Views.Settings.FpsChartAnalysisPage>();
        }

        // 【管理启用的功能】汉服页面与「汉服指南」标签页：需先开启「实验性功能」，并由「汉服指南」开关控制
        //   （默认开启）。关闭后这些页面不再注册（HanfuPageTemplate 模板不在此块内，始终注册），
        //   同时不再下载汉服 Markdown（见上方 HanfuMarkdownUpdater.Start 的调用条件）。
        if (Settings.EnableExperimentalFeatures && Settings.EnableHanfuGuide)
        {
            services.AddSettingsPage<Views.Settings.HanfuPage>();
            services.AddSettingsPage<Views.Settings.MamianQunCeZhePage>();
            services.AddSettingsPage<Views.Settings.MamianQunBaiZhePage>();
            services.AddSettingsPage<Views.Settings.BeiZiPage>();
            services.AddSettingsPage<Views.Settings.QiXiongPage>();
            services.AddSettingsPage<Views.Settings.QiXiongTopPage>();
            services.AddSettingsPage<Views.Settings.QiXiongJiaoYuQunPage>();
            services.AddSettingsPage<Views.Settings.RuQunPage>();
            services.AddSettingsPage<Views.Settings.ZhuYaoMingStylePage>();
            services.AddSettingsPage<Views.Settings.TieliMingStylePage>();
            services.AddSettingsPage<Views.Settings.TieliMingStyleMalePage>();
            services.AddSettingsPage<Views.Settings.BaiDieQunPage>();
            services.AddSettingsPage<Views.Settings.BaiDieQunMalePage>();
            services.AddSettingsPage<Views.Settings.DuanShanAoShuLingPage>();
            services.AddSettingsPage<Views.Settings.DuanShanAoJiaoLingPage>();
            services.AddSettingsPage<Views.Settings.ChangShanAoShuLingPage>();
            services.AddSettingsPage<Views.Settings.ChangShanAoJiaoLingPage>();
            services.AddSettingsPage<Views.Settings.HanfuPointNorthPage>();
            services.AddSettingsPage<Views.Settings.NanNvTongYongHanFuZhiBei>();
            services.AddSettingsPage<Views.Settings.MaMianQunMale>();
            services.AddSettingsPage<Views.Settings.ManZheQunMalePage>();
            services.AddSettingsPage<Views.Settings.SongMoPage>();
            services.AddSettingsPage<Views.Settings.JiaHao>();
            services.AddSettingsPage<Views.Settings.HanfuXuanGouZhiNanPage>();
            services.AddSettingsPage<Views.Settings.HanfuIssuesPage>();

            services.AddSettingsPage<Views.Settings.AoShanJiaolingSongzhiPage>();
            services.AddSettingsPage<Views.Settings.AoShanJiaolingTangzhiPage>();
            services.AddSettingsPage<Views.Settings.AoShanYuanlingSongzhiPage>();
            services.AddSettingsPage<Views.Settings.AoShanYuanlingTangzhiPage>();
            services.AddSettingsPage<Views.Settings.AoShanZhilingSongzhiPage>();
            services.AddSettingsPage<Views.Settings.BaidiequnJinweiheSongzhiPage>();
            services.AddSettingsPage<Views.Settings.BaidiequnTuohoukuanSongzhiPage>();
            services.AddSettingsPage<Views.Settings.BanbiTangzhiPage>();
            services.AddSettingsPage<Views.Settings.BanxiuJinzhiPage>();
            services.AddSettingsPage<Views.Settings.BanxiuqunruBixiJinzhiPage>();
            services.AddSettingsPage<Views.Settings.BanxiuqunruDonghanshiJinzhiPage>();
            services.AddSettingsPage<Views.Settings.BaofuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.BeixinBeisongshiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.BeixinNansongshiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.BeixinSongzhiPage>();
            services.AddSettingsPage<Views.Settings.BeiziTangzhiPage>();
            services.AddSettingsPage<Views.Settings.BijiaBeixinMingstyleMalePage>();
            services.AddSettingsPage<Views.Settings.BijiaBeixinMingstylePage>();
            services.AddSettingsPage<Views.Settings.BuziBufuMingstylePage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanBeisongshiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanJiaolingSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanJiaolingTangzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanNansongshiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanYuanlingSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanYuanlingTangzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanZhilingSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangaoShanZhilingTangzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangbeiziMingstylePage>();
            services.AddSettingsPage<Views.Settings.ChangbeiziSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangruDanyiXianqinzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangruFuyiXianqinzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangruJiayiXianqinzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangruQujushiHanzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangruZhijushiHanzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangshanAoFanglingMingstylePage>();
            services.AddSettingsPage<Views.Settings.ChangshanAoYuanlingMingstylePage>();
            services.AddSettingsPage<Views.Settings.ChangshanAoZhilingMingstylePage>();
            services.AddSettingsPage<Views.Settings.ChangxiuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangyiMingstyleMalePage>();
            services.AddSettingsPage<Views.Settings.ChangyiMingstylePage>();
            services.AddSettingsPage<Views.Settings.ChangyiSongzhiMalePage>();
            services.AddSettingsPage<Views.Settings.ChangyiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ChangxiDaxiJinzhiPage>();
            services.AddSettingsPage<Views.Settings.ChaofuFutouMingstylePage>();
            services.AddSettingsPage<Views.Settings.ChaofuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.ChenpaoChenbeiziSongzhiPage>();
            services.AddSettingsPage<Views.Settings.DahuMingstylePage>();
            services.AddSettingsPage<Views.Settings.DangSongkuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.DanyiBixiJinzhiPage>();
            services.AddSettingsPage<Views.Settings.DanyiHanzhiPage>();
            services.AddSettingsPage<Views.Settings.DaofuMingstylePage>();
            services.AddSettingsPage<Views.Settings.DaofuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.DaopaoMingstylePage>();
            services.AddSettingsPage<Views.Settings.DaxiulianshangTangzhiPage>();
            services.AddSettingsPage<Views.Settings.DaxiuqunruTangzhiPage>();
            services.AddSettingsPage<Views.Settings.DaxiushanXiapeiMingstylePage>();
            services.AddSettingsPage<Views.Settings.DaxiuyiHengpeiXiapeiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.DiguanMingstylePage>();
            services.AddSettingsPage<Views.Settings.DiyiMingstylePage>();
            services.AddSettingsPage<Views.Settings.DuanaoShanBeisongshiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.DuanaoShanJiaolingSongzhiPage>();
            services.AddSettingsPage<Views.Settings.DuanaoShanNansongshiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.DuanshanAoFanglingMingstylePage>();
            services.AddSettingsPage<Views.Settings.DuanshanAoYuanlingMingstylePage>();
            services.AddSettingsPage<Views.Settings.DuanshanAoZhilingMingstylePage>();
            services.AddSettingsPage<Views.Settings.FuyiHanzhiPage>();
            services.AddSettingsPage<Views.Settings.GongfuLiangguanMingstylePage>();
            services.AddSettingsPage<Views.Settings.GongfuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.GongfuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.GunmianSongzhiPage>();
            services.AddSettingsPage<Views.Settings.GunmianTangzhiPage>();
            services.AddSettingsPage<Views.Settings.HanshanAoziJiaolingTangzhiPage>();
            services.AddSettingsPage<Views.Settings.HanshanAoziYuanlingTangzhiPage>();
            services.AddSettingsPage<Views.Settings.HexiuMoxiuMingstylePage>();
            services.AddSettingsPage<Views.Settings.HexiuMoxiuSongzhiMalePage>();
            services.AddSettingsPage<Views.Settings.HexiuMoxiuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.HuangshengmoxiongSongzhiPage>();
            services.AddSettingsPage<Views.Settings.HuiyiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.HuiyiTangzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunDuanqunYaoqunTangzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunHanzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunLongqunTangzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunPandaishiTangzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunQunchenqunTangzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunShoushengkuanTangzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunSongzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunWuyuanqunJinzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunXianqinzhiPage>();
            services.AddSettingsPage<Views.Settings.JiaoyuqunYouyuanqunJinzhiPage>();
            services.AddSettingsPage<Views.Settings.JiayiHanzhiPage>();
            services.AddSettingsPage<Views.Settings.JifuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.JifuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.KuKaidangkuSongzhiMalePage>();
            services.AddSettingsPage<Views.Settings.KuKaidangkuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.KuMingstyleMalePage>();
            services.AddSettingsPage<Views.Settings.KuMingstylePage>();
            services.AddSettingsPage<Views.Settings.KunHedangkuSongzhiMalePage>();
            services.AddSettingsPage<Views.Settings.KunHedangkuSongzhiPage>();
            services.AddSettingsPage<Views.Settings.KunKuJinzhiPage>();
            services.AddSettingsPage<Views.Settings.KunKuTangzhiMalePage>();
            services.AddSettingsPage<Views.Settings.KunKuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.KunKuXianqinzhiPage>();
            services.AddSettingsPage<Views.Settings.LanpaoLanshanTangzhiPage>();
            services.AddSettingsPage<Views.Settings.LanshanLanpaoMingstylePage>();
            services.AddSettingsPage<Views.Settings.LanshanSongzhiPage>();
            services.AddSettingsPage<Views.Settings.LiangdangJinzhiPage>();
            services.AddSettingsPage<Views.Settings.LiangpianqunSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ManzhequnPage>();
            services.AddSettingsPage<Views.Settings.MianfuMingstylePage>();
            services.AddSettingsPage<Views.Settings.MoruMofuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.MujiMuxieJinzhiPage>();
            services.AddSettingsPage<Views.Settings.PeiziJiapeiziPiboTangzhiPage>();
            services.AddSettingsPage<Views.Settings.PeiziJinzhiPage>();
            services.AddSettingsPage<Views.Settings.PiAoMingstylePage>();
            services.AddSettingsPage<Views.Settings.PiaoPishanTangzhiPage>();
            services.AddSettingsPage<Views.Settings.PifengMingstyleMalePage>();
            services.AddSettingsPage<Views.Settings.PifengMingstylePage>();
            services.AddSettingsPage<Views.Settings.PipaoPishanTangzhiPage>();
            services.AddSettingsPage<Views.Settings.QunxiKuxiJinzhiPage>();
            services.AddSettingsPage<Views.Settings.RuJinzhiPage>();
            services.AddSettingsPage<Views.Settings.SanchanSanchuanSongzhiPage>();
            services.AddSettingsPage<Views.Settings.SanjianqunDuojianqunTangzhiPage>();
            services.AddSettingsPage<Views.Settings.SanjianqunSongzhiPage>();
            services.AddSettingsPage<Views.Settings.ShanAoJiaolingMingstylePage>();
            services.AddSettingsPage<Views.Settings.ShanAoYuanlingMingstylePage>();
            services.AddSettingsPage<Views.Settings.ShanruChuihuxiuJinzhiPage>();
            services.AddSettingsPage<Views.Settings.ShanruDaxiuJinzhiPage>();
            services.AddSettingsPage<Views.Settings.ShanruQulingJinzhiPage>();
            services.AddSettingsPage<Views.Settings.ShanruZhaixiuZhixiuJinzhiPage>();
            services.AddSettingsPage<Views.Settings.ShanruZhilingJinzhiPage>();
            services.AddSettingsPage<Views.Settings.ShenyiDadaiFujinMingstylePage>();
            services.AddSettingsPage<Views.Settings.ShenyiDadaiFujinSongzhiPage>();
            services.AddSettingsPage<Views.Settings.TongtianguanfuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.YaodaiTangzhiPage>();
            services.AddSettingsPage<Views.Settings.YefuMingstylePage>();
            services.AddSettingsPage<Views.Settings.YisaMingstylePage>();
            services.AddSettingsPage<Views.Settings.YuanlingjuyiMingstylePage>();
            services.AddSettingsPage<Views.Settings.YuanlingpaoKuipaoSongzhiPage>();
            services.AddSettingsPage<Views.Settings.YuanlingpaoLanpaoshanSongzhiPage>();
            services.AddSettingsPage<Views.Settings.YuanlingpaoShanMingstyleMalePage>();
            services.AddSettingsPage<Views.Settings.YuanlingpaoShanMingstylePage>();
            services.AddSettingsPage<Views.Settings.YuanlingpaoshanQuekuapaoshanTangzhiPage>();
            services.AddSettingsPage<Views.Settings.YuanlingpaoSongzhiPage>();
            services.AddSettingsPage<Views.Settings.YudiSongzhiPage>();
            services.AddSettingsPage<Views.Settings.YunjianMingstylePage>();
            services.AddSettingsPage<Views.Settings.YupaoTangzhiPage>();
            services.AddSettingsPage<Views.Settings.YuxiuTangzhiPage>();
            services.AddSettingsPage<Views.Settings.ZhaojiaMingstylePage>();
            services.AddSettingsPage<Views.Settings.XiShanJinzhiPage>();
            services.AddSettingsPage<Views.Settings.ZhiduoMingstylePage>();
            services.AddSettingsPage<Views.Settings.ZhishenMingstylePage>();
        }

        services.AddAction<Automation.Actions.SyncClassIslandTimeAction>();
        services.AddAction<Automation.Actions.SetFloatingScheduleAction, Automation.Actions.SetFloatingScheduleActionSettingsControl>();

        // ========== 新增条件：星座、节气、生肖 ==========
        if (Settings.EnableXingZuo)
        {
            services.AddRule<XingZuoRuleSettings, XingZuoRuleSettingsControl>(
                "advancedtimeisland.xingzuo",
                "当前星座是",
                "\uF05B",
                settings =>
                {
                    if (settings is not XingZuoRuleSettings s)
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetXingZuo))
                        return false;

                    var now = GetCurrentTime();
                    var currentXingZuo = LunarHelper.GetXingZuo(now);
                    return currentXingZuo == s.TargetXingZuo;
                }
            );
        }

        if (Settings.EnableJieQi)
        {
            services.AddRule<JieQiRuleSettings, JieQiRuleSettingsControl>(
                "advancedtimeisland.jieqi",
                "当前节气是",
                "\uF44F",
                settings =>
                {
                    if (settings is not JieQiRuleSettings s)
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetJieQi))
                        return false;

                    var now = GetCurrentTime();
                    var currentJieQi = LunarHelper.GetJieQi(now);
                    return currentJieQi == s.TargetJieQi;
                }
            );
        }

        if (Settings.EnableShengXiao)
        {
            services.AddRule<ShengXiaoRuleSettings, ShengXiaoRuleSettingsControl>(
                "advancedtimeisland.shengxiao",
                "当前生肖是",
                "\uE05D",
                settings =>
                {
                    if (settings is not ShengXiaoRuleSettings s)
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetShengXiao))
                        return false;

                    var now = GetCurrentTime();
                    var currentShengXiao = LunarHelper.GetCurrentShengXiao(now);
                    return currentShengXiao == s.TargetShengXiao;
                }
            );
        }

        if (Settings.EnableFestival)
        {
            services.AddRule<FestivalRuleSettings, FestivalRuleSettingsControl>(
                "advancedtimeisland.festival",
                "当前节日是",
                "\uE8ED",
                settings =>
                {
                    if (settings is not FestivalRuleSettings s)
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetFestival))
                        return false;

                    var now = GetCurrentTime();
                    var currentFestival = GetCurrentFestival(now);
                    return s.TargetFestival.StartsWith(currentFestival + " ");
                }
            );
        }

        // ========== 接管宿主内置「是否日出/日落」条件 ==========
        // 沿用宿主规则 Id，使已有自动化配置无需迁移；时间改用主界面「日出日落」组件的经纬度与时区。
        IRulesetService.Rules.Remove(SunDayNightRuleHandlerService.RuleId);
        services.AddRule<SunDayNightRuleSettings, SunDayNightRuleSettingsControl>(
            SunDayNightRuleHandlerService.RuleId,
            "当前处于白昼/黑夜",
            "\uE706",
            SunDayNightRuleEvaluator.IsSatisfied);
        services.AddHostedService<SunDayNightRuleHandlerService>();

        // ========== SuperAutoIsland Blockly 积木注册 ==========
        // 应用启动后（所有插件加载完毕）把本插件的行动与规则注册为 Blockly 积木。
        SaiBlockRegistrar.Register();
    }

    private string GetCurrentFestival(DateTime date)
    {
        // 节日只取决于日期（自动化规则高频求值），同一天内结果不变，记忆化避免反复农历转换与建表。
        var day = date.Date;
        if (_festivalCacheDate == day)
        {
            return _festivalCacheName;
        }

        var festivals = new List<(string Name, DateTime Date)>();

        // 国际节日
        festivals.Add(("元旦", new DateTime(date.Year, 1, 1)));
        festivals.Add(("妇女节", new DateTime(date.Year, 3, 8)));
        festivals.Add(("植树节", new DateTime(date.Year, 3, 12)));
        festivals.Add(("劳动节", new DateTime(date.Year, 5, 1)));
        festivals.Add(("儿童节", new DateTime(date.Year, 6, 1)));
        festivals.Add(("教师节", new DateTime(date.Year, 9, 10)));
        festivals.Add(("清明节", GetQingMingDate(date.Year)));
        festivals.Add(("冬至", GetDongZhiDate(date.Year)));

        // 中国传统节日（农历）
        var solar = Lunar.Solar.FromDate(date);
        var lunarYear = solar.Lunar.Year;
        festivals.Add(("春节", LunarToSolar(lunarYear, 1, 1)));
        festivals.Add(("元宵节", LunarToSolar(lunarYear, 1, 15)));
        festivals.Add(("寒食节", GetQingMingDate(date.Year).AddDays(-1)));
        festivals.Add(("端午节", LunarToSolar(lunarYear, 5, 5)));
        festivals.Add(("七夕节", LunarToSolar(lunarYear, 7, 7)));
        festivals.Add(("中元节", LunarToSolar(lunarYear, 7, 15)));
        festivals.Add(("中秋节", LunarToSolar(lunarYear, 8, 15)));
        festivals.Add(("重阳节", LunarToSolar(lunarYear, 9, 9)));
        festivals.Add(("腊八节", LunarToSolar(lunarYear, 12, 8)));
        festivals.Add(("小年", LunarToSolar(lunarYear, 12, 23)));
        festivals.Add(("除夕", GetChuXiDate(lunarYear)));

        // 红色节日
        festivals.Add(("二七纪念日", new DateTime(date.Year, 2, 7)));
        festivals.Add(("学雷锋纪念日", new DateTime(date.Year, 3, 5)));
        festivals.Add(("五四青年节", new DateTime(date.Year, 5, 4)));
        festivals.Add(("七一建党节", new DateTime(date.Year, 7, 1)));
        festivals.Add(("八一建军节", new DateTime(date.Year, 8, 1)));
        festivals.Add(("中国人民抗日战争胜利纪念日", new DateTime(date.Year, 9, 3)));
        festivals.Add(("九一八事变纪念日", new DateTime(date.Year, 9, 18)));
        festivals.Add(("烈士纪念日", new DateTime(date.Year, 9, 30)));
        festivals.Add(("十一国庆节", new DateTime(date.Year, 10, 1)));
        festivals.Add(("中国工农红军长征胜利纪念日", new DateTime(date.Year, 10, 22)));
        festivals.Add(("南京大屠杀死难者国家公祭日", new DateTime(date.Year, 12, 13)));

        var currentDate = date.Date;
        var matchedFestival = festivals.FirstOrDefault(f => f.Date.Date == currentDate);
        _festivalCacheDate = day;
        _festivalCacheName = matchedFestival.Name;
        return _festivalCacheName;
    }

    private DateTime GetQingMingDate(int year)
    {
        var solar = Lunar.Solar.FromYmdHms(year, 4, 4);
        var jieQi = solar.Lunar.JieQi;
        if (jieQi == "清明") return new DateTime(year, 4, 4);
        return new DateTime(year, 4, 5);
    }

    private DateTime GetDongZhiDate(int year)
    {
        var solar = Lunar.Solar.FromYmdHms(year, 12, 21);
        var jieQi = solar.Lunar.JieQi;
        if (jieQi == "冬至") return new DateTime(year, 12, 21);
        solar = Lunar.Solar.FromYmdHms(year, 12, 22);
        jieQi = solar.Lunar.JieQi;
        if (jieQi == "冬至") return new DateTime(year, 12, 22);
        return new DateTime(year, 12, 23);
    }

    private DateTime LunarToSolar(int lunarYear, int lunarMonth, int lunarDay)
    {
        try
        {
            var lunar = Lunar.Lunar.FromYmdHms(lunarYear, lunarMonth, lunarDay);
            var solar = lunar.Solar;
            return new DateTime(solar.Year, solar.Month, solar.Day);
        }
        catch
        {
            return DateTime.MaxValue;
        }
    }

    private DateTime GetChuXiDate(int lunarYear)
    {
        try
        {
            var nextYearLunar = Lunar.Lunar.FromYmdHms(lunarYear + 1, 1, 1);
            var nextYearSolar = nextYearLunar.Solar;
            var nextYearDate = new DateTime(nextYearSolar.Year, nextYearSolar.Month, nextYearSolar.Day);
            return nextYearDate.AddDays(-1);
        }
        catch
        {
            return DateTime.MaxValue;
        }
    }

    private void RegisterButtonPointerCursorStyle()
    {
        if (Avalonia.Application.Current != null)
        {
            var buttonStyle = new Style(x => x.OfType<Button>())
            {
                Setters =
                {
                    new Setter(Control.CursorProperty, new Cursor(StandardCursorType.Hand))
                }
            };
            Avalonia.Application.Current.Styles.Add(buttonStyle);
        }
    }
}



