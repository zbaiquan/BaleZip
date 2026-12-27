using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace BaleZip;

public partial class App : Application
{
    private Window? _window;
    private static Mutex? _instanceMutex;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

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

        // 标题栏与任务栏使用专属图标
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "BaleZip.ico");
            if (File.Exists(ico)) _window.AppWindow.SetIcon(ico);
        }
        catch { /* 图标缺失时沿用默认 */ }

        // 直接用物理像素设置窗口尺寸，避开 AppWindow.Resize 在高 DPI 下的换算偏差
        var hwnd = WindowNative.GetWindowHandle(_window);
        if (_window is UninstallWindow)
            SetWindowPos(hwnd, IntPtr.Zero, 100, 80, 960, 760, 0x0004 /* SWP_NOZORDER */);
        else
            SetWindowPos(hwnd, IntPtr.Zero, 100, 80, 1900, 1200, 0x0004 /* SWP_NOZORDER */);

        if (_window is MainWindow main)
        {
            var cli = Environment.GetCommandLineArgs();
            var verbs = new[]
            {
                "--compress-zip", "--compress-7z", "--compress-each", "--new-archive", "--checksum"
            };
            var verb = cli.Skip(1).FirstOrDefault(a =>
                verbs.Contains(a, StringComparer.OrdinalIgnoreCase));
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

    private static async Task RunSelfTestAsync()
    {
        try
        {
            var report = await SevenZipRunner.SelfTestAsync();
            report += Environment.NewLine + AppSettings.SelfTest();
            report += Environment.NewLine + FileAssociations.SelfTest();
            report += Environment.NewLine + UpdateChecker.SelfTest();
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "BaleZip_selftest.txt"), report);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "BaleZip_selftest.txt"), "EXCEPTION: " + ex);
        }
        Environment.Exit(0);
    }
}
