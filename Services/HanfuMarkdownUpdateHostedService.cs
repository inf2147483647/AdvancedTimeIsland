using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdvancedTimeIsland.Services;

/// <summary>
/// 汉服 Markdown 热更新启动器。
/// 在 Host.StartAsync 阶段宿主 SettingsService.Settings 已加载完成，此时再检查宿主「调试选项」开关
/// （IsDebugOptionsEnabled）；只有插件「实验性功能」、「管理启用的功能 → 汉服指南」与宿主调试选项
/// 三者同时开启时才真正启动后台热更新。
/// </summary>
public sealed class HanfuMarkdownUpdateHostedService : IHostedService
{
    private readonly ILogger<HanfuMarkdownUpdateHostedService>? _logger;

    public HanfuMarkdownUpdateHostedService(ILogger<HanfuMarkdownUpdateHostedService>? logger = null)
    {
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!IsHostDebugOptionsEnabled())
        {
            _logger?.LogInformation("宿主调试选项未开启，跳过汉服 Markdown 热更新");
            return Task.CompletedTask;
        }

        Helpers.HanfuMarkdownUpdater.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>反射读取宿主 SettingsService.Settings.IsDebugOptionsEnabled；解析失败按关闭处理。</summary>
    private static bool IsHostDebugOptionsEnabled()
    {
        try
        {
            var services = ClassIsland.Shared.IAppHost.Host?.Services;
            if (services == null)
            {
                return false;
            }

            var settingsServiceType =
                FindHostServiceType("ClassIsland.Services.SettingsService")
                ?? FindHostServiceType("ClassIsland.Core.Services.SettingsService");
            if (settingsServiceType == null)
            {
                return false;
            }

            var settingsService = services.GetService(settingsServiceType);
            if (settingsService == null)
            {
                return false;
            }

            var settings = settingsService.GetType()
                .GetProperty("Settings", BindingFlags.Instance | BindingFlags.Public)?
                .GetValue(settingsService);
            if (settings == null)
            {
                return false;
            }

            var value = settings.GetType()
                .GetProperty("IsDebugOptionsEnabled", BindingFlags.Instance | BindingFlags.Public)?
                .GetValue(settings);
            return value is true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在已加载程序集中按类型全名查找宿主类型（优先 ClassIsland* 程序集）。</summary>
    private static Type? FindHostServiceType(string typeName)
    {
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var asm in assemblies)
            {
                if (asm.GetName().Name == "ClassIsland" ||
                    asm.GetName().Name?.StartsWith("ClassIsland", StringComparison.Ordinal) == true)
                {
                    var t = asm.GetType(typeName);
                    if (t != null)
                    {
                        return t;
                    }
                }
            }

            foreach (var asm in assemblies)
            {
                var t = asm.GetType(typeName);
                if (t != null)
                {
                    return t;
                }
            }
        }
        catch
        {
        }

        return null;
    }
}