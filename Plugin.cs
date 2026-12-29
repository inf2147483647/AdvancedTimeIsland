// ============================================================================
// 文件说明：Plugin.cs —— AdvancedTimeIsland 插件的“总入口 / 总装配车间”。
// 对初学者的阅读建议：
//   1. ClassIsland 启动时会寻找带有 [PluginEntrance] 特性的类，并实例化它。
//   2. 真正干活的核心方法是 override 的 Initialize(...)（约第 600 行往后），
//      负责向宿主的“依赖注入容器”（DI 容器）登记本插件的服务、组件、规则、触发器和设置页。
//   3. 本文件前半部分（Initialize 之前）主要是“设置读写（JSON 存盘）”“时间换算工具”
//      和“悬浮窗启动兜底”等辅助代码，可以按需查阅，不必一开始就逐行死磕。
// ============================================================================
using Microsoft.Extensions.DependencyInjection; // 提供 IServiceCollection、GetRequiredService 等依赖注入扩展方法
using Microsoft.Extensions.Hosting; // 提供 IHostedService（后台托管服务）、HostBuilderContext、IHostApplicationLifetime
using Microsoft.Extensions.Logging; // 日志接口 ILogger<T>（写 Debug/Info/Error 日志给宿主日志系统）
using Microsoft.Extensions.Configuration; // 配置读取接口（宿主 Generic Host 配置体系）
using ClassIsland.Core.Abstractions; // PluginBase 基类所在的命名空间（插件基类与核心抽象）
using ClassIsland.Core.Abstractions.Services; // 宿主服务接口，如规则服务 IRulesetService
using ClassIsland.Core.Attributes; // [PluginEntrance] 等标记特性的定义处
using ClassIsland.Core.Extensions.Registry; // 扩展方法来源：AddComponent / AddRule / AddTrigger / AddSettingsPage 等
using ClassIsland.Shared.Helpers; // 宿主共享工具类
using AdvancedTimeIsland.Models; // 本插件数据模型：PluginSettings、DebugSettings、SettingsContainer 等
using AdvancedTimeIsland.Services; // 本插件服务：TimeBaseService、SharedRenderClockService、学期/考勤服务等
using AdvancedTimeIsland.Services.NotificationProviders; // 提醒/通知提供者（如下课倒计时提醒）
using AdvancedTimeIsland.Views.Main; // 主界面组件视图（各种 *Control 控件）
using AdvancedTimeIsland.ViewModels.Main; // 主界面组件 ViewModel（此处引入以便类型解析，部分场景配合绑定）
using AdvancedTimeIsland.Automation.Triggers; // 自动化“触发器”类（ExactTimeTrigger、DailyTimeTrigger 等）
using AdvancedTimeIsland.Automation.Rules; // 自动化“规则”设置类与判定相关类（XxxRuleSettings 等）
using AdvancedTimeIsland.Automation.Sai; // SuperAutoIsland（SAI）联动：Blockly 积木注册器 SaiBlockRegistrar
using AdvancedTimeIsland.Helpers; // 本插件工具类：农历帮助类、Unix 时间帮助类、表情/星期计算等
using Avalonia.Controls; // Avalonia 基础控件：Window、Button、Control 等
using Avalonia.Controls.ApplicationLifetimes; // IClassicDesktopStyleApplicationLifetime：传统桌面应用生命周期（用来找主窗口）
using Avalonia.Styling; // Style（样式）类：用来写全局按钮手型样式
using Avalonia.Input; // Cursor、StandardCursorType：鼠标光标形状
using Avalonia.Threading; // Dispatcher.UIThread：把代码切回 UI 线程执行（Avalonia 规定改界面必须在 UI 线程）
using ClassIsland.Core.Helpers.UI; // 宿主界面帮助扩展，如 ShowToast（在宿主主窗口弹 Toast 气泡）
using ClassIsland.Core.Models.UI; // ToastMessage 等界面提示数据模型
using System.IO; // 文件与目录操作：File、Directory、Path、FileStream、StreamWriter
using System.Linq; // LINQ 查询：Select、FirstOrDefault、OfType 等集合操作方法
using System.Reflection; // 反射：BindingFlags（指定查找公有/静态/实例成员）等
using System.Text.Json; // System.Text.Json：JsonSerializer 序列化/反序列化、JsonSerializerOptions
using System.Threading; // 线程相关：Timer（定时器）、Timeout（无限等待常量）

namespace AdvancedTimeIsland;

/// <summary>
/// 插件入口类：继承自 ClassIsland 插件 SDK 的 <see cref="PluginBase"/>。
/// [PluginEntrance] 特性相当于“挂牌子”，告诉 ClassIsland 宿主：“请从我这个类启动插件”。
/// </summary>
[PluginEntrance]
public class Plugin : PluginBase
{
    /// <summary>
    /// 插件的唯一标识 Guid（表达式体属性 =&gt; 表示每次访问都返回这个固定值）。
    /// </summary>
    public static Guid PluginId => new("11223344-5566-7788-9900-aabbccddeeff");

    /// <summary>
    /// 当前插件实例的全局访问点（单例模式的简化写法）。
    /// static 表示属于类本身而不是某个对象；private set 表示只有本类内部能改它（在构造函数里赋值）。
    /// = null! 中的 ! 是“空包容忍运算符”，告诉编译器“这里我保证初始化时会有值，别报可空警告”。
    /// </summary>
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

    /// <summary>插件主设置对象（主题、悬浮窗、功能开关等），会自动序列化进 settings.json。</summary>
    public PluginSettings Settings { get; set; } = new();

    /// <summary>调试专用设置对象，与主设置一起保存在同一个 settings.json 容器里。</summary>
    public DebugSettings DebugSettings { get; set; } = new();

    // const 表示编译期常量，值不可再修改。
    private const string SettingsFileName = "settings.json"; // 配置文件名
    private const string TempFileSuffix = ".tmp"; // 原子写入时临时文件的扩展名后缀

    // lock 锁对象：防止多个线程同时写同一个配置文件导致内容交叉错乱。static readonly 表示全局只有这一把锁。
    private static readonly object _saveLock = new();

    // 文本框每敲一键就触发 PropertyChanged，若每次都同步 FlushFileBuffers 会产生 1–20ms 的磁盘抖动。
    // 用一次性定时器做防抖：连续修改只在停顿 SaveDebounceMs 后落盘一次。
    private const int SaveDebounceMs = 500; // 防抖等待时间（毫秒）：500ms 内没有再改才写盘
    private readonly Timer _saveDebounceTimer; // System.Threading.Timer，在线程池线程上触发回调（不卡 UI 线程）

    // GetCurrentFestival 按日记忆化：记住上次算的是哪一天、算出来是什么节日，避免同一天反复重算农历
    private DateTime _festivalCacheDate = DateTime.MinValue;
    private string _festivalCacheName = string.Empty;

    // JSON 序列化选项：WriteIndented = true 让生成的 json 带换行和缩进，方便用户手动查看/修改。
    // static readonly 保证全局只创建一份序列化配置。
    private static readonly JsonSerializerOptions SaveJsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// 构造函数：宿主创建 Plugin 对象时最先执行。
    /// 在这里把全局 Instance 指向自己，并创建“防抖保存定时器”（初始不立即执行，等 ScheduleSave 调度）。
    /// </summary>
    public Plugin()
    {
        Instance = this;
        // Timer 回调参数是 object? 状态对象，这里用 _ 丢弃它，只调用 SaveSettings()。
        _saveDebounceTimer = new Timer(_ => SaveSettings());
    }

    /// <summary>
    /// 获取配置文件的完整路径（PluginConfigFolder 是基类提供的插件专属配置目录）。
    /// </summary>
    private string GetSettingsFilePath()
    {
        return Path.Combine(PluginConfigFolder, SettingsFileName);
    }

    /// <summary>
    /// 从磁盘读取 settings.json 并反序列化为设置对象，然后挂上 PropertyChanged 事件监听。
    /// 注意：反序列化会生成“新对象”，所以必须把旧对象上的事件监听解绑（-=）、再绑到新对象上（+=），
    /// 否则界面改的是新 Settings，而自动保存还挂在旧对象上。
    /// </summary>
    private void LoadSettings()
    {
        // try-catch 兜底：即使配置文件损坏（比如被手动改坏 JSON 格式），也不至于让插件启动崩溃，而是退回默认设置。
        try
        {
            var filePath = GetSettingsFilePath(); // 拼出 settings.json 完整路径
            if (File.Exists(filePath)) // 判断配置文件是否已经存在
            {
                var json = File.ReadAllText(filePath); // 一次性把文件文本读进内存字符串
                // 反序列化：把 JSON 字符串还原成 SettingsContainer 对象（字段名与类属性名对应）。
                var loadedContainer = JsonSerializer.Deserialize<SettingsContainer>(json, SaveJsonOptions);
                if (loadedContainer != null) // JSON 是 "null" 字面量时反序列化结果会是 null，需判空
                {
                    // 下面两组都做了判空：老版本配置里可能没有新增的设置分组字段。
                    if (loadedContainer.Settings != null)
                    {
                        Settings = loadedContainer.Settings; // 用磁盘加载出的对象替换内存默认对象
                        // 事件“先减后加”是防重复订阅的常用套路：先确保没订阅过，再订阅一次，避免一次改动触发两次保存。
                        Settings.PropertyChanged -= OnSettingsPropertyChanged;
                        Settings.PropertyChanged += OnSettingsPropertyChanged;
                    }
                    if (loadedContainer.DebugSettings != null)
                    {
                        DebugSettings = loadedContainer.DebugSettings; // 替换调试设置对象
                        DebugSettings.PropertyChanged -= OnDebugSettingsPropertyChanged; // 防重复订阅
                        DebugSettings.PropertyChanged += OnDebugSettingsPropertyChanged;
                    }
                }
            }
            else
            {
                // 没有配置文件（全新安装）：WelcomeGuideShown 默认即为 false（待展示），无需额外赋值。
                // 全新安装直接用构造函数里 new 出来的默认 Settings / DebugSettings，同样要挂自动保存监听。
                Settings.PropertyChanged -= OnSettingsPropertyChanged;
                Settings.PropertyChanged += OnSettingsPropertyChanged;
                DebugSettings.PropertyChanged -= OnDebugSettingsPropertyChanged;
                DebugSettings.PropertyChanged += OnDebugSettingsPropertyChanged;
            }
        }
        catch
        {
            // 读取或解析异常时：保留现有的内存默认 Settings/DebugSettings，重新挂好事件监听即可。
            Settings.PropertyChanged -= OnSettingsPropertyChanged;
            Settings.PropertyChanged += OnSettingsPropertyChanged;
            DebugSettings.PropertyChanged -= OnDebugSettingsPropertyChanged;
            DebugSettings.PropertyChanged += OnDebugSettingsPropertyChanged;
        }

        // 「女装」彩蛋触发门槛快照：只在插件启动（Initialize）时读一次，
        // 运行中改「实验性功能」开关不影响本次会话，重启应用后才生效
        EasterEggGateEnabled = Settings.EnableExperimentalFeatures;
    }

    /// <summary>
    /// 把当前设置写入磁盘（采用“原子写入”策略，保证断电/崩溃时不会留下半个坏掉的 json 文件）。
    /// 原子写入四步走：
    ///   1. 先写进同目录的 settings.json.tmp 临时文件；
    ///   2. fs.Flush(true) 强制把操作系统缓存里的数据真正刷到物理磁盘；
    ///   3. 用 File.Replace 把临时文件“原地替换”正式文件（首次没有正式文件则用 File.Move 改名）；
    ///   4. 整个过程加 lock，防止并发写冲突。
    /// </summary>
    private void SaveSettings()
    {
        lock (_saveLock)
        {
            try
            {
                var filePath = GetSettingsFilePath();
                var tempPath = filePath + TempFileSuffix;

                // 如果插件配置目录还不存在（例如首次运行），先创建目录。
                var directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // SettingsContainer 是一个包装类，把两组设置合并成 JSON 里的两个字段。
                var container = new SettingsContainer
                {
                    Settings = Settings,
                    DebugSettings = DebugSettings
                };

                var json = JsonSerializer.Serialize(container, SaveJsonOptions);

                // using 语句会在花括号结束时自动 Dispose（关闭文件句柄并释放资源）。
                // FileShare.None 表示写入期间不允许其它进程打开这个临时文件。
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs))
                {
                    writer.Write(json);
                    writer.Flush(); // 把 StreamWriter 缓冲区刷进 FileStream
                    fs.Flush(true); // 把 FileStream 缓冲区刷进物理磁盘（true 表示连同元数据一起刷）
                }

                if (File.Exists(filePath))
                {
                    // 第三个参数 null 表示不保留旧文件备份（.bak）。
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

    // 事件处理器签名：object? sender 是触发事件的对象，e 里装着“哪个属性变了”（e.PropertyName）。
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
        // Timer.Change(到期毫秒数, 周期间隔毫秒数)：
        // 第一个参数 SaveDebounceMs=500 表示“500ms 后执行一次”；若这 500ms 内再次调用 Change，旧计时会被重置重新倒数。
        // 第二个参数 Timeout.Infinite 表示“不周期重复，只执行这一次”（实现一次性防抖的关键）。
        _saveDebounceTimer.Change(SaveDebounceMs, Timeout.Infinite);
    }

    /// <summary>
    /// 立即触发一次设置原子落盘（在 <see cref="SaveSettings"/> 的锁 + 临时文件 + File.Replace 保护下于后台线程执行），
    /// 绕过防抖延迟。供高级外观等设置窗口在每个设置项写回后调用，避免改动停留在防抖窗口期内因宿主退出/崩溃而丢失。
    /// 连续触发（如 Slider 拖动）时多次保存请求会在锁内串行，不阻塞 UI 线程。
    /// </summary>
    public void SaveSettingsNow()
    {
        // 到期时间传 0 表示“立刻触发一次回调（即 SaveSettings）”；Timeout.Infinite 同样表示只跑一次不重复。
        // 注意它并非同步当场写盘，而是通知后台线程池立即调度执行，因此调用它的 UI 线程不会被磁盘 IO 卡住。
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
        // _ = ... 是“丢弃表达式”：Task.Run 会返回一个 Task 对象，我们不需要 await 等它跑完（故意让它后台异步跑），
        // 用 _ 明确告诉编译器“我知道返回值没接住，不是漏写了”，避免编译警告。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                // 先确认宿主启动流程已"尘埃落定"，再检查两个服务是否真的没启动。
                // 旧实现固定等 8s：宿主慢启动时会在 Host.StartAsync 尚未走到本服务前抢先兜底，
                // 与宿主启动并发建窗/拉子进程，反而拖慢启动并造成日志中的"误兜底"。
                // ConfigureAwait(false)：await 回来后不强制切回原线程（继续在后台线程跑即可，省一次线程切换开销）。
                await WaitForHostStartupSettledAsync().ConfigureAwait(false);

                // IAppHost.TryGetService<T>()：从宿主全局服务容器里“尝试取”某个服务，取不到返回 null（不抛异常）。
                var hostProcess = ClassIsland.Shared.IAppHost.TryGetService<Services.FloatScheduleHostProcessService>();
                var floating = ClassIsland.Shared.IAppHost.TryGetService<Services.FloatingScheduleService>();
                // 两个服务一个都拿不到，说明容器/类型解析本身有问题，没必要兜底，打条 Debug 日志就返回。
                if (hostProcess == null && floating == null)
                {
                    // ?. 空条件调用：如果左侧 logger 是 null 就什么都不做（不会报 NullReferenceException）。
                    ClassIsland.Shared.IAppHost.TryGetService<Microsoft.Extensions.Logging.ILogger<Plugin>>()
                        ?.LogDebug("悬浮窗启动兜底：宿主服务不可解析，跳过");
                    return;
                }

                // hostProcess?.IsStarted == true：如果 hostProcess 为 null 则整个表达式结果为 false，写法很简洁。
                var hostProcessStarted = hostProcess?.IsStarted == true;
                var floatingStarted = floating?.IsStarted == true;
                if (hostProcessStarted && floatingStarted)
                {
                    // 两个都已被宿主正常拉起 → 本兜底直接功成身退。
                    ClassIsland.Shared.IAppHost.TryGetService<Microsoft.Extensions.Logging.ILogger<Plugin>>()
                        ?.LogDebug("悬浮窗服务已由宿主正常启动，跳过兜底");
                    return;
                }

                // 顺序必须是 HostProcessService → FloatingScheduleService（管道监听先就绪）
                // 哪个没启动就只补启动哪个；? 表示对象不为 null 时才调用对应方法（这些方法内部是幂等的，重复调用无副作用）。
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
        var deadline = TimeSpan.FromSeconds(20); // 最长等待上限 20 秒
        var grace = TimeSpan.FromSeconds(5); // 主窗口出现后的“宽限期”5 秒
        var sw = System.Diagnostics.Stopwatch.StartNew(); // 启动秒表，sw.Elapsed 表示从开始到现在过了多久
        TimeSpan? windowSeenAt = null; // 第一次看见主窗口时秒表读数；null 表示还没见过主窗口
        while (sw.Elapsed < deadline) // 只要还没超过 20 秒就一直循环检查
        {
            // 信号 1：宿主成功启动完毕 → 立刻结束等待。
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
                    // Avalonia 的 Window 对象必须在 UI 线程访问才安全，所以用 Dispatcher.UIThread.InvokeAsync 包起来。
                    // 返回值是 Task<bool>，前面加 await 就能拿到 Lambda 里 return 出来的布尔结果。
                    seen = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var w = ResolveHostMainWindow();
                        // 排除启动画面：名字里带 "Splash" 的窗口不算主窗口（OrdinalIgnoreCase 表示不区分大小写）。
                        return w != null && !w.GetType().Name.Contains("Splash", StringComparison.OrdinalIgnoreCase);
                    });
                }
                catch { /* UI 线程尚未就绪：继续等待 */ }
                if (seen) windowSeenAt = sw.Elapsed; // 记录“第一次看到主窗口”的时刻，下一轮循环走 else if 分支
            }
            else if (sw.Elapsed - windowSeenAt.Value >= grace) // 当前时间 - 首见窗口时间 >= 5 秒？
            {
                // 主窗口已出现且宽限期已过：即使 Host.StartAsync 因其它插件异常中断，也不会再补启动本服务
                return;
            }

            // 每 250ms 检查一轮（Task.Delay 是异步等待，不会卡死 CPU 或 UI 线程）。
            try { await System.Threading.Tasks.Task.Delay(250).ConfigureAwait(false); }
            catch { return; }
        }
    }

    /// <summary>宿主的 IHostApplicationLifetime 是否已通知启动完成（成功路径的最可靠信号）。</summary>
    private static bool IsHostApplicationStarted()
    {
        try
        {
            // Host?.Services?.GetService(...)：从宿主容器取出 IHostApplicationLifetime 服务实例。
            // is IHostApplicationLifetime lifetime：如果取出来确实是这个接口类型，就顺便存进局部变量 lifetime。
            if (ClassIsland.Shared.IAppHost.Host?.Services?.GetService(typeof(IHostApplicationLifetime)) is IHostApplicationLifetime lifetime)
                // ApplicationStarted 是一个 CancellationToken，宿主启动完成时会把它“取消”（触发信号），
                // 所以 IsCancellationRequested 为 true 就代表“宿主已启动完成”。
                return lifetime.ApplicationStarted.IsCancellationRequested;
        }
        catch { /* 忽略：宿主持久化实现差异 */ }
        return false;
    }

    /// <summary>
    /// 获取当前时间（统一使用 ClassIsland 时间）
    /// </summary>
    /// <remarks>
    /// 优先取宿主 TimeBaseService 的时间（用户可以在 ClassIsland 里开启“时间偏移”校时），
    /// 若服务还没就绪（null），用 ?? 回退到系统当前时间 DateTime.Now。
    /// </remarks>
    public static DateTime GetCurrentTime()
    {
        return TimeBaseService.Instance?.GetCurrentTime() ?? DateTime.Now;
    }

    /// <summary>
    /// 计算地方时（按太阳位置算的本地真太阳平时间，使用设置里配置的默认经度）。
    /// </summary>
    /// <remarks>
    /// 原理：地球每 15° 经度对应 1 小时时差（每 1° 对应 4 分钟）。
    /// 东经为正、西经为负；经度比时区中央经线偏东，地方时就比区时早（加正数）。
    /// </remarks>
    public static DateTime GetLocalSolarTime(DateTime localTime)
    {
        var longitude = Instance?.Settings.Longitude ?? 116.4; // 默认 116.4°E（约北京经度）
        return GetLocalSolarTime(localTime, longitude);
    }

    /// <summary>
    /// 计算地方时（指定经度，供自动化规则等需要自定义经度的场景调用）。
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
    /// 计算区时（把本地时间换算到设置里指定的时区，默认中国标准时间）。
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
        // 先把 out 参数赋一个默认值（C# 强制要求 out 参数在方法返回前必须被赋值）。
        // C# 关系模式匹配：is < 1 or > 12 等价于 (month < 1 || month > 12)，读作“小于 1 或大于 12”。
        if (month is < 1 or > 12 || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
        {
            return false; // 月/时/分/秒超出合法范围 → 直接失败
        }

        // DaysInMonth 能算出某年某月实际有多少天（自动考虑闰年二月 29 天、小月 30 天）。
        if (year is < 1 or > 9999 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false; // 年份超出 DateTime 支持范围（1~9999）或日期不存在（如 2 月 30 日）→ 失败
        }

        result = new DateTime(year, month, day, hour, minute, second); // 校验通过，构造真正的日期时间赋给 out 参数
        return true; // 返回成功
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
        result = DateTime.MinValue; // out 参数兜底初值
        // 检查年、月、日下界以及时/分/秒范围（注意这里 day 只查 >= 1，上限交给下面 Math.Min 钳制）。
        if (year is < 1 or > 9999 || month is < 1 or > 12 ||
            day < 1 || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
        {
            return false; // 基础分量非法 → 返回 false
        }

        // Math.Min(a, b) 取两者较小值：如果填的 day 比当月最大天数还大，就用当月最后一天（钳制/收敛）。
        var clampedDay = Math.Min(day, DateTime.DaysInMonth(year, month));
        result = new DateTime(year, month, clampedDay, hour, minute, second); // 用修正后的天数创建日期
        return true;
    }

    /// <summary>构造「每年时间范围」的起止日期（日越界时钳制到当月最后一天）。</summary>
    private static bool TryCreateYearlyRange(
        int year,
        int startMonth, int startDay, int startHour, int startMinute, int startSecond,
        int endMonth, int endDay, int endHour, int endMinute, int endSecond,
        out DateTime start, out DateTime end)
    {
        // 先构造开始日期：out start 会把算好的开始时间直接写回调用方的 startTimeThisYear 变量。
        if (!TryCreateDateClamped(year, startMonth, startDay, startHour, startMinute, startSecond, out start))
        {
            end = DateTime.MinValue; // 开始日期非法时给 end 也赋兜底值（满足 out 必须赋值的要求）
            return false;
        }

        // 开始日期合法，再构造结束日期；直接把结束日期的构造结果作为本方法返回值返回。
        return TryCreateDateClamped(year, endMonth, endDay, endHour, endMinute, endSecond, out end);
    }

    /// <summary>构造「每月时间范围」的起止日期（日越界时钳制到当月最后一天）。</summary>
    private static bool TryCreateMonthlyRange(
        int year, int month,
        int startDay, int startHour, int startMinute, int startSecond,
        int endDay, int endHour, int endMinute, int endSecond,
        out DateTime start, out DateTime end)
    {
        // 与 TryCreateYearlyRange 同理，只是月固定为传入的 month，日可分别为起止日。
        if (!TryCreateDateClamped(year, month, startDay, startHour, startMinute, startSecond, out start))
        {
            end = DateTime.MinValue; // 给未用到的 out 参数赋兜底值
            return false; // 开始日期构造失败
        }

        return TryCreateDateClamped(year, month, endDay, endHour, endMinute, endSecond, out end); // 构造结束日期并返回结果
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
            // 预编译指令 #if：在“编译时”决定哪段代码参与编译，而不是运行时判断。
            // 目标框架为 net10.0 时定义了 NET10_0_OR_GREATER，编出的包是给 FA3 用的。
            const bool builtForFa3 = true;
#else
            // 否则（net8.0 等）编出的包是给 FA2 兼容版宿主用的。
            const bool builtForFa3 = false;
#endif
            var hostIsFa3 = FluentAvaloniaCompatibilityHelper.IsV3; // 检测当前正在运行的宿主实际用的是不是 FA3
            if (builtForFa3 == hostIsFa3)
            {
                return; // “包编译目标”与“宿主实际版本”一致 → 一切正常，直接返回
            }

            // 三元运算符 条件 ? A : B：条件为真取 A，为假取 B。这里根据装错的是哪个包生成对应的换包提示。
            HostCompatibilityWarning = builtForFa3
                ? "当前安装的是 net10（FA3）插件包，但 ClassIsland 宿主使用的是 FluentAvalonia 2.x（Avalonia 11）。\n请卸载本插件后改用 FA2 兼容包（AdvancedTimeIsland-net8.0-compat）。"
                : "当前安装的是 net8（FA2）兼容包，但 ClassIsland 宿主使用的是 FluentAvalonia 3.0（Avalonia 12）。\n请卸载本插件后改用 FA3 包（AdvancedTimeIsland-net10.0）。";

            // 把提示文本交给异步方法去弹窗（不在这里干等窗口出现）。
            ShowHostCompatibilityWarningAsync(HostCompatibilityWarning);
        }
        catch
        {
            // 自检失败不影响插件启动
        }
    }

    /// <summary>
    /// 异步弹出“插件包与宿主 FA 版本不匹配”的警告。
    /// async void 一般只建议用于事件处理器或这种“发后不理（fire-and-forget）”的提示方法；
    /// 内部用最多 40 次 × 500ms 的轮询等待宿主主窗口出现，优先用宿主 Toast，失败再退回 Windows 系统通知。
    /// </summary>
    private static async void ShowHostCompatibilityWarningAsync(string message)
    {
        try
        {
            Window? hostWindow = null; // 可空 Window 引用，先置空，等主窗口出现再填

            // 宿主主窗口可能晚于插件初始化出现（FA3 启动是异步的，且会先出现启动画面）
            // for 循环条件 i < 40 && hostWindow == null：最多试 40 次，一旦拿到窗口就提前结束循环。
            for (var i = 0; i < 40 && hostWindow == null; i++)
            {
                await Task.Delay(500); // 每次等 500ms 再找（异步等待，不卡 UI）
                hostWindow = ResolveHostMainWindow();
            }

            var shown = false; // 标记“是否成功在宿主窗口里弹出 Toast”
            // 属性模式匹配：hostWindow 不为 null 且其 IsVisible 属性为 true（窗口已经显示出来了）。
            if (hostWindow is { IsVisible: true })
            {
                // 切到 UI 线程操作窗口控件（Window.ShowToast 属于界面操作）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try
                    {
                        // 创建 ToastMessage（标题 + 正文），设置 AutoClose = false 不自动关闭（让用户看清楚怎么换包）。
                        hostWindow.ShowToast(new ToastMessage("AdvancedTimeIsland 插件版本不匹配", message)
                        {
                            AutoClose = false
                        });
                        shown = true; // 弹成功，把标志位置 true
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

    /// <summary>
    /// 解析宿主主窗口：优先 ClassIsland.Core.AppBase.Current.MainWindow，其次桌面生命周期窗口。
    /// 用到了“反射”（GetAssemblies / GetType / GetProperty）：因为插件不直接硬引用某些宿主内部类型，
    /// 运行时从已加载的程序集里把类型和属性“翻”出来调用，更灵活但要写好异常保护。
    /// </summary>
    internal static Window? ResolveHostMainWindow()
    {
        try
        {
            // 第一路尝试：遍历当前进程所有已加载程序集（DLL），找名叫 ClassIsland.Core.AppBase 的类型。
            var appBaseType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("ClassIsland.Core.AppBase")) // 在每个程序集里找这个类名（找不到返回 null）
                .FirstOrDefault(t => t != null); // 取第一个非 null 的类型对象
            // 反射读取静态属性 AppBase.Current（当前应用实例）：BindingFlags.Public | BindingFlags.Static 表示“公有静态成员”。
            var app = appBaseType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            // 接着反射读实例属性 MainWindow（实例属性 GetValue 要传对象实例 app），并用 is Window 判断并转成 Avalonia Window。
            if (app?.GetType().GetProperty("MainWindow", BindingFlags.Public | BindingFlags.Instance)?.GetValue(app) is Window mainWindow)
            {
                return mainWindow; // 找到了宿主主窗口，直接返回
            }
        }
        catch
        {
            // 忽略，继续尝试生命周期主窗口
        }

        try
        {
            // Avalonia 标准方式：Application.Current.ApplicationLifetime（应用生命周期对象）。
            // 桌面软件的生命周期实现 IClassicDesktopStyleApplicationLifetime 接口，里面保存了所有打开的窗口列表。
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // 排除启动画面 SplashWindow 等短命窗口：优先取类型名含 MainWindow 的窗口
                // is { } main：C# 非空模式匹配简写，意思是“只要 FirstOrDefault 没返回 null，就把它赋给 main”。
                if (desktop.Windows.FirstOrDefault(w => w.GetType().Name.Contains("MainWindow", StringComparison.Ordinal)) is { } main)
                {
                    return main;
                }
                return desktop.MainWindow; // 没找到名字带 MainWindow 的，退而使用生命周期自带的 MainWindow 属性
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
            // 反射找到宿主平台抽象服务入口类 ClassIsland.Platforms.Abstraction.PlatformServices。
            var servicesType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("ClassIsland.Platforms.Abstraction.PlatformServices"))
                .FirstOrDefault(t => t != null);
            // 取它的静态属性 DesktopToastService（系统通知发送器实例）。
            var toast = servicesType?.GetProperty("DesktopToastService", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            // 按“方法名 + 参数类型列表”精确找到 ShowToastAsync(string, string, Action) 方法（Action 是回调参数类型）。
            var method = toast?.GetType().GetMethod("ShowToastAsync", new[] { typeof(string), typeof(string), typeof(Action) });
            // 反射调用方法：第一个参数是方法所属的对象实例 toast，第二个是实参数组（标题、正文、无回调 null）。
            method?.Invoke(toast, new object?[] { title, body, null });
        }
        catch
        {
            // 系统通知不可用时静默忽略
        }
    }


    /// <summary>
    /// 插件初始化核心方法（由 ClassIsland 宿主在启动阶段自动调用，只执行一次）。
    /// </summary>
    /// <param name="context">宿主构建上下文（可读取宿主的配置信息等）。</param>
    /// <param name="services">
    /// 依赖注入（DI）服务集合 —— 可以把它理解成一本“点菜本”：
    /// 你在这里登记“什么接口/类型对应什么实现、是全局一份还是每次新建”，
    /// 之后宿主或界面需要某个服务时，由容器自动创建并派发（依赖注入）。
    /// </param>
    /// <remarks>
    /// 本方法里常见注册方式速查（初学者重点）：
    ///   - AddSingleton&lt;T&gt;()：单例。整个插件运行期间只有这一个实例（适合全局服务、共享时钟等）。
    ///   - AddHostedService&lt;T&gt;()：注册“后台托管服务”。T 需实现 IHostedService，
    ///     宿主启动时会依次调用它的 StartAsync，关闭时调用 StopAsync（适合常驻后台监听、定时任务）。
    ///   - AddComponent&lt;主界面控件, 设置控件&gt;()：注册主界面（桌面/主窗口）上的小部件组件。
    ///   - AddRule&lt;规则设置, 规则设置界面&gt;(...)：注册自动化里的“条件”（if 判断什么时候成立）。
    ///   - AddTrigger&lt;触发器, 触发器设置界面&gt;()：注册自动化里的“触发器”（到某个点自动触发动作）。
    ///   - AddAction&lt;行动, 行动设置界面&gt;()：注册自动化里的“执行动作”（被触发后要做什么）。
    ///   - AddSettingsPage&lt;页面类型&gt;()：把设置页注册进宿主的设置窗口侧边栏。
    /// 另外注意：很多功能包在 if (Settings.EnableXxx) 里 —— 这些开关在“插件加载时”读一次，
    /// 所以用户改完这类开关后需要重启 ClassIsland 才会重新决定注不注册。
    /// </remarks>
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

        // 把已经加载好、带事件监听的 Settings 实例直接作为单例放进容器，
        // 其它类通过构造函数注入 PluginSettings 时拿到的就是这一份（改设置能全局互通）。
        services.AddSingleton(Settings);

        services.AddSingleton<TimeBaseService>(); // 时间基准服务：插件内统一获取“当前时间”（支持 ClassIsland 校时偏移）
        services.AddSingleton<SharedRenderClockService>(); // 共享渲染时钟：多个组件共用一个刷新节拍，避免每个组件各起一个定时器
        services.AddSingleton<SemesterStartService>(); // 学期开始日期服务：计算开学第几周等
        services.AddSingleton<AttendanceCalendarService>(); // 考勤日历数据服务：管理节假日/调休/上学日配置
        // DutyIsland 值日表公共接口适配层（可选依赖 lrs2187.duty）：只做读取/事件转发，未安装时静默降级。
        services.AddSingleton<Services.DutyIslandBridgeService>();
        // 把上面那个同一个 DutyIslandBridgeService 实例也登记成 IHostedService，让宿主启动时调用它的 StartAsync。
        // sp => sp.GetRequiredService<T>() 是“工厂注册”：sp 是服务提供器（容器本身），这里主动从容器拿单例而不是新建实例。
        services.AddHostedService(sp => sp.GetRequiredService<Services.DutyIslandBridgeService>());
        // 「仅计在校时长」倒计时的逐日课表窗口缓存（多组件共享一份，避免重复扫描课表）
        services.AddSingleton<InSchoolCountdownCalculator>();
        // 注册倒计时通知提供者：集成到 ClassIsland 原生提醒中心，触发下课/上课提醒弹窗。
        services.AddNotificationProvider<CountdownNotificationProvider>();
        // 通用服务拉取后台任务（按插件业务需要在后台定时抓取/同步数据）。
        services.AddHostedService<Shared.ServicesFetcherService>();
        // 【启动速度】悬浮窗相关服务前置注册：宿主 Host.StartAsync 顺序 await 各 IHostedService，
        //   注册越靠前越早启动（早期它们排在 StartupDelayService 之后，被那 1s 延迟连带推迟）。
        //   两者先后关系仍需保持：HostProcessService 必须先于 FloatingScheduleService
        //   （HostedService 按注册顺序启动 → 管道监听先就绪；逆序停止 → 子进程收尾最后执行）。
        // 独立悬浮窗子进程管理服务：负责拉起/监控/关闭独立悬浮窗 exe 进程及命名管道通信。
        services.AddSingleton<Services.FloatScheduleHostProcessService>();
        // 用工厂方式注册 IHostedService，确保启动托管的就是上面那个单例（若直接 AddHostedService<T> 容器会另 new 一个实例！）。
        services.AddHostedService(sp => sp.GetRequiredService<Services.FloatScheduleHostProcessService>());
        // FloatingScheduleService 同样以"具体类型单例 + 工厂注册 IHostedService"的方式注册，
        //  以便启动兜底能从容器里取到同一个实例（见下方 KickFloatingScheduleStartFallback）。
        services.AddSingleton<Services.FloatingScheduleService>(); // 悬浮时间表核心渲染与逻辑服务
        services.AddHostedService(sp => sp.GetRequiredService<Services.FloatingScheduleService>());
        // 内置悬浮窗状态时，向 ClassIsland 宿主托盘菜单顶层插入「AdvancedTimeIsland」快捷入口
        //（独立悬浮窗有子进程自带托盘菜单，内置悬浮窗没有，靠该项提供层级/隐藏/复位/设置等快捷操作）。
        services.AddHostedService<Services.BuiltInFloatScheduleTrayMenuService>();
        // 宿主窗口防隐藏（"规避拦截"里的"保护宿主窗口"）：50ms 自检宿主 HWND，被外部隐藏/移屏时恢复。
        services.AddHostedService<Services.HostWindowGuardService>();
        KickFloatingScheduleStartFallback(); // 立即调用“启动兜底”方法：后台等宿主启动尘埃落定后检查悬浮窗服务是否漏启动
        services.AddHostedService<Services.AitComponentRevealService>(); // 主界面组件入场/显现动画或揭示控制服务
        services.AddHostedService<StartupDelayService>(); // 启动延迟服务（错峰执行非关键初始化，减轻启动瞬间压力）
        services.AddHostedService<Services.FontSizeSyncService>(); // 字号同步服务：跟随宿主设置同步调整插件字体大小
        services.AddHostedService<Services.SemesterStartService>(); // 让学期服务作为托管服务在启动时执行初始化加载
        // 在校统计后台计算：设置页与组件读取缓存，避免进入页面时同步扫描整学期课表。
        services.AddHostedService<Services.AttendanceStatisticsBackgroundService>();

        RegisterButtonPointerCursorStyle();

        // ==================== 注册主界面组件（小组件） ====================
        // 尖括号里两个类型：第 1 个是组件本体（显示在桌面上的样子），第 2 个是该组件的设置面板。
        // —— 以下 8 个是无条件注册的常驻基础组件 ——
        services.AddComponent<AdvancedDateControl, AdvancedDateSettingsControl>(); // 高级日期组件（显示年月日星期等增强信息）
        services.AddComponent<CountdownControl, CountdownSettingsControl>(); // 倒计时组件（距离指定目标时间还剩多久）
        services.AddComponent<ForwardTimerControl, ForwardTimerSettingsControl>(); // 正计时组件（从某时刻起已经过了多久）
        services.AddComponent<PeriodicCountdownControl, PeriodicCountdownSettingsControl>(); // 周期倒计时组件（每天/每周循环倒计时）
        services.AddComponent<YearWeekControl, YearWeekSettingsControl>(); // 年内周数组件（今年第几周）
        services.AddComponent<SemesterWeekControl, SemesterWeekSettingsControl>(); // 学期周组件（本学期第几周）
        services.AddComponent<WeekParityControl, WeekParitySettingsControl>(); // 单双周组件（显示本周单周/双周）
        services.AddComponent<AttendanceControl, AttendanceSettingsControl>(); // 考勤/在校统计组件（累计在校时长等）

        // —— 以下组件均受“管理启用的功能”开关控制，开关开启才注册（改动后需重启生效） ——
        if (Settings.EnableLunarCalendar) // 开关：启用农历功能
        {
            services.AddComponent<LunarCountdownControl, LunarCountdownSettingsControl>(); // 农历节日/生日倒计时组件
            services.AddComponent<LunarDateControl, LunarDateSettingsControl>(); // 农历日期组件（显示农历几月初几、干支等）
        }

        if (Settings.EnableLocalSolarTime) // 开关：启用地方时功能
        {
            services.AddComponent<LocalSolarTimeControl, LocalSolarTimeSettingsControl>(); // 地方时（当地太阳时）时钟组件
            services.AddComponent<SunriseSunsetControl, SunriseSunsetSettingsControl>(); // 日出日落时间组件（按经纬度计算）
        }

        if (Settings.EnableTimeZoneTime) // 开关：启用多时区区时功能
        {
            services.AddComponent<TimeZoneTimeControl, TimeZoneTimeSettingsControl>(); // 指定时区的区时时钟组件
        }

        if (Settings.EnableXingZuo) // 开关：启用星座功能
        {
            services.AddComponent<XingZuoControl, XingZuoSettingsControl>(); // 当前星座显示组件
            services.AddComponent<NextXingZuoCountdownControl, NextXingZuoCountdownSettingsControl>(); // 距离下一星座倒计时组件
        }

        if (Settings.EnableJieQi) // 开关：启用二十四节气功能
        {
            services.AddComponent<JieQiControl, JieQiSettingsControl>(); // 当前节气显示组件
            services.AddComponent<NextJieQiCountdownControl, NextJieQiCountdownSettingsControl>(); // 下一节气倒计时组件
        }

        if (Settings.EnableDayYiJi) // 开关：启用每日宜忌（老黄历）功能
        {
            services.AddComponent<DayYiJiControl, DayYiJiSettingsControl>(); // 今日宜忌显示组件
            services.AddComponent<TomorrowYiJiControl, TomorrowYiJiSettingsControl>(); // 明日宜忌预览组件
        }

        if (Settings.EnableShengXiao) // 开关：启用生肖功能
        {
            services.AddComponent<ShengXiaoControl, ShengXiaoSettingsControl>(); // 当前生肖显示组件
        }

        if (Settings.EnableFestival) // 开关：启用节日显示功能
        {
            services.AddComponent<FestivalControl, FestivalSettingsControl>(); // 当前节日显示组件
            services.AddComponent<NextFestivalCountdownControl, NextFestivalCountdownSettingsControl>(); // 下一节日倒计时组件
        }

        if (Settings.EnableExperimentalFeatures) // 开关：实验性功能（未稳定的组件放在这里）
        {
            services.AddComponent<SevenSegmentClockControl, SevenSegmentClockSettingsControl>(); // 数码管（七段显示）时钟组件
            services.AddComponent<FpsMonitorControl, FpsMonitorSettingsControl>(); // 帧率（FPS）监控显示组件
        }

        // 精确时间触发器单独注册为单例，方便内部共享/复用状态。
        services.AddSingleton<ExactTimeTrigger>();

        // ========== 现有条件：时间基准改为插件全局偏移后的时间 ==========
        // 【AddRule 参数说明】（以第一个规则为例，后面的规则结构完全相同）：
        //   泛型参数1：规则设置数据类（存用户填的起止时间等字段）；
        //   泛型参数2：规则设置界面控件（用户在自动化编辑器里看到的输入框）；
        //   参数1 字符串：规则的唯一 ID（全网唯一、固定不变，存在用户的自动化配置里，改了会导致旧配置失效！）；
        //   参数2 字符串：显示给用户的规则名称；
        //   参数3 字符串：图标字形（"\uXXXX" 是 Unicode 转义，对应 Fluent 图标字体的码点）；
        //   参数4 Lambda 表达式：settings => { ... }，即“判定函数”，宿主每次判断条件是否满足时调用它，返回 true/false。

        // 注册规则：精确时间在范围
        services.AddRule<ExactTimeRangeRuleSettings, ExactTimeRangeRuleSettingsControl>(
            "advancedtimeisland.exact_time_range",
            "精确时间在范围",
            "\uE4C4",
            settings =>
            {
                // “模式匹配”写法：如果 settings 不是 ExactTimeRangeRuleSettings 类型就返回 false；
                // 如果是，就把它强转并取名 s，后面直接用 s（不需要手动再写一次类型转换）。
                if (settings is not ExactTimeRangeRuleSettings s)
                    return false;

                // 字符串空或全是空格时直接判不满足，避免后面解析报错。
                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                // TryParse 系列方法：解析成功返回 true 并通过 out var 把结果放进变量；
                // 解析失败返回 false（|| 是“或”，左边为 true 就短路返回 false，不会继续执行右边）。
                if (!Helpers.UnixTimeHelper.TryParseExactTime(s.StartTime, out var startTime) ||
                    !Helpers.UnixTimeHelper.TryParseExactTime(s.EndTime, out var endTime))
                    return false;

                // 注意：所有时间判断都基于 GetCurrentTime()（即 ClassIsland 校时后的时间），而不是直接 DateTime.Now。
                var currentTime = GetCurrentTime();
                return currentTime >= startTime && currentTime <= endTime; // && 表示“同时满足”，含边界值
            }
        );

        // 【跨周期范围通用原理】（下面每年/每月/每天/每小时/每分钟规则都会用到）：
        // 如果用户填的“开始时间”比“结束时间”还晚（例如 22:00 ~ 次日 06:00，或者 12月31日 ~ 次年1月2日），
        // 直接比 now >= start && now <= end 永远是 false！
        // 解决办法：先判断 start > end，若成立说明区间“跨周期”：
        //   - 若当前时间 now 已经过了开始点（now >= start），就把结束点往后顺延一个周期（如 +1 天 / +1 年）；
        //   - 否则说明 now 处在“上一个周期跨过来的尾巴”里，把开始点往前挪一个周期（如 -1 天 / -1 年）。

        // 注册规则：每年时间范围 (MM-DD-hh-mm-ss)
        // 字符串格式为“月-日-时-分-秒”（例如 12-31-20-00-00）。先用 Split('-') 按短横线切成字符串数组，
        // 再用 int.TryParse 把每一段安全转成整数（用户填了非数字也不会抛异常，而是走 return false）。
        services.AddRule<YearlyTimeRangeRuleSettings, YearlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.yearly_time_range", // 规则唯一 ID（存进用户配置文件，切勿改动）
            "每年时间范围", // 界面显示名称
            "\uE304", // 图标字形码点（日历/时间类图标）
            settings => // settings 是宿主传进来的用户规则设置对象（静态类型为基类 object/接口）
            {
                if (settings is not YearlyTimeRangeRuleSettings s) // 类型不匹配（防御性检查）→ 返回 false
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 起止字符串为空
                    return false;

                var startParts = s.StartTime.Split('-'); // 按 '-' 分割开始字符串，如 "12-31-20-00-00" → ["12","31","20","00","00"]
                var endParts = s.EndTime.Split('-'); // 同样分割结束字符串
                if (startParts.Length < 5 || endParts.Length < 5) // 必须凑够 5 段（月/日/时/分/秒），少段说明格式不完整
                    return false;

                // 分别把开始时间的 5 段转成 int：parts[0] 月、parts[1] 日、parts[2] 时、parts[3] 分、parts[4] 秒。
                if (!int.TryParse(startParts[0], out int startMonth) ||
                    !int.TryParse(startParts[1], out int startDay) ||
                    !int.TryParse(startParts[2], out int startHour) ||
                    !int.TryParse(startParts[3], out int startMinute) ||
                    !int.TryParse(startParts[4], out int startSecond))
                    return false; // 任意一段不是合法整数就返回 false

                // 把结束时间的 5 段也分别转成 int。
                if (!int.TryParse(endParts[0], out int endMonth) ||
                    !int.TryParse(endParts[1], out int endDay) ||
                    !int.TryParse(endParts[2], out int endHour) ||
                    !int.TryParse(endParts[3], out int endMinute) ||
                    !int.TryParse(endParts[4], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                // 用今年的年份拼出今年的起止时刻（小月 31 号会自动钳制到月末，如 4 月 31 日 → 4 月 30 日）。
                // out var 在括号里直接声明两个变量接收结果；外层 ! 表示“构造失败则进入大括号”。
                if (!TryCreateYearlyRange(now.Year,
                        startMonth, startDay, startHour, startMinute, startSecond,
                        endMonth, endDay, endHour, endMinute, endSecond,
                        out var startTimeThisYear, out var endTimeThisYear))
                {
                    return false;
                }

                // LunarHelper.Compare(a, b) 比较两个时间先后：> 0 表示 start 在 end 之后（即跨年了）。
                if (LunarHelper.Compare(startTimeThisYear, endTimeThisYear) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisYear) >= 0) // 如果现在已经过了开始时刻
                        endTimeThisYear = LunarHelper.SolarAddYears(endTimeThisYear, 1); // 结束时刻顺延到明年（+1 年）
                    else
                        startTimeThisYear = LunarHelper.SolarAddYears(startTimeThisYear, -1); // 否则开始时刻往前挪到去年（-1 年）
                }

                return now >= startTimeThisYear && now <= endTimeThisYear; // 判断当前时间是否落在调整后的闭区间内
            }
        );

        // 注册规则：每月时间范围 (DD-hh-mm-ss)
        // 格式为“日-时-分-秒”，年份和月份取当前时间（now.Year, now.Month），跨月时自动加减月份。
        services.AddRule<MonthlyTimeRangeRuleSettings, MonthlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.monthly_time_range", // 规则唯一 ID
            "每月时间范围", // 显示名称
            "\uE336", // 图标字形
            settings =>
            {
                if (settings is not MonthlyTimeRangeRuleSettings s) // 检查并转换规则设置类型
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 空字符串检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 按 '-' 拆分开始时间（格式：日-时-分-秒）
                var endParts = s.EndTime.Split('-'); // 按 '-' 拆分结束时间
                if (startParts.Length < 4 || endParts.Length < 4) // 必须至少有 4 段（日/时/分/秒）
                    return false;

                // 解析开始时间的日、时、分、秒为整数。
                if (!int.TryParse(startParts[0], out int startDay) ||
                    !int.TryParse(startParts[1], out int startHour) ||
                    !int.TryParse(startParts[2], out int startMinute) ||
                    !int.TryParse(startParts[3], out int startSecond))
                    return false;

                // 解析结束时间的日、时、分、秒为整数。
                if (!int.TryParse(endParts[0], out int endDay) ||
                    !int.TryParse(endParts[1], out int endHour) ||
                    !int.TryParse(endParts[2], out int endMinute) ||
                    !int.TryParse(endParts[3], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                // 用当前的年和月构造本月的起止时间（小月 31 号自动变为月末最后一天）。
                if (!TryCreateMonthlyRange(now.Year, now.Month,
                        startDay, startHour, startMinute, startSecond,
                        endDay, endHour, endMinute, endSecond,
                        out var startTimeThisMonth, out var endTimeThisMonth))
                {
                    return false; // 时/分/秒越界等导致构造失败
                }

                // 跨月区间处理（如每月 30 日 ~ 次月 2 日，start > end）：按 now 所在位置顺延结束月或前推开始月。
                if (LunarHelper.Compare(startTimeThisMonth, endTimeThisMonth) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisMonth) >= 0)
                        endTimeThisMonth = LunarHelper.SolarAddMonths(endTimeThisMonth, 1); // 结束时间加 1 个月
                    else
                        startTimeThisMonth = LunarHelper.SolarAddMonths(startTimeThisMonth, -1); // 开始时间减 1 个月
                }

                return now >= startTimeThisMonth && now <= endTimeThisMonth; // 返回区间命中结果
            }
        );

        // 注册规则：每天时间范围 (hh-mm-ss)
        // 格式为“时-分-秒”，日期取今天；支持跨午夜区间（例如 22-00-00 ~ 06-00-00）。
        services.AddRule<DailyTimeRangeRuleSettings, DailyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.daily_time_range", // 规则唯一 ID
            "每天时间范围", // 显示名称
            "\uE322", // 时钟图标
            settings =>
            {
                if (settings is not DailyTimeRangeRuleSettings s) // 类型匹配并取出强类型对象 s
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 空值检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成 [时, 分, 秒]
                var endParts = s.EndTime.Split('-'); // 拆成 [时, 分, 秒]
                if (startParts.Length < 3 || endParts.Length < 3) // 不足 3 段说明缺项
                    return false;

                // 解析开始时分秒。
                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                // 解析结束时分秒。
                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetCurrentTime();
                // 用今天（now.Year, now.Month, now.Day）拼出今天的起止时间点（注意这里用 TryCreateDate 严格校验，越界即 false）。
                if (!TryCreateDate(now.Year, now.Month, now.Day, startHour, startMinute, startSecond, out var startTimeToday) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, endHour, endMinute, endSecond, out var endTimeToday))
                {
                    return false;
                }

                // 跨午夜处理：例如 22:00 ~ 06:00，开始时间大于结束时间。
                if (LunarHelper.Compare(startTimeToday, endTimeToday) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeToday) >= 0) // 现在是晚上（在 22 点之后）
                        endTimeToday = LunarHelper.SolarAddDays(endTimeToday, 1); // 结束时间推到“明天早上 6 点”
                    else // 现在是凌晨（在早上 6 点之前）
                        startTimeToday = LunarHelper.SolarAddDays(startTimeToday, -1); // 开始时间拉回“昨天晚上 10 点”
                }

                return now >= startTimeToday && now <= endTimeToday; // 最终区间判断
            }
        );

        // 注册规则：每小时时间范围 (mm-ss)
        // 格式为“分-秒”，小时取当前小时；例如 50-00 ~ 10-00 表示每小时第 50 分到下一小时第 10 分。
        services.AddRule<HourlyTimeRangeRuleSettings, HourlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.hourly_time_range", // 规则唯一 ID
            "每小时时间范围", // 显示名称
            "\uE4C4", // 图标字形
            settings =>
            {
                if (settings is not HourlyTimeRangeRuleSettings s) // 类型检查与转换
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成 [分, 秒]
                var endParts = s.EndTime.Split('-'); // 拆成 [分, 秒]
                if (startParts.Length < 2 || endParts.Length < 2) // 至少要有分和秒两段
                    return false;

                if (!int.TryParse(startParts[0], out int startMinute) || // 解析开始“分”
                    !int.TryParse(startParts[1], out int startSecond)) // 解析开始“秒”
                    return false;

                if (!int.TryParse(endParts[0], out int endMinute) || // 解析结束“分”
                    !int.TryParse(endParts[1], out int endSecond)) // 解析结束“秒”
                    return false;

                var now = GetCurrentTime();
                // 用当前小时 now.Hour 拼出本小时的起止时刻。
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, startMinute, startSecond, out var startTimeThisHour) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, endMinute, endSecond, out var endTimeThisHour))
                {
                    return false;
                }

                // 跨小时区间处理（例如第 50 分 ~ 下一小时第 10 分）。
                if (LunarHelper.Compare(startTimeThisHour, endTimeThisHour) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisHour) >= 0)
                        endTimeThisHour = LunarHelper.SolarAddHours(endTimeThisHour, 1); // 结束时间加 1 小时
                    else
                        startTimeThisHour = LunarHelper.SolarAddHours(startTimeThisHour, -1); // 开始时间减 1 小时
                }

                return now >= startTimeThisHour && now <= endTimeThisHour; // 判断 now 是否在区间内
            }
        );

        // 注册规则：每分钟时间范围 (ss)
        // 只需填秒数（0~59）：例如 50 ~ 10 表示每分钟第 50 秒到下一分钟第 10 秒。
        services.AddRule<MinutelyTimeRangeRuleSettings, MinutelyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.minutely_time_range", // 规则唯一 ID
            "每分钟时间范围", // 显示名称
            "\uF361", // 秒表/计时图标字形
            settings =>
            {
                if (settings is not MinutelyTimeRangeRuleSettings s) // 类型检查与转换
                    return false;

                // 这条规则只需填秒，字段名是 StartSecond / EndSecond（不需要 Split，直接就是纯数字字符串）。
                if (string.IsNullOrWhiteSpace(s.StartSecond) || string.IsNullOrWhiteSpace(s.EndSecond))
                    return false;

                if (!int.TryParse(s.StartSecond, out int startSecond) || // 把开始秒字符串解析为整数
                    !int.TryParse(s.EndSecond, out int endSecond)) // 把结束秒字符串解析为整数
                    return false;

                var now = GetCurrentTime();
                // 用当前“年-月-日 时:分”加上秒数，构造这一分钟内的起止时间点。
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, startSecond, out var startTimeThisMinute) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, endSecond, out var endTimeThisMinute))
                {
                    return false; // 例如秒数填了 75（>59），TryCreateDate 会判非法返回 false
                }

                if (startTimeThisMinute > endTimeThisMinute) // DateTime 可直接用 > 比较先后；大于表示跨分钟
                {
                    if (now >= startTimeThisMinute)
                        endTimeThisMinute = endTimeThisMinute.AddMinutes(1); // 结束时间加 1 分钟（进入下一分钟）
                    else
                        startTimeThisMinute = startTimeThisMinute.AddMinutes(-1); // 开始时间减 1 分钟（退回上一分钟）
                }

                return now >= startTimeThisMinute && now <= endTimeThisMinute; // 区间包含判断（闭区间）
            }
        );

        // 注册规则：在指定时间范围内（周期 + 范围表达式，例如 "1,3-5,7~11"）
        // 表达式解析逻辑较复杂，单独抽到了 SpecifiedTimeRangeHelper.Matches 里，保持本文件整洁。
        services.AddRule<SpecifiedTimeRangeRuleSettings, SpecifiedTimeRangeRuleSettingsControl>(
            "advancedtimeisland.specified_time_range", // 规则唯一 ID
            "在指定时间范围内", // 显示名称
            "\uE33C", // 图标字形
            settings =>
            {
                if (settings is not SpecifiedTimeRangeRuleSettings s) // 类型检查
                    return false;

                // s.Expression：范围表达式（如 "1,3-5,7~11" 表示第 1 段、第 3~5 段、第 7~11 段）；
                // s.Period：周期粒度（按分钟/小时/天等切分）；Matches 内部会按周期和当前时间精确比对。
                return SpecifiedTimeRangeHelper.Matches(s.Expression, s.Period, GetCurrentTime());
            }
        );

        // ========== 地方时条件（带经度设置）==========
        // 与前面的普通时间规则逻辑几乎一样，唯一区别是：
        //   1. 计算 now/currentTime 时套了一层 GetLocalSolarTime(GetCurrentTime(), s.Longitude)（先换算成当地太阳时）；
        //   2. 设置类里多了 Longitude（经度）属性。
        // 多出来的第 7 条是“地方时每周时间范围”，按星期几 + 时分秒判断（调用 WeekNumberHelper.IsInWeeklyRange）。

        if (Settings.EnableLocalSolarTime)
        {
            // 1. 地方时精确时间在范围
            services.AddRule<LocalSolarExactTimeRuleSettings, LocalSolarExactTimeRuleSettingsControl>(
            "advancedtimeisland.local_solar_exact_time_range", // 规则唯一 ID（地方时精确范围）
            "地方时精确时间在范围", // 界面显示名称
            "\uE4C4", // 图标字形
            settings =>
            {
                if (settings is not LocalSolarExactTimeRuleSettings s) // 类型检查并转换
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                // TryParseExactTime 把精确时间字符串解析为当天的起止 DateTime。
                if (!Helpers.UnixTimeHelper.TryParseExactTime(s.StartTime, out var startTime) ||
                    !Helpers.UnixTimeHelper.TryParseExactTime(s.EndTime, out var endTime))
                    return false;

                // 先取插件统一当前时间，再按规则里用户填写的经度 s.Longitude 换算成地方时。
                var currentTime = GetLocalSolarTime(GetCurrentTime(), s.Longitude);
                return currentTime >= startTime && currentTime <= endTime; // 判断地方时是否在精确时间范围内
            }
        );

        // 2. 地方时每年时间范围
        services.AddRule<LocalSolarYearlyTimeRangeRuleSettings, LocalSolarYearlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_yearly_time_range", // 规则唯一 ID
            "地方时每年时间范围", // 显示名称
            "\uE304", // 图标
            settings =>
            {
                if (settings is not LocalSolarYearlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 空值检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成月/日/时/分/秒 5 段
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 5 || endParts.Length < 5) // 段数不足判格式错误
                    return false;

                // 解析开始时间的月、日、时、分、秒。
                if (!int.TryParse(startParts[0], out int startMonth) ||
                    !int.TryParse(startParts[1], out int startDay) ||
                    !int.TryParse(startParts[2], out int startHour) ||
                    !int.TryParse(startParts[3], out int startMinute) ||
                    !int.TryParse(startParts[4], out int startSecond))
                    return false;

                // 解析结束时间的月、日、时、分、秒。
                if (!int.TryParse(endParts[0], out int endMonth) ||
                    !int.TryParse(endParts[1], out int endDay) ||
                    !int.TryParse(endParts[2], out int endHour) ||
                    !int.TryParse(endParts[3], out int endMinute) ||
                    !int.TryParse(endParts[4], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude); // 当前时间 → 换算成指定经度的地方时
                // 用地方时的年份 now.Year 构造起止日期（保证年界也按地方时走）。
                if (!TryCreateYearlyRange(now.Year,
                        startMonth, startDay, startHour, startMinute, startSecond,
                        endMonth, endDay, endHour, endMinute, endSecond,
                        out var startTimeThisYear, out var endTimeThisYear))
                {
                    return false;
                }

                // 跨年起止（start > end）：now 已过起点就把结束推到明年，否则把起点拉回去年。
                if (LunarHelper.Compare(startTimeThisYear, endTimeThisYear) > 0)
                {
                    if (LunarHelper.Compare(now, startTimeThisYear) >= 0)
                        endTimeThisYear = LunarHelper.SolarAddYears(endTimeThisYear, 1);
                    else
                        startTimeThisYear = LunarHelper.SolarAddYears(startTimeThisYear, -1);
                }

                return now >= startTimeThisYear && now <= endTimeThisYear; // 区间命中判断
            }
        );

        // 3. 地方时每月时间范围
        services.AddRule<LocalSolarMonthlyTimeRangeRuleSettings, LocalSolarMonthlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_monthly_time_range", // 规则唯一 ID
            "地方时每月时间范围", // 显示名称
            "\uE336", // 图标
            settings =>
            {
                if (settings is not LocalSolarMonthlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆分为日-时-分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 4 || endParts.Length < 4) // 需满足 4 段
                    return false;

                // 解析开始时间的日、时、分、秒。
                if (!int.TryParse(startParts[0], out int startDay) ||
                    !int.TryParse(startParts[1], out int startHour) ||
                    !int.TryParse(startParts[2], out int startMinute) ||
                    !int.TryParse(startParts[3], out int startSecond))
                    return false;

                // 解析结束时间的日、时、分、秒。
                if (!int.TryParse(endParts[0], out int endDay) ||
                    !int.TryParse(endParts[1], out int endHour) ||
                    !int.TryParse(endParts[2], out int endMinute) ||
                    !int.TryParse(endParts[3], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude); // 换算成地方时（年月日都以地方时为准）
                // 用地方时的年月构造本月起止时间（日期超上限自动钳制到月末）。
                if (!TryCreateMonthlyRange(now.Year, now.Month,
                        startDay, startHour, startMinute, startSecond,
                        endDay, endHour, endMinute, endSecond,
                        out var startTimeThisMonth, out var endTimeThisMonth))
                {
                    return false;
                }

                // 跨月区间（start > end）时顺延/回推一个月。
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
            "advancedtimeisland.local_solar_daily_time_range", // 规则唯一 ID
            "地方时每天时间范围", // 显示名称
            "\uE322", // 图标
            settings =>
            {
                if (settings is not LocalSolarDailyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆分为时-分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3) // 段数检查
                    return false;

                // 解析开始的时、分、秒。
                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                // 解析结束的时、分、秒。
                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude); // 换算成地方时
                // 用地方时的“今天”构造起止时刻（严格模式，时分秒越界返回 false）。
                if (!TryCreateDate(now.Year, now.Month, now.Day, startHour, startMinute, startSecond, out var startTimeToday) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, endHour, endMinute, endSecond, out var endTimeToday))
                {
                    return false;
                }

                // 跨午夜区间处理：调整结束到下一天或开始回前一天。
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
            "advancedtimeisland.local_solar_hourly_time_range", // 规则唯一 ID
            "地方时每小时时间范围", // 显示名称
            "\uE4C4", // 图标
            settings =>
            {
                if (settings is not LocalSolarHourlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆分为分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 2 || endParts.Length < 2) // 至少 2 段
                    return false;

                if (!int.TryParse(startParts[0], out int startMinute) || // 开始分
                    !int.TryParse(startParts[1], out int startSecond)) // 开始秒
                    return false;

                if (!int.TryParse(endParts[0], out int endMinute) || // 结束分
                    !int.TryParse(endParts[1], out int endSecond)) // 结束秒
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude); // 换算成地方时
                // 用地方时的当前小时 now.Hour 构造本小时内的起止时间。
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, startMinute, startSecond, out var startTimeThisHour) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, endMinute, endSecond, out var endTimeThisHour))
                {
                    return false;
                }

                // 跨小时区间调整（加减 1 小时）。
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
            "advancedtimeisland.local_solar_minutely_time_range", // 规则唯一 ID
            "地方时每分钟时间范围", // 显示名称
            "\uF361", // 图标
            settings =>
            {
                if (settings is not LocalSolarMinutelyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartSecond) || string.IsNullOrWhiteSpace(s.EndSecond)) // 秒数非空检查
                    return false;

                if (!int.TryParse(s.StartSecond, out int startSecond) || // 解析开始秒
                    !int.TryParse(s.EndSecond, out int endSecond)) // 解析结束秒
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude); // 换算成地方时
                // 用地方时的当前分钟构造起止秒点。
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, startSecond, out var startTimeThisMinute) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, now.Minute, endSecond, out var endTimeThisMinute))
                {
                    return false;
                }

                // 跨分钟区间：用 DateTime 自带的 AddMinutes 加减 1 分钟（不用 LunarHelper 也可以，效果一样）。
                if (startTimeThisMinute > endTimeThisMinute)
                {
                    if (now >= startTimeThisMinute)
                        endTimeThisMinute = endTimeThisMinute.AddMinutes(1); // 结束顺延 1 分钟
                    else
                        startTimeThisMinute = startTimeThisMinute.AddMinutes(-1); // 开始回退 1 分钟
                }

                return now >= startTimeThisMinute && now <= endTimeThisMinute;
            }
        );

        // 7. 地方时每周时间范围
        services.AddRule<LocalSolarWeeklyTimeRangeRuleSettings, LocalSolarWeeklyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.local_solar_weekly_time_range", // 规则唯一 ID
            "地方时每周时间范围", // 显示名称
            "\uE362", // 日历图标
            settings =>
            {
                if (settings is not LocalSolarWeeklyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆分开始时分秒（星期几存在 StartDayOfWeek 属性里）
                var endParts = s.EndTime.Split('-'); // 拆分结束时分秒（星期几存在 EndDayOfWeek 属性里）
                if (startParts.Length < 3 || endParts.Length < 3) // 3 段检查
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetLocalSolarTime(GetCurrentTime(), s.Longitude); // 先换算成地方时，星期几也随地方时变化
                // IsInWeeklyRange 参数依次为：当前时间、开始星期+时分秒、结束星期+时分秒；内部处理了跨周情况。
                return WeekNumberHelper.IsInWeeklyRange(
                    now,
                    s.StartDayOfWeek, startHour, startMinute, startSecond,
                    s.EndDayOfWeek, endHour, endMinute, endSecond);
            }
        );
        }

        // ========== 区时条件（带时区设置）==========
        // 与普通时间规则的区别仅在于：先调用 GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId) 换算成目标时区的区时，
        // 再做起止范围比较；设置类里用 TimeZoneId（时区 ID，如 "China Standard Time"）指定时区。

        if (Settings.EnableTimeZoneTime)
        {
            // 7. 区时精确时间在范围
        services.AddRule<TimeZoneExactTimeRuleSettings, TimeZoneExactTimeRuleSettingsControl>(
            "advancedtimeisland.time_zone_exact_time_range", // 规则唯一 ID
            "区时精确时间在范围", // 显示名称
            "\uE4C4", // 图标
            settings =>
            {
                if (settings is not TimeZoneExactTimeRuleSettings s) // 类型检查并转换
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                // 把用户填写的起止时间字符串解析成 DateTime。
                if (!Helpers.UnixTimeHelper.TryParseExactTime(s.StartTime, out var startTime) ||
                    !Helpers.UnixTimeHelper.TryParseExactTime(s.EndTime, out var endTime))
                    return false;

                // 把当前时间换算到规则设置的时区 s.TimeZoneId（例如 "Eastern Standard Time" 美国东部时间）。
                var currentTime = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId);
                return currentTime >= startTime && currentTime <= endTime; // 在目标时区下比较区间
            }
        );

        // 8. 区时每年时间范围
        services.AddRule<TimeZoneYearlyTimeRangeRuleSettings, TimeZoneYearlyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.time_zone_yearly_time_range", // 规则唯一 ID
            "区时每年时间范围", // 显示名称
            "\uE304", // 图标
            settings =>
            {
                if (settings is not TimeZoneYearlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 空值检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成 月-日-时-分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 5 || endParts.Length < 5) // 5 段格式校验
                    return false;

                // 解析开始时间的 5 个整数分量。
                if (!int.TryParse(startParts[0], out int startMonth) ||
                    !int.TryParse(startParts[1], out int startDay) ||
                    !int.TryParse(startParts[2], out int startHour) ||
                    !int.TryParse(startParts[3], out int startMinute) ||
                    !int.TryParse(startParts[4], out int startSecond))
                    return false;

                // 解析结束时间的 5 个整数分量。
                if (!int.TryParse(endParts[0], out int endMonth) ||
                    !int.TryParse(endParts[1], out int endDay) ||
                    !int.TryParse(endParts[2], out int endHour) ||
                    !int.TryParse(endParts[3], out int endMinute) ||
                    !int.TryParse(endParts[4], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId); // 换算成目标时区的当前时间
                // 用目标时区当前年份构造起止时刻（保证元旦跨年按目标时区算）。
                if (!TryCreateYearlyRange(now.Year,
                        startMonth, startDay, startHour, startMinute, startSecond,
                        endMonth, endDay, endHour, endMinute, endSecond,
                        out var startTimeThisYear, out var endTimeThisYear))
                {
                    return false;
                }

                // 跨年时（start > end）按 now 位置加 1 年结束或减 1 年开始。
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
            "advancedtimeisland.time_zone_monthly_time_range", // 规则唯一 ID
            "区时每月时间范围", // 显示名称
            "\uE336", // 图标
            settings =>
            {
                if (settings is not TimeZoneMonthlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成 日-时-分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 4 || endParts.Length < 4) // 4 段校验
                    return false;

                // 解析开始日、时、分、秒。
                if (!int.TryParse(startParts[0], out int startDay) ||
                    !int.TryParse(startParts[1], out int startHour) ||
                    !int.TryParse(startParts[2], out int startMinute) ||
                    !int.TryParse(startParts[3], out int startSecond))
                    return false;

                // 解析结束日、时、分、秒。
                if (!int.TryParse(endParts[0], out int endDay) ||
                    !int.TryParse(endParts[1], out int endHour) ||
                    !int.TryParse(endParts[2], out int endMinute) ||
                    !int.TryParse(endParts[3], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId); // 换算为目标时区时间
                // 按目标时区的年月构造本月起止时间。
                if (!TryCreateMonthlyRange(now.Year, now.Month,
                        startDay, startHour, startMinute, startSecond,
                        endDay, endHour, endMinute, endSecond,
                        out var startTimeThisMonth, out var endTimeThisMonth))
                {
                    return false;
                }

                // 跨月区间调整（结束加 1 月或开始减 1 月）。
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
            "advancedtimeisland.time_zone_daily_time_range", // 规则唯一 ID
            "区时每天时间范围", // 显示名称
            "\uE322", // 图标
            settings =>
            {
                if (settings is not TimeZoneDailyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成 时-分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3) // 3 段校验
                    return false;

                // 解析开始时分秒。
                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                // 解析结束时分秒。
                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId); // 换算为目标时区当前时间
                // 按目标时区的“今天”构造起止时刻。
                if (!TryCreateDate(now.Year, now.Month, now.Day, startHour, startMinute, startSecond, out var startTimeToday) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, endHour, endMinute, endSecond, out var endTimeToday))
                {
                    return false;
                }

                // 跨午夜区间（例如目标时区的 22:00 到次日 06:00）自动跨天调整。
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
            "advancedtimeisland.time_zone_hourly_time_range", // 规则唯一 ID
            "区时每小时时间范围", // 显示名称
            "\uE4C4", // 图标
            settings =>
            {
                if (settings is not TimeZoneHourlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成 分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 2 || endParts.Length < 2) // 2 段校验
                    return false;

                if (!int.TryParse(startParts[0], out int startMinute) || // 开始分
                    !int.TryParse(startParts[1], out int startSecond)) // 开始秒
                    return false;

                if (!int.TryParse(endParts[0], out int endMinute) || // 结束分
                    !int.TryParse(endParts[1], out int endSecond)) // 结束秒
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId); // 换算为目标时区时间
                // 用目标时区当前小时构造本小时内的起止点。
                if (!TryCreateDate(now.Year, now.Month, now.Day, now.Hour, startMinute, startSecond, out var startTimeThisHour) ||
                    !TryCreateDate(now.Year, now.Month, now.Day, now.Hour, endMinute, endSecond, out var endTimeThisHour))
                {
                    return false;
                }

                // 跨小时区间加减 1 小时调整。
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
            "advancedtimeisland.time_zone_weekly_time_range", // 规则唯一 ID
            "区时每周时间范围", // 显示名称
            "\uE362", // 图标
            settings =>
            {
                if (settings is not TimeZoneWeeklyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆成 时-分-秒
                var endParts = s.EndTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3) // 3 段校验
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) ||
                    !int.TryParse(startParts[1], out int startMinute) ||
                    !int.TryParse(startParts[2], out int startSecond))
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) ||
                    !int.TryParse(endParts[1], out int endMinute) ||
                    !int.TryParse(endParts[2], out int endSecond))
                    return false;

                var now = GetTimeZoneTime(GetCurrentTime(), s.TimeZoneId); // 目标时区的当前时间（连星期几一起换算过去）
                // 结合开始/结束星期枚举与时分秒判断是否在每周区间（含跨周支持）。
                return WeekNumberHelper.IsInWeeklyRange(
                    now,
                    s.StartDayOfWeek, startHour, startMinute, startSecond,
                    s.EndDayOfWeek, endHour, endMinute, endSecond);
            }
        );
        }

        // ========== 每周规则 ==========
        // StartTime / EndTime 仍是“时-分-秒”，具体星期几存在设置类的 StartDayOfWeek / EndDayOfWeek 属性里，
        // 统一交给 WeekNumberHelper.IsInWeeklyRange 判断（同样支持跨周区间，如周五 22:00 到周一 06:00）。

        // 注册规则：每周时间范围
        services.AddRule<WeeklyTimeRangeRuleSettings, WeeklyTimeRangeRuleSettingsControl>(
            "advancedtimeisland.weekly_time_range", // 规则唯一 ID
            "每周时间范围", // 显示名称
            "\uE362", // 图标字形
            settings =>
            {
                if (settings is not WeeklyTimeRangeRuleSettings s) // 类型检查并转换
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 非空检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆出开始“时-分-秒”
                var endParts = s.EndTime.Split('-'); // 拆出结束“时-分-秒”
                if (startParts.Length < 3 || endParts.Length < 3) // 必须 3 段
                    return false;

                if (!int.TryParse(startParts[0], out int startHour) || // 开始时
                    !int.TryParse(startParts[1], out int startMinute) || // 开始分
                    !int.TryParse(startParts[2], out int startSecond)) // 开始秒
                    return false;

                if (!int.TryParse(endParts[0], out int endHour) || // 结束时
                    !int.TryParse(endParts[1], out int endMinute) || // 结束分
                    !int.TryParse(endParts[2], out int endSecond)) // 结束秒
                    return false;

                var now = GetCurrentTime(); // 本地校时后的当前时间（StartDayOfWeek 是星期枚举，如 Monday）
                return WeekNumberHelper.IsInWeeklyRange(
                    now,
                    s.StartDayOfWeek, startHour, startMinute, startSecond, // 起点：星期几 + 时分秒
                    s.EndDayOfWeek, endHour, endMinute, endSecond); // 终点：星期几 + 时分秒
            }
        );

        // ========== 农历时间范围规则 ==========
        // 农历有“闰月”和大小月（29 或 30 天），所以设置里除了月/日，还有 IsLeapMonth（是否闰月）布尔属性。
        // LunarCalendarHelper.LunarToSolar 负责把农历日期转成公历（阳历）DateTime?（可空类型），
        // 若农历日期不存在（例如该月没有三十）会返回 null，用 == null 检查后再用 .Value 取实际值。
        // 外层 try-catch 是为了兜底农历库遇到超范围年份等情况抛出的异常，保证自动化求值不会把宿主搞崩。

        if (Settings.EnableLunarCalendar)
        {
            // 注册规则：农历精确时间范围
            services.AddRule<LunarExactTimeRangeRuleSettings, LunarExactTimeRangeRuleSettingsControl>(
            "advancedtimeisland.lunar_exact_time_in_range", // 规则唯一 ID
            "农历精确时间范围", // 显示名称
            "\uE354", // 图标字形
            settings =>
            {
                if (settings is not LunarExactTimeRangeRuleSettings s) // 类型检查
                    return false;

                // 农历年份限定在 1901~2101：农历库的数据表通常覆盖这个区间，超出范围转换不可靠。
                if (s.StartLunarYear < 1901 || s.StartLunarYear > 2101 ||
                    s.EndLunarYear < 1901 || s.EndLunarYear > 2101)
                    return false;

                // 农历月份 1~12，农历日期 1~30（农历一个月最多 30 天，没有 31 日）。
                if (s.StartLunarMonth < 1 || s.StartLunarMonth > 12 ||
                    s.EndLunarMonth < 1 || s.EndLunarMonth > 12 ||
                    s.StartLunarDay < 1 || s.StartLunarDay > 30 ||
                    s.EndLunarDay < 1 || s.EndLunarDay > 30)
                    return false;

                // 这条规则的“当天时分秒”存在 StartTargetTime / EndTargetTime 字段里（格式 hh-mm-ss）。
                if (string.IsNullOrWhiteSpace(s.StartTargetTime) || string.IsNullOrWhiteSpace(s.EndTargetTime))
                    return false;

                var startParts = s.StartTargetTime.Split('-'); // 拆分时-分-秒
                var endParts = s.EndTargetTime.Split('-');
                if (startParts.Length < 3 || endParts.Length < 3) // 3 段检查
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
                    // LunarToSolar 参数：农历年、农历月、是否闰月、农历日、时、分、秒 → 返回公历 DateTime?。
                    var startTime = LunarCalendarHelper.LunarToSolar(
                        s.StartLunarYear, s.StartLunarMonth, s.StartIsLeapMonth, s.StartLunarDay,
                        startHour, startMinute, startSecond);
                    var endTime = LunarCalendarHelper.LunarToSolar(
                        s.EndLunarYear, s.EndLunarMonth, s.EndIsLeapMonth, s.EndLunarDay,
                        endHour, endMinute, endSecond);

                    if (startTime == null || endTime == null)
                        return false; // 该农历日期实际不存在（比如非闰月设了闰月）→ 返回 false

                    // .Value：可空类型 DateTime? 确认非 null 后取出里面的 DateTime 值。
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
            "advancedtimeisland.lunar_yearly_time_in_range", // 规则唯一 ID
            "农历每年时间范围", // 显示名称
            "\uE354", // 图标
            settings =>
            {
                if (settings is not LunarYearlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (s.StartMonth < 1 || s.StartMonth > 12 || // 起始农历月 1~12
                    s.EndMonth < 1 || s.EndMonth > 12 || // 结束农历月 1~12
                    s.StartDay < 1 || s.StartDay > 30 || // 起始农历日 1~30
                    s.EndDay < 1 || s.EndDay > 30) // 结束农历日 1~30
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime)) // 时分秒字符串检查
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆开始时分秒
                var endParts = s.EndTime.Split('-'); // 拆结束时分秒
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
                    // 先根据公历 now 查出当前属于哪个“农历年”（春节前后农历年份和公历年份不同！）。
                    var lunarYear = LunarCalendarHelper.GetLunarYear(now);

                    // 用农历年 lunarYear 构造今年的起止公历时间点。
                    var startTimeThisYear = LunarCalendarHelper.LunarToSolar(
                        lunarYear, s.StartMonth, s.StartIsLeapMonth, s.StartDay,
                        startHour, startMinute, startSecond);
                    var endTimeThisYear = LunarCalendarHelper.LunarToSolar(
                        lunarYear, s.EndMonth, s.EndIsLeapMonth, s.EndDay,
                        endHour, endMinute, endSecond);

                    if (startTimeThisYear == null || endTimeThisYear == null)
                        return false; // 今年没有对应闰月/三十等导致转换失败

                    if (startTimeThisYear > endTimeThisYear) // 跨农历年区间（如腊月 ~ 正月）
                    {
                        if (now >= startTimeThisYear)
                        {
                            // 已在腊月之后：把结束时间按“下一个农历年”重新换算（不能简单 AddYears，因为春节日期每年不同！）。
                            var endTimeNextYear = LunarCalendarHelper.LunarToSolar(
                                lunarYear + 1, s.EndMonth, s.EndIsLeapMonth, s.EndDay,
                                endHour, endMinute, endSecond);
                            if (endTimeNextYear == null)
                                return false;
                            endTimeThisYear = endTimeNextYear;
                        }
                        else
                        {
                            // 尚在正月之前：把开始时间按“上一个农历年”重新换算。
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
            "advancedtimeisland.lunar_monthly_time_in_range", // 规则唯一 ID
            "农历每月时间范围", // 显示名称
            "\uE354", // 图标
            settings =>
            {
                if (settings is not LunarMonthlyTimeRangeRuleSettings s) // 类型检查
                    return false;

                if (s.StartDay < 1 || s.StartDay > 30 || // 农历日最大 30
                    s.EndDay < 1 || s.EndDay > 30)
                    return false;

                if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
                    return false;

                var startParts = s.StartTime.Split('-'); // 拆时-分-秒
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
                    // 取当前农历年、农历月，以及“当前这个月是不是闰月”。
                    var lunarYear = LunarCalendarHelper.GetLunarYear(now);
                    var lunarMonth = LunarCalendarHelper.GetLunarMonth(now);
                    var isLeapMonth = LunarCalendarHelper.IsLeapMonth(now);
                    // 查出当前农历月有多少天（29 天为小月，30 天为大月）。
                    var daysInMonth = LunarCalendarHelper.GetDaysInLunarMonth(lunarYear, lunarMonth);

                    // 小月只有 29 天，用户填 30 时自动钳制到 29（月末最后一天）。
                    var startDay = Math.Min(s.StartDay, daysInMonth);
                    var endDay = Math.Min(s.EndDay, daysInMonth);

                    // 把农历月日转成公历 DateTime?（注意 isLeapMonth 原样传入，匹配当前是否闰月）。
                    var startTimeThisMonth = LunarCalendarHelper.LunarToSolar(
                        lunarYear, lunarMonth, isLeapMonth, startDay,
                        startHour, startMinute, startSecond);
                    var endTimeThisMonth = LunarCalendarHelper.LunarToSolar(
                        lunarYear, lunarMonth, isLeapMonth, endDay,
                        endHour, endMinute, endSecond);

                    if (startTimeThisMonth == null || endTimeThisMonth == null)
                        return false;

                    if (startTimeThisMonth > endTimeThisMonth) // 跨农历月区间
                    {
                        if (now >= startTimeThisMonth)
                        {
                            // 计算“下一个农历月”（简化处理：相邻月直接进位，跨 12 月回到 1 月并加年）。
                            int nextMonth = lunarMonth + 1;
                            int nextYear = lunarYear;
                            bool nextIsLeap = false; // 跨月推算默认按非闰月查（若有闰月，相邻公历月相隔约 29.5 天，此处是近似农历月递推）
                            if (nextMonth > 12)
                            {
                                nextMonth = 1; // 12 月之后回到正月
                                nextYear++; // 农历年份加 1
                            }

                            // 下个月可能只有 29 天，结束日同样需要按下个月天数钳制。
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
                            // 往前推“上一个农历月”（月份 < 1 时借一年变 12 月）。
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
        // Unix 时间戳：从 1970-01-01 00:00:00 UTC 起经过的秒数（这里用 double 以保留小数精度）。
        // 好处是完全不受时区、夏令时、跨天跨月的影响，就是单纯比较两个数字大小。
        services.AddRule<UnixTimestampRangeRuleSettings, UnixTimestampRangeRuleSettingsControl>(
            "advancedtimeisland.unix_timestamp_range", // 规则唯一 ID
            "绝对时间范围", // 显示名称
            "\uE990", // 图标字形
            settings =>
            {
                if (settings is not UnixTimestampRangeRuleSettings s) // 类型检查
                    return false;

                var now = GetCurrentTime(); // 当前时间
                var currentTimestamp = UnixTimeHelper.ToUnixTimestampDouble(now); // 转成 Unix 秒级时间戳（double 带小数）

                // StartTimestamp / EndTimestamp 是用户设置的起止 Unix 时间戳（秒），直接比大小即可。
                return currentTimestamp >= s.StartTimestamp && currentTimestamp <= s.EndTimestamp;
            }
        );

        // ========== 触发器注册 ==========
        // 触发器（Trigger）是自动化的“发令枪”：条件规则是持续判断 true/false，
        // 而触发器是在指定时刻“到点触发一次”（或按间隔反复触发），然后执行绑定的行动（Action）。
        // AddTrigger 同样接收“触发器类 + 触发器设置控件类”两个泛型参数。

        // 注：最后两个日出/日落触发器共用同一个设置控件 SunEventTriggerSettingsControl（因为只需填偏移量等少量选项）。
        services.AddTrigger<ExactTimeTrigger, ExactTimeTriggerSettingsControl>(); // 精确时间触发：到具体日期时间点触发一次
        services.AddTrigger<YearlyTimeTrigger, YearlyTimeTriggerSettingsControl>(); // 每年触发：每年指定月日时分触发
        services.AddTrigger<MonthlyTimeTrigger, MonthlyTimeTriggerSettingsControl>(); // 每月触发：每月指定日时分触发
        services.AddTrigger<WeeklyTimeTrigger, WeeklyTimeTriggerSettingsControl>(); // 每周触发：每周指定星期和时分触发
        services.AddTrigger<DailyTimeTrigger, DailyTimeTriggerSettingsControl>(); // 每天触发：每天固定时刻触发（如下课提醒）
        services.AddTrigger<HourlyTimeTrigger, HourlyTimeTriggerSettingsControl>(); // 每小时触发：每小时的指定分秒触发
        services.AddTrigger<MinutelyTimeTrigger, MinutelyTimeTriggerSettingsControl>(); // 每分钟触发：每分钟的指定秒触发
        services.AddTrigger<UnixTimestampTrigger, UnixTimestampTriggerSettingsControl>(); // Unix 时间戳触发：到指定秒级时间戳触发
        services.AddTrigger<SunriseTimeTrigger, SunEventTriggerSettingsControl>(); // 日出触发：按当地经纬度算出当天日出时刻触发
        services.AddTrigger<SunsetTimeTrigger, SunEventTriggerSettingsControl>(); // 日落触发：按当地经纬度算出当天日落时刻触发

        if (Settings.EnableLunarCalendar) // 开关：启用农历后，额外注册以下农历触发器
        {
            services.AddTrigger<LunarExactTimeTrigger, LunarExactTimeTriggerSettingsControl>(); // 农历精确时刻（某农历年月日）触发
            services.AddTrigger<LunarYearlyTimeTrigger, LunarYearlyTimeTriggerSettingsControl>(); // 每年农历月日（如春节、生日）触发
            services.AddTrigger<LunarMonthlyTimeTrigger, LunarMonthlyTimeTriggerSettingsControl>(); // 每月农历某日触发
            services.AddTrigger<LunarLastDayTimeTrigger, LunarLastDayTimeTriggerSettingsControl>(); // 农历月末最后一天（廿九/三十）触发
        }

        if (Settings.EnableLocalSolarTime) // 开关：启用地方时后，注册按地方时触发的触发器
        {
            services.AddTrigger<LocalSolarExactTimeTrigger, LocalSolarExactTimeTriggerSettingsControl>(); // 地方时精确时刻触发
            services.AddTrigger<LocalSolarMonthlyTimeTrigger, LocalSolarMonthlyTimeTriggerSettingsControl>(); // 地方时每月触发
            services.AddTrigger<LocalSolarWeeklyTimeTrigger, LocalSolarWeeklyTimeTriggerSettingsControl>(); // 地方时每周触发
            services.AddTrigger<LocalSolarDailyTimeTrigger, LocalSolarDailyTimeTriggerSettingsControl>(); // 地方时每天触发
            services.AddTrigger<LocalSolarHourlyTimeTrigger, LocalSolarHourlyTimeTriggerSettingsControl>(); // 地方时每小时触发
            services.AddTrigger<LocalSolarMinutelyTimeTrigger, LocalSolarMinutelyTimeTriggerSettingsControl>(); // 地方时每分钟触发
        }

        if (Settings.EnableTimeZoneTime) // 开关：启用区时后，注册按指定时区区时触发的触发器
        {
            services.AddTrigger<TimeZoneExactTimeTrigger, TimeZoneExactTimeTriggerSettingsControl>(); // 区时精确时刻触发
            services.AddTrigger<TimeZoneYearlyTimeTrigger, TimeZoneYearlyTimeTriggerSettingsControl>(); // 区时每年触发
            services.AddTrigger<TimeZoneMonthlyTimeTrigger, TimeZoneMonthlyTimeTriggerSettingsControl>(); // 区时每月触发
            services.AddTrigger<TimeZoneWeeklyTimeTrigger, TimeZoneWeeklyTimeTriggerSettingsControl>(); // 区时每周触发
            services.AddTrigger<TimeZoneDailyTimeTrigger, TimeZoneDailyTimeTriggerSettingsControl>(); // 区时每天触发
            services.AddTrigger<TimeZoneHourlyTimeTrigger, TimeZoneHourlyTimeTriggerSettingsControl>(); // 区时每小时触发
        }

        // ========== 时间范围间隔触发触发器（已转正，始终注册） ==========
        // “间隔触发（Interval）”和普通触发器的区别：进入某个时间范围后，每隔 N 秒/分钟重复触发一次，直到离开范围。
        // 基础时间范围间隔触发
        services.AddTrigger<ExactTimeIntervalTrigger, ExactTimeIntervalTriggerSettingsControl>(); // 指定精确时间段内每隔 N 时间触发
        services.AddTrigger<YearlyTimeIntervalTrigger, YearlyTimeIntervalTriggerSettingsControl>(); // 每年指定月日时段内间隔触发
        services.AddTrigger<MonthlyTimeIntervalTrigger, MonthlyTimeIntervalTriggerSettingsControl>(); // 每月指定日时段内间隔触发
        services.AddTrigger<DailyTimeIntervalTrigger, DailyTimeIntervalTriggerSettingsControl>(); // 每天指定时段内（如上课时段）间隔触发
        services.AddTrigger<HourlyTimeIntervalTrigger, HourlyTimeIntervalTriggerSettingsControl>(); // 每小时指定分秒区间内间隔触发
        services.AddTrigger<MinutelyTimeIntervalTrigger, MinutelyTimeIntervalTriggerSettingsControl>(); // 每分钟指定秒区间内间隔触发
        services.AddTrigger<UnixTimestampIntervalTrigger, UnixTimestampIntervalTriggerSettingsControl>(); // Unix 时间戳区间内间隔触发

        // 地方时时间范围间隔触发
        if (Settings.EnableLocalSolarTime) // 开关：地方时功能开启时注册
        {
            services.AddTrigger<LocalSolarExactTimeIntervalTrigger, LocalSolarExactTimeIntervalTriggerSettingsControl>(); // 地方时精确区间间隔触发
            services.AddTrigger<LocalSolarYearlyTimeIntervalTrigger, LocalSolarYearlyTimeIntervalTriggerSettingsControl>(); // 地方时每年区间间隔触发
            services.AddTrigger<LocalSolarMonthlyTimeIntervalTrigger, LocalSolarMonthlyTimeIntervalTriggerSettingsControl>(); // 地方时每月区间间隔触发
            services.AddTrigger<LocalSolarDailyTimeIntervalTrigger, LocalSolarDailyTimeIntervalTriggerSettingsControl>(); // 地方时每天区间间隔触发
            services.AddTrigger<LocalSolarHourlyTimeIntervalTrigger, LocalSolarHourlyTimeIntervalTriggerSettingsControl>(); // 地方时每小时区间间隔触发
            services.AddTrigger<LocalSolarMinutelyTimeIntervalTrigger, LocalSolarMinutelyTimeIntervalTriggerSettingsControl>(); // 地方时每分钟区间间隔触发
        }

        // 区时时间范围间隔触发
        if (Settings.EnableTimeZoneTime) // 开关：区时功能开启时注册
        {
            services.AddTrigger<TimeZoneExactTimeIntervalTrigger, TimeZoneExactTimeIntervalTriggerSettingsControl>(); // 区时精确区间间隔触发
            services.AddTrigger<TimeZoneYearlyTimeIntervalTrigger, TimeZoneYearlyTimeIntervalTriggerSettingsControl>(); // 区时每年区间间隔触发
            services.AddTrigger<TimeZoneMonthlyTimeIntervalTrigger, TimeZoneMonthlyTimeIntervalTriggerSettingsControl>(); // 区时每月区间间隔触发
            services.AddTrigger<TimeZoneDailyTimeIntervalTrigger, TimeZoneDailyTimeIntervalTriggerSettingsControl>(); // 区时每天区间间隔触发
            services.AddTrigger<TimeZoneHourlyTimeIntervalTrigger, TimeZoneHourlyTimeIntervalTriggerSettingsControl>(); // 区时每小时区间间隔触发
        }

        // 农历时间范围间隔触发
        if (Settings.EnableLunarCalendar) // 开关：农历功能开启时注册
        {
            services.AddTrigger<LunarExactTimeIntervalTrigger, LunarExactTimeIntervalTriggerSettingsControl>(); // 农历精确区间间隔触发
            services.AddTrigger<LunarYearlyTimeIntervalTrigger, LunarYearlyTimeIntervalTriggerSettingsControl>(); // 农历每年区间间隔触发
            services.AddTrigger<LunarMonthlyTimeIntervalTrigger, LunarMonthlyTimeIntervalTriggerSettingsControl>(); // 农历每月区间间隔触发
        }

        // ========== 设置页注册 ==========
        // AddSettingsPage<T>()：把 T 页面加进 ClassIsland 设置窗口左侧导航。
        // 每个页面内部都有自己固定的页面 Guid / 特性 ID（注意不同页面之间绝不能重复）。

        services.AddSettingsPage<Views.Settings.AboutPage>(); // “关于”设置页（版本信息、开源许可、更新日志、问题反馈入口等）
        // 注册 AdvancedTimeIsland 导航分组，使"主设置"与"时间表悬浮窗"等页折叠在同一父节点下（仿 SystemTools）。
        // net8 兼容版 SDK 需 ≥ 2.0.1.1（该版本起 ClassIsland.Core 提供 AddSettingsPageGroup/GroupAttribute）。
        // 参数依次为：分组唯一 ID、分组图标字形、分组显示名称。
        services.AddSettingsPageGroup("advancedtimeisland.main", "\uE06F", "AdvancedTimeIsland");
        services.AddSettingsPage<Views.Settings.FloatingScheduleSettingsPage>(); // 悬浮时间表设置页（外观、层级、规则等总开关配置）
        // 【管理启用的功能】「小工具」页（时间格式转换 / 时间计算器 / 注释），默认关闭。
        //   是否注册在插件加载时决定，修改开关后需重启 ClassIsland 才能生效。
        if (Settings.EnableUtilities)
        {
            services.AddSettingsPage<Views.Settings.UtilitiesPage>(); // 小工具页（时间戳转换、时间加减计算器等）
        }
        services.AddSettingsPage<Views.Settings.AttendanceCalendarPage>(); // 考勤日历设置页（配置上课日历、节假日、调休等）
        services.AddSettingsPage<Views.Settings.DebugPage>(); // 调试选项页（DebugSettings 里各项调试开关的界面）
        // 幽灵页面：不出现在导航列表（hideDefault），用于取代那些已被删除的页面。
        services.AddSettingsPage<Views.Settings.GhostPage>(); // 幽灵占位页本体：显示“页面已移除/不可用”提示
        // 已删除的「女装」页面：保留原页面 ID 占位，导航到该页时显示 Ghost Page。
        services.AddSettingsPage<Views.Settings.WomenswearPage>(); // 占位类：类内部继承/复用 GhostPage 逻辑（防旧链接 404）
        // 已删除的「女装使用须知」页面：同样占位为 Ghost Page。
        services.AddSettingsPage<Views.Settings.WomenswearNoticePage>(); // 占位类：保留历史页面注册项防止异常
        services.AddSettingsPage<Views.Settings.HanfuPageTemplate>(); // 汉服页面基类模板（同时注册以便直接预览/复用）
        services.AddSettingsPage<Views.Settings.UsingPointerPage>(); // 指针（Pointer）使用说明页（调试/开发者向说明页）
        services.AddSettingsPage<Views.Settings.IssueFeedbackPage>(); // 问题反馈页（GitHub/GitCode Issue 跳转与徽章展示）
        // 已删除的「帧率折线图」/「帧率折线图分析」页面：保留原页面 ID 占位，导航到该页时显示 Ghost Page。
        //   仍需先开启「实验性功能」，并由「帧率折线」开关控制是否注册（默认关闭）。
        if (Settings.EnableExperimentalFeatures && Settings.EnableFpsChart)
        {
            services.AddSettingsPage<Views.Settings.FpsChartPage>(); // 帧率折线图页面（当前为占位实现）
            services.AddSettingsPage<Views.Settings.FpsChartAnalysisPage>(); // 帧率折线图分析页面（当前为占位实现）
        }

        // 【管理启用的功能】汉服页面与「汉服指南」标签页：需先开启「实验性功能」，并由「汉服指南」开关控制
        //   （默认开启）。关闭后这些页面不再注册（HanfuPageTemplate 模板不在此块内，始终注册），
        //   同时不再下载汉服 Markdown（见上方 HanfuMarkdownUpdater.Start 的调用条件）。
        if (Settings.EnableExperimentalFeatures && Settings.EnableHanfuGuide)
        {
            // ==================== 汉服热门形制与指南专页（按用户常用程度排列） ====================
            services.AddSettingsPage<Views.Settings.HanfuPage>(); // 汉服指南主页（形制导航总入口）
            services.AddSettingsPage<Views.Settings.MamianQunCeZhePage>(); // 马面裙·侧褶款专页
            services.AddSettingsPage<Views.Settings.MamianQunBaiZhePage>(); // 马面裙·百迭款专页
            services.AddSettingsPage<Views.Settings.BeiZiPage>(); // 褙子形制专页
            services.AddSettingsPage<Views.Settings.QiXiongPage>(); // 齐胸裙形制专页
            services.AddSettingsPage<Views.Settings.QiXiongTopPage>(); // 齐胸上衣搭配专页
            services.AddSettingsPage<Views.Settings.QiXiongJiaoYuQunPage>(); // 齐胸交窬裙专页
            services.AddSettingsPage<Views.Settings.RuQunPage>(); // 襦裙形制总页
            services.AddSettingsPage<Views.Settings.ZhuYaoMingStylePage>(); // 主腰（明制内衣形制）专页
            services.AddSettingsPage<Views.Settings.TieliMingStylePage>(); // 贴里（明制）形制专页
            services.AddSettingsPage<Views.Settings.TieliMingStyleMalePage>(); // 贴里（明制男装）专页
            services.AddSettingsPage<Views.Settings.BaiDieQunPage>(); // 百迭裙形制专页
            services.AddSettingsPage<Views.Settings.BaiDieQunMalePage>(); // 百迭裙男装专页
            services.AddSettingsPage<Views.Settings.DuanShanAoShuLingPage>(); // 短衫袄·竖领款专页
            services.AddSettingsPage<Views.Settings.DuanShanAoJiaoLingPage>(); // 短衫袄·交领款专页
            services.AddSettingsPage<Views.Settings.ChangShanAoShuLingPage>(); // 长衫袄·竖领款专页
            services.AddSettingsPage<Views.Settings.ChangShanAoJiaoLingPage>(); // 长衫袄·交领款专页
            // —— 汉服选购指南、避坑与知识科普页面 ——
            services.AddSettingsPage<Views.Settings.HanfuPointNorthPage>(); // 汉服“南北”知识/指北科普页
            services.AddSettingsPage<Views.Settings.NanNvTongYongHanFuZhiBei>(); // 男女通用汉服指南页
            services.AddSettingsPage<Views.Settings.MaMianQunMale>(); // 男款马面裙专页
            services.AddSettingsPage<Views.Settings.ManZheQunMalePage>(); // 男款满褶裙专页
            services.AddSettingsPage<Views.Settings.SongMoPage>(); // 宋抹（宋制内衣）专页
            services.AddSettingsPage<Views.Settings.JiaHao>(); // “加号”汉服知识专页
            services.AddSettingsPage<Views.Settings.HanfuXuanGouZhiNanPage>(); // 汉服选购指南页（新手挑形制/尺码参考）
            services.AddSettingsPage<Views.Settings.HanfuIssuesPage>(); // 汉服常见问题/疑问解答页

            // ==================== 以下按类名拼音首字母 A~C 顺序注册的汉服形制专页 ====================
            // 命名规律：部件名拼音 + 领型/袖型拼音 + 朝代后缀（Songzhi=宋制、Tangzhi=唐制、Mingstyle=明制、Jinzhi=晋制、Hanzhi=汉制、Xianqinzhi=先秦制）。
            services.AddSettingsPage<Views.Settings.AoShanJiaolingSongzhiPage>(); // 宋制·交领袄衫
            services.AddSettingsPage<Views.Settings.AoShanJiaolingTangzhiPage>(); // 唐制·交领袄衫
            services.AddSettingsPage<Views.Settings.AoShanYuanlingSongzhiPage>(); // 宋制·圆领袄衫
            services.AddSettingsPage<Views.Settings.AoShanYuanlingTangzhiPage>(); // 唐制·圆领袄衫
            services.AddSettingsPage<Views.Settings.AoShanZhilingSongzhiPage>(); // 宋制·直领袄衫
            services.AddSettingsPage<Views.Settings.BaidiequnJinweiheSongzhiPage>(); // 宋制·百迭裙（金尾合款）专页
            services.AddSettingsPage<Views.Settings.BaidiequnTuohoukuanSongzhiPage>(); // 宋制·百迭裙（拖后款）专页
            services.AddSettingsPage<Views.Settings.BanbiTangzhiPage>(); // 唐制·半臂专页
            services.AddSettingsPage<Views.Settings.BanxiuJinzhiPage>(); // 晋制·半袖专页
            services.AddSettingsPage<Views.Settings.BanxiuqunruBixiJinzhiPage>(); // 晋制·半袖裙襦（敝膝款）专页
            services.AddSettingsPage<Views.Settings.BanxiuqunruDonghanshiJinzhiPage>(); // 晋制·半袖裙襦（东汉式）专页
            services.AddSettingsPage<Views.Settings.BaofuSongzhiPage>(); // 宋制·袍服专页
            services.AddSettingsPage<Views.Settings.BeixinBeisongshiSongzhiPage>(); // 宋制·背心（北宋式）专页
            services.AddSettingsPage<Views.Settings.BeixinNansongshiSongzhiPage>(); // 宋制·背心（南宋式）专页
            services.AddSettingsPage<Views.Settings.BeixinSongzhiPage>(); // 宋制·背心专页
            services.AddSettingsPage<Views.Settings.BeiziTangzhiPage>(); // 唐制·褙子专页
            services.AddSettingsPage<Views.Settings.BijiaBeixinMingstyleMalePage>(); // 明制·比甲背心（男款）专页
            services.AddSettingsPage<Views.Settings.BijiaBeixinMingstylePage>(); // 明制·比甲背心（女款）专页
            services.AddSettingsPage<Views.Settings.BuziBufuMingstylePage>(); // 明制·补子补服专页
            // 长袄衫系列（ChangaoShan 开头）：覆盖北宋、南宋、交领、圆领、直领、立领等不同朝代与领型组合。
            services.AddSettingsPage<Views.Settings.ChangaoShanBeisongshiSongzhiPage>(); // 宋制·长袄衫（北宋式）
            services.AddSettingsPage<Views.Settings.ChangaoShanJiaolingSongzhiPage>(); // 宋制·长袄衫（交领）
            services.AddSettingsPage<Views.Settings.ChangaoShanJiaolingTangzhiPage>(); // 唐制·长袄衫（交领）
            services.AddSettingsPage<Views.Settings.ChangaoShanNansongshiSongzhiPage>(); // 宋制·长袄衫（南宋式）
            services.AddSettingsPage<Views.Settings.ChangaoShanYuanlingSongzhiPage>(); // 宋制·长袄衫（圆领）
            services.AddSettingsPage<Views.Settings.ChangaoShanYuanlingTangzhiPage>(); // 唐制·长袄衫（圆领）
            services.AddSettingsPage<Views.Settings.ChangaoShanZhilingSongzhiPage>(); // 宋制·长袄衫（直领）
            services.AddSettingsPage<Views.Settings.ChangaoShanZhilingTangzhiPage>(); // 唐制·长袄衫（直领）
            // 长褙子 / 长襦 / 长衫袄 / 长袖 / 长衣 系列
            services.AddSettingsPage<Views.Settings.ChangbeiziMingstylePage>(); // 明制·长褙子专页
            services.AddSettingsPage<Views.Settings.ChangbeiziSongzhiPage>(); // 宋制·长褙子专页
            services.AddSettingsPage<Views.Settings.ChangruDanyiXianqinzhiPage>(); // 先秦制·长襦（单衣式）专页
            services.AddSettingsPage<Views.Settings.ChangruFuyiXianqinzhiPage>(); // 先秦制·长襦（复衣式）专页
            services.AddSettingsPage<Views.Settings.ChangruJiayiXianqinzhiPage>(); // 先秦制·长襦（夹衣式）专页
            services.AddSettingsPage<Views.Settings.ChangruQujushiHanzhiPage>(); // 汉制·长襦（曲裾式）专页
            services.AddSettingsPage<Views.Settings.ChangruZhijushiHanzhiPage>(); // 汉制·长襦（直裾式）专页
            // 长衫袄（ChangshanAo）方领 / 圆领 / 直领（均为明制）
            services.AddSettingsPage<Views.Settings.ChangshanAoFanglingMingstylePage>(); // 明制·长衫袄（方领）
            services.AddSettingsPage<Views.Settings.ChangshanAoYuanlingMingstylePage>(); // 明制·长衫袄（圆领）
            services.AddSettingsPage<Views.Settings.ChangshanAoZhilingMingstylePage>(); // 明制·长衫袄（直领）
            // 长袖、长衣、长禧大袖、朝服、臣袍臣褙子等形制专页
            services.AddSettingsPage<Views.Settings.ChangxiuTangzhiPage>(); // 唐制·长袖形制专页
            services.AddSettingsPage<Views.Settings.ChangyiMingstyleMalePage>(); // 明制·长衣（男款）专页
            services.AddSettingsPage<Views.Settings.ChangyiMingstylePage>(); // 明制·长衣专页
            services.AddSettingsPage<Views.Settings.ChangyiSongzhiMalePage>(); // 宋制·长衣（男款）专页
            services.AddSettingsPage<Views.Settings.ChangyiSongzhiPage>(); // 宋制·长衣专页
            services.AddSettingsPage<Views.Settings.ChangxiDaxiJinzhiPage>(); // 晋制·长系大袖形制专页
            services.AddSettingsPage<Views.Settings.ChaofuFutouMingstylePage>(); // 明制·朝服（配幞头）专页
            services.AddSettingsPage<Views.Settings.ChaofuTangzhiPage>(); // 唐制·朝服专页
            services.AddSettingsPage<Views.Settings.ChenpaoChenbeiziSongzhiPage>(); // 宋制·臣袍臣褙子专页
            // D 字母开头形制：大胡、裆宋裤、单衣、道服、道袍、大袖、翟冠、翟衣、短袄衫 等
            services.AddSettingsPage<Views.Settings.DahuMingstylePage>(); // 明制·大胡形制专页
            services.AddSettingsPage<Views.Settings.DangSongkuSongzhiPage>(); // 宋制·裆宋裤专页
            services.AddSettingsPage<Views.Settings.DanyiBixiJinzhiPage>(); // 晋制·单衣（配敝膝）专页
            services.AddSettingsPage<Views.Settings.DanyiHanzhiPage>(); // 汉制·单衣专页
            services.AddSettingsPage<Views.Settings.DaofuMingstylePage>(); // 明制·道服专页
            services.AddSettingsPage<Views.Settings.DaofuSongzhiPage>(); // 宋制·道服专页
            services.AddSettingsPage<Views.Settings.DaopaoMingstylePage>(); // 明制·道袍专页（明代流行男装）
            services.AddSettingsPage<Views.Settings.DaxiulianshangTangzhiPage>(); // 唐制·大袖连裳专页
            services.AddSettingsPage<Views.Settings.DaxiuqunruTangzhiPage>(); // 唐制·大袖裙襦专页
            services.AddSettingsPage<Views.Settings.DaxiushanXiapeiMingstylePage>(); // 明制·大袖衫配霞帔专页
            services.AddSettingsPage<Views.Settings.DaxiuyiHengpeiXiapeiSongzhiPage>(); // 宋制·大袖衣配横帔霞帔专页
            services.AddSettingsPage<Views.Settings.DiguanMingstylePage>(); // 明制·翟冠专页
            services.AddSettingsPage<Views.Settings.DiyiMingstylePage>(); // 明制·翟衣专页
            services.AddSettingsPage<Views.Settings.DuanaoShanBeisongshiSongzhiPage>(); // 宋制·短袄衫（北宋式）专页
            services.AddSettingsPage<Views.Settings.DuanaoShanJiaolingSongzhiPage>(); // 宋制·短袄衫（交领）专页
            services.AddSettingsPage<Views.Settings.DuanaoShanNansongshiSongzhiPage>(); // 宋制·短袄衫（南宋式）专页
            services.AddSettingsPage<Views.Settings.DuanshanAoFanglingMingstylePage>(); // 明制·短衫袄（方领）专页
            services.AddSettingsPage<Views.Settings.DuanshanAoYuanlingMingstylePage>(); // 明制·短衫袄（圆领）专页
            services.AddSettingsPage<Views.Settings.DuanshanAoZhilingMingstylePage>(); // 明制·短衫袄（直领）专页
            // F ~ H 字母开头形制：复衣、公服、衮冕、襕衫、合袖/抹胸、黄升墨胸、惠衣 等
            services.AddSettingsPage<Views.Settings.FuyiHanzhiPage>(); // 汉制·复衣专页
            services.AddSettingsPage<Views.Settings.GongfuLiangguanMingstylePage>(); // 明制·公服（配梁冠）专页
            services.AddSettingsPage<Views.Settings.GongfuSongzhiPage>(); // 宋制·公服专页
            services.AddSettingsPage<Views.Settings.GongfuTangzhiPage>(); // 唐制·公服专页
            services.AddSettingsPage<Views.Settings.GunmianSongzhiPage>(); // 宋制·衮冕专页
            services.AddSettingsPage<Views.Settings.GunmianTangzhiPage>(); // 唐制·衮冕专页
            services.AddSettingsPage<Views.Settings.HanshanAoziJiaolingTangzhiPage>(); // 唐制·汗衫袄子（交领）专页
            services.AddSettingsPage<Views.Settings.HanshanAoziYuanlingTangzhiPage>(); // 唐制·汗衫袄子（圆领）专页
            services.AddSettingsPage<Views.Settings.HexiuMoxiuMingstylePage>(); // 明制·合袖/抹袖形制专页
            services.AddSettingsPage<Views.Settings.HexiuMoxiuSongzhiMalePage>(); // 宋制·合袖/抹袖（男款）专页
            services.AddSettingsPage<Views.Settings.HexiuMoxiuSongzhiPage>(); // 宋制·合袖/抹袖专页
            services.AddSettingsPage<Views.Settings.HuangshengmoxiongSongzhiPage>(); // 宋制·黄升墨胸专页
            services.AddSettingsPage<Views.Settings.HuiyiSongzhiPage>(); // 宋制·惠衣专页
            services.AddSettingsPage<Views.Settings.HuiyiTangzhiPage>(); // 唐制·惠衣专页
            // ==================== 以下按类名拼音首字母 J~Z 顺序注册的汉服形制专页 ====================
            // 交窬裙（Jiaoyuqun，又写作交嵛裙）：唐代及晋代常见裙型，这里有唐制多款式、汉制与晋制变体。
            services.AddSettingsPage<Views.Settings.JiaoyuqunDuanqunYaoqunTangzhiPage>(); // 唐制·交窬裙（短裙/腰裙）专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunHanzhiPage>(); // 汉制·交窬裙专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunLongqunTangzhiPage>(); // 唐制·交窬裙（笼裙）专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunPandaishiTangzhiPage>(); // 唐制·交窬裙（披帛式）专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunQunchenqunTangzhiPage>(); // 唐制·交窬裙（裙衬裙）专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunShoushengkuanTangzhiPage>(); // 唐制·交窬裙（收省款）专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunSongzhiPage>(); // 宋制·交窬裙专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunWuyuanqunJinzhiPage>(); // 晋制·交窬裙（五色裙）专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunXianqinzhiPage>(); // 先秦制·交窬裙专页
            services.AddSettingsPage<Views.Settings.JiaoyuqunYouyuanqunJinzhiPage>(); // 晋制·交窬裙（有缘裙）专页
            // 夹衣、祭服、裤装（裤/裈：开裆裤、满褶裤、裈裤等）
            services.AddSettingsPage<Views.Settings.JiayiHanzhiPage>(); // 汉制·夹衣专页
            services.AddSettingsPage<Views.Settings.JifuSongzhiPage>(); // 宋制·祭服专页
            services.AddSettingsPage<Views.Settings.JifuTangzhiPage>(); // 唐制·祭服专页
            services.AddSettingsPage<Views.Settings.KuKaidangkuSongzhiMalePage>(); // 宋制·裤（开裆裤，男款）专页
            services.AddSettingsPage<Views.Settings.KuKaidangkuSongzhiPage>(); // 宋制·裤（开裆裤）专页
            services.AddSettingsPage<Views.Settings.KuMingstyleMalePage>(); // 明制·裤（男款）专页
            services.AddSettingsPage<Views.Settings.KuMingstylePage>(); // 明制·裤专页
            services.AddSettingsPage<Views.Settings.KunHedangkuSongzhiMalePage>(); // 宋制·裈（合裆裤，男款）专页
            services.AddSettingsPage<Views.Settings.KunHedangkuSongzhiPage>(); // 宋制·裈（合裆裤）专页
            services.AddSettingsPage<Views.Settings.KunKuJinzhiPage>(); // 晋制·裈裤专页
            services.AddSettingsPage<Views.Settings.KunKuTangzhiMalePage>(); // 唐制·裈裤（男款）专页
            services.AddSettingsPage<Views.Settings.KunKuTangzhiPage>(); // 唐制·裈裤专页
            services.AddSettingsPage<Views.Settings.KunKuXianqinzhiPage>(); // 先秦制·裈裤专页
            // 襕袍/襕衫（Lanshan/Lanpao：唐宋明经典男装袍服）、两裆、两片裙
            services.AddSettingsPage<Views.Settings.LanpaoLanshanTangzhiPage>(); // 唐制·襕袍/襕衫专页
            services.AddSettingsPage<Views.Settings.LanshanLanpaoMingstylePage>(); // 明制·襕衫/襕袍专页
            services.AddSettingsPage<Views.Settings.LanshanSongzhiPage>(); // 宋制·襕衫专页
            services.AddSettingsPage<Views.Settings.LiangdangJinzhiPage>(); // 晋制·两裆专页
            services.AddSettingsPage<Views.Settings.LiangpianqunSongzhiPage>(); // 宋制·两片裙专页
            // 满褶裙、冕服、陌腹/袜腹、木屐、佩子/帔子、披袄、披衫、披风、皮袍 等（M ~ P 段）
            services.AddSettingsPage<Views.Settings.ManzhequnPage>(); // 满褶裙专页
            services.AddSettingsPage<Views.Settings.MianfuMingstylePage>(); // 明制·冕服专页
            services.AddSettingsPage<Views.Settings.MoruMofuTangzhiPage>(); // 唐制·陌腹/抹腹专页
            services.AddSettingsPage<Views.Settings.MujiMuxieJinzhiPage>(); // 晋制·木屐/木鞋专页
            services.AddSettingsPage<Views.Settings.PeiziJiapeiziPiboTangzhiPage>(); // 唐制·帔子（夹帔子/披帛）专页
            services.AddSettingsPage<Views.Settings.PeiziJinzhiPage>(); // 晋制·帔子专页
            services.AddSettingsPage<Views.Settings.PiAoMingstylePage>(); // 明制·披袄专页
            services.AddSettingsPage<Views.Settings.PiaoPishanTangzhiPage>(); // 唐制·飘/披衫专页
            services.AddSettingsPage<Views.Settings.PifengMingstyleMalePage>(); // 明制·披风（男款）专页
            services.AddSettingsPage<Views.Settings.PifengMingstylePage>(); // 明制·披风专页
            services.AddSettingsPage<Views.Settings.PipaoPishanTangzhiPage>(); // 唐制·皮袍/披衫专页
            // 裙/裤膝、襦（晋制）、三襴/三繎、三裥裙、衫袄（明制）、衫入（晋制袖型）、深衣、通天冠服、腰带（Q ~ Y 段前部）
            services.AddSettingsPage<Views.Settings.QunxiKuxiJinzhiPage>(); // 晋制·裙膝/裤膝专页
            services.AddSettingsPage<Views.Settings.RuJinzhiPage>(); // 晋制·襦专页
            services.AddSettingsPage<Views.Settings.SanchanSanchuanSongzhiPage>(); // 宋制·三襂/三襴形制专页
            services.AddSettingsPage<Views.Settings.SanjianqunDuojianqunTangzhiPage>(); // 唐制·三裥裙/多裥裙专页
            services.AddSettingsPage<Views.Settings.SanjianqunSongzhiPage>(); // 宋制·三裥裙专页
            services.AddSettingsPage<Views.Settings.ShanAoJiaolingMingstylePage>(); // 明制·衫袄（交领）专页
            services.AddSettingsPage<Views.Settings.ShanAoYuanlingMingstylePage>(); // 明制·衫袄（圆领）专页
            // 晋制“衫入”系列：垂胡袖、大袖、曲领、窄袖/直袖、直领等不同袖型领型组合
            services.AddSettingsPage<Views.Settings.ShanruChuihuxiuJinzhiPage>(); // 晋制·衫入（垂胡袖）
            services.AddSettingsPage<Views.Settings.ShanruDaxiuJinzhiPage>(); // 晋制·衫入（大袖）
            services.AddSettingsPage<Views.Settings.ShanruQulingJinzhiPage>(); // 晋制·衫入（曲领）
            services.AddSettingsPage<Views.Settings.ShanruZhaixiuZhixiuJinzhiPage>(); // 晋制·衫入（窄袖/直袖）
            services.AddSettingsPage<Views.Settings.ShanruZhilingJinzhiPage>(); // 晋制·衫入（直领）
            services.AddSettingsPage<Views.Settings.ShenyiDadaiFujinMingstylePage>(); // 明制·深衣（配大带/复巾）专页
            services.AddSettingsPage<Views.Settings.ShenyiDadaiFujinSongzhiPage>(); // 宋制·深衣（配大带/复巾）专页
            services.AddSettingsPage<Views.Settings.TongtianguanfuTangzhiPage>(); // 唐制·通天冠服专页
            services.AddSettingsPage<Views.Settings.YaodaiTangzhiPage>(); // 唐制·腰带专页
            services.AddSettingsPage<Views.Settings.YefuMingstylePage>(); // 明制·野服专页
            services.AddSettingsPage<Views.Settings.YisaMingstylePage>(); // 明制·曳撒专页
            services.AddSettingsPage<Views.Settings.YuanlingjuyiMingstylePage>(); // 明制·圆领居衣专页
            // 圆领袍（Yuanlingpao）大家族：宋制阔袍、宋制襕袍/衫、明制衫（男女款）、唐制缺胯袍、宋制袍、纻丝等
            services.AddSettingsPage<Views.Settings.YuanlingpaoKuipaoSongzhiPage>(); // 宋制·圆领袍（阔袍）专页
            services.AddSettingsPage<Views.Settings.YuanlingpaoLanpaoshanSongzhiPage>(); // 宋制·圆领袍（襕袍/襕衫）专页
            services.AddSettingsPage<Views.Settings.YuanlingpaoShanMingstyleMalePage>(); // 明制·圆领袍衫（男款）专页
            services.AddSettingsPage<Views.Settings.YuanlingpaoShanMingstylePage>(); // 明制·圆领袍衫专页
            services.AddSettingsPage<Views.Settings.YuanlingpaoshanQuekuapaoshanTangzhiPage>(); // 唐制·圆领袍衫（缺胯袍衫）专页
            services.AddSettingsPage<Views.Settings.YuanlingpaoSongzhiPage>(); // 宋制·圆领袍专页
            services.AddSettingsPage<Views.Settings.YudiSongzhiPage>(); // 宋制·褕翟/羽翟专页
            services.AddSettingsPage<Views.Settings.YunjianMingstylePage>(); // 明制·云肩专页
            services.AddSettingsPage<Views.Settings.YupaoTangzhiPage>(); // 唐制·袍服专页
            services.AddSettingsPage<Views.Settings.YuxiuTangzhiPage>(); // 唐制·羽袖/窄袖专页
            // Z 字母收尾：罩甲、帔衫/戏衫、直裰、直身（后几款为明代士庶常见便服/道服类形制）
            services.AddSettingsPage<Views.Settings.ZhaojiaMingstylePage>(); // 明制·罩甲专页
            services.AddSettingsPage<Views.Settings.XiShanJinzhiPage>(); // 晋制·戏衫/细衫专页
            services.AddSettingsPage<Views.Settings.ZhiduoMingstylePage>(); // 明制·直裰专页
            services.AddSettingsPage<Views.Settings.ZhishenMingstylePage>(); // 明制·直身专页
        }

        // ========== 自动化行动（Action）注册 ==========
        // 行动是触发器/规则触发后真正执行的操作（例如“同步 ClassIsland 时间”“设置悬浮时间表”）。
        // 没有第二个泛型参数的重载表示该行动使用默认设置界面（不需要自定义控件）。

        services.AddAction<Automation.Actions.SyncClassIslandTimeAction>(); // 行动：把 ClassIsland 内部时间强制同步/校准一次
        // 行动：设置悬浮时间表（比如自动开启/关闭悬浮窗、切换层级等），带专属设置面板控件。
        services.AddAction<Automation.Actions.SetFloatingScheduleAction, Automation.Actions.SetFloatingScheduleActionSettingsControl>();

        // ========== 新增条件：星座、节气、生肖、节日 ==========
        if (Settings.EnableXingZuo) // 开关：启用星座功能才注册此规则
        {
            services.AddRule<XingZuoRuleSettings, XingZuoRuleSettingsControl>(
                "advancedtimeisland.xingzuo", // 规则唯一 ID
                "当前星座是", // 规则显示名称
                "\uF05B", // 星星图标字形
                settings =>
                {
                    if (settings is not XingZuoRuleSettings s) // 类型检查并转换
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetXingZuo)) // 用户没选目标星座则直接不成立
                        return false;

                    var now = GetCurrentTime();
                    var currentXingZuo = LunarHelper.GetXingZuo(now); // 根据月日计算今天的星座名（如“白羊座”）
                    return currentXingZuo == s.TargetXingZuo; // 字符串相等比较（== 对 string 比较内容）
                }
            );
        }

        if (Settings.EnableJieQi) // 开关：启用节气功能才注册此规则
        {
            services.AddRule<JieQiRuleSettings, JieQiRuleSettingsControl>(
                "advancedtimeisland.jieqi", // 规则唯一 ID
                "当前节气是", // 显示名称
                "\uF44F", // 叶子图标字形
                settings =>
                {
                    if (settings is not JieQiRuleSettings s)
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetJieQi)) // 未选节气则判 false
                        return false;

                    var now = GetCurrentTime();
                    var currentJieQi = LunarHelper.GetJieQi(now); // 获取今天所处的节气名（非节气日当天返回空串或最近节气名，取决于实现）
                    return currentJieQi == s.TargetJieQi; // 比对是否等于用户选中的节气
                }
            );
        }

        if (Settings.EnableShengXiao) // 开关：启用生肖功能才注册此规则
        {
            services.AddRule<ShengXiaoRuleSettings, ShengXiaoRuleSettingsControl>(
                "advancedtimeisland.shengxiao", // 规则唯一 ID
                "当前生肖是", // 显示名称
                "\uE05D", // 生肖图标字形
                settings =>
                {
                    if (settings is not ShengXiaoRuleSettings s)
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetShengXiao)) // 目标生肖非空校验
                        return false;

                    var now = GetCurrentTime();
                    var currentShengXiao = LunarHelper.GetCurrentShengXiao(now); // 取当前农历年的生肖（如“龙”“蛇”）
                    return currentShengXiao == s.TargetShengXiao;
                }
            );
        }

        if (Settings.EnableFestival) // 开关：启用节日功能才注册此规则
        {
            services.AddRule<FestivalRuleSettings, FestivalRuleSettingsControl>(
                "advancedtimeisland.festival", // 规则唯一 ID
                "当前节日是", // 显示名称
                "\uE8ED", // 礼物图标字形
                settings =>
                {
                    if (settings is not FestivalRuleSettings s)
                        return false;

                    if (string.IsNullOrWhiteSpace(s.TargetFestival)) // 未选目标节日直接返回 false
                        return false;

                    var now = GetCurrentTime();
                    var currentFestival = GetCurrentFestival(now); // 查表得到今天的节日简称（如“春节”；非节日为 null/空）
                    // StartsWith(前缀匹配)：TargetFestival 格式类似“春节 正月初一”，所以用“节日名 + 空格”判断属于哪个节日。
                    return s.TargetFestival.StartsWith(currentFestival + " ");
                }
            );
        }

        // ========== AB 周 ==========
        // 学期开始日自动取自宿主（ClassIsland 单周开始时间），以其为第 1 周第 1 天，
        // A 单周固定为奇数组（第 1、3、5… 周），B 双周为偶数组。
        // 与其他时间规则组合使用，可实现“A 单周做语文周测、B 双周做数学周测”这类隔周轮换的提醒。
        services.AddRule<ABWeekRuleSettings, ABWeekRuleSettingsControl>(
            "advancedtimeisland.ab_week", // 规则唯一 ID
            "AB 周", // 显示名称
            "\uE362", // 日历图标
            settings =>
            {
                if (settings is not ABWeekRuleSettings s) // 类型检查
                    return false;

                var semesterStartDate = SemesterStartService.CurrentSemesterStartDate; // 从宿主获取学期开始日
                if (semesterStartDate == null)
                    return false;

                var now = GetCurrentTime(); // 使用宿主校时后的当前时间
                if (!WeekNumberHelper.TryGetABWeek(
                        now, semesterStartDate.Value, out _, out var isAWeek)) // 早于学期开始日视为不成立
                    return false;

                return isAWeek == s.ExpectAWeek; // 当前周类型与“判断当前为”一致时成立
            }
        );

        // ========== 接管宿主内置「是否日出/日落」条件 ==========
        // 接管（覆盖）宿主规则的思路：
        //   1. 先从宿主全局规则字典 IRulesetService.Rules 里移除原来的同 Id 规则；
        //   2. 再用“一模一样的规则 Id”注册我们自己的版本（规则名称、图标、判定委托 SunDayNightRuleEvaluator.IsSatisfied）。
        // 因为 Id 没变，用户以前配好的自动化条目不会失效、无需迁移；
        // 同时 SunDayNightRuleHandlerService 作为托管服务负责刷新时间缓存。
        IRulesetService.Rules.Remove(SunDayNightRuleHandlerService.RuleId); // 用规则 Id 把宿主原版规则从字典中移除
        // 方法组转换（Method Group Conversion）：最后一个参数直接传 SunDayNightRuleEvaluator.IsSatisfied 方法名而不加括号，
        // 表示“把这个方法本身作为委托（回调函数）交出去，等以后需要判断时再调用它”。
        services.AddRule<SunDayNightRuleSettings, SunDayNightRuleSettingsControl>(
            SunDayNightRuleHandlerService.RuleId, // 直接复用原宿主规则的 Id 常量
            "当前处于白昼/黑夜", // 显示名称（与原版含义一致，但按插件经纬度算）
            "\uE706", // 太阳/昼夜图标
            SunDayNightRuleEvaluator.IsSatisfied); // 判定委托：调用自定义的静态求值方法
        services.AddHostedService<SunDayNightRuleHandlerService>(); // 日出日落判定后台刷新服务（定时更新缓存的天亮/天黑状态）

        // ========== SuperAutoIsland Blockly 积木注册 ==========
        // 应用启动后（所有插件加载完毕）把本插件的行动与规则注册为 Blockly 积木。
        SaiBlockRegistrar.Register(); // SAI 是第三方自动化插件，这里让它在宿主加载完后把本插件功能暴露为可视化积木块
    }

    /// <summary>
    /// 查询某一天对应的节日名称（找不到则返回空字符串 ""）。
    /// 由于自动化规则可能每秒甚至更高频地调用，这里做了“按天缓存”（记忆化）：同一天内第二次调用直接返回缓存结果。
    /// </summary>
    private string GetCurrentFestival(DateTime date)
    {
        // 节日只取决于日期（自动化规则高频求值），同一天内结果不变，记忆化避免反复农历转换与建表。
        var day = date.Date; // .Date 把时分秒清零，只保留年月日，方便比较“是不是同一天”
        if (_festivalCacheDate == day) // 如果上次缓存的日期就是今天（不管过没过半夜 12 点，只要日期没变）
        {
            return _festivalCacheName; // 直接返回上次算好的节日名，省掉下面几百行建表和农历换算
        }

        // List<T>：可动态增删元素的列表。尖括号里 (string Name, DateTime Date) 是“值元组”类型，
        // 相当于一个轻量级小包裹，里面装两个字段：Name（节日名）和 Date（对应公历日期）。
        var festivals = new List<(string Name, DateTime Date)>();

        // 国际节日 / 固定月日节日：new DateTime(年, 月, 日) 只传三个参数时，时分秒默认是 00:00:00。
        festivals.Add(("元旦", new DateTime(date.Year, 1, 1))); // 元旦：1 月 1 日（用 date.Year 保证年份跟着传入日期走）
        festivals.Add(("妇女节", new DateTime(date.Year, 3, 8))); // 国际妇女节：3 月 8 日
        festivals.Add(("植树节", new DateTime(date.Year, 3, 12))); // 植树节：3 月 12 日
        festivals.Add(("劳动节", new DateTime(date.Year, 5, 1))); // 劳动节：5 月 1 日
        festivals.Add(("儿童节", new DateTime(date.Year, 6, 1))); // 儿童节：6 月 1 日
        festivals.Add(("教师节", new DateTime(date.Year, 9, 10))); // 教师节：9 月 10 日
        festivals.Add(("清明节", GetQingMingDate(date.Year))); // 清明节：公历 4 月 4 或 5 日（调专门方法算节气）
        festivals.Add(("冬至", GetDongZhiDate(date.Year))); // 冬至：既是二十四节气之一也常被视为节日，公历 12 月 21~23 日

        // 中国传统节日（农历）：先把公历 date 包装成农历库的 Solar 对象，再取出它对应的农历年份 lunarYear。
        var solar = Lunar.Solar.FromDate(date); // Lunar 是第三方农历库命名空间；Solar 表示阳历/公历对象
        var lunarYear = solar.Lunar.Year; // .Lunar 拿到对应的阴历对象，.Year 是其农历年份（春节后才进新农历年）
        festivals.Add(("春节", LunarToSolar(lunarYear, 1, 1))); // 春节：农历正月初一
        festivals.Add(("元宵节", LunarToSolar(lunarYear, 1, 15))); // 元宵节：农历正月十五
        festivals.Add(("寒食节", GetQingMingDate(date.Year).AddDays(-1))); // 寒食节：传统在清明前一天（AddDays(-1) 表示减一天）
        festivals.Add(("端午节", LunarToSolar(lunarYear, 5, 5))); // 端午节：农历五月初五
        festivals.Add(("七夕节", LunarToSolar(lunarYear, 7, 7))); // 七夕节：农历七月初七
        festivals.Add(("中元节", LunarToSolar(lunarYear, 7, 15))); // 中元节：农历七月十五
        festivals.Add(("中秋节", LunarToSolar(lunarYear, 8, 15))); // 中秋节：农历八月十五
        festivals.Add(("重阳节", LunarToSolar(lunarYear, 9, 9))); // 重阳节：农历九月初九
        festivals.Add(("腊八节", LunarToSolar(lunarYear, 12, 8))); // 腊八节：农历腊月初八（12 月为腊月）
        festivals.Add(("小年", LunarToSolar(lunarYear, 12, 23))); // 小年：农历腊月二十三（北方小年）
        festivals.Add(("除夕", GetChuXiDate(lunarYear))); // 除夕：下一农历年正月初一的前一天

        // 红色节日（近现代纪念节日，均按公历固定月日计算）
        festivals.Add(("二七纪念日", new DateTime(date.Year, 2, 7))); // 京汉铁路工人大罢工纪念日：2 月 7 日
        festivals.Add(("学雷锋纪念日", new DateTime(date.Year, 3, 5))); // 学雷锋纪念日：3 月 5 日
        festivals.Add(("五四青年节", new DateTime(date.Year, 5, 4))); // 五四青年节：5 月 4 日
        festivals.Add(("七一建党节", new DateTime(date.Year, 7, 1))); // 建党节：7 月 1 日
        festivals.Add(("八一建军节", new DateTime(date.Year, 8, 1))); // 建军节：8 月 1 日
        festivals.Add(("中国人民抗日战争胜利纪念日", new DateTime(date.Year, 9, 3))); // 抗战胜利纪念日：9 月 3 日
        festivals.Add(("九一八事变纪念日", new DateTime(date.Year, 9, 18))); // 九一八事变纪念日：9 月 18 日
        festivals.Add(("烈士纪念日", new DateTime(date.Year, 9, 30))); // 烈士纪念日：9 月 30 日
        festivals.Add(("十一国庆节", new DateTime(date.Year, 10, 1))); // 国庆节：10 月 1 日
        festivals.Add(("中国工农红军长征胜利纪念日", new DateTime(date.Year, 10, 22))); // 长征胜利纪念日：10 月 22 日
        festivals.Add(("南京大屠杀死难者国家公祭日", new DateTime(date.Year, 12, 13))); // 国家公祭日：12 月 13 日

        // FirstOrDefault：返回列表中第一个满足“日期等于今天”的节日；如果都不匹配，返回默认元组（Name 为 null）。
        // 后续规则判断用 currentFestival + " "（null 拼字符串会得到 " "，不会抛异常），因此找不到节日时不会匹配任何节日名。
        var currentDate = date.Date;
        var matchedFestival = festivals.FirstOrDefault(f => f.Date.Date == currentDate);
        _festivalCacheDate = day; // 把本次计算的日期存进缓存日期字段
        _festivalCacheName = matchedFestival.Name; // 把查到的节日名（或 null）存进缓存名称字段
        return _festivalCacheName; // 返回结果（下一次同一天再调用就直接走开头的缓存分支了）
    }

    /// <summary>
    /// 计算某年“清明节”的公历日期（清明是节气，通常在 4 月 4 日或 4 月 5 日）。
    /// 原理：用农历库看当年 4 月 4 日是不是“清明”节气，是则取 4 日，否则取 5 日。
    /// </summary>
    private DateTime GetQingMingDate(int year)
    {
        // FromYmdHms 参数：年、月、日、时、分、秒；只传前 3 个可选参数时后 3 个默认 0（即 4 月 4 日 00:00:00）。
        var solar = Lunar.Solar.FromYmdHms(year, 4, 4);
        var jieQi = solar.Lunar.JieQi; // 取该公历日对应的农历节气名（字符串，如“清明”；当天不是交节日时返回空或特定标识）
        if (jieQi == "清明") return new DateTime(year, 4, 4); // 若 4 月 4 日当天正好是清明交节，则清明为 4 月 4 日
        return new DateTime(year, 4, 5); // 否则按常规取 4 月 5 日
    }

    /// <summary>
    /// 计算某年“冬至”的公历日期（冬至通常在 12 月 21、22 或 23 日，依次检查哪一天是冬至节气）。
    /// </summary>
    private DateTime GetDongZhiDate(int year)
    {
        // 依次试探 12 月 21 日、22 日、23 日哪一天的节气是“冬至”。
        var solar = Lunar.Solar.FromYmdHms(year, 12, 21); // 先构造 12 月 21 日公历对象
        var jieQi = solar.Lunar.JieQi; // 查它的节气
        if (jieQi == "冬至") return new DateTime(year, 12, 21); // 是冬至则返回 12 月 21 日
        solar = Lunar.Solar.FromYmdHms(year, 12, 22); // 不是则再试 12 月 22 日
        jieQi = solar.Lunar.JieQi; // 重新读取节气属性
        if (jieQi == "冬至") return new DateTime(year, 12, 22); // 是则返回 12 月 22 日
        return new DateTime(year, 12, 23); // 21、22 都不是，就只能是 12 月 23 日
    }

    /// <summary>
    /// 农历转公历的小工具：成功返回公历日期（时分秒为 0），失败返回 DateTime.MaxValue（最大值日期，不可能匹配今天）。
    /// </summary>
    private DateTime LunarToSolar(int lunarYear, int lunarMonth, int lunarDay)
    {
        try
        {
            var lunar = Lunar.Lunar.FromYmdHms(lunarYear, lunarMonth, lunarDay); // 构造农历对象（这里 Lunar.Lunar 中第一个 Lunar 是命名空间，第二个是类）
            var solar = lunar.Solar; // 从农历对象拿到换算好的公历（Solar）对象
            return new DateTime(solar.Year, solar.Month, solar.Day); // 提取年月日数字，重新组装成干净的 C# DateTime（时分秒为 0）
        }
        catch
        {
            return DateTime.MaxValue; // 转换出错返回最大日期（公元 9999 年底），确保不会等于今天，从而不被误认为节日
        }
    }

    /// <summary>
    /// 计算“除夕”：除夕就是下一农历年正月初一的前一天（注意腊月可能是 29 天也可能是 30 天，所以不能简单加 29 天）。
    /// </summary>
    private DateTime GetChuXiDate(int lunarYear)
    {
        try
        {
            var nextYearLunar = Lunar.Lunar.FromYmdHms(lunarYear + 1, 1, 1); // 找下一个农历年的正月初一（大年初一）
            var nextYearSolar = nextYearLunar.Solar; // 转成对应的公历日期
            var nextYearDate = new DateTime(nextYearSolar.Year, nextYearSolar.Month, nextYearSolar.Day); // 取出公历年月日
            return nextYearDate.AddDays(-1); // 大年初一再往前减 1 天，就是除夕！（自动处理腊月 29/30 天大小月）
        }
        catch
        {
            return DateTime.MaxValue;
        }
    }

    /// <summary>
    /// 向全局 Avalonia 应用样式表添加一条样式：让所有 Button 按钮在鼠标悬停时显示“手型光标”。
    /// </summary>
    private void RegisterButtonPointerCursorStyle()
    {
        if (Avalonia.Application.Current != null)
        {
            // x.OfType<Button>() 是 Avalonia 样式选择器语法，表示“匹配所有 Button 类型控件”。
            // Setter 表示设置器：把 Control.CursorProperty 属性设为 StandardCursorType.Hand（手型）。
            var buttonStyle = new Style(x => x.OfType<Button>())
            {
                Setters =
                {
                    new Setter(Control.CursorProperty, new Cursor(StandardCursorType.Hand))
                }
            };
            // 把创建好的样式对象塞进全局 Application.Styles 集合末尾；Avalonia 立即生效，所有 Button 悬停变手型。
            Avalonia.Application.Current.Styles.Add(buttonStyle);
        }
    }
}



