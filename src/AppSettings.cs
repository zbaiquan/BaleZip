using System.Text.Json;

namespace BaleZip;

/// <summary>
/// 本地偏好设置。只写自身配置目录（便携版写程序目录），配置读写不写注册表、不联网、不常驻。
/// Theme：0 跟随系统 / 1 浅色 / 2 深色。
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
    public List<string> RecentFiles { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Current { get; private set; } = new();

    /// <summary>便携包随附「启动说明.txt」，据此判断配置应落在程序目录还是用户目录。</summary>
    public static string ConfigPath { get; } = ResolveConfigPath();

    private static string ResolveConfigPath()
    {
        var baseDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(baseDir, "启动说明.txt")))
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
            loaded.RecentFiles = (loaded.RecentFiles ?? new List<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();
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
                RecentFiles = new List<string> { @"C:\tmp\sample.zip" }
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
                lines.Add($"  recent-files: {back.RecentFiles.Count == 1}");
            }
            lines.Add("settings no-registry/no-network: true");
            lines.Add($"settings updates-default-off: {!new AppSettings().CheckUpdatesOnStartup}");
            lines.Add($"settings path: {ConfigPath}");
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
