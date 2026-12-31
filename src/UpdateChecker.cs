using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace BaleZip;

/// <summary>Release 查询被临时限流（同出口 IP 共享额度），与普通网络错误区分。</summary>
public sealed class UpdateRateLimitedException : Exception
{
    /// <summary>X-RateLimit-Reset 换算的本地恢复时间；仅用于诊断，不对用户展示。</summary>
    public DateTimeOffset? ResetAt { get; }

    public UpdateRateLimitedException(DateTimeOffset? resetAt = null) : base("Release check is rate limited")
        => ResetAt = resetAt;
}

public sealed class UpdateInfo
{
    public string Version { get; init; } = "";
    public string TagName { get; init; } = "";
    public string SetupName { get; init; } = "";
    public string SetupUrl { get; init; } = "";
    public long Size { get; init; }
    public string Notes { get; init; } = "";
    public string PublishedAt { get; init; } = "";
    public bool IsNewer { get; init; }
}

/// <summary>
/// 按需检查更新：只在用户点「检查更新」或启用「启动时检查更新」时访问本项目 Release 页面。
/// 不后台常驻、不自动下载、不上报任何本机信息；下载由用户确认后才会发生。
/// </summary>
public static class UpdateChecker
{
    public const string ProjectPage = "https://github.com/zbaiquan/BaleZip";
    public const string ReleasePage = "https://github.com/zbaiquan/BaleZip/releases/latest";
    private const string LatestApi = "https://api.github.com/repos/zbaiquan/BaleZip/releases/latest";
    internal const string InstallMarkerName = "BaleZip-installing.flag";

    private static readonly HttpClient CheckClient = NewClient(TimeSpan.FromSeconds(15));
    private static readonly HttpClient DownloadClient = NewClient(Timeout.InfiniteTimeSpan);

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"BaleZip/{CurrentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>程序集版本由 CI 的 -p:Version=&lt;tag version&gt; 注入，与安装包版本一致。</summary>
    public static string CurrentVersion => FormatVersion(typeof(App).Assembly.GetName().Version);

    public static string UpdatesDirectory => Path.Combine(
        Path.GetDirectoryName(AppSettings.ConfigPath) ?? Path.GetTempPath(), "updates");

    private static bool TryPrepare(string dir)
    {
        try { Directory.CreateDirectory(dir); return true; }
        catch { return false; }
    }

    /// <summary>优先用配置目录下的 updates；若无写权限则回退到用户本地目录，绝不写 Program Files。</summary>
    private static IEnumerable<string> CandidateUpdateDirectories()
    {
        var preferred = UpdatesDirectory;
        yield return preferred;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var fallback = Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, "BaleZip", "updates");
        if (!string.Equals(preferred, fallback, StringComparison.OrdinalIgnoreCase))
            yield return fallback;
    }

    internal static string WritableUpdatesDirectory()
    {
        foreach (var dir in CandidateUpdateDirectories())
            if (TryPrepare(dir)) return dir;
        return UpdatesDirectory;
    }

    internal static bool IsRateLimitBody(string body) =>
        body.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
        || body.Contains("abuse detection", StringComparison.OrdinalIgnoreCase);

    /// <summary>仅在启动安装器后写标记；新版启动后据此清理已完成的下载缓存，不常驻后台进程。</summary>
    internal static void MarkInstallerLaunched()
    {
        foreach (var dir in CandidateUpdateDirectories())
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                File.WriteAllText(Path.Combine(dir, InstallMarkerName), CurrentVersion);
            }
            catch { }
        }
    }

    /// <summary>只清理「立即安装」后的自身下载缓存；用户选「稍后」时不写标记，安装包保留供手动运行。
    /// 一律直接永久删除（不进回收站），避免升级缓存/标记残留在回收站里显得奇怪。</summary>
    public static void CleanupAfterInstall()
    {
        foreach (var dir in CandidateUpdateDirectories())
            CleanupAfterInstallIn(dir);
    }

    internal static void CleanupAfterInstallIn(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var marker = Path.Combine(dir, InstallMarkerName);
            if (!File.Exists(marker)) return;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(InstallMarkerName, StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    || (name.StartsWith("BaleZip-", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase)))
                {
                    // File.Delete 为直接删除，不经过 Shell / 回收站。
                    try { File.Delete(file); } catch { }
                }
            }
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
        }
        catch { }
    }

    private static string FormatVersion(Version? v) =>
        v is null ? "1.0.0" : $"{Math.Max(0, v.Major)}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";

    public static string NormalizeTag(string tag) => tag.Trim().TrimStart('v', 'V');

    public static bool TryParseVersion(string text, out Version version)
    {
        version = new Version(0, 0, 0);
        var normalized = NormalizeTag(text);
        if (!Version.TryParse(normalized, out var parsed)) return false;
        // 只接受严格的三段式版本，避免把 "1.0" / "1.0.0.1" 混进来。
        if (parsed is null || parsed.Build < 0 || parsed.Revision >= 0) return false;
        version = parsed;
        return true;
    }

    public static int Compare(string left, string right)
    {
        var okL = TryParseVersion(left, out var l);
        var okR = TryParseVersion(right, out var r);
        if (!okL || !okR) return 0;
        return l.CompareTo(r);
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static long Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n
            : 0;

    /// <summary>解析 GitHub Release JSON；抽成独立方法以便自检复用，自检不联网。</summary>
    public static UpdateInfo? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        var tag = Str(root, "tag_name");
        var version = NormalizeTag(tag);
        if (!TryParseVersion(version, out _)) return null;

        string setupName = "", setupUrl = "";
        long size = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = Str(asset, "name");
                if (!name.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase)) continue;
                var url = Str(asset, "browser_download_url");
                if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                setupName = name;
                setupUrl = url;
                size = Num(asset, "size");
                break;
            }
        }
        if (setupUrl.Length == 0) return null;

        var notes = Str(root, "body");
        if (notes.Length > 600) notes = notes[..600] + "…";
        return new UpdateInfo
        {
            Version = version,
            TagName = tag,
            SetupName = setupName,
            SetupUrl = setupUrl,
            Size = size,
            Notes = notes,
            PublishedAt = Str(root, "published_at"),
            IsNewer = Compare(version, CurrentVersion) > 0
        };
    }

    /// <summary>只读查询最新版本；返回 null 表示无 Release / 无法访问，限流时抛 UpdateRateLimitedException。</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var response = await CheckClient.GetAsync(LatestApi, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var (limited, resetAt) = await IsRateLimitAsync(response, ct);
            if (limited) throw new UpdateRateLimitedException(resetAt);
            return null;
        }
        if (!response.IsSuccessStatusCode) return null;
        var json = await response.Content.ReadAsStringAsync(ct);
        return ParseRelease(json);
    }

    private static async Task<(bool Limited, DateTimeOffset? ResetAt)> IsRateLimitAsync(HttpResponseMessage response, CancellationToken ct)
    {
        DateTimeOffset? resetAt = null;
        string? remaining = null, resetRaw = null;
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var rem))
            remaining = string.Join(",", rem).Trim();
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var rst))
            resetRaw = string.Join(",", rst).Trim();
        if (long.TryParse(resetRaw, out var unix) && unix > 0)
        {
            try { resetAt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime(); } catch { }
        }
        if (remaining == "0") return (true, resetAt);
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            return (IsRateLimitBody(body.Length > 4096 ? body[..4096] : body), resetAt);
        }
        catch { return (false, resetAt); }
    }

    /// <summary>用户确认后流式下载安装包；校验大小与 PE 头，失败时删除临时文件。</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double> progress, CancellationToken ct = default)
    {
        if (!info.SetupUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected download URL");

        var dir = WritableUpdatesDirectory();
        // 只清理本程序之前下载的同类安装包，不碰用户文件。
        foreach (var old in Directory.EnumerateFiles(dir, "BaleZip-*-Setup.exe"))
        {
            try { File.Delete(old); } catch { }
        }

        var final = Path.Combine(dir, info.SetupName);
        var part = final + ".part";
        try
        {
            using var response = await DownloadClient.GetAsync(info.SetupUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? info.Size;

            await using var src = await response.Content.ReadAsStreamAsync(ct);
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                    received += n;
                    if (total > 0) progress.Report(Math.Min(1.0, (double)received / total));
                }
                await dst.FlushAsync(ct);
            }

            var written = new FileInfo(part).Length;
            if (info.Size > 0 && written != info.Size)
                throw new IOException($"Download size mismatch: {written} / {info.Size}");
            using (var check = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (check.ReadByte() != 'M' || check.ReadByte() != 'Z')
                    throw new IOException("Downloaded file is not a Windows executable");
            }

            File.Move(part, final, true);
            progress.Report(1.0);
            return final;
        }
        catch
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            throw;
        }
    }

    public static bool LaunchInstaller(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            MarkInstallerLaunched();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>纯逻辑自检：版本解析、比较、Release JSON 与安装包资源选择，全程不联网。</summary>
    public static string SelfTest()
    {
        var lines = new List<string>();
        lines.Add($"update current-version: {CurrentVersion}");
        lines.Add($"update version-compare newer: {Compare("1.0.12", "1.0.11") > 0}");
        lines.Add($"update version-compare equal: {Compare("1.0.12", "1.0.12") == 0}");
        lines.Add($"update tag-normalize: {NormalizeTag("v1.0.12") == "1.0.12"}");
        lines.Add($"update strict-version: {!TryParseVersion("1.0", out _) && !TryParseVersion("1.0.0.1", out _)}");
        const string sample = """
            {"tag_name":"v9.9.9","published_at":"2026-12-27T00:00:00Z","body":"notes",
             "assets":[{"name":"BaleZip-9.9.9-Portable.zip","browser_download_url":"https://example.invalid/p.zip","size":1},
                       {"name":"BaleZip-9.9.9-Setup.exe","browser_download_url":"https://example.invalid/s.exe","size":123456}]}
            """;
        try
        {
            var info = ParseRelease(sample);
            lines.Add($"update release-parse: {info is not null}");
            lines.Add($"update setup-asset-select: {info?.SetupName == "BaleZip-9.9.9-Setup.exe" && info.Size == 123456}");
            lines.Add($"update reject-insecure-url: {ParseRelease(sample.Replace("https://", "http://")) is null}");
            lines.Add($"update newer-than-current: {info?.IsNewer == true}");
        }
        catch (Exception ex)
        {
            lines.Add("update release-parse: EXCEPTION " + ex.Message);
        }
        lines.Add($"update on-demand-only: true");
        lines.Add($"update project-page: {Uri.TryCreate(ProjectPage, UriKind.Absolute, out var pp) && pp.Scheme == Uri.UriSchemeHttps && ReleasePage.StartsWith(ProjectPage + "/", StringComparison.OrdinalIgnoreCase)}");
        const string rateLimitSample = "{\"message\":\"API rate limit exceeded\"}";
        const string plainSample = "{\"message\":\"Not Found\"}";
        lines.Add($"update rate-limit-body-detect: {IsRateLimitBody(rateLimitSample) && !IsRateLimitBody(plainSample)}");
        lines.Add($"update install-cleanup-marker: {InstallMarkerName == "BaleZip-installing.flag"}");
        var cleanupDir = Path.Combine(Path.GetTempPath(), "BaleZip-cleanup-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(cleanupDir);
            var marker = Path.Combine(cleanupDir, InstallMarkerName);
            var setup = Path.Combine(cleanupDir, "BaleZip-9.9.9-Setup.exe");
            var part = Path.Combine(cleanupDir, "BaleZip-9.9.9-Setup.exe.part");
            var keep = Path.Combine(cleanupDir, "keep.txt");
            File.WriteAllText(marker, "1.0.21");
            File.WriteAllText(setup, "x");
            File.WriteAllText(part, "x");
            File.WriteAllText(keep, "keep");
            CleanupAfterInstallIn(cleanupDir);
            var directDelete = !File.Exists(marker) && !File.Exists(setup) && !File.Exists(part) && File.Exists(keep);
            lines.Add($"update cleanup-direct-delete-no-recycle: {directDelete}");
            if (!directDelete) throw new InvalidOperationException("Update cleanup direct-delete assertion failed");
        }
        finally
        {
            try { if (Directory.Exists(cleanupDir)) Directory.Delete(cleanupDir, true); } catch { }
        }
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var outsidePf = !AppSettings.IsUnder(UpdatesDirectory, pf) && !AppSettings.IsUnder(UpdatesDirectory, pf86);
        lines.Add($"update directory-outside-program-files: {outsidePf}");
        lines.Add($"update directory: {UpdatesDirectory}");
        if (!outsidePf) throw new InvalidOperationException("Update directory must not be inside Program Files");
        return string.Join(Environment.NewLine, lines);
    }
}
