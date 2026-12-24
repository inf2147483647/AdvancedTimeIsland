using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using DutyIsland.Interface.Models.Duty;
using DutyIsland.Interface.Models.Notification;
using DutyIsland.Interface.Models.Profile;
using DutyIsland.Interface.Models.Rolling;
using DutyIsland.Interface.Models.Worker;
using DutyIsland.Interface.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdvancedTimeIsland.Services;

/// <summary>
/// DutyIsland（lrs2187.duty）值日表公共接口的适配服务层。
/// <para>
/// 只做「读取 + 转发」，不含界面与自动化：把 DutyIsland.Interface 的 <see cref="IPublicDutyPlanService"/>
/// （CurrentDutyPlan / Profile / RefreshDutyPlan）与宿主侧 <see cref="IDutyPlanService"/> 的
/// 事件（WhenRefreshDutyPlan / WhenDutyPlanChanged / OnDutyJobAutoNotificationEvent）包装成
/// 与 DutyIsland 类型解耦的不可变快照和普通事件，供插件其余部分（悬浮窗、自动化等）按需消费。
/// </para>
/// <para>
/// 接入方式：宿主在插件加载时把 <see cref="IDutyPlanService"/> 单例注册进 DI 容器
/// （DutyPlanService），因此通过 <see cref="IAppHost.TryGetService{T}"/> 直接取同一进程内的实现，
/// 不走 IPC。未安装/未启用 DutyIsland 时 <see cref="IsAvailable"/> 保持 false，静默降级。
/// </para>
/// <para>
/// 线程约定：DutyIsland 的事件在其值日表刷新线程（通常为 UI 线程）触发，本服务转发的事件也在
/// 同一线程触发；<see cref="CurrentPlan"/> 返回不可变快照，可跨线程安全读取。
/// </para>
/// </summary>
public sealed class DutyIslandBridgeService : IHostedService, IDisposable
{
    /// <summary>DutyIsland 插件 Id（见其 manifest.yml）。</summary>
    private const string DutyIslandPluginId = "lrs2187.duty";

    private static readonly TimeSpan AttachRetryInterval = TimeSpan.FromSeconds(2);
    private const int AttachMaxRetryAttempts = 30;

    private readonly ILogger<DutyIslandBridgeService> _logger;

    private IDutyPlanService? _service;
    private CancellationTokenSource? _retryCts;
    private bool _subscribedAppStarted;
    private bool _stopped;

    private DutyIslandPlanSnapshot? _currentPlan;
    private string _lastSignature = NoPlanSignature;
    private const string NoPlanSignature = "<no-plan>";

    public DutyIslandBridgeService(ILogger<DutyIslandBridgeService> logger)
    {
        _logger = logger;
    }

    /// <summary>DutyIsland 是否已安装、启用并成功接入其值日表服务。</summary>
    public bool IsAvailable => _service != null;

    /// <summary>
    /// 最近一次同步得到的当前值日表快照（无活动值日表或未接入时为 null）。
    /// 快照不可变，可在任意线程读取；接入成功、切换值日表或值日内容变化时更新。
    /// </summary>
    public DutyIslandPlanSnapshot? CurrentPlan => Volatile.Read(ref _currentPlan);

    /// <summary>接入状态变化（接入成功 / 断开）。</summary>
    public event EventHandler? AvailabilityChanged;

    /// <summary>
    /// 当前值日表变化：切换了值日表，或当前值日表的任务 / 值日生内容发生变化。
    /// 参数为变化后的快照（无活动值日表时为 null）。在 DutyIsland 事件所在线程触发。
    /// </summary>
    public event EventHandler<DutyIslandPlanSnapshot?>? CurrentPlanChanged;

    /// <summary>
    /// DutyIsland 自动提醒事件（模板项配置了自动提醒且到达提醒时间）。
    /// 标题 / 正文已按 DutyIsland 的 %j（任务名）与 %n（值日生）占位符渲染好。
    /// </summary>
    public event EventHandler<DutyIslandAutoNotificationEventArgs>? AutoNotification;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _retryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            AppBase.Current.AppStarted += OnAppStarted;
            _subscribedAppStarted = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "DutyIsland 适配层订阅 AppStarted 失败（忽略）");
        }

        // 宿主可能在 StartAsync 时已完成插件注册：先直接试一次
        if (!TryAttach())
        {
            _ = RetryAttachAsync(_retryCts.Token);
        }
        else
        {
            UnsubscribeAppStarted();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        try
        {
            _retryCts?.Cancel();
        }
        catch
        {
            // 忽略
        }

        UnsubscribeAppStarted();
        DetachService();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        try
        {
            _retryCts?.Cancel();
            _retryCts?.Dispose();
        }
        catch
        {
            // 忽略
        }
    }

    // ========== 对外方法（DutyIsland 公共接口的透传）==========

    /// <summary>
    /// 主动刷新当前值日表（等价于 <see cref="IPublicDutyPlanService.RefreshDutyPlan"/>）。
    /// 返回 false 表示未接入 DutyIsland 或调用失败。
    /// </summary>
    public bool TryRefreshPlan()
    {
        var service = _service;
        if (service == null)
        {
            return false;
        }

        try
        {
            service.RefreshDutyPlan();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "调用 DutyIsland RefreshDutyPlan 失败");
            return false;
        }
    }

    /// <summary>
    /// 读取档案快照（值日表列表 / 模板 / 执行者 / 轮换设置）。未接入或读取失败返回 null。
    /// </summary>
    public DutyIslandProfileSnapshot? GetProfileSnapshot()
    {
        var service = _service;
        if (service == null)
        {
            return null;
        }

        try
        {
            return BuildProfileSnapshot(service);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取 DutyIsland 档案快照失败");
            return null;
        }
    }

    /// <summary>
    /// 获取指定任务的执行者文本（等价于 <see cref="IDutyPlanService.GetWorkersContent"/> 的无回滚版本）。
    /// 未接入返回 null；接入但当前无值日表或无该任务时返回 DutyIsland 的占位文本 "???"。
    /// </summary>
    public string? GetWorkersContent(Guid jobGuid, string connectorString = "、")
    {
        var service = _service;
        if (service == null)
        {
            return null;
        }

        try
        {
            return service.GetWorkersContent(jobGuid, new FallbackSettings(), connectorString);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "调用 DutyIsland GetWorkersContent 失败");
            return null;
        }
    }

    // ========== 接入 / 断开 ==========

    private void OnAppStarted(object? sender, EventArgs e)
    {
        if (TryAttach())
        {
            UnsubscribeAppStarted();
        }
    }

    private async Task RetryAttachAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < AttachMaxRetryAttempts; attempt++)
        {
            try
            {
                await Task.Delay(AttachRetryInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_stopped || _service != null)
            {
                return;
            }

            bool attached;
            try
            {
                // 切回 UI 线程接入：DutyIsland 的数据集合由 UI 线程维护
                attached = await Dispatcher.UIThread.InvokeAsync(TryAttach);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "DutyIsland 适配层重试接入调度失败（忽略）");
                attached = false;
            }

            if (attached)
            {
                UnsubscribeAppStarted();
                return;
            }
        }

        _logger.LogDebug("DutyIsland 适配层等待超时：未检测到已启用且提供值日表服务的 DutyIsland");
    }

    private bool TryAttach()
    {
        if (_service != null)
        {
            return true;
        }

        if (_stopped || !IsDutyIslandEnabled())
        {
            return false;
        }

        try
        {
            var service = IAppHost.TryGetService<IDutyPlanService>();
            if (service == null)
            {
                return false;
            }

            _service = service;
            service.WhenDutyPlanChanged += OnDutyPlanChanged;
            service.WhenRefreshDutyPlan += OnDutyPlanRefreshed;
            service.OnDutyJobAutoNotificationEvent += OnDutyJobAutoNotification;

            _logger.LogInformation("已接入 DutyIsland 值日表公共接口（{PluginId}）", DutyIslandPluginId);

            RebuildSnapshot(forceNotify: true);

            var plan = CurrentPlan;
            if (plan != null)
            {
                var jobsText = string.Join("；", plan.Jobs.Select(job => $"{job.JobName}[{job.WorkersText}]"));
                _logger.LogInformation(
                    "DutyIsland 当前值日表：{PlanName}（模板：{TemplateName}，{JobCount} 个任务：{JobsText}）",
                    plan.PlanName, plan.TemplateName, plan.Jobs.Count, jobsText);
            }
            else
            {
                _logger.LogInformation("DutyIsland 当前没有活动值日表");
            }

            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "接入 DutyIsland 值日表接口失败");
            return false;
        }
    }

    private void DetachService()
    {
        var service = _service;
        if (service == null)
        {
            return;
        }

        _service = null;
        try
        {
            service.WhenDutyPlanChanged -= OnDutyPlanChanged;
            service.WhenRefreshDutyPlan -= OnDutyPlanRefreshed;
            service.OnDutyJobAutoNotificationEvent -= OnDutyJobAutoNotification;
        }
        catch
        {
            // 忽略
        }

        _lastSignature = NoPlanSignature;
        Volatile.Write(ref _currentPlan, null);
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UnsubscribeAppStarted()
    {
        if (!_subscribedAppStarted)
        {
            return;
        }

        _subscribedAppStarted = false;
        try
        {
            AppBase.Current.AppStarted -= OnAppStarted;
        }
        catch
        {
            // 忽略
        }
    }

    private static bool IsDutyIslandEnabled()
    {
        try
        {
            return IPluginService.LoadedPlugins.Any(info =>
                info.Manifest.Id == DutyIslandPluginId && info.IsEnabled);
        }
        catch
        {
            return false;
        }
    }

    // ========== 事件转发与快照构建 ==========

    private void OnDutyPlanChanged(object? sender, EventArgs e) => RebuildSnapshot(forceNotify: true);

    private void OnDutyPlanRefreshed(object? sender, EventArgs e) => RebuildSnapshot(forceNotify: false);

    private void OnDutyJobAutoNotification(object? sender, AutoNotificationInfo info)
    {
        try
        {
            var templateItem = info.TemplateItem;
            var jobName = templateItem?.Name is { Length: > 0 } name ? name : "???";
            var workerNames = new List<string>();
            if (info.Item?.Workers != null)
            {
                foreach (var worker in info.Item.Workers)
                {
                    if (!string.IsNullOrWhiteSpace(worker?.Name))
                    {
                        workerNames.Add(worker!.Name);
                    }
                }
            }

            var workersText = string.Join("、", workerNames);
            var settings = info.NotificationSettings;

            AutoNotification?.Invoke(this, new DutyIslandAutoNotificationEventArgs
            {
                JobGuid = info.Guid,
                JobName = jobName,
                Workers = workerNames,
                WorkersText = workersText,
                Title = RenderNotificationText(settings?.Title ?? string.Empty, jobName, workersText),
                Text = RenderNotificationText(settings?.Text ?? string.Empty, jobName, workersText),
                TitleDurationSeconds = settings?.TitleDuration ?? 0,
                TextDurationSeconds = settings?.TextDuration ?? 0,
                TitleEnableSpeech = settings?.TitleEnableSpeech ?? false,
                TextEnableSpeech = settings?.TextEnableSpeech ?? false,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "转发 DutyIsland 自动提醒事件失败");
        }
    }

    /// <summary>与 DutyIsland 的 <c>IDutyPlanService.FormatString</c> 占位符语义保持一致（%j 任务名、%n 值日生）。</summary>
    private static string RenderNotificationText(string template, string jobName, string workersText)
    {
        return template
            .Replace("%j", jobName)
            .Replace("%n", workersText);
    }

    private void RebuildSnapshot(bool forceNotify)
    {
        var service = _service;
        if (service == null)
        {
            return;
        }

        DutyIslandPlanSnapshot? snapshot;
        try
        {
            snapshot = BuildPlanSnapshot(service);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "构建 DutyIsland 值日表快照失败");
            return;
        }

        var signature = BuildSignature(snapshot);
        var changed = !string.Equals(signature, _lastSignature, StringComparison.Ordinal);
        _lastSignature = signature;
        Volatile.Write(ref _currentPlan, snapshot);

        if (forceNotify || changed)
        {
            CurrentPlanChanged?.Invoke(this, snapshot);
        }
    }

    /// <summary>
    /// 当前值日表内容签名：值日表名、模板名、各任务（Guid / 名称 / 值日生）。
    /// 用于在 DutyIsland 约 200ms 一次的高频刷新中筛出真正的“内容变化”，避免下游被无变化刷新刷屏。
    /// </summary>
    private static string BuildSignature(DutyIslandPlanSnapshot? snapshot)
    {
        if (snapshot == null)
        {
            return NoPlanSignature;
        }

        var sb = new StringBuilder();
        sb.Append(snapshot.PlanGuid?.ToString() ?? string.Empty).Append('|')
            .Append(snapshot.PlanName).Append('|')
            .Append(snapshot.TemplateName);
        foreach (var job in snapshot.Jobs)
        {
            sb.Append('|').Append(job.JobGuid.ToString()).Append(':').Append(job.JobName).Append('=');
            for (var i = 0; i < job.Workers.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(job.Workers[i]);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 由 DutyIsland 服务对象构建当前值日表快照。
    /// 注意：模板统一从 Profile.DutyPlanTemplates 按 TemplateGuid 查，不访问 DutyPlan.Template / ComplexItems，
    /// 因为那两个属性内部会走 IDutyPlanService.GetService()（未命中宿主时可能回退到 IPC 阻塞连接）。
    /// </summary>
    private static DutyIslandPlanSnapshot? BuildPlanSnapshot(IDutyPlanService service)
    {
        var profile = service.Profile;
        var plan = service.CurrentDutyPlan;
        if (plan == null)
        {
            return null;
        }

        Guid? planGuid = null;
        foreach (var kvp in profile.DutyPlans)
        {
            if (ReferenceEquals(kvp.Value, plan))
            {
                planGuid = kvp.Key;
                break;
            }
        }

        DutyPlanTemplate? template = null;
        if (plan.TemplateGuid != Guid.Empty)
        {
            profile.DutyPlanTemplates.TryGetValue(plan.TemplateGuid, out template);
        }

        var jobs = new List<DutyIslandJobSnapshot>();
        if (template != null)
        {
            foreach (var kvp in template.WorkerTemplateDictionary)
            {
                var templateItem = kvp.Value;
                plan.WorkerDictionary.TryGetValue(kvp.Key, out var planItem);
                var workers = CollectWorkerNames(planItem);
                jobs.Add(new DutyIslandJobSnapshot
                {
                    JobGuid = kvp.Key,
                    JobName = templateItem?.Name ?? string.Empty,
                    Workers = workers,
                    WorkersText = string.Join("、", workers),
                    IsActivated = templateItem?.IsActivated ?? false,
                });
            }
        }
        else
        {
            // 模板缺失（被删除或未设置）时退化为仅列出值日表项，任务名留空
            foreach (var kvp in plan.WorkerDictionary)
            {
                var workers = CollectWorkerNames(kvp.Value);
                jobs.Add(new DutyIslandJobSnapshot
                {
                    JobGuid = kvp.Key,
                    JobName = string.Empty,
                    Workers = workers,
                    WorkersText = string.Join("、", workers),
                });
            }
        }

        return new DutyIslandPlanSnapshot
        {
            PlanGuid = planGuid,
            PlanName = plan.Name ?? string.Empty,
            TemplateName = template?.TemplateName ?? string.Empty,
            Jobs = jobs,
            CapturedAt = DateTimeOffset.Now,
        };
    }

    private static List<string> CollectWorkerNames(DutyPlanItem? planItem)
    {
        var names = new List<string>();
        if (planItem?.Workers == null)
        {
            return names;
        }

        foreach (var worker in planItem.Workers)
        {
            if (!string.IsNullOrWhiteSpace(worker?.Name))
            {
                names.Add(worker!.Name);
            }
        }

        return names;
    }

    private static DutyIslandProfileSnapshot BuildProfileSnapshot(IDutyPlanService service)
    {
        var profile = service.Profile;

        var plans = new List<DutyIslandPlanSummary>();
        foreach (var kvp in profile.DutyPlans)
        {
            var plan = kvp.Value;
            var templateName = string.Empty;
            if (plan != null && plan.TemplateGuid != Guid.Empty &&
                profile.DutyPlanTemplates.TryGetValue(plan.TemplateGuid, out var tpl))
            {
                templateName = tpl?.TemplateName ?? string.Empty;
            }

            plans.Add(new DutyIslandPlanSummary
            {
                PlanGuid = kvp.Key,
                Name = plan?.Name ?? string.Empty,
                TemplateGuid = plan?.TemplateGuid ?? Guid.Empty,
                TemplateName = templateName,
            });
        }

        var templates = new List<DutyIslandTemplateSnapshot>();
        foreach (var kvp in profile.DutyPlanTemplates)
        {
            var template = kvp.Value;
            var jobs = new List<DutyIslandTemplateJobSnapshot>();
            if (template?.WorkerTemplateDictionary != null)
            {
                foreach (var jobKvp in template.WorkerTemplateDictionary)
                {
                    var item = jobKvp.Value;
                    jobs.Add(new DutyIslandTemplateJobSnapshot
                    {
                        JobGuid = jobKvp.Key,
                        Name = item?.Name ?? string.Empty,
                        WorkerCount = item?.WorkerCount ?? 0,
                        AutoNotificationEnabled = item?.NotificationTimes?.Enable ?? false,
                    });
                }
            }

            templates.Add(new DutyIslandTemplateSnapshot
            {
                TemplateGuid = kvp.Key,
                TemplateName = template?.TemplateName ?? string.Empty,
                Jobs = jobs,
            });
        }

        var workers = new List<DutyIslandWorkerSnapshot>();
        if (profile.Workers != null)
        {
            foreach (var worker in profile.Workers)
            {
                if (worker == null)
                {
                    continue;
                }

                workers.Add(new DutyIslandWorkerSnapshot
                {
                    Name = worker.Name ?? string.Empty,
                    Id = worker.Id ?? string.Empty,
                    Sex = worker.Sex.ToString(),
                });
            }
        }

        return new DutyIslandProfileSnapshot
        {
            Plans = plans,
            Templates = templates,
            Workers = workers,
            Rolling = BuildRollingSnapshot(profile),
            CapturedAt = DateTimeOffset.Now,
        };
    }

    private static DutyIslandRollingSnapshot BuildRollingSnapshot(Profile profile)
    {
        var rolling = profile.Rolling;
        if (rolling == null)
        {
            return new DutyIslandRollingSnapshot();
        }

        var items = new List<DutyIslandRollItemSnapshot>();
        if (rolling.RollItems != null)
        {
            foreach (var item in rolling.RollItems)
            {
                if (item == null)
                {
                    continue;
                }

                string? planName = null;
                if (item.HasDutyPlan)
                {
                    // 不读 RollItem.DutyPlan（内部走 GetService() 静态兜底），直接查档案
                    profile.DutyPlans.TryGetValue(item.DutyPlanGuid, out var plan);
                    planName = plan?.Name;
                }

                items.Add(new DutyIslandRollItemSnapshot
                {
                    HasDutyPlan = item.HasDutyPlan,
                    DutyPlanGuid = item.DutyPlanGuid,
                    DutyPlanName = planName,
                });
            }
        }

        return new DutyIslandRollingSnapshot
        {
            RollItems = items,
            RollIndex = rolling.RollIndex,
            LastChangedDate = rolling.LastChangedDate,
            RollDays = rolling.RollDays,
            RollOnUnopenDay = rolling.RollOnUnopenDay,
            SkipWeekend = rolling.SkipWeekend,
        };
    }
}

/// <summary>DutyIsland 当前值日表的不可变快照。</summary>
public sealed class DutyIslandPlanSnapshot
{
    /// <summary>值日表 Guid（未在档案中命中时为 null）。</summary>
    public Guid? PlanGuid { get; init; }

    /// <summary>值日表名称。</summary>
    public string PlanName { get; init; } = string.Empty;

    /// <summary>值日表模板名称（模板缺失时为空）。</summary>
    public string TemplateName { get; init; } = string.Empty;

    /// <summary>值日任务列表（按模板项顺序）。</summary>
    public IReadOnlyList<DutyIslandJobSnapshot> Jobs { get; init; } = Array.Empty<DutyIslandJobSnapshot>();

    /// <summary>快照生成时刻（本地时间）。</summary>
    public DateTimeOffset CapturedAt { get; init; }
}

/// <summary>单个值日任务及其值日生。</summary>
public sealed class DutyIslandJobSnapshot
{
    /// <summary>任务（模板项）Guid。</summary>
    public Guid JobGuid { get; init; }

    /// <summary>任务名称。</summary>
    public string JobName { get; init; } = string.Empty;

    /// <summary>值日生姓名列表。</summary>
    public IReadOnlyList<string> Workers { get; init; } = Array.Empty<string>();

    /// <summary>值日生姓名按 DutyIsland 默认连接符「、」拼接的文本。</summary>
    public string WorkersText { get; init; } = string.Empty;

    /// <summary>该任务的自动提醒是否已处于激活状态（DutyIsland 内部状态）。</summary>
    public bool IsActivated { get; init; }
}

/// <summary>DutyIsland 档案快照（值日表 / 模板 / 执行者 / 轮换）。</summary>
public sealed class DutyIslandProfileSnapshot
{
    public IReadOnlyList<DutyIslandPlanSummary> Plans { get; init; } = Array.Empty<DutyIslandPlanSummary>();
    public IReadOnlyList<DutyIslandTemplateSnapshot> Templates { get; init; } = Array.Empty<DutyIslandTemplateSnapshot>();
    public IReadOnlyList<DutyIslandWorkerSnapshot> Workers { get; init; } = Array.Empty<DutyIslandWorkerSnapshot>();
    public DutyIslandRollingSnapshot Rolling { get; init; } = new();
    public DateTimeOffset CapturedAt { get; init; }
}

/// <summary>档案中的一张值日表概要。</summary>
public sealed class DutyIslandPlanSummary
{
    public Guid PlanGuid { get; init; }
    public string Name { get; init; } = string.Empty;
    public Guid TemplateGuid { get; init; }
    public string TemplateName { get; init; } = string.Empty;
}

/// <summary>值日表模板概要。</summary>
public sealed class DutyIslandTemplateSnapshot
{
    public Guid TemplateGuid { get; init; }
    public string TemplateName { get; init; } = string.Empty;
    public IReadOnlyList<DutyIslandTemplateJobSnapshot> Jobs { get; init; } = Array.Empty<DutyIslandTemplateJobSnapshot>();
}

/// <summary>模板项概要。</summary>
public sealed class DutyIslandTemplateJobSnapshot
{
    public Guid JobGuid { get; init; }
    public string Name { get; init; } = string.Empty;
    public int WorkerCount { get; init; }
    public bool AutoNotificationEnabled { get; init; }
}

/// <summary>执行者概要。</summary>
public sealed class DutyIslandWorkerSnapshot
{
    public string Name { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string Sex { get; init; } = string.Empty;
}

/// <summary>轮换设置快照。</summary>
public sealed class DutyIslandRollingSnapshot
{
    public IReadOnlyList<DutyIslandRollItemSnapshot> RollItems { get; init; } = Array.Empty<DutyIslandRollItemSnapshot>();
    public int RollIndex { get; init; }
    public DateOnly LastChangedDate { get; init; }
    public int RollDays { get; init; }
    public bool RollOnUnopenDay { get; init; }
    public bool SkipWeekend { get; init; }
}

/// <summary>轮换项概要。</summary>
public sealed class DutyIslandRollItemSnapshot
{
    public bool HasDutyPlan { get; init; }
    public Guid DutyPlanGuid { get; init; }
    public string? DutyPlanName { get; init; }
}

/// <summary>DutyIsland 自动提醒事件参数（文本已按 %j / %n 渲染）。</summary>
public sealed class DutyIslandAutoNotificationEventArgs : EventArgs
{
    /// <summary>任务（模板项）Guid。</summary>
    public Guid JobGuid { get; init; }

    /// <summary>任务名称。</summary>
    public string JobName { get; init; } = string.Empty;

    /// <summary>值日生姓名列表。</summary>
    public IReadOnlyList<string> Workers { get; init; } = Array.Empty<string>();

    /// <summary>值日生姓名拼接文本。</summary>
    public string WorkersText { get; init; } = string.Empty;

    /// <summary>渲染后的遮罩标题文本。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>渲染后的内容文本。</summary>
    public string Text { get; init; } = string.Empty;

    public double TitleDurationSeconds { get; init; }
    public double TextDurationSeconds { get; init; }
    public bool TitleEnableSpeech { get; init; }
    public bool TextEnableSpeech { get; init; }
}