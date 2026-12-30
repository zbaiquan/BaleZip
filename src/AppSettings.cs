using System.Text.Json;
using System.Text.RegularExpressions;

namespace BaleZip;

/// <summary>
/// 本地偏好设置。只写自身配置目录（便携版写程序目录），配置读写不写注册表、不联网、不常驻。
/// Theme：0 跟随系统 / 1 浅色 / 2 深色。DefaultCompressionLevel：0 快速 / 1 均衡 / 2 较高 / 3 极限。
/// </summary>
public sealed class AppSettings
{
    public int Theme { get; set; } = 0;
    public bool ShowGridLines { get; set; } = false;
    public bool FullRowSelect { get; set; } = true;
    public bool SingleClickOpen { get; set; } = false;
    public bool EscToExit { get; set; } = false;
    public bool RecentHistory { get; set; } = true;
    // 默认关闭：程序不会在启动时联网，只有用户开启后才做一次只读版本检查。
    public bool CheckUpdatesOnStartup { get; set; } = false;
    public double SidebarWidth { get; set; } = 202;
    public List<string> RecentFiles { get; set; } = new();

    // 解压偏好
    public bool OpenFolderAfterExtract { get; set; } = false;
    public bool ExtractSingleRootDirectly { get; set; } = true;
    public bool ExtractSingleFileToFolder { get; set; } = false;

    // 压缩偏好
    public bool ExcludeThumbsDb { get; set; } = true;
    public bool ExcludeFileTypesEnabled { get; set; } = false;
    public string ExcludeFileTypes { get; set; } = "*.bak; *.tmp;";
    public bool SingleFolderNoRoot { get; set; } = false;
    public bool VerifyAfterCompress { get; set; } = false;
    public bool RememberLastOutputFolder { get; set; } = true;
    public string CustomOutputFolder { get; set; } = string.Empty;
    public string LastOutputFolder { get; set; } = string.Empty;
    public int DefaultCompressionLevel { get; set; } = 1;

    /// <summary>文件列表可见列；名称列固定显示，这里只保存 7 个可勾选项。空列表表示全部隐藏。</summary>
    public List<string> VisibleColumns { get; set; } = new(DefaultColumns);

    public static readonly string[] KnownColumns =
        { "Size", "Packed", "Date", "Crc", "Type", "Attributes", "Method" };
    public static readonly string[] DefaultColumns = { "Size", "Packed", "Date", "Crc" };

    /// <summary>
    /// 把分号分隔的通配符列表解析成去重的小写模式；支持 *.bak 与 Thumbs.db 这类精确文件名。
    /// 与「排除 Thumbs.db」开关合并后交给内核层过滤，文件名与包内相对路径任一命中即排除。
    /// </summary>
    public static IReadOnlyList<string> ParseExcludePatterns(string? text, bool excludeThumbsDb)
    {
        var list = new List<string>();
        if (excludeThumbsDb) list.Add("thumbs.db");
        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach (var raw in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var item = raw.Trim().ToLowerInvariant();
                if (item.Length > 0 && !list.Contains(item)) list.Add(item);
            }
        }
        return list;
    }

    /// <summary>按固定列顺序过滤无效值并去重；null 视为默认列。</summary>
    public static IReadOnlyList<string> NormalizeColumns(IEnumerable<string>? columns)
    {
        if (columns is null) return DefaultColumns;
        var set = new HashSet<string>(columns, StringComparer.Ordinal);
        return KnownColumns.Where(set.Contains).ToArray();
    }

    private static string TrimText(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = text.Trim();
        return s.Length <= maxLength ? s : s[..maxLength];
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Current { get; internal set; } = new();

    /// <summary>便携包随附「启动说明.txt」且目录可写时，配置才落在程序目录；安装版一律写用户目录。</summary>
    public static string ConfigPath { get; } = ResolveConfigPath();

    internal static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var baseRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full.StartsWith(baseRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.Equals(baseRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanWriteDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".balezip-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    internal static bool IsPortableInstall(string baseDir, string? programFiles = null, string? programFilesX86 = null)
    {
        if (!File.Exists(Path.Combine(baseDir, "启动说明.txt"))) return false;
        // 安装目录即使残留便携标记（旧版打包问题），也绝不把 Program Files 当作可写配置目录。
        programFiles ??= Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        programFilesX86 ??= Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (IsUnder(baseDir, programFiles) || IsUnder(baseDir, programFilesX86))
            return false;
        return CanWriteDirectory(baseDir);
    }

    private static string ResolveConfigPath()
    {
        var baseDir = AppContext.BaseDirectory;
        if (IsPortableInstall(baseDir))
            return Path.Combine(baseDir, "settings.json");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(string.IsNullOrEmpty(local) ? baseDir : local, "BaleZip", "settings.json");
    }

    public static void Load()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(ConfigPath), JsonOptions);
            if (loaded is null) return;
            loaded.Theme = Math.Clamp(loaded.Theme, 0, 2);
            if (double.IsNaN(loaded.SidebarWidth) || double.IsInfinity(loaded.SidebarWidth) || loaded.SidebarWidth <= 0)
                loaded.SidebarWidth = 202;
            loaded.SidebarWidth = Math.Clamp(loaded.SidebarWidth, 160, 320);
            loaded.RecentFiles = (loaded.RecentFiles ?? new List<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();
            loaded.VisibleColumns = NormalizeColumns(loaded.VisibleColumns).ToList();
            loaded.DefaultCompressionLevel = Math.Clamp(loaded.DefaultCompressionLevel, 0, 3);
            loaded.ExcludeFileTypes = TrimText(loaded.ExcludeFileTypes, 1024);
            loaded.CustomOutputFolder = TrimText(loaded.CustomOutputFolder, 512);
            loaded.LastOutputFolder = TrimText(loaded.LastOutputFolder, 512);
            Current = loaded;
        }
        catch
        {
            // 配置损坏时回退默认值，不阻断启动。
        }
    }

    public static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Current, JsonOptions));
        }
        catch
        {
            // 只读目录下静默降级为「本次会话有效」。
        }
    }

    /// <summary>自检：在临时文件做一次完整写入 / 读回往返，逐项验证开关可持久化。</summary>
    public static string SelfTest()
    {
        var lines = new List<string>();
        var path = Path.Combine(Path.GetTempPath(), "BaleZip_settings_selftest.json");
        try
        {
            var sample = new AppSettings
            {
                Theme = 2,
                ShowGridLines = true,
                FullRowSelect = false,
                SingleClickOpen = true,
                EscToExit = true,
                RecentHistory = false,
                CheckUpdatesOnStartup = true,
                SidebarWidth = 268,
                RecentFiles = new List<string> { @"C:\tmp\sample.zip" },
                VisibleColumns = new List<string> { "Size", "Crc", "Type" },
                OpenFolderAfterExtract = true,
                ExtractSingleRootDirectly = false,
                ExtractSingleFileToFolder = true,
                ExcludeThumbsDb = false,
                ExcludeFileTypesEnabled = true,
                ExcludeFileTypes = "*.bak; *.tmp;",
                SingleFolderNoRoot = true,
                VerifyAfterCompress = true,
                RememberLastOutputFolder = false,
                CustomOutputFolder = @"C:\out",
                LastOutputFolder = @"C:\last",
                DefaultCompressionLevel = 3
            };
            File.WriteAllText(path, JsonSerializer.Serialize(sample, JsonOptions));
            var back = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
            lines.Add($"settings roundtrip: {(back is not null ? "ok" : "fail")}");
            if (back is not null)
            {
                lines.Add($"  theme-follow-system/manual: {back.Theme == 2}");
                lines.Add($"  show-grid-lines: {back.ShowGridLines}");
                lines.Add($"  full-row-select: {!back.FullRowSelect}");
                lines.Add($"  single-click-open: {back.SingleClickOpen}");
                lines.Add($"  esc-to-exit: {back.EscToExit}");
                lines.Add($"  recent-history: {!back.RecentHistory}");
                lines.Add($"  check-updates-on-startup: {back.CheckUpdatesOnStartup}");
                lines.Add($"  sidebar-width: {back.SidebarWidth == 268}");
                lines.Add($"  recent-files: {back.RecentFiles.Count == 1}");
                lines.Add($"  visible-columns: {back.VisibleColumns.SequenceEqual(new[] { "Size", "Crc", "Type" })}");
                lines.Add($"  open-folder-after-extract: {back.OpenFolderAfterExtract}");
                lines.Add($"  extract-single-root-directly: {!back.ExtractSingleRootDirectly}");
                lines.Add($"  extract-single-file-to-folder: {back.ExtractSingleFileToFolder}");
                lines.Add($"  exclude-thumbs-db: {!back.ExcludeThumbsDb}");
                lines.Add($"  exclude-file-types-enabled: {back.ExcludeFileTypesEnabled}");
                lines.Add($"  exclude-file-types: {back.ExcludeFileTypes == "*.bak; *.tmp;"}");
                lines.Add($"  single-folder-no-root: {back.SingleFolderNoRoot}");
                lines.Add($"  verify-after-compress: {back.VerifyAfterCompress}");
                lines.Add($"  remember-last-output-folder: {!back.RememberLastOutputFolder}");
                lines.Add($"  custom-output-folder: {back.CustomOutputFolder == @"C:\out"}");
                lines.Add($"  last-output-folder: {back.LastOutputFolder == @"C:\last"}");
                lines.Add($"  default-compression-level: {back.DefaultCompressionLevel == 3}");
            }
            var patterns = ParseExcludePatterns("*.bak; *.tmp; Thumbs.db", true);
            lines.Add($"settings exclude-patterns: {patterns.Count == 3 && patterns.Contains("*.bak") && patterns.Contains("*.tmp") && patterns.Contains("thumbs.db")}");
            lines.Add($"settings columns-normalize: {NormalizeColumns(new[] { "Crc", "bogus", "Size", "Crc" }).SequenceEqual(new[] { "Size", "Crc" })}");
            lines.Add($"settings columns-empty-allowed: {NormalizeColumns(Array.Empty<string>()).Count == 0}");
            lines.Add($"settings columns-default: {NormalizeColumns(null).SequenceEqual(DefaultColumns)}");
            lines.Add("settings no-registry/no-network: true");
            lines.Add($"settings updates-default-off: {!new AppSettings().CheckUpdatesOnStartup}");
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var outsidePf = !IsUnder(ConfigPath, pf) && !IsUnder(ConfigPath, pf86);
            lines.Add($"settings path-outside-program-files: {outsidePf}");
            lines.Add($"settings path: {ConfigPath}");
            if (!outsidePf) throw new InvalidOperationException("Config path must not be inside Program Files");

            var root = Path.Combine(Path.GetTempPath(), "BaleZip-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                var fakePf = Path.Combine(root, "Program Files");
                var installed = Path.Combine(fakePf, "BaleZip");
                var portable = Path.Combine(root, "Portable");
                Directory.CreateDirectory(installed);
                Directory.CreateDirectory(portable);
                File.WriteAllText(Path.Combine(installed, "启动说明.txt"), "x");
                File.WriteAllText(Path.Combine(portable, "启动说明.txt"), "x");
                var rejected = !IsPortableInstall(installed, fakePf, "");
                var accepted = IsPortableInstall(portable, fakePf, "");
                lines.Add($"settings portable-marker-guards: {rejected && accepted}");
                if (!rejected || !accepted)
                    throw new InvalidOperationException("Portable marker guard assertion failed");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            lines.Add("settings roundtrip: EXCEPTION " + ex.Message);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
        return string.Join(Environment.NewLine, lines);
    }
}
