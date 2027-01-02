using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace BaleZip;

public partial class App : Application
{
    private Window? _window;
    private static Mutex? _instanceMutex;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    // 程序级最小窗口尺寸（逻辑像素，对应整个窗口外框）；工具栏与内容区据此留出安全空间。
    internal const int MinMainWindowWidth = 960;
    internal const int MinMainWindowHeight = 560;
    internal const int MinUninstallWindowWidth = 640;
    internal const int MinUninstallWindowHeight = 520;

    /// <summary>右键 shell 扩展可能下发的命令行动词（压缩菜单 + 压缩包解压菜单）。</summary>
    internal static readonly string[] ShellVerbs =
    {
        "--compress-zip", "--compress-7z", "--compress-each", "--new-archive", "--checksum", "--open",
        "--extract-here", "--extract-smart", "--extract-named", "--extract-browse"
    };

    /// <summary>
    /// 按显示器工作区计算初始窗口位置与物理像素尺寸：默认尺寸不变，尽量在桌面居中；
    /// 仅当工作区不足以容纳时收敛，且不把窗口压得小于程序级最小尺寸。
    /// </summary>
    internal static (int X, int Y, int Width, int Height) ComputeWindowBounds(
        int workLeft, int workTop, int workRight, int workBottom, int dpi, bool isUninstall)
    {
        const int edge = 12;
        var workW = Math.Max(1, workRight - workLeft);
        var workH = Math.Max(1, workBottom - workTop);
        var desiredW = isUninstall ? 960 : 1900;
        var desiredH = isUninstall ? 760 : 1200;
        var scale = Math.Max(96, dpi) / 96.0;
        var minW = (int)Math.Ceiling((isUninstall ? MinUninstallWindowWidth : MinMainWindowWidth) * scale);
        var minH = (int)Math.Ceiling((isUninstall ? MinUninstallWindowHeight : MinMainWindowHeight) * scale);
        var maxW = Math.Max(1, workW - edge * 2);
        var maxH = Math.Max(1, workH - edge * 2);
        var w = Math.Clamp(Math.Min(desiredW, maxW), Math.Min(minW, maxW), maxW);
        var h = Math.Clamp(Math.Min(desiredH, maxH), Math.Min(minH, maxH), maxH);
        var x = Math.Clamp(workLeft + (workW - w) / 2, workLeft + edge, Math.Max(workLeft + edge, workRight - w - edge));
        var y = Math.Clamp(workTop + (workH - h) / 2, workTop + edge, Math.Max(workTop + edge, workBottom - h - edge));
        return (x, y, w, h);
    }

    /// <summary>
    /// 按所在显示器工作区把辅助窗口设为指定逻辑尺寸并居中（物理像素定位）。
    /// 尺寸会按工作区收敛，保证不越界且不小于给定下限。
    /// </summary>
    internal static void PlaceCentered(Window window, int widthDips, int heightDips, int minWidthDips, int minHeightDips)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info)) return;
            var scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96.0;
            var workW = Math.Max(1, info.rcWork.Right - info.rcWork.Left);
            var workH = Math.Max(1, info.rcWork.Bottom - info.rcWork.Top);
            const int edge = 12;
            var minW = (int)Math.Ceiling(minWidthDips * scale);
            var minH = (int)Math.Ceiling(minHeightDips * scale);
            var maxW = Math.Max(1, workW - edge * 2);
            var maxH = Math.Max(1, workH - edge * 2);
            var w = Math.Clamp((int)Math.Round(widthDips * scale), Math.Min(minW, maxW), maxW);
            var h = Math.Clamp((int)Math.Round(heightDips * scale), Math.Min(minH, maxH), maxH);
            var x = Math.Clamp(info.rcWork.Left + (workW - w) / 2,
                info.rcWork.Left + edge, Math.Max(info.rcWork.Left + edge, info.rcWork.Right - w - edge));
            var y = Math.Clamp(info.rcWork.Top + (workH - h) / 2,
                info.rcWork.Top + edge, Math.Max(info.rcWork.Top + edge, info.rcWork.Bottom - h - edge));
            SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0004 /* SWP_NOZORDER */);
        }
        catch { /* 取不到显示器信息时保留系统默认位置 */ }
    }

    internal static string SelfTest()
    {
        var lines = new List<string> { "window bounds:" };
        var lightOk = TryGetThemeResource(Application.Current.Resources, "Light", "TextFillColorSecondary", out var lc);
        var darkOk = TryGetThemeResource(Application.Current.Resources, "Default", "TextFillColorSecondary", out var dc);
        var brushesDiffer = lc is Windows.UI.Color lcol && dc is Windows.UI.Color dcol && lcol != dcol;
        lines.Add($"theme colors: light={lightOk} ({lc}) dark={darkOk} ({dc}) differs={brushesDiffer}");
        if (!lightOk || !darkOk || !brushesDiffer)
            throw new InvalidOperationException("Theme dictionary lookup failed");
        foreach (var brush in new[]
                 {
                     "TextFillColorSecondaryBrush", "TextFillColorPrimaryBrush",
                     "DividerStrokeColorDefaultBrush", "ControlFillColorDefaultBrush",
                     "ControlFillColorSecondaryBrush"
                 })
        {
            var foundLight = TryGetThemeResource(Application.Current.Resources, "Light", brush[..^"Brush".Length], out _);
            var foundDark = TryGetThemeResource(Application.Current.Resources, "Default", brush[..^"Brush".Length], out _);
            if (!foundLight || !foundDark)
                throw new InvalidOperationException($"Missing theme color for {brush}");
        }
        lines.Add("theme colors all-keys: ok");
        var cases = new (string Name, int WorkW, int WorkH, int Dpi, bool Exact)[]
        {
            ("4k150", 3840, 2100, 144, true),
            ("4k100", 3840, 2112, 96, true),
            ("2k100", 2560, 1400, 96, true),
            ("1080p100", 1920, 1040, 96, false),
            ("1080p150", 1920, 1040, 144, false),
            ("1366x768-125", 1366, 728, 120, false),
            ("1024x700-100", 1024, 676, 96, false)
        };
        foreach (var c in cases)
        {
            var b = ComputeWindowBounds(0, 0, c.WorkW, c.WorkH, c.Dpi, false);
            var inside = b.X >= 0 && b.Y >= 0 && b.X + b.Width <= c.WorkW && b.Y + b.Height <= c.WorkH;
            var scale = c.Dpi / 96.0;
            var minOk = b.Width >= MinMainWindowWidth * scale - 1 && b.Height >= MinMainWindowHeight * scale - 1;
            var defaultOk = b.X == (c.WorkW - 1900) / 2 && b.Y == (c.WorkH - 1200) / 2
                         && b.Width == 1900 && b.Height == 1200;
            lines.Add($"  {c.Name}: inside={inside} min={minOk} default-kept={(c.Exact ? defaultOk.ToString() : "n/a")} [{b.X},{b.Y} {b.Width}x{b.Height}]");
            if (!inside || !minOk || (c.Exact && !defaultOk))
                throw new InvalidOperationException($"Window bounds assertion failed: {c.Name}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>当前生效的主题：0 跟随系统 / 1 浅色 / 2 深色。只读查询，不改系统设置。</summary>
    internal static ElementTheme CurrentRequestedTheme => AppSettings.Current.Theme switch
    {
        1 => ElementTheme.Light,
        2 => ElementTheme.Dark,
        _ => IsSystemDark() ? ElementTheme.Dark : ElementTheme.Light
    };

    /// <summary>只读查询系统主题，不修改任何系统设置。</summary>
    internal static bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch { return false; }
    }

    internal static void ApplyTheme(FrameworkElement root) => root.RequestedTheme = CurrentRequestedTheme;

    /// <summary>
    /// 从 WinUI 主题字典按当前明暗取色并构造笔刷。
    /// 不能直接用 Application.Current.Resources[key]：WinUI 3 在代码里这样取笔刷永远返回浅色版本，
    /// 深色模式下的辅助文字会变成深灰、几乎看不清（microsoft-ui-xaml#7663）。
    /// 主题字典里的 Color 资源是各主题独立定值，按 Light / Default（深色）取色即可。
    /// </summary>
    private static readonly Dictionary<(ElementTheme, string), Brush> ThemeBrushCache = new();

    internal static Brush ThemeBrush(string brushKey)
    {
        var theme = CurrentRequestedTheme;
        lock (ThemeBrushCache)
            if (ThemeBrushCache.TryGetValue((theme, brushKey), out var cached)) return cached;

        // WinUI 3 的 XamlControlsResources 用 Default 表示深色、Light 表示浅色（没有 Dark 键）。
        var themeName = theme == ElementTheme.Dark ? "Default" : "Light";
        var colorKey = brushKey.EndsWith("Brush", StringComparison.Ordinal)
            ? brushKey[..^"Brush".Length] : brushKey;
        Brush? result = null;
        if (TryGetThemeResource(Application.Current.Resources, themeName, colorKey, out var value)
            && value is Windows.UI.Color color) result = new SolidColorBrush(color);
        if (result is null
            && TryGetThemeResource(Application.Current.Resources, themeName, brushKey, out var brushValue)
            && brushValue is Brush brush) result = brush;
        result ??= Application.Current.Resources[brushKey] as Brush
            ?? new SolidColorBrush(Microsoft.UI.Colors.Gray);
        lock (ThemeBrushCache) ThemeBrushCache[(theme, brushKey)] = result;
        return result;
    }

    private static bool TryGetThemeResource(ResourceDictionary dict, string themeName, string key, out object? value)
    {
        if (dict.ThemeDictionaries.TryGetValue(themeName, out var themed)
            && themed is ResourceDictionary themeDict
            && themeDict.ContainsKey(key))
        {
            value = themeDict[key];
            return true;
        }
        foreach (var merged in dict.MergedDictionaries)
            if (TryGetThemeResource(merged, themeName, key, out value)) return true;
        value = null;
        return false;
    }

    public App()
    {
        InitializeComponent();
        // 安装器 [Setup] AppMutex 用：只表示「本程序进程存活」，不做单实例限制。
        // 句柄由静态字段持有到进程退出，安装器据此给出明确提示，而不会去结束 explorer。
        try { _instanceMutex = new Mutex(true, "BaleZip.SingleInstance", out _); }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppSettings.Load();
        if (Environment.GetCommandLineArgs().Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunSelfTestAsync();
            return;
        }

        _window = Environment.GetCommandLineArgs().Any(a =>
            a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase))
            ? new UninstallWindow()
            : new MainWindow();
        _window.Activate();
        ApplyWindowMinimum(_window, _window is UninstallWindow);

        // 标题栏与任务栏使用专属图标
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "BaleZip.ico");
            if (File.Exists(ico)) _window.AppWindow.SetIcon(ico);
        }
        catch { /* 图标缺失时沿用默认 */ }

        // 直接用物理像素设置窗口尺寸，避开 AppWindow.Resize 在高 DPI 下的换算偏差；
        // 按所在显示器工作区收敛，默认尺寸不变并在桌面居中。
        var hwnd = WindowNative.GetWindowHandle(_window);
        int wx = 100, wy = 80, ww = 1900, wh = 1200;
        try
        {
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var bounds = ComputeWindowBounds(
                    info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom,
                    (int)GetDpiForWindow(hwnd), _window is UninstallWindow);
                (wx, wy, ww, wh) = bounds;
            }
        }
        catch { /* 取不到显示器信息时回退到默认尺寸 */ }
        SetWindowPos(hwnd, IntPtr.Zero, wx, wy, ww, wh, 0x0004 /* SWP_NOZORDER */);

        if (_window is MainWindow main)
        {
            var cli = Environment.GetCommandLineArgs();
            var verb = cli.Skip(1).FirstOrDefault(a =>
                ShellVerbs.Contains(a, StringComparer.OrdinalIgnoreCase));
            // 右键 shell 扩展把选中的文件 / 文件夹逐个以引号路径传入。
            var paths = cli.Skip(1)
                .Where(a => !a.StartsWith("--", StringComparison.Ordinal))
                .Where(a => File.Exists(a) || Directory.Exists(a))
                .ToList();
            if (verb is not null)
                main.QueueShellCommand(verb.ToLowerInvariant(), paths);
            else if (cli.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase)))
                _ = main.RunDemoAsync();
            else
            {
                // 文件关联 / 右键「打开方式」/ 命令行双击都会走 "BaleZip.exe" "%1"。
                // 取第一个真实存在的文件参数，直接打开，而不是只弹一个空窗口。
                var target = cli.Skip(1).FirstOrDefault(a =>
                    !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a));
                if (target is not null) _ = main.OpenArchiveAsync(target);
            }
        }
    }

    /// <summary>给 Win32 顶层窗口设置真正的拖动下限，不依赖 Win11 系统默认最小值。</summary>
    private static void ApplyWindowMinimum(Window window, bool isUninstall)
    {
        try
        {
            if (window.AppWindow.Presenter is not OverlappedPresenter presenter) return;
            var hwnd = WindowNative.GetWindowHandle(window);
            var scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96.0;
            presenter.PreferredMinimumWidth = (int)Math.Ceiling(
                (isUninstall ? MinUninstallWindowWidth : MinMainWindowWidth) * scale);
            presenter.PreferredMinimumHeight = (int)Math.Ceiling(
                (isUninstall ? MinUninstallWindowHeight : MinMainWindowHeight) * scale);
        }
        catch { /* 呈现器不支持时退化为 XAML 布局下限 */ }
    }

    private static async Task RunSelfTestAsync()
    {
        try
        {
            var report = await SevenZipRunner.SelfTestAsync();
            report += Environment.NewLine + AppSettings.SelfTest();
            report += Environment.NewLine + FileAssociations.SelfTest();
            report += Environment.NewLine + UpdateChecker.SelfTest();
            report += Environment.NewLine + await ChecksumCalculator.SelfTestAsync();
            report += Environment.NewLine + ChecksumColumnLayout.SelfTest();
            report += Environment.NewLine + ChecksumCommandRouter.SelfTest();
            report += Environment.NewLine + MainWindow.SelfTest();
            report += Environment.NewLine + ExtractConflictPolicy.SelfTest();
            report += Environment.NewLine + ArchiveProbe.SelfTest();
            report += Environment.NewLine + BatchObservableCollection<int>.SelfTest();
            report += Environment.NewLine + ZipFastReader.SelfTest();
            report += Environment.NewLine + SelfTest();
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "BaleZip_selftest.txt"), report);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "BaleZip_selftest.txt"), "EXCEPTION: " + ex);
        }
        Environment.Exit(0);
    }
}
