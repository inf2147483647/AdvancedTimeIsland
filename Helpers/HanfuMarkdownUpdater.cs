using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace AdvancedTimeIsland.Helpers;

/// <summary>
/// 汉服 Markdown 内容热更新。
/// 仅在启用「实验性功能」且「管理启用的功能 → 汉服指南」开启时才会被启动，
/// 启动前还会由宿主检查「调试选项」（IsDebugOptionsEnabled），三者同时开启才运行。
/// 启动时先获取云端校验清单 AdvancedTimeIslandHanfu.sha256（包含 zip 的 SHA-256 与每个 Markdown 文件的 SHA-256）：
///   - 本地 Markdown 目录与云端清单逐文件哈希一致 → 直接跳过，不下载资源包；
///   - 不一致 → 按 GitHub 直链 → 各高速镜像顺序下载 zip，先校验 zip 的 SHA-256 与清单一致，
///     再解压并用清单逐文件校验，全部通过后才原子覆盖本地文件，避免未校验或损坏的内容落盘。
/// 下载地址使用 releases/latest/download/&lt;asset&gt; 形式，位于 github.com 域，
/// 因此可以整体套用高速镜像前缀，不依赖 api.github.com。
/// 下载回退链：GitHub 直链 → 高速镜像1 → 高速镜像2 → … ；全部失败则保留本地缓存。
/// 全程异步执行、不阻塞 UI。
/// </summary>
public static class HanfuMarkdownUpdater
{
    /// <summary>
    /// GitHub「最新 release」资产直链。该地址会在服务端重定向到最新 release 中的同名资产，
    /// 语义与 api.github.com/repos/.../releases/latest 一致，但域名不会被单独阻断，
    /// 且可以整体套用下面的镜像前缀。
    /// </summary>
    private const string LatestReleaseDownloadUrl =
        "https://github.com/inf2147483647/AdvancedTimeIslandHanfu/releases/latest/download/AdvancedTimeIslandHanfu.zip";

    /// <summary>与 zip 同 release 发布的云端校验清单（内容哈希 + zip 哈希）。</summary>
    private const string LatestManifestDownloadUrl =
        "https://github.com/inf2147483647/AdvancedTimeIslandHanfu/releases/latest/download/AdvancedTimeIslandHanfu.sha256";

    private const string ZipAssetName = "AdvancedTimeIslandHanfu.zip";
    private const string MarkdownFolderName = "Markdown";
    private const string StagingFolderName = "Markdown.update.tmp";

    /// <summary>
    /// GitHub release 高速下载源回退链：先尝试 GitHub 直链，再依次尝试镜像前缀。
    /// 顺序：GitHub → gh-proxy.com → gh-proxy.at9.net → ghproxy.net → ghfast.top。
    /// 镜像均为「前缀 + 完整 GitHub URL」的透传代理；节点可用性会变化，
    /// 因此任一来源只要下载失败、内容不是合法 zip 或哈希不匹配就立即切换，全部失败才回退本地缓存。
    /// </summary>
    private static readonly string[] DownloadMirrorPrefixes =
    {
        "https://gh-proxy.com/",
        "https://gh-proxy.at9.net/",
        "https://ghproxy.net/",
        "https://ghfast.top/"
    };

    private static readonly HttpClient HttpClient = CreateHttpClient();
    private static readonly object UpdateLock = new();
    private static bool _isUpdating;

    /// <summary>云端校验清单解析结果。</summary>
    private sealed class CloudManifest
    {
        /// <summary>资源 zip 的 SHA-256（可能为空，为空时仍会做逐文件内容校验）。</summary>
        public string? ZipSha256 { get; init; }

        /// <summary>相对路径（'/' 分隔）→ 文件 SHA-256（小写十六进制）。</summary>
        public Dictionary<string, string> FileHashes { get; init; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>在后台线程启动一次更新检查，立即返回，不阻塞插件加载。</summary>
    public static void Start()
    {
        _ = Task.Run(CheckAndUpdateAsync);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AdvancedTimeIsland-Plugin");
        return client;
    }

    /// <summary>插件根目录：优先使用程序集所在目录，拿不到时回退到 AppContext.BaseDirectory。</summary>
    private static string ResolvePluginRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        var assemblyLocation = System.Reflection.Assembly.GetExecutingAssembly().Location;
        return string.IsNullOrEmpty(assemblyLocation)
            ? baseDir
            : Path.GetDirectoryName(assemblyLocation) ?? baseDir;
    }

    public static async Task CheckAndUpdateAsync()
    {
        lock (UpdateLock)
        {
            if (_isUpdating)
            {
                return;
            }
            _isUpdating = true;
        }

        string? stagingRoot = null;
        try
        {
            var pluginRoot = ResolvePluginRoot();
            var finalDir = Path.Combine(pluginRoot, MarkdownFolderName);

            // 先获取云端校验清单：拿不到清单就不做未经校验的下载，保留本地缓存。
            var manifest = await TryFetchCloudManifestAsync();
            if (manifest == null)
            {
                return;
            }

            // 本地 Markdown 目录与云端清单哈希完全一致 → 无需下载资源包。
            if (LocalContentMatches(finalDir, manifest.FileHashes))
            {
                return;
            }

            stagingRoot = Path.Combine(pluginRoot, StagingFolderName);
            TryDelete(stagingRoot);
            var extractDir = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(extractDir);

            var zipPath = Path.Combine(stagingRoot, ZipAssetName);
            var usedSource = await DownloadWithMirrorsAsync(LatestReleaseDownloadUrl, zipPath, manifest.ZipSha256);
            if (!IsValidZip(zipPath))
            {
                throw new InvalidDataException($"来源 {usedSource} 下载的文件不是有效的 zip 压缩包。");
            }

            ExtractZip(zipPath, extractDir);
            var contentDir = FindContentDirectory(extractDir);
            if (contentDir == null ||
                Directory.GetFiles(contentDir, "*.md", SearchOption.TopDirectoryOnly).Length == 0)
            {
                throw new InvalidDataException("压缩包中未找到任何 Markdown 内容文件。");
            }

            // 解压后的每个文件都必须与云端清单哈希一致，避免镜像返回被篡改的压缩包。
            if (!LocalContentMatches(contentDir, manifest.FileHashes))
            {
                throw new InvalidDataException("压缩包内容与云端哈希清单不一致。");
            }

            await ApplyContentAsync(contentDir, finalDir);
        }
        catch
        {
            // 下载/校验/解压/覆盖任一环节失败，都尽量不破坏现有 Markdown 目录，
            // 页面继续从本地缓存源加载（此时内容可能已被篡改，防篡改可能失效）。
        }
        finally
        {
            if (stagingRoot != null)
            {
                TryDelete(stagingRoot);
            }
            lock (UpdateLock)
            {
                _isUpdating = false;
            }
        }
    }

    /// <summary>
    /// 从 GitHub 直链及各镜像依次尝试获取云端校验清单；全部失败返回 null。
    /// </summary>
    private static async Task<CloudManifest?> TryFetchCloudManifestAsync()
    {
        foreach (var (_, url) in BuildDownloadSources(LatestManifestDownloadUrl))
        {
            try
            {
                using var response = await HttpClient.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync();
                var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                var manifest = ParseCloudManifest(text);
                if (manifest != null)
                {
                    return manifest;
                }
            }
            catch
            {
                // 当前来源失败（网络错误 / 非 2xx / 内容非法），换下一个来源
            }
        }

        return null;
    }

    /// <summary>
    /// 解析清单文本：
    /// <code>
    /// zip=&lt;zip 的 SHA-256&gt;
    /// file=&lt;文件 SHA-256&gt; &lt;相对路径&gt;
    /// ...
    /// </code>
    /// </summary>
    private static CloudManifest? ParseCloudManifest(string content)
    {
        string? zipSha256 = null;
        var fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("zip=", StringComparison.Ordinal))
            {
                var value = line.Substring(4).Trim();
                if (IsSha256Hex(value))
                {
                    zipSha256 = value.ToLowerInvariant();
                }
            }
            else if (line.StartsWith("file=", StringComparison.Ordinal))
            {
                var payload = line.Substring(5).TrimStart();
                var separator = payload.IndexOf(' ');
                if (separator <= 0)
                {
                    continue;
                }

                var hash = payload.Substring(0, separator);
                var path = payload.Substring(separator + 1).TrimStart();
                if (path.StartsWith("./", StringComparison.Ordinal))
                {
                    path = path.Substring(2);
                }
                path = path.Replace('\\', '/');

                if (path.Length == 0 || !IsSha256Hex(hash))
                {
                    continue;
                }

                fileHashes[path] = hash.ToLowerInvariant();
            }
        }

        return fileHashes.Count == 0
            ? null
            : new CloudManifest { ZipSha256 = zipSha256, FileHashes = fileHashes };
    }

    private static bool IsSha256Hex(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            var isHex = (c >= '0' && c <= '9') ||
                        (c >= 'a' && c <= 'f') ||
                        (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 判断目录内容与云端清单是否完全一致（文件集合与每个文件的 SHA-256 均相同）。
    /// 与 zip 打包规则一致，忽略以 '.' 开头的路径。
    /// </summary>
    private static bool LocalContentMatches(string directory, IReadOnlyDictionary<string, string> expected)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        try
        {
            var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(directory, file).Replace('\\', '/');
                if (IsDotPath(relativePath))
                {
                    continue;
                }
                actual[relativePath] = ComputeFileSha256(file);
            }

            if (actual.Count != expected.Count)
            {
                return false;
            }

            foreach (var (path, expectedHash) in expected)
            {
                if (!actual.TryGetValue(path, out var actualHash) ||
                    !string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDotPath(string relativePath)
    {
        foreach (var segment in relativePath.Split('/'))
        {
            if (segment.StartsWith(".", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            81920,
            FileOptions.SequentialScan);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static List<(string name, string url)> BuildDownloadSources(string originalUrl)
    {
        var sources = new List<(string name, string url)> { ("GitHub", originalUrl) };
        foreach (var prefix in DownloadMirrorPrefixes)
        {
            sources.Add((new Uri(prefix).Host, prefix + originalUrl));
        }
        return sources;
    }

    /// <summary>
    /// 按 GitHub 直链 → 各高速镜像的顺序依次尝试下载；返回实际成功的来源描述。
    /// 「成功」的定义不仅是 HTTP 200，还要求落地文件非空、为合法 zip，
    /// 且（有云端清单时）文件 SHA-256 与清单中的 zip 哈希一致，否则切换下一来源。
    /// </summary>
    private static async Task<string> DownloadWithMirrorsAsync(
        string originalUrl,
        string destinationPath,
        string? expectedZipSha256)
    {
        var errors = new List<string>();
        foreach (var (name, url) in BuildDownloadSources(originalUrl))
        {
            try
            {
                await DownloadFileAsync(url, destinationPath);
                if (!IsValidZip(destinationPath))
                {
                    errors.Add($"{name}：返回内容不是 zip");
                    TryDeleteFile(destinationPath);
                    continue;
                }

                if (!string.IsNullOrEmpty(expectedZipSha256))
                {
                    var actualSha256 = ComputeFileSha256(destinationPath);
                    if (!string.Equals(actualSha256, expectedZipSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add($"{name}：SHA-256 与云端清单不一致");
                        TryDeleteFile(destinationPath);
                        continue;
                    }
                }

                return name;
            }
            catch (Exception ex)
            {
                errors.Add($"{name}：{ex.Message}");
                TryDeleteFile(destinationPath);
            }
        }

        throw new InvalidOperationException(
            "所有下载来源均失败：" + string.Join("；", errors));
    }

    private static async Task DownloadFileAsync(string url, string destinationPath)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var response = await HttpClient.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        await using var contentStream = await response.Content.ReadAsStreamAsync();
        await using var fileStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);
        await contentStream.CopyToAsync(fileStream);

        // 落地校验：文件必须真实存在且非空，避免把错误页当成压缩包
        var info = new FileInfo(destinationPath);
        if (!info.Exists || info.Length == 0)
        {
            throw new InvalidDataException("压缩包下载完成但文件不存在或大小为 0。");
        }
    }

    private static bool IsValidZip(string zipPath)
    {
        try
        {
            using var fs = File.OpenRead(zipPath);
            Span<byte> header = stackalloc byte[2];
            if (fs.Read(header) < 2)
            {
                return false;
            }
            return header[0] == (byte)'P' && header[1] == (byte)'K';
        }
        catch
        {
            return false;
        }
    }

    private static void ExtractZip(string zipPath, string targetDir)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var fullTarget = Path.GetFullPath(targetDir)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (var entry in archive.Entries)
        {
            // 目录条目没有文件名，跳过
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var relativePath = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            var destinationPath = Path.GetFullPath(Path.Combine(targetDir, relativePath));

            // 防止 zip slip 路径穿越
            if (!destinationPath.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");
            }

            var parent = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    /// <summary>
    /// 压缩包内容可能平铺在根目录，也可能整体包在单层文件夹中；定位真正含 .md 的目录。
    /// </summary>
    private static string? FindContentDirectory(string extractDir)
    {
        if (Directory.GetFiles(extractDir, "*.md", SearchOption.TopDirectoryOnly).Length > 0)
        {
            return extractDir;
        }

        foreach (var sub in Directory.GetDirectories(extractDir))
        {
            if (Directory.GetFiles(sub, "*.md", SearchOption.TopDirectoryOnly).Length > 0)
            {
                return sub;
            }
        }

        return null;
    }

    /// <summary>
    /// 用暂存内容更新正式 Markdown 目录。
    /// 这里逐个文件原地覆盖，而不是整体移动目录：整体替换会让 Markdown 目录短暂消失，
    /// 此时正在打开汉服页面会读取失败（内容空白、条目被误判为未开发）。
    /// 覆盖完成后删除远端已不存在的文件，维持「远端内容覆盖本地」的防篡改语义。
    /// </summary>
    private static async Task ApplyContentAsync(string contentDir, string finalDir)
    {
        Directory.CreateDirectory(finalDir);

        var currentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourceFile in Directory.GetFiles(contentDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(contentDir, sourceFile);
            var destinationPath = Path.Combine(finalDir, relativePath);

            var parent = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await MoveWithRetryAsync(sourceFile, destinationPath);
            currentFiles.Add(Path.GetFullPath(destinationPath));
        }

        foreach (var existingFile in Directory.GetFiles(finalDir, "*", SearchOption.AllDirectories))
        {
            if (currentFiles.Contains(Path.GetFullPath(existingFile)))
            {
                continue;
            }
            TryDeleteFile(existingFile);
        }
    }

    /// <summary>
    /// 源文件与目标目录在同一卷上，File.Move(overwrite: true) 是原子替换，
    /// 页面读取只会看到完整的旧内容或新内容，不会读到「文件不存在」或半截内容。
    /// 但目标文件正被页面读取时会抛出占用异常，因此做短暂重试。
    /// </summary>
    private static async Task MoveWithRetryAsync(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (
                (ex is IOException || ex is UnauthorizedAccessException) && attempt < maxAttempts)
            {
                await Task.Delay(50);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}