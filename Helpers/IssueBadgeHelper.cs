using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace AdvancedTimeIsland.Helpers;

/// <summary>「反馈问题」页提供 Issue 数量徽章的代码托管平台。</summary>
public enum IssueBadgePlatform
{
    GitHub,
    GitCode
}

/// <summary>
/// 「反馈问题」页 GitHub / GitCode 提交按钮所用 Issue 数量徽章的后台加载与周期刷新。
/// 插件初始化时调用 <see cref="Start"/> 立即拉取一次，之后每 5 分钟重新拉取；
/// 请求或解码失败时保留上一次成功的位图，不覆盖。
/// 徽章均由 shields.io 输出位图：Avalonia 的 Bitmap 只解码位图，而 shields.io 默认返回 SVG，
/// 故 GitHub 动态徽章 URL 末尾追加 .png，静态徽章在路径中带 .png。
/// </summary>
public static class IssueBadgeHelper
{
    // GitHub：shields.io 官方 github/issues 徽章（未关闭 issue 数）。
    private const string GitHubBadgeUrl =
        "https://img.shields.io/github/issues/inf2147483647/AdvancedTimeIsland.png?style=flat&logo=github&label=Issues";

    // GitCode：shields.io 没有官方 gitcode/issues 集成，先请求 GitCode 开放 API 获取未关闭 issue 列表，
    // 再用 shields.io 静态徽章按同一风格（flat + 白色 logo + 品牌色 #fc5531）生成「GitCode | N open」。
    private const string GitCodeIssuesApiUrl =
        "https://api.gitcode.com/api/v5/repos/inf2147483647/AdvancedTimeIsland/issues?state=open&per_page=100";

    private const string GitCodeStaticBadgeUrlFormat =
        "https://img.shields.io/badge/GitCode-{0}%20open-fc5531.png?style=flat&logo=gitcode";

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly object StartLock = new();
    private static readonly object BitmapLock = new();
    private static readonly Dictionary<IssueBadgePlatform, Bitmap> Bitmaps = new();
    private static bool _started;

    /// <summary>最近一次成功加载的指定平台徽章位图；尚未成功加载过时为 null。</summary>
    public static Bitmap? GetCurrent(IssueBadgePlatform platform)
    {
        lock (BitmapLock)
        {
            return Bitmaps.TryGetValue(platform, out var bitmap) ? bitmap : null;
        }
    }

    /// <summary>后台成功刷新到新位图时触发（在非 UI 线程触发，订阅方需自行切回 UI 线程）。</summary>
    public static event Action<IssueBadgePlatform, Bitmap>? Updated;

    /// <summary>启动后台加载与 5 分钟周期刷新（幂等，可重复调用）。由插件初始化时调用。</summary>
    public static void Start()
    {
        lock (StartLock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        _ = Task.Run(RefreshLoopAsync);
    }

    private static async Task RefreshLoopAsync()
    {
        while (true)
        {
            await Task.WhenAll(
                RefreshGitHubBadgeAsync(),
                RefreshGitCodeBadgeAsync()).ConfigureAwait(false);
            await Task.Delay(RefreshInterval).ConfigureAwait(false);
        }
    }

    private static async Task RefreshGitHubBadgeAsync()
    {
        try
        {
            var bytes = await DownloadBytesAsync(GitHubBadgeUrl).ConfigureAwait(false);
            if (bytes != null)
            {
                await PublishAsync(IssueBadgePlatform.GitHub, bytes).ConfigureAwait(false);
            }
        }
        catch
        {
            // 请求失败 / 解码失败：不覆盖已有位图
        }
    }

    private static async Task RefreshGitCodeBadgeAsync()
    {
        try
        {
            // 先向 GitCode 开放 API 取未关闭 issue 数量；取不到则不覆盖已有徽章
            var count = await FetchGitCodeOpenIssueCountAsync().ConfigureAwait(false);
            if (count == null)
            {
                return;
            }

            var badgeUrl = string.Format(GitCodeStaticBadgeUrlFormat, count.Value);
            var bytes = await DownloadBytesAsync(badgeUrl).ConfigureAwait(false);
            if (bytes != null)
            {
                await PublishAsync(IssueBadgePlatform.GitCode, bytes).ConfigureAwait(false);
            }
        }
        catch
        {
            // 请求失败 / 解码失败：不覆盖已有位图
        }
    }

    private static async Task<int?> FetchGitCodeOpenIssueCountAsync()
    {
        using var response = await HttpClient.GetAsync(GitCodeIssuesApiUrl).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        // 优先用响应头里的准确计数（不受 per_page 上限影响）
        if (response.Headers.TryGetValues("open_issues", out var values) &&
            int.TryParse(values.FirstOrDefault(), out var headerCount))
        {
            return headerCount;
        }

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.GetArrayLength()
            : null;
    }

    private static async Task<byte[]?> DownloadBytesAsync(string url)
    {
        using var response = await HttpClient.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }

    private static async Task PublishAsync(IssueBadgePlatform platform, byte[] bytes)
    {
        var bitmap = await Task.Run(() =>
        {
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }).ConfigureAwait(false);

        lock (BitmapLock)
        {
            Bitmaps[platform] = bitmap;
        }

        Updated?.Invoke(platform, bitmap);
    }
}