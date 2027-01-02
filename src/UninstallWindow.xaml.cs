using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace BaleZip;

/// <summary>
/// Friendly, fully self-contained uninstall UI. Launched with --uninstall.
/// The window only prepares the cleanup; a hidden bootstrap script in %TEMP%
/// removes the install folder after this process exits (it cannot delete itself).
/// </summary>
public sealed partial class UninstallWindow : Window
{
    private readonly string _installDir;
    private readonly string _scope;
    private string? _scriptPath;

    public UninstallWindow()
    {
        InitializeComponent();
        App.ApplyTheme(Root);

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        _installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var machine = !string.IsNullOrEmpty(programFiles) &&
                      _installDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase);
        _scope = machine ? "Machine" : "User";

        VersionText.Text = ReadProductVersion();
        PathText.Text = _installDir;
        ScopeText.Text = machine ? "所有用户（系统级安装）" : "仅当前用户";
        SizeText.Text = FormatSize(DirectorySize(_installDir));
    }

    private string ReadProductVersion()
    {
        try
        {
            var exe = Path.Combine(_installDir, "BaleZip.exe");
            var v = File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).ProductVersion : null;
            return string.IsNullOrWhiteSpace(v) ? "1.0.0" : v;
        }
        catch { return "1.0.0"; }
    }

    private static long DirectorySize(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)
                .Aggregate(0L, (sum, f) => sum + f.Length);
        }
        catch { return 0; }
    }

    private static string FormatSize(long bytes) =>
        bytes <= 0 ? "未知" : $"{bytes / 1024.0 / 1024.0:F1} MB（{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB 以内）";

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        StartButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        DonePanel.Visibility = Visibility.Collapsed;
        FooterHint.Text = "正在准备卸载…";

        try
        {
            Step("正在温和关闭其他 BaleZip 窗口…", 20);
            await CloseOtherInstancesAsync();

            Step("正在准备清理清单…", 60);
            _scriptPath = WriteBootstrapScript();

            Step("准备完成", 100);
            DonePanel.Visibility = Visibility.Visible;
            StartButton.Visibility = Visibility.Collapsed;
            CancelButton.Visibility = Visibility.Collapsed;
            FinishButton.Visibility = Visibility.Visible;
            FooterHint.Text = "点「完成」即自动收尾，无需其他操作";
        }
        catch (Exception ex)
        {
            StepText.Text = "准备失败：" + ex.Message;
            StartButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            FooterHint.Text = "可以重试，或取消后手动删除安装文件夹";
        }
    }

    private void Step(string text, int value)
    {
        StepText.Text = text;
        UninstallProgress.Value = value;
    }

    private static async Task CloseOtherInstancesAsync()
    {
        var others = Process.GetProcessesByName("BaleZip")
            .Where(p => p.Id != Environment.ProcessId).ToList();
        if (others.Count == 0) return;
        foreach (var p in others)
        {
            try { p.CloseMainWindow(); } catch { /* already gone */ }
        }
        await Task.Delay(900);
        foreach (var p in others)
        {
            try { p.Refresh(); if (!p.HasExited) p.Kill(); } catch { /* already gone */ }
        }
    }

    private string WriteBootstrapScript()
    {
        // Pure ASCII + CRLF: PowerShell 5.1 parses it correctly under any OEM code page.
        const string script = """
param([string]$Dir,[string]$Scope,[int]$UiPid)
$ErrorActionPreference = 'SilentlyContinue'

# Wait for the uninstall UI to exit so its own exe can be removed.
for ($i = 0; $i -lt 60; $i++) {
  if (-not (Get-Process -Id $UiPid -ErrorAction SilentlyContinue)) { break }
  Start-Sleep -Milliseconds 200
}
Get-Process BaleZip -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

$unins = Join-Path $Dir 'unins000.exe'
if (Test-Path -LiteralPath $unins) {
  # Inno Setup keeps its own file/shortcut/registry manifest and self-bootstraps.
  Start-Process -FilePath $unins -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait
} else {
  # Local dev install (no Inno uninstaller): remove the folder ourselves.
  if (Test-Path -LiteralPath $Dir) { Remove-Item -LiteralPath $Dir -Recurse -Force }
}

$sm1 = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$sm2 = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
$desk1 = [Environment]::GetFolderPath('Desktop')
$desk2 = Join-Path $env:PUBLIC 'Desktop'
foreach ($d in @($sm1, $sm2, $desk1, $desk2)) {
  foreach ($n in @('BaleZip.lnk', 'Uninstall BaleZip.lnk')) {
    $p = Join-Path $d $n
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force }
  }
}

foreach ($hive in @('HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
                    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
                    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')) {
  foreach ($k in @('BaleZip', 'BaleZip_is1')) {
    $p = Join-Path $hive $k
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force }
  }
  # Inno Setup names its key after AppId; find it by display name instead of guessing.
  Get-ChildItem -LiteralPath $hive -ErrorAction SilentlyContinue | ForEach-Object {
    $dn = (Get-ItemProperty -LiteralPath $_.PSPath -Name DisplayName -ErrorAction SilentlyContinue).DisplayName
    if ($dn -eq 'BaleZip') { Remove-Item -LiteralPath $_.PSPath -Recurse -Force }
  }
}

# Keep non-empty folders (never delete files the user may have put there).
if (Test-Path -LiteralPath $Dir) {
  $left = @(Get-ChildItem -LiteralPath $Dir -Force)
  if ($left.Count -eq 0) { Remove-Item -LiteralPath $Dir -Force }
}

$upd = Join-Path $env:LOCALAPPDATA 'BaleZip\updates'
if (Test-Path -LiteralPath $upd) {
  Get-ChildItem -LiteralPath $upd -File | Where-Object { $_.Name -eq 'BaleZip-installing.flag' -or $_.Name -like 'BaleZip-*-Setup.exe' -or $_.Name -like '*.part' } | Remove-Item -Force
  if (@(Get-ChildItem -LiteralPath $upd -Force).Count -eq 0) { Remove-Item -LiteralPath $upd -Force }
}

$tmp = $env:TEMP
$prev = Join-Path $tmp 'BaleZip-Preview'
if (Test-Path -LiteralPath $prev) { Remove-Item -LiteralPath $prev -Recurse -Force }
Remove-Item -LiteralPath (Join-Path $tmp 'BaleZip_selftest.txt') -Force
Get-ChildItem -LiteralPath $tmp -Filter 'BaleZip-Uninstall-*.ps1' -File | Remove-Item -Force
Remove-Item -LiteralPath $PSCommandPath -Force
""";
        var path = Path.Combine(Path.GetTempPath(), $"BaleZip-Uninstall-{Environment.ProcessId}.ps1");
        File.WriteAllText(path, script.Replace("\r\n", "\n").Replace("\n", "\r\n"), Encoding.ASCII);
        return path;
    }

    private void OnFinish(object sender, RoutedEventArgs e)
    {
        if (_scriptPath is null || !File.Exists(_scriptPath)) return;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var a in new[]
                     {
                         "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
                         "-File", _scriptPath,
                         "-Dir", _installDir,
                         "-Scope", _scope,
                         "-UiPid", Environment.ProcessId.ToString()
                     }) psi.ArgumentList.Add(a);
            Process.Start(psi);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            StepText.Text = "启动清理失败：" + ex.Message;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_scriptPath is not null)
        {
            try { if (File.Exists(_scriptPath)) File.Delete(_scriptPath); } catch { /* ignore */ }
        }
        Environment.Exit(0);
    }
}
