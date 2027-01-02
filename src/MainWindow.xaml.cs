using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;

namespace BaleZip;

public sealed partial class MainWindow : Window
{
    private readonly BatchObservableCollection<ArchiveFileItem> _allFiles = new();
    private readonly BatchObservableCollection<ArchiveFileItem> _visibleFiles = new();
    private readonly ObservableCollection<string> _recentArchives = new();
    private string _filter = "全部文件";
    private string? _currentArchive;
    private string? _currentPassword;
    private bool _currentArchiveEncrypted;
    private bool _busy;
    private (string Verb, IReadOnlyList<string> Paths)? _pendingShell;
    private ChecksumWindow? _checksumWindow;
    private UISettings? _uiSettings;
    private readonly List<ContentDialog> _activeDialogs = new();
    private DateTime _lastItemClick;
    private const double DefaultSidebarWidth = 202;
    private const double MinSidebarWidth = 160;
    private const double MaxSidebarWidth = 320;
    private const int IdcSizeWe = 13;
    private const int IdcArrow = 32512;

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private string? _suppressedRecentPath;
    private DateTime _suppressedRecentUntil;

    private static readonly string[] ArchiveExtensions = FileAssociations.SupportedExtensions;
    private static readonly string[] ColumnLabels =
        { "原始大小", "压缩后", "修改日期", "CRC", "文件类型", "文件属性", "压缩方式" };
    private static readonly double[] ColumnWidths = { 96, 96, 126, 88, 72, 80, 100 };

    public MainWindow()
    {
        InitializeComponent();

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        FileList.ItemsSource = _visibleFiles;
        ArchiveList.ItemsSource = _recentArchives;
        StatusRight.Text = "就绪";
        // 7z.dll 冷加载挪到窗口 Loaded 后的线程池：ZIP / ZIP64 快速列包根本不用内核，
        // 从资源管理器 / Shell 关联启动时先把首屏画出来，不把内核加载放在关键路径上。
        KernelText.Text = "内核：7-Zip SDK · 进程内";
        UpdatePasswordButton();
        InitializeShellCommands();
        // 右键菜单在窗口刚 Activate 时就会下命令，XamlRoot 尚未就绪会弹不出 ContentDialog；
        // 统一排队到 Loaded 之后再执行。
        RootGrid.Loaded += (_, _) =>
        {
            // 首屏已就绪后再解析 7z.dll 版本并回填状态栏（后台线程，不阻塞打开流程）。
            _ = Task.Run(() =>
            {
                var kernel = SevenZipRunner.KernelVersion();
                DispatcherQueue.TryEnqueue(() => KernelText.Text = $"内核：{kernel}");
            });
            if (_pendingShell is not null)
            {
                var pending = _pendingShell.Value;
                _pendingShell = null;
                _ = RunShellCommandAsync(pending.Verb, pending.Paths);
            }
            // 上次「立即安装」留下的下载缓存，在新版启动后静默清理，不留后台进程。
            UpdateChecker.CleanupAfterInstall();
            // 仅当用户显式开启时才联网，且只做一次只读版本检查；
            // 发现新版本只提醒，绝不自动下载或安装。
            if (AppSettings.Current.CheckUpdatesOnStartup)
            {
                var timer = DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromSeconds(3);
                timer.IsRepeating = false;
                timer.Tick += (_, _) => { _ = CheckForUpdatesAsync(userInitiated: false); };
                timer.Start();
            }
        };
        Closed += (_, _) => CleanPreviewDir();
    }

    private static bool IsArchivePath(string path)
    {
        var ext = Path.GetExtension(path);
        return ArchiveExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) ||
               path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 压缩 / 解压进度会话：弹出独立的进度窗（百分比 + 当前文件 + 已用时 + 取消），
    /// 同时把进度同步到状态栏的细进度条。取消令牌由会话持有，
    /// 内核在条目边界处中止，操作结束后会话失效，迟到回调不再改界面。
    /// </summary>
    private sealed class ProgressSession : IDisposable
    {
        private readonly MainWindow _owner;
        private readonly string _label;
        private readonly CancellationTokenSource _cts = new();
        private readonly DelegateProgress<OperationProgress> _sink;
        private int _shownPercent;
        private bool _active = true;

        public ProgressWindow Window { get; }
        public CancellationToken Token => _cts.Token;
        public IProgress<OperationProgress> Sink => _sink;

        public ProgressSession(MainWindow owner, string label)
        {
            _owner = owner;
            _label = label;
            Window = new ProgressWindow(label);
            App.PlaceCentered(Window, 520, 300, 420, 250);
            Window.Activate();
            Window.CancelRequested += () =>
            {
                try { _cts.Cancel(); } catch { /* 已释放 */ }
            };
            _sink = new DelegateProgress<OperationProgress>(p => owner.DispatcherQueue.TryEnqueue(() =>
            {
                if (!_active) return;
                // 进度条只增不减：内核的字节百分比偶尔会回落，界面不能跟着倒退。
                if (p.Percent < _shownPercent) return;
                _shownPercent = p.Percent;
                Window.Report(p.Percent, p.CurrentFile);
                owner.Progress.Visibility = Visibility.Visible;
                owner.Progress.Value = p.Percent;
                owner.StatusRight.Text = $"{label} {p.Percent}%";
                owner.StatusText.Text = $"{label}中…";
            }));
        }

        /// <summary>重置进度显示（同一窗口接着跑下一个包时用）。</summary>
        public void Reset()
        {
            _shownPercent = 0;
            Window.Reset();
        }

        public void Dispose()
        {
            _active = false;
            Window.Finish();
            try { Window.Close(); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }

    private sealed class DelegateProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;
        public DelegateProgress(Action<T> handler) => _handler = handler;
        public void Report(T value) => _handler(value);
    }

    /// <summary>
    /// 统一的压缩 / 解压执行入口：拉起进度窗、执行内核、把取消令牌接进去。
    /// 内核返回 Canceled 时不做失败弹窗，由调用方按「用户取消」口径收尾。
    /// </summary>
    private async Task<CommandResult> RunOperationAsync(
        string label,
        Func<IProgress<OperationProgress>, CancellationToken, Task<CommandResult>> operation,
        ProgressSession? reuse = null)
    {
        var session = reuse ?? new ProgressSession(this, label);
        try
        {
            return await operation(session.Sink, session.Token);
        }
        finally
        {
            if (reuse is null) session.Dispose();
        }
    }

    private void SetBusy(bool value, string status)
    {
        _busy = value;
        OpenButton.IsEnabled = !value;
        NewButton.IsEnabled = !value;
        ExtractButton.IsEnabled = !value && _visibleFiles.Count > 0 && _currentArchive is not null;
        PreviewButton.IsEnabled = !value && _visibleFiles.Count > 0 && _currentArchive is not null;
        TestButton.IsEnabled = !value && _currentArchive is not null;
        PasswordButton.IsEnabled = !value && _currentArchive is not null;
        StatusRight.Text = status;
        UpdatePasswordButton();
        if (!value)
        {
            Progress.Visibility = Visibility.Collapsed;
            StatusText.Text = _currentArchive is null ? "就绪" : $"{_visibleFiles.Count} 项";
        }
    }

    /// <summary>
    /// 让「解压密码」的状态一眼可见：只影响本次会话的读取密码，绝不会改动压缩包。
    /// </summary>
    private void UpdatePasswordButton()
    {
        var hasPassword = !string.IsNullOrEmpty(_currentPassword);
        PasswordButton.Content = hasPassword ? "解压密码 ✓" : "解压密码";
        ToolTipService.SetToolTip(PasswordButton, hasPassword
            ? "已指定解压密码（仅本次会话有效，不会修改压缩包）；点击可更换或清除"
            : "为当前压缩包指定读取用的密码，仅本次会话有效，不会修改压缩包");
    }

    public async Task OpenArchiveAsync(string path, string? password = null)
    {
        if (_busy) return;
        if (!File.Exists(path))
        {
            await ShowErrorAsync("找不到文件", path);
            return;
        }

        // 列包前只读尾部预检：大包先给出规模提示，避免界面看起来像死机。
        // 预检只读 64 KiB，不解压、不遍历条目，非 ZIP 格式会安静降级为「不知道」。
        var probe = ArchiveProbe.Read(path);
        SetBusy(true, probe.IsLarge ? $"正在读取 {probe.EntryCount} 个条目…" : "读取中…");
        // 先把状态画到界面上再开始重活：否则数万条目时窗口会一直空白，看起来像卡死。
        await YieldToUiAsync();

        // 大包的进度窗覆盖「列包 → 生成列表 → 填充界面」整个过程。
        // 只包住内核调用的话，进度窗会在列表真正出现前就关掉（实测只闪现 0.3 秒），
        // 用户看到的就是「弹出来了又什么都没有，也没有进度条」。
        ProgressSession? session = null;
        try
        {
            var pass = password;

            async Task<CommandResult> ListAsync(string? pwd)
            {
                if (session is null) return await SevenZipRunner.ListAsync(path, pwd);
                return await SevenZipRunner.ListAsync(path, pwd, session.Token, session.Sink);
            }

            if (probe.IsLarge) session = new ProgressSession(this, "读取压缩包");
            var result = await ListAsync(pass);
            if (!result.Success && (result.ExitCode == 2 || result.FriendlyError == "需要密码"))
            {
                // 密码对话框与进度窗同屏会互相遮挡：先收掉进度窗再问密码。
                session?.Dispose();
                session = null;
                var ask = await AskPasswordAsync("压缩包已加密", Path.GetFileName(path), false);
                if (!ask.Ok) { SetBusy(false, "已取消"); return; }
                pass = ask.Password;
                if (probe.IsLarge) session = new ProgressSession(this, "读取压缩包");
                result = await ListAsync(pass);
            }

            if (result.Canceled) { SetBusy(false, "已取消"); return; }
            if (!result.Success)
            {
                await ShowErrorAsync("无法打开压缩包", result.FriendlyError ?? "未知错误");
                SetBusy(false, "打开失败");
                return;
            }

            var entries = result.Entries
                .Where(e => !e.IsFolder)
                .ToList();

            _currentArchive = path;
            _currentPassword = pass;
            _currentArchiveEncrypted = entries.Any(e => e.Encrypted);

            // 视图模型在后台线程构造：4.8 万个条目在 UI 线程构造会把窗口卡成一片空白。
            session?.Window.SetStage("正在生成列表…");
            var items = await Task.Run(() => entries.Select(e => new ArchiveFileItem(e)).ToList());
            await YieldToUiAsync();

            // 一次 Reset 通知代替逐条 Add：数万条目时不再让 UI 线程处理数万次集合变更。
            _allFiles.ReplaceAll(items);

            RecordRecentArchive(path);
            foreach (var item in ArchiveList.Items.OfType<ListViewItem>())
                item.IsSelected = false;

            ArchiveTitle.Text = Path.GetFileName(path);
            ArchivePath.Text = path;
            var total = entries.Sum(e => e.Size);
            ArchiveMeta.Text = $"{entries.Count} 项 · {SevenZipRunner.FormatSize(total)}" +
                               (result.PackedSize > 0 ? $" · 压缩后 {SevenZipRunner.FormatSize(result.PackedSize)}" : "") +
                               (probe.IsZip64 ? " · ZIP64" : "") +
                               (_currentArchiveEncrypted ? " · 已加密" : "");

            ApplyFilter();
            SetBusy(false, "已打开");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("打开失败", ex.Message);
            SetBusy(false, "出错");
        }
        finally
        {
            session?.Dispose();
        }
    }

    /// <summary>把控制权还给 UI 线程一次，让刚设置的状态先画到屏幕上再继续干活。</summary>
    private Task YieldToUiAsync()
    {
        var tcs = new TaskCompletionSource();
        if (!DispatcherQueue.TryEnqueue(() => tcs.TrySetResult())) tcs.TrySetResult();
        return tcs.Task;
    }

    private async Task ExtractAsync(string outputDir, IReadOnlyList<string>? selected = null)
    {
        if (_currentArchive is null || _busy) return;
        outputDir = Path.GetFullPath(outputDir);
        var wanted = selected is { Count: > 0 }
            ? selected.ToList()
            : _allFiles.Select(i => i.FullPath).Where(p => p is not null).Select(p => p!).ToList();
        // 不安全条目（绝对路径 / 设备名 / ADS / 结尾点空格 / 越界）与重解析点条目不交给解压内核。
        var reparsePaths = new HashSet<string>(
            _allFiles.Where(i => i.IsReparsePoint && i.FullPath is not null)
                     .Select(i => i.FullPath!), StringComparer.OrdinalIgnoreCase);
        var safeWanted = wanted.Where(e =>
            !reparsePaths.Contains(e) && ExtractConflictPolicy.SafeTargetPath(outputDir, e).Length > 0).ToList();
        var rejectedCount = wanted.Count - safeWanted.Count;
        var plan = ExtractConflictPolicy.Analyze(safeWanted, outputDir);
        ConflictResolution? resolution = null;
        if (plan.Conflicts.Count > 0)
        {
            resolution = await AskExtractConflictsAsync(plan, outputDir);
            if (resolution is null) { SetBusy(false, "已取消"); return; }
        }
        // 选择「跳过」的条目根本不交给解压内核；未预判到的冲突改写到临时丢弃文件，绝不静默覆盖。
        var extractEntries = resolution is null
            ? safeWanted
            : safeWanted.Where(e =>
            {
                var target = ExtractConflictPolicy.SafeTargetPath(outputDir, e);
                return target.Length > 0
                    && !resolution.SkippedTargets.Contains(ExtractConflictPolicy.NormalizeKey(target, outputDir));
            }).ToList();
        var discard = resolution is null
            ? string.Empty
            : Path.Combine(Path.GetTempPath(), "BaleZip-Discard-" + Guid.NewGuid().ToString("N") + ".tmp");
        Func<string, string?>? resolver = resolution is null
            ? null
            : raw => resolution.Map.TryGetValue(ExtractConflictPolicy.NormalizeKey(raw, outputDir), out var target)
                ? target
                : discard;

        var before = SnapshotFiles(outputDir);
        SetBusy(true, "解压中…");
        try
        {
            CommandResult result = new(true, 0, string.Empty, string.Empty, null);

            if (extractEntries.Count > 0)
            {
                result = await RunOperationAsync("解压", (p, ct) => SevenZipRunner.ExtractAsync(
                    _currentArchive, outputDir, _currentPassword, extractEntries, p, resolver, ct));
                if (!result.Success && result.IsWrongPassword)
                {
                    var ask = await AskPasswordAsync("密码不正确", "请重新输入解压密码", false);
                    if (!ask.Ok) { SetBusy(false, "已取消"); return; }
                    _currentPassword = ask.Password;
                    result = await RunOperationAsync("解压", (p, ct) => SevenZipRunner.ExtractAsync(
                        _currentArchive, outputDir, _currentPassword, extractEntries, p, resolver, ct));
                }
            }
            if (result.Canceled)
            {
                var doneFiles = CountNewFiles(outputDir, before);
                SetBusy(false, "已取消");
                await ShowInfoAsync("已取消解压",
                    doneFiles > 0
                        ? $"已取消解压，已写入 {doneFiles} 个文件（保留在原处，未自动删除）。"
                        : "已取消解压，未写入任何文件。");
                return;
            }
            if (!result.Success)
            {
                var written = CountNewFiles(outputDir, before);
                var reason = result.FriendlyError ?? "未知错误";
                var content = written > 0
                    ? $"{reason}。\n\n解压未完成：已写入 {written} 个文件，可能不完整。已写入的文件保留在原处，未自动删除。"
                    : result.IsCrcError
                        ? $"{reason}。\n\n解压未完成：部分文件可能不完整，已写入的文件保留在原处，未自动删除。"
                        : reason;
                var fail = new ContentDialog
                {
                    Title = "解压失败",
                    Content = content,
                    PrimaryButtonText = "打开文件夹",
                    CloseButtonText = "好",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = RootGrid.XamlRoot
                };
                if (await ShowThemedAsync(fail) == ContentDialogResult.Primary)
                    OpenExplorerFolder(outputDir);
                SetBusy(false, "解压失败");
                return;
            }
            var autoOpen = AppSettings.Current.OpenFolderAfterExtract;
            if (autoOpen) OpenExplorerFolder(outputDir);
            var detail = new StringBuilder($"已解压到：\n{outputDir}");
            if (resolution is not null)
                detail.Append("\n\n同名冲突处理：")
                      .Append($"覆盖 {resolution.Overwritten} · 跳过 {resolution.Skipped} · 重命名 {resolution.Renamed}");
            if (rejectedCount > 0)
                detail.Append($"\n\n已拒绝 {rejectedCount} 个不安全条目（越界 / 设备名 / 非法字符 / 链接），未写入磁盘");
            if (autoOpen) detail.Append("\n\n已自动打开目标文件夹。");
            var done = new ContentDialog
            {
                Title = "解压完成",
                Content = detail.ToString(),
                PrimaryButtonText = autoOpen ? null : "打开文件夹",
                CloseButtonText = "好",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await ShowThemedAsync(done) == ContentDialogResult.Primary)
                OpenExplorerFolder(outputDir);
            SetBusy(false, "解压完成");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("解压失败", ex.Message);
            SetBusy(false, "出错");
        }
        finally
        {
            if (discard.Length > 0)
            {
                try { if (File.Exists(discard)) File.Delete(discard); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>轻量快照目标目录现有文件（路径 + 大小 + 修改时间），上限 5 万条以免大目录卡顿。</summary>
    private static Dictionary<string, (long Length, long Ticks)> SnapshotFiles(string dir)
    {
        var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(dir)) return map;
            foreach (var path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (map.Count >= 50000) return map;
                try
                {
                    var info = new FileInfo(path);
                    map[path] = (info.Length, info.LastWriteTimeUtc.Ticks);
                }
                catch { /* ignore single inaccessible file */ }
            }
        }
        catch { /* ignore unreadable directory */ }
        return map;
    }

    private static int CountNewFiles(string dir, Dictionary<string, (long Length, long Ticks)> before)
        => SnapshotFiles(dir).Count(p =>
            !before.TryGetValue(p.Key, out var old) || old != p.Value);

    private sealed record ConflictResolution(
        Dictionary<string, string?> Map,
        HashSet<string> SkippedTargets,
        int Overwritten,
        int Skipped,
        int Renamed);

    /// <summary>
    /// 主流压缩软件式同名冲突确认：覆盖 / 跳过 / 重命名，可勾选「对所有冲突文件执行相同操作」。
    /// 取消则返回 null，整个解压不开始。
    /// </summary>
    private async Task<ConflictResolution?> AskExtractConflictsAsync(ExtractConflictPlan plan, string outputDir)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var skippedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overwritten = 0;
        var skipped = 0;
        var renamed = 0;
        ExtractConflictAction? universal = null;

        for (var i = 0; i < plan.Conflicts.Count; i++)
        {
            var conflict = plan.Conflicts[i];
            var action = universal;
            if (action is null)
            {
                var asked = await AskOneConflictAsync(conflict, plan.Conflicts, i, outputDir);
                if (asked.Action is null) return null;
                action = asked.Action;
                if (asked.ApplyAll) universal = action;
            }
            var target = ExtractConflictPolicy.Decide(conflict, action.Value, plan.ReservedKeys, outputDir);
            var key = ExtractConflictPolicy.NormalizeKey(conflict.TargetPath, outputDir);
            map[key] = target;
            if (target is null) skippedTargets.Add(key);
            switch (action.Value)
            {
                case ExtractConflictAction.Overwrite: overwritten++; break;
                case ExtractConflictAction.Rename:
                    if (target is null) skipped++; else renamed++;
                    break;
                default: skipped++; break;
            }
        }
        return new ConflictResolution(map, skippedTargets, overwritten, skipped, renamed);
    }

    private async Task<(ExtractConflictAction? Action, bool ApplyAll)> AskOneConflictAsync(
        ExtractConflict conflict, IReadOnlyList<ExtractConflict> all, int index, string outputDir)
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = $"目标文件夹：{outputDir}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        });
        stack.Children.Add(new TextBlock
        {
            Text = all.Count == 1
                ? "下面这个文件在目标位置已经存在，希望怎么处理？"
                : $"发现 {all.Count} 个同名文件，当前为第 {index + 1} 项，希望怎么处理？",
            TextWrapping = TextWrapping.Wrap
        });
        var list = new StackPanel { Spacing = 2 };
        foreach (var item in all.Take(4))
        {
            list.Children.Add(new TextBlock
            {
                Text = "· " + item.DisplayName,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
            });
        }
        if (all.Count > 4)
            list.Children.Add(new TextBlock
            {
                Text = $"… 等共 {all.Count} 项",
                FontSize = 12,
                Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
            });
        if (all.Count > 1)
            list.Children.Add(new TextBlock
            {
                Text = "当前文件：" + conflict.DisplayName,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
        stack.Children.Add(list);

        CheckBox? applyAllBox = null;
        if (all.Count > 1)
        {
            applyAllBox = new CheckBox { Content = "对所有冲突文件执行相同操作", IsChecked = true };
            stack.Children.Add(applyAllBox);
        }

        ExtractConflictAction? choice = null;
        ContentDialog dialog = null!;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void AddChoice(string label, ExtractConflictAction action, bool accent)
        {
            var button = new Button { Content = label, MinWidth = 96 };
            if (accent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out var styleObj)
                && styleObj is Style accentStyle)
                button.Style = accentStyle;
            button.Click += (_, _) => { choice = action; dialog.Hide(); };
            buttons.Children.Add(button);
        }
        AddChoice("覆盖", ExtractConflictAction.Overwrite, true);
        AddChoice("跳过", ExtractConflictAction.Skip, false);
        AddChoice("重命名", ExtractConflictAction.Rename, false);
        stack.Children.Add(buttons);

        dialog = new ContentDialog
        {
            Title = "目标文件已存在",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                Content = stack,
                MaxHeight = 460,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            XamlRoot = RootGrid.XamlRoot
        };
        dialog.Resources["ContentDialogMinWidth"] = 520.0;
        dialog.Resources["ContentDialogMaxWidth"] = 520.0;
        await ShowThemedAsync(dialog);
        return (choice, applyAllBox?.IsChecked == true);
    }

    private static void OpenExplorerFolder(string dir)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { /* 资源管理器不可用时忽略 */ }
    }

    // ---- 内容预览 ---------------------------------------------------------
    private static readonly string PreviewRoot =
        Path.Combine(Path.GetTempPath(), "BaleZip-Preview");

    private static readonly string[] PreviewTextExts =
    {
        ".txt", ".md", ".csv", ".json", ".xml", ".log", ".ini", ".cfg",
        ".yml", ".yaml", ".toml", ".py", ".cs", ".js", ".ts", ".css",
        ".html", ".htm", ".cpp", ".c", ".h", ".hpp", ".java", ".go", ".rs",
        ".sh", ".bat", ".ps1", ".sql", ".svg", ".rtf"
    };

    private static readonly string[] PreviewImageExts =
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp" };

    private static void CleanPreviewDir()
    {
        try { if (Directory.Exists(PreviewRoot)) Directory.Delete(PreviewRoot, true); }
        catch { /* 仍被外部程序占用时忽略，下次预览再清 */ }
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        var item = FileList.SelectedItem as ArchiveFileItem ?? _visibleFiles.FirstOrDefault();
        if (item is not null) await PreviewEntryAsync(item);
    }

    private async void OnFileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var item = (e.OriginalSource as FrameworkElement)?.DataContext as ArchiveFileItem
                   ?? FileList.SelectedItem as ArchiveFileItem;
        if (item is not null) await PreviewEntryAsync(item);
    }

    private async Task PreviewEntryAsync(ArchiveFileItem item)
    {
        if (_busy || _currentArchive is null) return;
        SetBusy(true, "准备预览…");
        try
        {
            CleanPreviewDir();
            Directory.CreateDirectory(PreviewRoot);
            var rel = item.FullPath ?? item.Name;
            var result = await RunOperationAsync("解压预览", (p, ct) => SevenZipRunner.ExtractAsync(
                _currentArchive, PreviewRoot, _currentPassword, new[] { rel }, p, null, ct));
            if (!result.Success && result.IsWrongPassword)
            {
                var ask = await AskPasswordAsync("密码不正确", "请重新输入预览密码", false);
                if (!ask.Ok) { SetBusy(false, "已取消"); return; }
                _currentPassword = ask.Password;
                result = await RunOperationAsync("解压预览", (p, ct) => SevenZipRunner.ExtractAsync(
                    _currentArchive, PreviewRoot, _currentPassword, new[] { rel }, p, null, ct));
            }
            if (result.Canceled)
            {
                SetBusy(false, "已取消");
                return;
            }
            if (!result.Success)
            {
                await ShowErrorAsync("预览失败", result.FriendlyError ?? "未知错误");
                SetBusy(false, "预览失败");
                return;
            }

            var relPath = rel.Replace('/', Path.DirectorySeparatorChar)
                             .Replace('\\', Path.DirectorySeparatorChar);
            var file = Path.GetFullPath(Path.Combine(PreviewRoot, relPath));
            if (!file.StartsWith(PreviewRoot + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                file = Directory.EnumerateFiles(PreviewRoot, "*", SearchOption.AllDirectories)
                                .Select(Path.GetFullPath)
                                .FirstOrDefault(p => p.StartsWith(PreviewRoot + Path.DirectorySeparatorChar,
                                    StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            if (file.Length == 0 || !File.Exists(file))
            {
                await ShowErrorAsync("预览失败", "未找到解压出的条目");
                SetBusy(false, "预览失败");
                return;
            }

            var open = await ShowPreviewDialogAsync(item, file);
            if (open && !OpenWithDefaultApp(file))
                await ShowErrorAsync("打开失败", "系统里没有关联这个格式的默认程序");
            SetBusy(false, open ? "已交给默认程序" : "已预览");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("预览失败", ex.Message);
            SetBusy(false, "出错");
        }
    }

    private static bool OpenWithDefaultApp(string file)
    {
        try
        {
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    private async Task<bool> ShowPreviewDialogAsync(ArchiveFileItem item, string file)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        var stack = new StackPanel { Spacing = 10, Width = 620 };
        stack.Children.Add(new TextBlock
        {
            Text = $"{item.Name} · {item.SizeText} · {item.DateText} · CRC {item.CrcText}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });

        if (PreviewImageExts.Contains(ext))
        {
            try
            {
                stack.Children.Add(new ScrollViewer
                {
                    Height = 420,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new Image
                    {
                        Stretch = Stretch.Uniform,
                        MaxHeight = 420,
                        Source = new BitmapImage(new Uri(file))
                    }
                });
            }
            catch
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "图片预览不可用，可点「用默认程序打开」。",
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }
        else if (PreviewTextExts.Contains(ext) && new FileInfo(file).Length <= 512 * 1024)
        {
            string text;
            try
            {
                using var reader = new StreamReader(file, Encoding.UTF8, true);
                text = await reader.ReadToEndAsync();
            }
            catch { text = "（无法按文本读取）"; }
            stack.Children.Add(new ScrollViewer
            {
                Height = 420,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Border
                {
                    Background = App.ThemeBrush("ControlFillColorDefaultBrush"),
                    Padding = new Thickness(12),
                    Child = new TextBlock
                    {
                        Text = text,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 12,
                        IsTextSelectionEnabled = true
                    }
                }
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = "这个格式没有内置预览，点「用默认程序打开」交给系统里对应的软件查看就好～\n"
                     + "临时文件放在系统临时目录，退出程序会清理。",
                TextWrapping = TextWrapping.Wrap
            });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "内容预览 · " + item.Name,
            Content = stack,
            PrimaryButtonText = "用默认程序打开",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        return await ShowThemedAsync(dialog) == ContentDialogResult.Primary;
    }

    private static IReadOnlyList<string>? BuildExcludePatterns()
    {
        var s = AppSettings.Current;
        if (!s.ExcludeThumbsDb && !s.ExcludeFileTypesEnabled) return null;
        return AppSettings.ParseExcludePatterns(s.ExcludeFileTypesEnabled ? s.ExcludeFileTypes : null, s.ExcludeThumbsDb);
    }

    private static string GetInitialOutputFolder()
    {
        var s = AppSettings.Current;
        if (s.RememberLastOutputFolder && !string.IsNullOrWhiteSpace(s.LastOutputFolder)
            && Directory.Exists(s.LastOutputFolder))
            return s.LastOutputFolder;
        if (!s.RememberLastOutputFolder && !string.IsNullOrWhiteSpace(s.CustomOutputFolder)
            && Directory.Exists(s.CustomOutputFolder))
            return s.CustomOutputFolder;
        return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
    }

    private async Task CreateArchiveAsync(IReadOnlyList<string> inputs, string? suggestedName = null)
    {
        if (_busy || inputs.Count == 0) return;
        var dialog = BuildCreateDialog(inputs, suggestedName);
        var choice = await ShowThemedAsync(dialog);
        if (choice != ContentDialogResult.Primary) return;

        // 以对话框里增删后的列表为准，而不是最初传入的选中项。
        var finalInputs = _createInputs.Select(i => i.FullPath).ToList();
        if (finalInputs.Count == 0)
        {
            await ShowInfoAsync("没有文件", "请先添加要打包的文件或文件夹。");
            return;
        }

        var format = CreateFormatBox.SelectedIndex == 0 ? "7z" : "zip";
        var formatExt = format == "7z" ? ".7z" : ".zip";
        var ext = CreateVolumeBox.SelectedIndex > 0 ? formatExt + ".001" : formatExt;
        var name = CleanArchiveName(CreateFileBox.Text.Trim());
        var archivePath = Path.Combine(CreateNameBox.Text.Trim(), name + ext);
        if (!Path.IsPathFullyQualified(archivePath))
            archivePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), archivePath);
        if (File.Exists(archivePath)) archivePath = UniqueFile(archivePath);

        var level = CreateLevelBox.SelectedIndex switch { 0 => 1, 1 => 5, 2 => 7, _ => 9 };
        var password = CreatePasswordBox.Password.Length > 0 ? CreatePasswordBox.Password : null;
        var volume = CreateVolumeBox.SelectedIndex > 0 ? CreateVolumeBox.SelectedValue as string : null;

        var s = AppSettings.Current;
        SetBusy(true, "压缩中…");
        try
        {
            var result = await RunOperationAsync("压缩", (p, ct) => SevenZipRunner.CreateAsync(
                new CreateOptions(archivePath, finalInputs, format, level, password, volume,
                    BuildExcludePatterns(), s.SingleFolderNoRoot),
                p, ct));
            // 先复位 busy / 进度条，再弹任何对话框，否则「压缩完成」与「压缩中…」会同时出现，
            // 且后续 OpenArchiveAsync 会被 _busy 挡住。
            SetBusy(false, result.Success ? "压缩完成" : result.Canceled ? "已取消" : "压缩失败");
            if (result.Canceled)
            {
                await ShowInfoAsync("已取消压缩", "已取消，未生成压缩包（半成品已清理）。");
                return;
            }
            if (!result.Success)
            {
                await ShowErrorAsync("压缩失败", result.FriendlyError ?? "未知错误");
                return;
            }
            // 分卷 ZIP 是按字节切分的裸流，成品已拆成 .001/.002，无法再整体做 CRC 校验。
            var hasVolume = volume is not null && volume is not ("不分卷" or "none" or "0");
            if (s.VerifyAfterCompress && !(hasVolume && format == "zip"))
            {
                SetBusy(true, "校验中…");
                var verify = await SevenZipRunner.TestAsync(archivePath, password);
                SetBusy(false, verify.Success ? "校验通过" : "校验失败");
                if (!verify.Success)
                {
                    await ShowErrorAsync("压缩后校验失败",
                        "压缩包已生成，但 CRC 完整性检查未通过，请检查磁盘空间或重试。");
                    return;
                }
            }
            var outDir = Path.GetDirectoryName(archivePath);
            if (!string.IsNullOrEmpty(outDir))
            {
                s.LastOutputFolder = outDir;
                AppSettings.Save();
            }
            var done = new ContentDialog
            {
                Title = "压缩完成",
                Content = $"已生成：\n{archivePath}",
                PrimaryButtonText = "打开压缩包",
                CloseButtonText = "好",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await ShowThemedAsync(done) == ContentDialogResult.Primary)
                await OpenArchiveAsync(archivePath, password);
        }
        catch (Exception ex)
        {
            SetBusy(false, "出错");
            await ShowErrorAsync("压缩失败", ex.Message);
        }
    }

    /// <summary>
    /// 由 App.OnLaunched 调用：窗口未 Loaded 时先排队，Loaded 后再执行，
    /// 避免 ContentDialog 在 XamlRoot 就绪前 ShowAsync 静默失败。
    /// </summary>
    public void QueueShellCommand(string verb, IReadOnlyList<string> paths)
    {
        if (RootGrid.IsLoaded) _ = RunShellCommandAsync(verb, paths);
        else _pendingShell = (verb, paths);
    }

    /// <summary>
    /// 右键菜单 / 命令行动词入口（常用快速操作），不弹文件选择器。
    /// --compress-zip / --compress-7z：全部选中项打成一个包；单选取自身名字，多选取所在文件夹名
    /// --compress-each：每个选中项各自打成一个「名字.zip」
    /// --new-archive：打开新建压缩包对话框并预填选中项
    /// --checksum：单选压缩包显示包信息 + CRC 完整性；多选 / 普通文件 / 文件夹打开多算法哈希表
    /// --open：只打开（列包）选中的压缩包，不解压、不弹文件选择器
    /// --extract-here / --extract-smart / --extract-named / --extract-browse：
    ///   压缩包右键的解压菜单，逐个打开并解压选中的压缩包
    /// </summary>
    public async Task RunShellCommandAsync(string verb, IReadOnlyList<string> paths)
    {
        switch (verb)
        {
            case "--extract-here":
            case "--extract-smart":
            case "--extract-named":
            case "--extract-browse":
                await RunShellExtractAsync(verb, paths);
                break;
            case "--open":
                var openTarget = paths.FirstOrDefault(p => File.Exists(p) && IsArchivePath(p));
                if (openTarget is not null) await OpenArchiveAsync(openTarget);
                else await ShowInfoAsync("无法打开", "请选中一个 BaleZip 支持的压缩包后再点「使用 BaleZip 打开」。");
                break;
            case "--compress-zip":
            case "--compress-7z":
                await QuickCompressAsync(paths, verb == "--compress-zip" ? "zip" : "7z", false);
                break;
            case "--compress-each":
                await QuickCompressAsync(paths, "zip", true);
                break;
            case "--new-archive":
                if (paths.Count == 0)
                {
                    await ShowInfoAsync("没有选中文件",
                        "请先在资源管理器里选中文件或文件夹，再从右键菜单点「新建压缩包 (BaleZip)…」。\n也可以在本窗口点「新建压缩包」手动挑选。");
                    break;
                }
                await CreateArchiveAsync(paths, SuggestArchiveName(paths));
                break;
            case "--checksum":
                var mode = ChecksumCommandRouter.SelectMode(
                    paths, p => File.Exists(p) && IsArchivePath(p));
                if (mode == ChecksumCommandRouter.ArchiveInfo)
                    await ShowArchiveInfoAsync(paths[0]);
                else if (paths.Count > 0)
                    ShowChecksumWindow(paths);
                else
                    await ShowInfoAsync("校验和信息", "没有选中文件。");
                break;
        }
    }

    /// <summary>
    /// 压缩包右键的解压动词：按选中的压缩包逐个打开并解压。
    /// 复用 OpenArchiveAsync 与窗口内既有的解压路径，密码、冲突处理、进度窗与
    /// 智能解压设置全部一致；多选压缩包时每个包都会得到正确结果。
    /// </summary>
    private async Task RunShellExtractAsync(string verb, IReadOnlyList<string> paths)
    {
        var archives = paths.Where(p => File.Exists(p) && IsArchivePath(p)).ToList();
        if (archives.Count == 0)
        {
            await ShowInfoAsync("无法解压", "请选中 BaleZip 支持的压缩包后再点解压。");
            return;
        }

        string? browseDir = null;
        if (verb == "--extract-browse")
        {
            browseDir = await PickExtractFolderAsync();
            if (browseDir is null) return;
        }

        foreach (var archive in archives)
        {
            await OpenArchiveAsync(archive);
            // 打开失败、取消或密码对话框取消时 _currentArchive 不会切换到当前包，跳过该项。
            if (_currentArchive is null ||
                !string.Equals(Path.GetFullPath(_currentArchive), Path.GetFullPath(archive),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var archiveDir = Path.GetDirectoryName(archive)
                             ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            switch (verb)
            {
                case "--extract-here":
                    await ExtractToFolderAsync(archiveDir);
                    break;
                case "--extract-smart":
                    await ExtractToSmartFolderAsync(archiveDir, GetArchiveBaseName());
                    break;
                case "--extract-named":
                    await ExtractToFolderAsync(UniqueFolder(archiveDir, GetArchiveBaseName()));
                    break;
                case "--extract-browse":
                    await ExtractToFolderAsync(browseDir!);
                    break;
            }
        }
    }

    /// <summary>按选中项自身推导包名：文件夹保留完整名字（含点号），文件去掉最后一个扩展名。</summary>
    internal static string ArchiveNameFrom(string path, bool isDirectory)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        // 点开头的隐藏文件（如 .gitignore）没有真正扩展名，保留全名；与 shell DLL 规则一致。
        if (isDirectory || name.LastIndexOf('.') <= 0) return name;
        return Path.GetFileNameWithoutExtension(name);
    }

    private static string ArchiveStemOf(string path)
        => ArchiveNameFrom(path, Directory.Exists(path.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));

    internal static string SelfTest()
    {
        var ok = ArchiveNameFrom(@"C:\Desktop\idea-2025.3.3-win", true) == "idea-2025.3.3-win"
              && ArchiveNameFrom(@"C:\Desktop\idea-2025.3.3-win", false) == "idea-2025.3"
              && ArchiveNameFrom(@"C:\Desktop\report.tar.gz", false) == "report.tar"
              && ArchiveNameFrom(@"C:\Desktop\.gitignore", false) == ".gitignore";
        var snapDir = Path.Combine(Path.GetTempPath(), "BaleZip-SnapSelfTest-" + Guid.NewGuid().ToString("N")[..8]);
        var snapOk = false;
        try
        {
            Directory.CreateDirectory(snapDir);
            var a = Path.Combine(snapDir, "a.txt");
            var b = Path.Combine(snapDir, "b.txt");
            File.WriteAllText(a, "1");
            var before = SnapshotFiles(snapDir);
            File.WriteAllText(b, "2");
            var oneNew = CountNewFiles(snapDir, before) == 1;
            File.WriteAllText(a, "changed-length");
            var twoNew = CountNewFiles(snapDir, before) == 2;
            var emptyBefore = SnapshotFiles(Path.Combine(snapDir, "not-exists"));
            snapOk = oneNew && twoNew && emptyBefore.Count == 0;
        }
        catch { snapOk = false; }
        finally { try { Directory.Delete(snapDir, true); } catch { /* ignore */ } }
        var openPathOk = NormalizeOpenPath("  \"C:\\Users\\me\\a b.zip\"  ") == @"C:\Users\me\a b.zip"
                      && NormalizeOpenPath("   ") == string.Empty
                      && NormalizeOpenPath(null) == string.Empty;
        var shellVerbsOk = App.ShellVerbs.Length == 10
                        && new[] { "--extract-here", "--extract-smart", "--extract-named", "--extract-browse",
                                   "--compress-zip", "--open" }
                            .All(v => App.ShellVerbs.Contains(v))
                        && IsArchivePath(@"C:\temp\HDTunePro 5.5.zip")
                        && IsArchivePath(@"C:\temp\data.tar.gz")
                        && !IsArchivePath(@"C:\temp\notes.txt");
        return $"archive stem/route: {ok}\nsnapshot-delta: ok={snapOk}\nopen-path: ok={openPathOk}\nshell-verbs: ok={shellVerbsOk}";
    }

    private static string SuggestArchiveName(IReadOnlyList<string> inputs)
    {
        if (inputs.Count == 0) return "新建压缩包";
        var first = inputs[0];
        // 多选时用「所在文件夹名」当包名（如 Desktop.zip），单选时用选中项自身名字。
        if (inputs.Count > 1)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(first.TrimEnd(Path.DirectorySeparatorChar)));
            var folder = string.IsNullOrEmpty(dir) ? "" : new DirectoryInfo(dir).Name;
            return string.IsNullOrEmpty(folder) ? "新建压缩包" : folder;
        }
        var name = ArchiveStemOf(first);
        return string.IsNullOrEmpty(name)
            ? new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(first))!).Name
            : name;
    }

    /// <summary>直接按规则生成压缩包：单选取自身名字，多选取所在文件夹名；每项独立时以各自名字命名。</summary>
    private async Task QuickCompressAsync(IReadOnlyList<string> inputs, string format, bool each)
    {
        if (_busy || inputs.Count == 0) return;
        var ext = "." + format;
        var jobs = new List<(string Path, IReadOnlyList<string> Inputs)>();
        if (each)
        {
            foreach (var p in inputs)
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(p))!;
                var stem = CleanArchiveName(ArchiveStemOf(p));
                jobs.Add((Path.Combine(parent, stem + ext), new[] { p }));
            }
        }
        else
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(inputs[0]))!;
            var stem = inputs.Count == 1 ? ArchiveStemOf(inputs[0]) : new DirectoryInfo(dir).Name;
            if (string.IsNullOrEmpty(stem)) stem = new DirectoryInfo(dir).Name;
            jobs.Add((Path.Combine(dir, CleanArchiveName(stem) + ext), inputs));
        }

        var made = new List<string>();
        foreach (var (target, ins) in jobs)
        {
            var archivePath = File.Exists(target) ? UniqueFile(target) : target;
            SetBusy(true, "压缩中…");
            try
            {
                var quickLevel = AppSettings.Current.DefaultCompressionLevel switch
                    { 0 => 1, 1 => 5, 2 => 7, _ => 9 };
                var result = await RunOperationAsync("压缩", (p, ct) => SevenZipRunner.CreateAsync(
                    new CreateOptions(archivePath, ins, format, quickLevel, null, null,
                        BuildExcludePatterns(), AppSettings.Current.SingleFolderNoRoot),
                    p, ct));
                // 先复位 busy 再弹任何对话框，避免「压缩完成」与进度条并存。
                SetBusy(false, result.Success ? "压缩完成" : result.Canceled ? "已取消" : "压缩失败");
                if (result.Canceled)
                {
                    await ShowInfoAsync("已取消压缩", "已取消，未生成压缩包（半成品已清理）。");
                    return;
                }
                if (!result.Success)
                {
                    await ShowErrorAsync("压缩失败", result.FriendlyError ?? "未知错误");
                    return;
                }
                made.Add(archivePath);
            }
            catch (Exception ex)
            {
                SetBusy(false, "出错");
                await ShowErrorAsync("压缩失败", ex.Message);
                return;
            }
        }

        var done = new ContentDialog
        {
            Title = "压缩完成",
            Content = "已生成：\n" + string.Join("\n", made),
            CloseButtonText = "好",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };
        if (made.Count == 1) done.PrimaryButtonText = "打开压缩包";
        var choice = await ShowThemedAsync(done);
        if (made.Count == 1 && choice == ContentDialogResult.Primary)
            await OpenArchiveAsync(made[0]);
    }

    /// <summary>校验和信息：包信息 + CRC 完整性，随后顺带打开列包。</summary>
    private async Task ShowArchiveInfoAsync(string path)
    {
        if (!IsArchivePath(path))
        {
            await ShowErrorAsync("校验和信息", "请选择压缩包文件。");
            return;
        }
        SetBusy(true, "读取校验信息…");
        try
        {
            var list = await SevenZipRunner.ListAsync(path, null);
            SetBusy(false, list.Success ? "校验信息" : "读取失败");
            if (!list.Success)
            {
                await ShowErrorAsync("校验和信息", list.FriendlyError ?? "无法读取压缩包");
                return;
            }
            var test = await SevenZipRunner.TestAsync(path, null);
            var files = list.Entries.Count(e => !e.IsFolder);
            var folders = list.Entries.Count(e => e.IsFolder);
            var info = $"压缩包：{Path.GetFileName(path)}\n位置：{path}\n\n" +
                       $"条目：{files} 个文件 / {folders} 个文件夹\n" +
                       $"原始大小：{SevenZipRunner.FormatSize(list.Entries.Sum(e => e.Size))}\n" +
                       $"压缩后：{SevenZipRunner.FormatSize(list.PackedSize)}\n" +
                       $"CRC 完整性：{(test.Success ? "通过，未发现损坏" : (test.FriendlyError ?? "发现损坏"))}";
            await ShowInfoAsync("校验和信息", info);
            await OpenArchiveAsync(path);
        }
        catch (Exception ex)
        {
            SetBusy(false, "出错");
            await ShowErrorAsync("校验和信息", ex.Message);
        }
    }

    /// <summary>清理用户输入 / 拖入项推导出的名字：非法字符、超长、尾部 GUID 噪音。</summary>
    private static string CleanArchiveName(string raw)
    {
        var name = raw.Trim().TrimEnd('.', ' ');
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        // 形如 "_1c73b348 - e8b6 - 47d6 - 84b0 - 6dbacbe28268" 的同步/下载工具尾巴
        name = System.Text.RegularExpressions.Regex.Replace(name,
            @"[\s_\-]*[0-9a-fA-F]{8}(\s*-\s*[0-9a-fA-F]{4}){3}\s*-\s*[0-9a-fA-F]{12}\s*$", string.Empty).Trim();
        if (name.Length > 80) name = name[..80].TrimEnd(' ', '-', '_');
        return string.IsNullOrEmpty(name) ? "新建压缩包" : name;
    }

    private static string UniqueFile(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var n = 2; n < 1000; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem} ({DateTime.Now:HHmmss}){ext}");
    }

    private sealed class CreateInputItem
    {
        public string Name { get; init; } = "";
        public string FullPath { get; init; } = "";
    }

    private ObservableCollection<CreateInputItem> _createInputs = new();

    private ContentDialog BuildCreateDialog(IReadOnlyList<string> inputs, string? suggestedName)
    {
        _createInputs = new ObservableCollection<CreateInputItem>(inputs.Select(p => new CreateInputItem
        {
            Name = Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar)),
            FullPath = p
        }));

        // 左右两列：左侧待打包文件，右侧压缩参数；避免对话框又窄又高、密码项要滚动才可见
        var body = new Grid { ColumnSpacing = 24 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Spacing = 8 };
        var right = new StackPanel { Spacing = 8 };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);

        left.Children.Add(new TextBlock
        {
            Text = "添加文件到压缩文件（右键菜单带入的选中项已自动填好，可增删）",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        });

        var list = new ListView
        {
            Height = 216,
            ItemsSource = _createInputs,
            DisplayMemberPath = "Name",
            SelectionMode = ListViewSelectionMode.Extended,
            BorderThickness = new Thickness(1),
            BorderBrush = App.ThemeBrush("DividerStrokeColorDefaultBrush")
        };
        left.Children.Add(list);

        var pathText = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        };
        left.Children.Add(pathText);

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var removeBtn = new Button { Content = "删除(D)", IsEnabled = false };
        var addBtn = new Button { Content = "添加(A)" };
        list.SelectionChanged += (_, _) =>
        {
            pathText.Text = (list.SelectedItem as CreateInputItem)?.FullPath ?? "";
            removeBtn.IsEnabled = list.SelectedItems.Count > 0;
        };
        removeBtn.Click += (_, _) =>
        {
            foreach (var item in list.SelectedItems.OfType<CreateInputItem>().ToList())
                _createInputs.Remove(item);
            pathText.Text = "";
        };
        addBtn.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
                CommitButtonText = "添加"
            };
            picker.FileTypeFilter.Add("*");
            InitializePicker(picker);
            var picked = await picker.PickMultipleFilesAsync();
            foreach (var f in picked)
            {
                if (_createInputs.Any(i => string.Equals(i.FullPath, f.Path, StringComparison.OrdinalIgnoreCase))) continue;
                _createInputs.Add(new CreateInputItem { Name = f.Name, FullPath = f.Path });
            }
        };
        buttonRow.Children.Add(addBtn);
        buttonRow.Children.Add(removeBtn);
        left.Children.Add(buttonRow);

        CreateNameBox = new TextBox
        {
            Header = "保存位置",
            Text = GetInitialOutputFolder()
        };
        right.Children.Add(CreateNameBox);

        CreateFileBox = new TextBox
        {
            Header = "压缩包名称（自动补扩展名）",
            Text = CleanArchiveName(suggestedName ?? string.Empty)
        };
        right.Children.Add(CreateFileBox);

        var formatRow = new Grid { ColumnSpacing = 10 };
        formatRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        formatRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        CreateFormatBox = new ComboBox { Header = "格式", SelectedIndex = 1 };
        CreateFormatBox.Items.Add("7z（高压缩比）");
        CreateFormatBox.Items.Add("ZIP（通用，默认）");
        CreateLevelBox = new ComboBox
        {
            Header = "压缩级别",
            SelectedIndex = Math.Clamp(AppSettings.Current.DefaultCompressionLevel, 0, 3)
        };
        CreateLevelBox.Items.Add("快速");
        CreateLevelBox.Items.Add("均衡");
        CreateLevelBox.Items.Add("较高");
        CreateLevelBox.Items.Add("极限");
        Grid.SetColumn(CreateLevelBox, 1);
        formatRow.Children.Add(CreateFormatBox);
        formatRow.Children.Add(CreateLevelBox);
        right.Children.Add(formatRow);

        CreateVolumeBox = new ComboBox { Header = "分卷大小（不分卷请保持第一项）", SelectedIndex = 0 };
        foreach (var v in new[] { "不分卷", "10m", "50m", "100m", "500m", "1g", "650m", "4g" }) CreateVolumeBox.Items.Add(v);
        right.Children.Add(CreateVolumeBox);

        var passwordRow = new Grid { ColumnSpacing = 10 };
        passwordRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        passwordRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        CreatePasswordBox = new PasswordBox { Header = "密码（AES-256）" };
        CreateConfirmBox = new PasswordBox { Header = "确认密码" };
        Grid.SetColumn(CreateConfirmBox, 1);
        passwordRow.Children.Add(CreatePasswordBox);
        passwordRow.Children.Add(CreateConfirmBox);
        right.Children.Add(passwordRow);

        var showBox = new CheckBox { Content = "显示密码" };
        showBox.Checked += (_, _) => { CreatePasswordBox.PasswordRevealMode = PasswordRevealMode.Visible; CreateConfirmBox.PasswordRevealMode = PasswordRevealMode.Visible; };
        showBox.Unchecked += (_, _) => { CreatePasswordBox.PasswordRevealMode = PasswordRevealMode.Peek; CreateConfirmBox.PasswordRevealMode = PasswordRevealMode.Peek; };
        right.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { showBox, new TextBlock
            {
                Text = "留空则不加密，请务必记牢密码",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
            } }
        });

        body.Children.Add(left);
        body.Children.Add(right);

        var dialog = new ContentDialog
        {
            Title = "新建压缩包",
            PrimaryButtonText = "开始压缩",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 440,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            XamlRoot = RootGrid.XamlRoot
        };
        // WinUI 模板默认把对话框限制在 320~548 宽，覆盖主题资源才能撑到两列布局的宽度；
        // 按窗口宽度收敛，避免小窗口下溢出。
        var width = Math.Min(880.0, Math.Max(560.0, RootGrid.ActualWidth - 80));
        dialog.Resources["ContentDialogMinWidth"] = width;
        dialog.Resources["ContentDialogMaxWidth"] = width;
        return dialog;
    }

    private TextBox CreateNameBox = null!, CreateFileBox = null!;
    private ComboBox CreateFormatBox = null!, CreateLevelBox = null!, CreateVolumeBox = null!;
    private PasswordBox CreatePasswordBox = null!, CreateConfirmBox = null!;

    private async Task<(bool Ok, string? Password)> AskPasswordAsync(string title, string message, bool confirm)
    {
        var box = new StackPanel { Spacing = 10 };
        box.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        var pwd = new PasswordBox { Header = "密码", PlaceholderText = "输入密码" };
        box.Children.Add(pwd);
        PasswordBox? confirmBox = null;
        if (confirm)
        {
            confirmBox = new PasswordBox { Header = "确认密码" };
            box.Children.Add(confirmBox);
        }
        var show = new CheckBox { Content = "显示密码" };
        show.Checked += (_, _) =>
        {
            pwd.PasswordRevealMode = PasswordRevealMode.Visible;
            if (confirmBox is not null) confirmBox.PasswordRevealMode = PasswordRevealMode.Visible;
        };
        show.Unchecked += (_, _) =>
        {
            pwd.PasswordRevealMode = PasswordRevealMode.Peek;
            if (confirmBox is not null) confirmBox.PasswordRevealMode = PasswordRevealMode.Peek;
        };
        box.Children.Add(show);

        var dialog = new ContentDialog
        {
            Title = title,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = box,
            XamlRoot = RootGrid.XamlRoot
        };
        var result = await ShowThemedAsync(dialog);
        if (result != ContentDialogResult.Primary) return (false, null);
        if (confirmBox is not null && pwd.Password != confirmBox.Password)
        {
            await ShowErrorAsync("密码不一致", "两次输入的密码不同，请重试。");
            return (false, null);
        }
        return (true, pwd.Password);
    }

    private async Task ShowInfoAsync(string title, string message)
    {
        await ShowThemedAsync(new ContentDialog
        {
            Title = title, Content = message, CloseButtonText = "好",
            XamlRoot = RootGrid.XamlRoot
        });
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        await ShowThemedAsync(new ContentDialog
        {
            Title = title, Content = message, CloseButtonText = "知道了",
            XamlRoot = RootGrid.XamlRoot
        });
    }

    private void InitializePicker(object picker)
    {
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
    }

    private async void OnOpenClick(object sender, RoutedEventArgs e) => await OpenArchiveEntryAsync();

    /// <summary>
    /// 打开入口：默认用纯文本路径框，不经过系统 FileOpenPicker。
    /// FileOpenPicker 属于 Explorer 的 shell 命名空间，选中超大 ZIP64 时 shell 会同步读取
    /// 属性 handler / 缩略图 / 预览处理器，可能让文件对话框与 explorer.exe 卡几分钟；
    /// 粘贴路径、命令行直开、拖进窗口或右键「Open with BaleZip」都绕开这一层。
    /// </summary>
    private async Task OpenArchiveEntryAsync()
    {
        var box = new StackPanel { Spacing = 10 };
        box.Children.Add(new TextBlock
        {
            Text = "粘贴或输入压缩包完整路径后点「打开」。大包建议用这种方式：系统文件对话框会读取文件属性与缩略图，超大压缩包可能连带卡住资源管理器。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        });
        var pathBox = new TextBox
        {
            Header = "压缩包路径",
            PlaceholderText = @"C:\Users\...\symbolic.zip",
            IsSpellCheckEnabled = false
        };
        await TryFillPathFromClipboardAsync(pathBox);
        box.Children.Add(pathBox);
        box.Children.Add(new TextBlock
        {
            Text = "也可以把压缩包拖进窗口、用命令行 BaleZip.exe \"路径\"，或右键「Open with BaleZip」。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.75
        });

        var dialog = new ContentDialog
        {
            Title = "打开压缩包",
            PrimaryButtonText = "打开",
            SecondaryButtonText = "浏览…",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = box,
            XamlRoot = RootGrid.XamlRoot
        };
        var choice = await ShowThemedAsync(dialog);
        // 「浏览…」保留原来的系统文件对话框，只是不再是默认路径。
        if (choice == ContentDialogResult.Secondary) { await OpenArchivePickerAsync(); return; }
        if (choice != ContentDialogResult.Primary) return;
        var path = NormalizeOpenPath(pathBox.Text);
        if (path.Length == 0 || !File.Exists(path))
        {
            await ShowErrorAsync("找不到文件", path.Length == 0 ? "请输入压缩包完整路径。" : path);
            return;
        }
        await OpenArchiveAsync(path);
    }

    /// <summary>去掉复制路径常见的首尾空白与成对引号，不改动路径本身。</summary>
    internal static string NormalizeOpenPath(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') s = s[1..^1].Trim();
        return s;
    }

    private static async Task TryFillPathFromClipboardAsync(TextBox pathBox)
    {
        try
        {
            var pkg = Clipboard.GetContent();
            if (!pkg.Contains(StandardDataFormats.Text)) return;
            var text = await pkg.GetTextAsync();
            var p = NormalizeOpenPath(text);
            if (p.Length > 0 && File.Exists(p)) pathBox.Text = p;
        }
        catch { /* 剪贴板不可用 / 无权限时保持空白 */ }
    }

    private async Task OpenArchivePickerAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        foreach (var ext in ArchiveExtensions) picker.FileTypeFilter.Add(ext);
        InitializePicker(picker);
        var file = await picker.PickSingleFileAsync();
        if (file is not null) await OpenArchiveAsync(file.Path);
    }

    private async void OnNewClick(object sender, RoutedEventArgs e) => await NewArchivePickerAsync();

    private async Task NewArchivePickerAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads, CommitButtonText = "打包所选" };
        picker.FileTypeFilter.Add("*");
        InitializePicker(picker);
        // 支持 Ctrl / Shift 多选，也可直接把多个文件拖进窗口
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count == 0) return;
        var paths = files.Select(f => f.Path).ToList();
        var suggested = paths.Count == 1
            ? Path.GetFileNameWithoutExtension(files[0].Name)
            : Path.GetFileName(Path.GetDirectoryName(paths[0]) ?? string.Empty);
        await CreateArchiveAsync(paths, string.IsNullOrEmpty(suggested) ? "新建压缩包" : suggested);
    }

    // ---- 解压目标：对齐主流软件的三条路径 -------------------------------
    private void OnExtractClick(object sender, RoutedEventArgs e)
    {
        if (_currentArchive is null || _busy) return;
        var archiveDir = Path.GetDirectoryName(_currentArchive)
                         ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var baseName = GetArchiveBaseName();

        var menu = new MenuFlyout();

        var smart = new MenuFlyoutItem { Text = $"解压到「{baseName}」（推荐）" };
        smart.Click += (_, _) => _ = ExtractToSmartFolderAsync(archiveDir, baseName);
        menu.Items.Add(smart);

        var here = new MenuFlyoutItem { Text = "解压到当前文件夹（压缩包所在目录）" };
        here.Click += (_, _) => _ = ExtractToFolderAsync(archiveDir);
        menu.Items.Add(here);

        var browse = new MenuFlyoutItem { Text = "解压到…（自选位置）" };
        browse.Click += (_, _) => _ = ExtractBrowseAsync();
        menu.Items.Add(browse);

        menu.ShowAt(ExtractButton);
    }

    private string GetArchiveBaseName()
    {
        var name = Path.GetFileName(_currentArchive ?? "archive");
        foreach (var ext in new[] { ".tar.gz", ".tar.xz", ".tar.bz2" })
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return name[..^ext.Length];
        var stripped = Path.GetFileNameWithoutExtension(name);
        return string.IsNullOrEmpty(stripped) ? "解压结果" : stripped;
    }

    /// <summary>
    /// 智能解压规则（均受设置页开关控制）：
    /// 单根文件夹直接展开、单文件是否另建文件夹；其余情况建同名文件夹，
    /// 已存在则依次用 (2)(3) 递增，绝不覆盖旧目录。
    /// </summary>
    private Task ExtractToSmartFolderAsync(string archiveDir, string baseName)
    {
        var paths = _allFiles.Select(i => (i.FullPath ?? i.Name).Replace('\\', '/').TrimStart('/')).ToList();
        var roots = paths.Where(p => p.Length > 0)
                         .Select(p => p.Split('/')[0])
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .ToList();
        var hasSubPath = paths.Any(p => p.Contains('/'));
        var singleRootFolder = roots.Count == 1 && hasSubPath;
        var singleFile = roots.Count == 1 && !hasSubPath;
        var s = AppSettings.Current;
        var target = (singleRootFolder && s.ExtractSingleRootDirectly) || (singleFile && !s.ExtractSingleFileToFolder)
            ? archiveDir
            : UniqueFolder(archiveDir, baseName);
        return ExtractToFolderAsync(target);
    }

    private static string UniqueFolder(string parent, string name)
    {
        var candidate = Path.Combine(parent, name);
        if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        for (var n = 2; n < 1000; n++)
        {
            candidate = Path.Combine(parent, $"{name} ({n})");
            if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        }
        return Path.Combine(parent, $"{name} ({DateTime.Now:HHmmss})");
    }

    private async Task<string?> PickExtractFolderAsync()
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.Desktop,
            CommitButtonText = "解压到这里"
        };
        picker.FileTypeFilter.Add("*");
        InitializePicker(picker);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private async Task ExtractBrowseAsync()
    {
        var dir = await PickExtractFolderAsync();
        if (dir is null) return;
        await ExtractToFolderAsync(dir);
    }

    private async Task ExtractToFolderAsync(string outputDir)
    {
        var selected = FileList.SelectedItems.OfType<ArchiveFileItem>()
            .Where(i => i.FullPath is not null).Select(i => i.FullPath!).ToList();
        try { Directory.CreateDirectory(outputDir); }
        catch (Exception ex) { await ShowErrorAsync("解压失败", "无法创建目标文件夹：" + ex.Message); return; }
        await ExtractAsync(outputDir, selected.Count > 0 ? selected : null);
    }

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (_currentArchive is null || _busy) return;
        SetBusy(true, "测试完整性…");
        try
        {
            var result = await SevenZipRunner.TestAsync(_currentArchive, _currentPassword);
            if (result.Success)
                await ShowInfoAsync("完整性测试通过", "未发现 CRC 错误，压缩包完好。");
            else
                await ShowErrorAsync("完整性测试失败", result.FriendlyError ?? "发现损坏");
            SetBusy(false, result.Success ? "测试通过" : "测试失败");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("测试失败", ex.Message);
            SetBusy(false, "出错");
        }
    }

    private async void OnPasswordClick(object sender, RoutedEventArgs e)
    {
        if (_currentArchive is null || _busy) return;

        var message = "用于解压、完整性测试与内容预览；仅本次会话有效，不会修改压缩包。留空则清除已指定的密码。";
        if (!_currentArchiveEncrypted)
            message += "\n\n当前压缩包未加密，输入的密码不会生效。";

        var ask = await AskPasswordAsync("输入解压密码", message, false);
        if (!ask.Ok) return;

        var candidate = string.IsNullOrEmpty(ask.Password) ? null : ask.Password;
        if (candidate is null || !_currentArchiveEncrypted)
        {
            // 留空 = 清除；未加密的包不保存无效密码，避免按钮状态与提示自相矛盾
            var hadPassword = !string.IsNullOrEmpty(_currentPassword);
            _currentPassword = null;
            UpdatePasswordButton();
            StatusRight.Text = hadPassword ? "已清除解压密码" : "未指定解压密码";
            return;
        }

        SetBusy(true, "校验密码…");
        bool ok;
        try { ok = (await SevenZipRunner.ListAsync(_currentArchive, candidate)).Success; }
        catch (Exception ex)
        {
            SetBusy(false, "出错");
            await ShowErrorAsync("校验失败", ex.Message);
            return;
        }
        SetBusy(false, "就绪");
        if (!ok)
        {
            await ShowErrorAsync("密码不正确", "解压密码未变更，请重新输入。");
            return;
        }

        _currentPassword = candidate;
        await OpenArchiveAsync(_currentArchive, _currentPassword);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "打开压缩包 / 打包文件";
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.OfType<IStorageItem>().Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        if (paths.Count == 0) return;
        if (paths.Count == 1 && IsArchivePath(paths[0]))
            await OpenArchiveAsync(paths[0]);
        else
            await CreateArchiveAsync(paths, Path.GetFileNameWithoutExtension(paths[0]));
    }

    private void ApplyFilter()
    {
        var query = SearchBox.Text.Trim();
        var shown = new List<ArchiveFileItem>();
        foreach (var item in _allFiles)
        {
            if (_filter != "全部文件" && item.TypeText != _filter) continue;
            if (query.Length > 0 && !item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            shown.Add(item);
        }
        // 同样压成一次 Reset 通知：搜索 / 筛选在大包上不再逐条刷新列表。
        _visibleFiles.ReplaceAll(shown);
        StatusText.Text = _currentArchive is null ? "就绪" : $"{_visibleFiles.Count} 项";
        ExtractButton.IsEnabled = !_busy && _visibleFiles.Count > 0 && _currentArchive is not null;
        PreviewButton.IsEnabled = !_busy && _visibleFiles.Count > 0 && _currentArchive is not null;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void OnArchiveClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not string name) return;
        // 点悬浮删除按钮时，ListView 偶尔仍会把同一次点击派发为 ItemClick；
        // 短暂拦截刚被移除的路径，避免「删掉又立刻重新打开」。
        if (string.Equals(name, _suppressedRecentPath, StringComparison.OrdinalIgnoreCase)
            && DateTime.UtcNow < _suppressedRecentUntil) return;
        await OpenArchiveAsync(name, _currentPassword);
    }

    private void OnFilterClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is string name) { _filter = name; ApplyFilter(); }
    }

    // ---- 菜单栏、快捷键与偏好设置 ------------------------------------

    private void InitializeShellCommands()
    {
        ApplyAll();
        LoadRecentHistory();
        SetupAccelerators();
        HookSystemTheme();
        RootGrid.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || !AppSettings.Current.EscToExit) return;
            e.Handled = true;
            Close();
        };
    }

    private void SetupAccelerators()
    {
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var a = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            a.Invoked += (_, e) => { e.Handled = true; action(); };
            RootGrid.KeyboardAccelerators.Add(a);
        }
        Add(VirtualKey.O, VirtualKeyModifiers.Control, () => { _ = OpenArchivePickerAsync(); });
        Add(VirtualKey.N, VirtualKeyModifiers.Control, () => { _ = NewArchivePickerAsync(); });
        Add(VirtualKey.W, VirtualKeyModifiers.Control, CloseArchive);
        Add(VirtualKey.T, VirtualKeyModifiers.Control, () => OnTestClick(this, new RoutedEventArgs()));
        Add(VirtualKey.E, VirtualKeyModifiers.Control, () => OnExtractClick(this, new RoutedEventArgs()));
        Add(VirtualKey.F, VirtualKeyModifiers.Control, FocusSearch);
        Add(VirtualKey.F4, VirtualKeyModifiers.None, OpenArchiveLocation);
        Add(VirtualKey.F5, VirtualKeyModifiers.None, () => { _ = ShowSettingsAsync(); });
        Add(VirtualKey.F1, VirtualKeyModifiers.None, () => { _ = ShowAboutAsync(); });
    }

    private void FocusSearch() => SearchBox.Focus(FocusState.Programmatic);

    private void HookSystemTheme()
    {
        try
        {
            _uiSettings = new UISettings();
            _uiSettings.ColorValuesChanged += (_, _) => DispatcherQueue.TryEnqueue(() => ApplyTheme());
        }
        catch
        {
            // 系统主题通知不可用时，退化为启动时读取一次。
        }
    }

    private void ApplyTheme(bool animate = false)
    {
        var theme = App.CurrentRequestedTheme;
        RootGrid.RequestedTheme = theme;
        // 弹窗挂在独立的 PopupRoot 下，不会继承 RootGrid.RequestedTheme，必须逐个同步。
        foreach (var dialog in _activeDialogs) dialog.RequestedTheme = theme;

        var dark = theme == ElementTheme.Dark;
        var label = dark ? "切到浅色" : "切到深色";
        ToolTipService.SetToolTip(ThemeButton, label);
        AutomationProperties.SetName(ThemeButton, label);
        UpdateThemeIcon(dark, animate);
    }

    /// <summary>统一弹出 ContentDialog：绑定 XamlRoot 并显式套用当前主题，关闭后自动取消跟踪。</summary>
    private async Task<ContentDialogResult> ShowThemedAsync(ContentDialog dialog)
    {
        dialog.XamlRoot = RootGrid.XamlRoot;
        dialog.RequestedTheme = RootGrid.RequestedTheme;
        _activeDialogs.Add(dialog);
        try { return await dialog.ShowAsync(); }
        finally { _activeDialogs.Remove(dialog); }
    }

    // ---- 日月主题图标：形态变形 + 点击/悬停微交互 ----------------------

    private void UpdateThemeIcon(bool dark, bool animate)
    {
        ThemeToDarkStoryboard.Stop();
        ThemeToLightStoryboard.Stop();
        ThemeBurstStoryboard.Stop();
        ThemeTwinkleStoryboard.Stop();

        // 先把所有被动画驱动的属性写到目标终态（基值）。四个主题故事板的动画都是
        // FillBehavior="Stop"，结束或中断后都会落回这组基值，避免残留 HoldEnd 让
        // 太阳透明度已恢复、缩放却仍卡在深色 0.35 之类半变形状态。
        SetThemeIconBaseState(dark);

        if (!animate)
        {
            if (dark) ThemeTwinkleStoryboard.Begin();
            return;
        }

        (dark ? ThemeToDarkStoryboard : ThemeToLightStoryboard).Begin();
        ThemeBurstStoryboard.Begin();
        if (dark) ThemeTwinkleStoryboard.Begin();
    }

    private void SetThemeIconBaseState(bool dark)
    {
        SunGroup.Opacity = dark ? 0 : 1;
        SunTransform.ScaleX = SunTransform.ScaleY = dark ? 0.35 : 1;
        SunTransform.Rotation = dark ? -90 : 0;
        SunTransform.TranslateX = dark ? 4 : 0;

        MoonGroup.Opacity = dark ? 1 : 0;
        MoonTransform.ScaleX = MoonTransform.ScaleY = dark ? 1 : 0.55;
        MoonTransform.Rotation = dark ? 0 : -45;
        MoonTransform.TranslateX = dark ? 0 : -4;
        MoonStars.Opacity = dark ? 1 : 0;
        MoonStarsTransform.ScaleX = MoonStarsTransform.ScaleY = dark ? 1 : 0.3;

        ThemeHalo.Opacity = 0;
        ThemeHaloTransform.ScaleX = ThemeHaloTransform.ScaleY = 1;
        ThemeSpinTransform.Rotation = 0;
    }

    private void OnThemeButtonPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        ThemeHoverOutStoryboard.Stop();
        ThemePressStoryboard.Stop();
        ThemeReleaseStoryboard.Stop();
        ThemeHoverInStoryboard.Begin();
    }

    private void OnThemeButtonPointerExited(object sender, PointerRoutedEventArgs e)
    {
        ThemeHoverInStoryboard.Stop();
        ThemePressStoryboard.Stop();
        ThemeReleaseStoryboard.Stop();
        ThemeHoverOutStoryboard.Begin();
    }

    private void OnThemeButtonPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ThemeHoverInStoryboard.Stop();
        ThemeHoverOutStoryboard.Stop();
        ThemeReleaseStoryboard.Stop();
        ThemePressStoryboard.Begin();
    }

    private void OnThemeButtonPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        ThemeHoverInStoryboard.Stop();
        ThemeHoverOutStoryboard.Stop();
        ThemePressStoryboard.Stop();
        ThemeReleaseStoryboard.Begin();
    }

    private void ApplyListOptions()
    {
        FileList.IsItemClickEnabled = AppSettings.Current.SingleClickOpen;
        ApplyColumnVisibility(ListHeaderGrid);
        if (FileList.ItemsPanelRoot is Panel panel)
            foreach (var item in panel.Children.OfType<ListViewItem>())
            {
                ApplyContainerStyle(item);
                if (item.ContentTemplateRoot is Grid rowGrid) ApplyColumnVisibility(rowGrid);
            }
    }

    private static void ApplyColumnVisibility(Grid grid)
    {
        var visible = new HashSet<string>(AppSettings.Current.VisibleColumns, StringComparer.Ordinal);
        var minWidth = 150.0;
        for (var i = 0; i < AppSettings.KnownColumns.Length; i++)
        {
            var on = visible.Contains(AppSettings.KnownColumns[i]);
            var column = i + 1;
            if (column >= grid.ColumnDefinitions.Count) break;
            grid.ColumnDefinitions[column].Width = on ? new GridLength(ColumnWidths[i]) : new GridLength(0);
            if (on) minWidth += ColumnWidths[i];
            foreach (var child in grid.Children.OfType<FrameworkElement>())
                if (Grid.GetColumn(child) == column)
                    child.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
        grid.MinWidth = minWidth;
    }

    private static void ApplyContainerStyle(ListViewItem item)
    {
        var s = AppSettings.Current;
        item.BorderThickness = s.ShowGridLines ? new Thickness(0, 0, 0, 0.5) : new Thickness(0);
        item.BorderBrush = App.ThemeBrush("DividerStrokeColorDefaultBrush");
        item.HorizontalContentAlignment = s.FullRowSelect ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
    }

    private void OnFileContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (e.ItemContainer is ListViewItem item)
        {
            ApplyContainerStyle(item);
            if (item.ContentTemplateRoot is Grid rowGrid) ApplyColumnVisibility(rowGrid);
        }
    }

    private void ApplyRecentVisibility()
    {
        var enabled = AppSettings.Current.RecentHistory;
        ArchiveList.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        RecentEmptyText.Visibility = enabled && _recentArchives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearRecentButton.Visibility = enabled && _recentArchives.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplySidebarWidth()
    {
        var width = Math.Clamp(AppSettings.Current.SidebarWidth, MinSidebarWidth, MaxSidebarWidth);
        SidebarColumn.Width = new GridLength(width);
    }

    private void ApplyAll()
    {
        ApplyTheme();
        ApplyListOptions();
        ApplyRecentVisibility();
        ApplySidebarWidth();
    }

    private void LoadRecentHistory()
    {
        _recentArchives.Clear();
        if (AppSettings.Current.RecentHistory)
            foreach (var p in AppSettings.Current.RecentFiles.Where(File.Exists)) _recentArchives.Add(p);
        ApplyRecentVisibility();
    }

    private void RecordRecentArchive(string path)
    {
        if (!AppSettings.Current.RecentHistory) { _recentArchives.Clear(); ApplyRecentVisibility(); return; }
        // 重新打开已有记录时移到最前，保证列表按最近使用排序。
        var existing = _recentArchives.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) _recentArchives.Remove(existing);
        _recentArchives.Insert(0, path);
        while (_recentArchives.Count > 12) _recentArchives.RemoveAt(_recentArchives.Count - 1);
        AppSettings.Current.RecentFiles = _recentArchives.Take(12).ToList();
        AppSettings.Save();
        ApplyRecentVisibility();
    }

    // ---- 最近打开：悬浮删除、右键菜单、一键清空 --------------------------------

    private void OnRecentContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (e.InRecycleQueue) return;
        if (e.ItemContainer is not ListViewItem item || e.Item is not string path) return;
        // 复用的容器先复位悬浮删除按钮，避免残留上一项的悬浮态。
        DispatcherQueue.TryEnqueue(() => SetRecentRemoveButtonOpacity(item, 0));

        var flyout = new MenuFlyout();
        var remove = new MenuFlyoutItem
        {
            Text = "从最近打开中移除",
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        remove.Click += (_, _) => RemoveRecentArchive(path);
        var clear = new MenuFlyoutItem
        {
            Text = "清空最近打开",
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        clear.Click += (_, _) => _ = ClearRecentArchivesAsync();
        flyout.Items.Add(remove);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(clear);
        item.ContextFlyout = flyout;
        ToolTipService.SetToolTip(item, path);
    }

    private void OnRecentItemPointerEntered(object sender, PointerRoutedEventArgs e) =>
        SetRecentRemoveButtonOpacity(sender, 1);

    private void OnRecentItemPointerExited(object sender, PointerRoutedEventArgs e) =>
        SetRecentRemoveButtonOpacity(sender, 0);

    private static void SetRecentRemoveButtonOpacity(object sender, double opacity)
    {
        if (sender is not FrameworkElement root) return;
        var button = FindRecentRemoveButton(root);
        if (button is not null) button.Opacity = opacity;
    }

    private static Button? FindRecentRemoveButton(DependencyObject node)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is Button button && button.Name == "RecentRemoveButton") return button;
            var found = FindRecentRemoveButton(child);
            if (found is not null) return found;
        }
        return null;
    }

    private void OnRemoveRecentClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is string path)
            RemoveRecentArchive(path);
    }

    private void RemoveRecentArchive(string path)
    {
        var removed = _recentArchives.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (removed is null) return;
        _recentArchives.Remove(removed);
        AppSettings.Current.RecentFiles.RemoveAll(p => string.Equals(p, removed, StringComparison.OrdinalIgnoreCase));
        _suppressedRecentPath = removed;
        _suppressedRecentUntil = DateTime.UtcNow.AddMilliseconds(250);
        AppSettings.Save();
        ApplyRecentVisibility();
        StatusRight.Text = "已从最近打开移除";
    }

    private void OnClearRecentClick(object sender, RoutedEventArgs e) => _ = ClearRecentArchivesAsync();

    private async Task ClearRecentArchivesAsync()
    {
        if (_recentArchives.Count == 0) return;
        var dialog = new ContentDialog
        {
            Title = "清空最近打开",
            Content = "确定清空所有最近打开记录吗？只会清除列表记录，不会删除任何压缩包文件。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };
        if (await ShowThemedAsync(dialog) != ContentDialogResult.Primary) return;
        _recentArchives.Clear();
        AppSettings.Current.RecentFiles.Clear();
        AppSettings.Save();
        ApplyRecentVisibility();
        StatusRight.Text = "已清空最近打开";
    }

    // ---- 侧栏分隔条拖动与宽度持久化 ------------------------------------------

    private bool _splitterDragging;
    private double _splitterStartX;
    private double _splitterStartWidth;

    private void OnSplitterPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        SetCursor(LoadCursor(IntPtr.Zero, IdcSizeWe));
        if (sender is Border splitter)
            splitter.Background = App.ThemeBrush("ControlFillColorSecondaryBrush");
    }

    private void OnSplitterPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging)
        {
            SetCursor(LoadCursor(IntPtr.Zero, IdcArrow));
            if (sender is Border splitter) splitter.Background = TransparentBrush;
        }
    }

    private void OnSplitterPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _splitterDragging = true;
        _splitterStartX = e.GetCurrentPoint(RootGrid).Position.X;
        _splitterStartWidth = SidebarColumn.ActualWidth;
        SetCursor(LoadCursor(IntPtr.Zero, IdcSizeWe));
        if (sender is UIElement element) element.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSplitterPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging) return;
        SetCursor(LoadCursor(IntPtr.Zero, IdcSizeWe));
        var x = e.GetCurrentPoint(RootGrid).Position.X;
        var width = Math.Clamp(_splitterStartWidth + (x - _splitterStartX), MinSidebarWidth, MaxSidebarWidth);
        SidebarColumn.Width = new GridLength(width);
        e.Handled = true;
    }

    private void OnSplitterPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        EndSplitterDrag(sender, e);
    }

    private void OnSplitterPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        EndSplitterDrag(sender, e);
    }

    private void EndSplitterDrag(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging) return;
        _splitterDragging = false;
        if (sender is UIElement element) element.ReleasePointerCapture(e.Pointer);
        if (sender is Border splitter) splitter.Background = TransparentBrush;
        SetCursor(LoadCursor(IntPtr.Zero, IdcArrow));
        var width = SidebarColumn.ActualWidth;
        if (width > 0)
        {
            AppSettings.Current.SidebarWidth = Math.Clamp(width, MinSidebarWidth, MaxSidebarWidth);
            AppSettings.Save();
        }
    }

    private void CloseArchive()
    {
        if (_busy) return;
        _currentArchive = null;
        _currentPassword = null;
        _currentArchiveEncrypted = false;
        _allFiles.Clear();
        ApplyFilter();
        ArchiveTitle.Text = "欢迎使用 BaleZip";
        ArchiveMeta.Text = "打开压缩包或把文件拖进来";
        ArchivePath.Text = "支持 ZIP / 7z / TAR / GZ / XZ · AES-256 密码 · 分卷";
        foreach (var item in ArchiveList.Items.OfType<ListViewItem>()) item.IsSelected = false;
        CleanPreviewDir();
        SetBusy(false, "已关闭");
    }

    private void OpenArchiveLocation()
    {
        if (_currentArchive is null || !File.Exists(_currentArchive))
        {
            _ = ShowInfoAsync("打开压缩包所在文件夹", "当前没有打开压缩包。");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_currentArchive}\"")
                { UseShellExecute = true });
        }
        catch (Exception ex) { _ = ShowErrorAsync("打开失败", ex.Message); }
    }

    private void OpenInstallDirectory()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppContext.BaseDirectory}\"")
                { UseShellExecute = true });
        }
        catch (Exception ex) { _ = ShowErrorAsync("打开失败", ex.Message); }
    }

    private void OpenProjectHome()
    {
        try
        {
            Process.Start(new ProcessStartInfo(UpdateChecker.ProjectPage) { UseShellExecute = true });
            StatusRight.Text = "已打开项目主页";
        }
        catch (Exception ex)
        {
            _ = ShowErrorAsync("打开失败", $"无法打开项目主页：{ex.Message}\n地址：{UpdateChecker.ProjectPage}");
        }
    }

    private void CopyFullPath()
    {
        var selected = FileList.SelectedItems.OfType<ArchiveFileItem>().FirstOrDefault();
        var path = selected?.FullPath ?? _currentArchive;
        if (string.IsNullOrEmpty(path))
        {
            _ = ShowInfoAsync("复制完整路径", "请先打开压缩包或选中条目。");
            return;
        }
        var package = new DataPackage();
        package.SetText(path);
        Clipboard.SetContent(package);
        StatusRight.Text = "已复制完整路径";
    }

    private async Task PasteFilesAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.StorageItems))
            {
                await ShowInfoAsync("从剪贴板粘贴文件", "剪贴板里没有文件。");
                return;
            }
            var items = await view.GetStorageItemsAsync();
            var paths = items.OfType<IStorageItem>().Select(i => i.Path)
                             .Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count == 0)
            {
                await ShowInfoAsync("从剪贴板粘贴文件", "剪贴板里没有可用路径。");
                return;
            }
            if (paths.Count == 1 && IsArchivePath(paths[0])) await OpenArchiveAsync(paths[0]);
            else await CreateArchiveAsync(paths, Path.GetFileNameWithoutExtension(paths[0]));
        }
        catch (Exception ex) { await ShowErrorAsync("粘贴失败", ex.Message); }
    }

    private void ShowChecksumAsync() =>
        ShowChecksumWindow(_currentArchive is null ? null : new[] { _currentArchive });

    /// <summary>打开多算法哈希表；若已打开则把新选中的路径追加进去。</summary>
    private void ShowChecksumWindow(IReadOnlyList<string>? paths = null)
    {
        if (_checksumWindow is null)
        {
            _checksumWindow = new ChecksumWindow(paths);
            _checksumWindow.Closed += (_, _) => _checksumWindow = null;
            _checksumWindow.Activate();
            // 比系统默认略收一点（默认约 1920x1025 逻辑像素），并尽量在桌面居中
            App.PlaceCentered(_checksumWindow, 1600, 900, 860, 520);
        }
        else
        {
            if (paths is { Count: > 0 }) _checksumWindow.AddPaths(paths);
            _checksumWindow.Activate();
        }
    }

    private void ToggleGridLines()
    {
        var s = AppSettings.Current;
        s.ShowGridLines = !s.ShowGridLines;
        AppSettings.Save();
        ApplyListOptions();
        StatusRight.Text = s.ShowGridLines ? "已显示网格线" : "已隐藏网格线";
    }

    private void ToggleRecentHistory()
    {
        var s = AppSettings.Current;
        s.RecentHistory = !s.RecentHistory;
        if (!s.RecentHistory) s.RecentFiles.Clear();
        AppSettings.Save();
        LoadRecentHistory();
        StatusRight.Text = s.RecentHistory ? "已启用最近打开" : "已停用最近打开";
    }

    private void OnFileItemClick(object sender, ItemClickEventArgs e)
    {
        if (!AppSettings.Current.SingleClickOpen || _busy) return;
        // 双击会连带触发两次 ItemClick，做一点防抖避免重复预览。
        if ((DateTime.Now - _lastItemClick).TotalMilliseconds < 350) return;
        _lastItemClick = DateTime.Now;
        if (e.ClickedItem is ArchiveFileItem item) _ = PreviewEntryAsync(item);
    }

    private void OnThemeClick(object sender, RoutedEventArgs e)
    {
        var dark = RootGrid.RequestedTheme == ElementTheme.Dark;
        AppSettings.Current.Theme = dark ? 1 : 2;
        AppSettings.Save();
        ApplyTheme(animate: true);
    }

    // ---- 菜单事件（统一入口，命令复用既有实现） ------------------------

    private void OnMenuOpen(object sender, RoutedEventArgs e) => _ = OpenArchiveEntryAsync();
    private void OnMenuNew(object sender, RoutedEventArgs e) => _ = NewArchivePickerAsync();
    private void OnMenuCloseArchive(object sender, RoutedEventArgs e) => CloseArchive();
    private void OnMenuOpenLocation(object sender, RoutedEventArgs e) => OpenArchiveLocation();
    private void OnMenuTest(object sender, RoutedEventArgs e) => OnTestClick(this, new RoutedEventArgs());
    private void OnMenuExtract(object sender, RoutedEventArgs e) => OnExtractClick(this, new RoutedEventArgs());
    private void OnMenuExit(object sender, RoutedEventArgs e) => Close();
    private void OnMenuCopyPath(object sender, RoutedEventArgs e) => CopyFullPath();
    private void OnMenuPasteFiles(object sender, RoutedEventArgs e) => _ = PasteFilesAsync();
    private void OnMenuFind(object sender, RoutedEventArgs e) => FocusSearch();
    private void OnMenuGridLines(object sender, RoutedEventArgs e) => ToggleGridLines();
    private void OnMenuRecent(object sender, RoutedEventArgs e) => ToggleRecentHistory();
    private void OnMenuSettings(object sender, RoutedEventArgs e) => _ = ShowSettingsAsync();
    private void OnMenuChecksum(object sender, RoutedEventArgs e) => ShowChecksumAsync();
    private void OnMenuAbout(object sender, RoutedEventArgs e) => _ = ShowAboutAsync();
    private void OnMenuOpenInstallDir(object sender, RoutedEventArgs e) => OpenInstallDirectory();
    private void OnMenuCheckUpdate(object sender, RoutedEventArgs e) => _ = CheckForUpdatesAsync(userInitiated: true);

    // ---- 按需更新（不后台常驻、不自动下载） ----------------------------

    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        UpdateInfo? info = null;
        string? error = null;
        try { info = await UpdateChecker.CheckAsync(); }
        catch (UpdateRateLimitedException)
        {
            // 临时限流不打扰启动检查；手动检查只给温和提示，不暴露接口与额度细节。
            if (userInitiated)
                await ShowInfoAsync("检查更新",
                    $"暂时没能取到更新信息，过一会儿再试就好。\n当前版本：{UpdateChecker.CurrentVersion}\n也可从「帮助 → 关于 BaleZip」查看项目主页与发布页。");
            return;
        }
        catch (Exception ex) { error = ex.Message; }

        if (error is not null)
        {
            if (userInitiated)
                await ShowErrorAsync("检查更新失败",
                    $"无法访问项目发布页：{error}\n可稍后重试，或前往 {UpdateChecker.ReleasePage} 手动下载。");
            return;
        }
        if (info is null)
        {
            if (userInitiated)
                await ShowInfoAsync("检查更新", $"暂时没有可用的发布信息。\n当前版本：{UpdateChecker.CurrentVersion}");
            return;
        }
        if (!info.IsNewer)
        {
            if (userInitiated)
                await ShowInfoAsync("检查更新", $"当前已是最新版本 {UpdateChecker.CurrentVersion}。");
            return;
        }

        var secondary = App.ThemeBrush("TextFillColorSecondaryBrush");
        var panel = new StackPanel { Spacing = 8, MinWidth = 400 };
        panel.Children.Add(new TextBlock
        {
            Text = $"BaleZip {info.Version} 已发布（当前 {UpdateChecker.CurrentVersion}）",
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap
        });
        var meta = new List<string>();
        if (info.PublishedAt.Length >= 10) meta.Add("发布于 " + info.PublishedAt[..10]);
        if (info.Size > 0) meta.Add($"{info.Size / 1024d / 1024d:0.0} MB");
        if (meta.Count > 0)
            panel.Children.Add(new TextBlock { Text = string.Join("  ·  ", meta), FontSize = 12, Foreground = secondary });
        panel.Children.Add(new TextBlock { Text = "安装包：" + info.SetupName, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(info.Notes))
            panel.Children.Add(new TextBlock
            {
                Text = info.Notes,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 120,
                Foreground = secondary
            });
        panel.Children.Add(new TextBlock
        {
            Text = "仅从本项目发布页下载安装程序；下载完成后会再次确认，不会自动安装、不会重启桌面。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = secondary
        });

        var dialog = new ContentDialog
        {
            Title = "发现新版本",
            Content = panel,
            PrimaryButtonText = "下载并安装",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };
        if (await ShowThemedAsync(dialog) == ContentDialogResult.Primary)
            await DownloadAndInstallAsync(info);
    }

    private async Task DownloadAndInstallAsync(UpdateInfo info)
    {
        var secondary = App.ThemeBrush("TextFillColorSecondaryBrush");
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Width = 380, Value = 0 };
        var label = new TextBlock { Text = "准备下载…", FontSize = 12, Foreground = secondary };
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        panel.Children.Add(new TextBlock { Text = $"正在下载 BaleZip {info.Version} 安装包", FontSize = 14 });
        panel.Children.Add(bar);
        panel.Children.Add(label);
        panel.Children.Add(new TextBlock
        {
            Text = "来源：本项目 GitHub Release（HTTPS）。下载完成后会先询问，不会自动安装。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = secondary
        });

        var dialog = new ContentDialog
        {
            Title = "下载更新",
            Content = panel,
            CloseButtonText = "取消",
            XamlRoot = RootGrid.XamlRoot
        };
        var cts = new CancellationTokenSource();
        string? file = null, error = null;
        var progress = new Progress<double>(p =>
        {
            bar.Value = p * 100;
            label.Text = info.Size > 0
                ? $"{p * 100:0}%  ·  {p * info.Size / 1024d / 1024d:0.0} / {info.Size / 1024d / 1024d:0.0} MB"
                : $"{p * 100:0}%";
        });
        dialog.CloseButtonClick += (_, _) => cts.Cancel();
        // ContentDialog 显示后由 Loaded 触发下载，避免「还没显示就 Hide」。
        panel.Loaded += async (_, _) =>
        {
            try { file = await UpdateChecker.DownloadAsync(info, progress, cts.Token); }
            catch (Exception ex) { error = ex.Message; }
            dialog.Hide();
        };
        await ShowThemedAsync(dialog);

        if (file is null)
        {
            if (error is not null && !cts.IsCancellationRequested)
                await ShowErrorAsync("下载失败", error);
            return;
        }

        var confirm = new ContentDialog
        {
            Title = "安装包已就绪",
            Content = new StackPanel
            {
                Spacing = 8,
                MinWidth = 380,
                Children =
                {
                    new TextBlock { Text = $"BaleZip {info.Version} 安装包已下载并校验完成：", TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = file, FontSize = 11, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, Foreground = secondary },
                    new TextBlock { Text = "点击「立即安装」将关闭 BaleZip 并打开安装向导；安装完成后不会再出现占用提示，也不会关闭桌面。", FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = secondary }
                }
            },
            PrimaryButtonText = "立即安装",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };
        if (await ShowThemedAsync(confirm) != ContentDialogResult.Primary)
        {
            await ShowInfoAsync("更新已取消", $"安装包已保存到：\n{file}\n可稍后手动运行。");
            return;
        }
        if (!UpdateChecker.LaunchInstaller(file))
        {
            await ShowErrorAsync("无法启动安装向导", $"请手动运行：\n{file}");
            return;
        }
        // 主动干净退出，避免残留进程让安装器误报「程序正在使用文件」。
        Close();
        Environment.Exit(0);
    }

    // ---- 设置窗口 ------------------------------------------------------

    private static StackPanel MakeSettingRow(string header, string description, bool value, Action<bool> onChanged)
    {
        var panel = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 14) };
        var toggle = new ToggleSwitch { Header = header, IsOn = value };
        toggle.Toggled += (_, _) => onChanged(toggle.IsOn);
        panel.Children.Add(toggle);
        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        });
        return panel;
    }

    // ---- 文件关联状态页（只读） ----------------------------------------

    private static Grid AssocGrid()
    {
        // 给表格一个不挤压列的最小宽度；窄窗口下由外层横向滚动承载，宽窗口下自动铺满。
        var grid = new Grid { MinWidth = 520 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        return grid;
    }

    private static void FillAssocRow(Grid grid, string ext, string capability, string app, string status,
                                    bool header = false, bool warning = false)
    {
        var cells = new[] { ext, capability, app, status };
        for (var i = 0; i < cells.Length; i++)
        {
            var warn = warning && !header && i == 3;
            var text = new TextBlock
            {
                Text = cells[i],
                FontSize = 11,
                Margin = new Thickness(0, 3, 0, 3),
                TextWrapping = TextWrapping.Wrap,
                FontWeight = header || warn
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = warn
                    ? new SolidColorBrush(Colors.OrangeRed)
                    : App.ThemeBrush("TextFillColorSecondaryBrush")
            };
            Grid.SetColumn(text, i);
            grid.Children.Add(text);
        }
    }

    private static StackPanel BuildAssociationPanel()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "只读展示系统里各扩展名当前的默认应用。此页不修改任何设置，也不会替你设为默认应用。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        });

        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var openSettings = new Button { Content = "打开系统默认应用设置" };
        openSettings.Click += (_, _) =>
        {
            // 只弹系统设置页面，是否改、改成什么都由用户在系统里亲手决定。
            try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
            catch { }
        };
        var refresh = new Button { Content = "重新查询" };
        buttonRow.Children.Add(openSettings);
        buttonRow.Children.Add(refresh);
        panel.Children.Add(buttonRow);

        var summary = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        };
        panel.Children.Add(summary);
        var list = new StackPanel();
        panel.Children.Add(new ScrollViewer
        {
            Content = list,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        });

        void Refresh()
        {
            list.Children.Clear();
            var header = AssocGrid();
            FillAssocRow(header, "扩展名", "支持情况", "当前默认应用", "状态", header: true);
            list.Children.Add(header);

            var items = FileAssociations.Query();
            foreach (var item in items)
            {
                var row = AssocGrid();
                FillAssocRow(row, item.Extension, item.Capability, item.DefaultAppText, item.StatusText,
                             warning: item.NeedsReview);
                list.Children.Add(row);
            }
            var bad = items.Count(i => i.NeedsReview);
            summary.Text = bad == 0
                ? "当前没有发现超出能力范围的关联。"
                : $"发现 {bad} 项超出能力范围却指向 BaleZip，建议到系统设置里改回系统默认，避免双击报错。";
        }

        refresh.Click += (_, _) => Refresh();
        Refresh();
        return panel;
    }

    private async Task ShowSettingsAsync()
    {
        var s = AppSettings.Current;
        // JSON 快照整体回滚：设置项变多后不再逐字段手工还原，避免漏掉任何开关。
        var snapshot = JsonSerializer.Serialize(s);
        // 在代码里显式赋值的辅助文字笔刷不会随 ThemeResource 自动更新，切换主题时手动刷新。
        var secondaryTexts = new List<TextBlock>();
        TextBlock SecondaryText(string text, double fontSize = 11, TextWrapping wrap = TextWrapping.NoWrap)
        {
            var block = new TextBlock
            {
                Text = text, FontSize = fontSize, TextWrapping = wrap,
                Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
            };
            secondaryTexts.Add(block);
            return block;
        }

        var general = new StackPanel { Spacing = 6 };
        var themeBox = new ComboBox { Header = "主题", Width = 220, SelectedIndex = s.Theme };
        foreach (var t in new[] { "跟随系统", "浅色", "深色" }) themeBox.Items.Add(t);
        themeBox.SelectionChanged += (_, _) =>
        {
            s.Theme = themeBox.SelectedIndex;
            AppSettings.Save();
            ApplyTheme();
            var brush = App.ThemeBrush("TextFillColorSecondaryBrush");
            foreach (var block in secondaryTexts) block.Foreground = brush;
        };
        general.Children.Add(themeBox);
        general.Children.Add(MakeSettingRow("Esc 键退出", "无对话框弹出时按 Esc 关闭主窗口。",
            s.EscToExit, v => { s.EscToExit = v; AppSettings.Save(); }));
        general.Children.Add(MakeSettingRow("记录最近打开", "在侧栏保留最近 12 个压缩包，配置随程序重启保留。",
            s.RecentHistory, v =>
            {
                s.RecentHistory = v;
                if (!v) s.RecentFiles.Clear();
                AppSettings.Save();
                LoadRecentHistory();
            }));
        general.Children.Add(MakeSettingRow("启动时检查更新",
            "开启后仅在启动时做一次只读版本检查；默认关闭，不后台常驻、不自动下载。",
            s.CheckUpdatesOnStartup, v => { s.CheckUpdatesOnStartup = v; AppSettings.Save(); }));

        var extract = new StackPanel { Spacing = 6 };
        extract.Children.Add(MakeSettingRow("解压后自动打开文件夹",
            "解压完成后直接在资源管理器打开目标文件夹；关闭时仍可在完成弹窗里点「打开文件夹」。",
            s.OpenFolderAfterExtract, v => { s.OpenFolderAfterExtract = v; AppSettings.Save(); }));
        extract.Children.Add(MakeSettingRow("单根文件夹直接展开",
            "包内所有条目都在同一个顶层文件夹下时不再额外套一层；作用于「解压到「包名」（推荐）」。",
            s.ExtractSingleRootDirectly, v => { s.ExtractSingleRootDirectly = v; AppSettings.Save(); }));
        extract.Children.Add(MakeSettingRow("单个文件解压到新文件夹",
            "包里只有一个文件时也放进以压缩包命名的文件夹；关闭时直接放在压缩包所在目录。",
            s.ExtractSingleFileToFolder, v => { s.ExtractSingleFileToFolder = v; AppSettings.Save(); }));

        var compress = new StackPanel { Spacing = 6 };
        compress.Children.Add(MakeSettingRow("只压缩单个文件夹时不创建根文件夹",
            "拖入单个文件夹时把里面的内容直接打到包根目录；关闭时保留文件夹这一层。",
            s.SingleFolderNoRoot, v => { s.SingleFolderNoRoot = v; AppSettings.Save(); }));
        compress.Children.Add(MakeSettingRow("排除 Thumbs.db",
            "压缩时自动跳过 Windows 缩略图缓存文件 Thumbs.db。",
            s.ExcludeThumbsDb, v => { s.ExcludeThumbsDb = v; AppSettings.Save(); }));
        var excludeBox = new TextBox
        {
            Header = "排除的文件类型",
            Text = s.ExcludeFileTypes,
            IsEnabled = s.ExcludeFileTypesEnabled,
            PlaceholderText = "*.bak; *.tmp;"
        };
        var excludeRow = MakeSettingRow("按类型排除文件",
            "按分号分隔的通配符跳过文件，例如 *.bak; *.tmp;。",
            s.ExcludeFileTypesEnabled, v =>
            {
                s.ExcludeFileTypesEnabled = v;
                excludeBox.IsEnabled = v;
                AppSettings.Save();
            });
        compress.Children.Add(excludeRow);
        excludeBox.TextChanged += (_, _) =>
        {
            s.ExcludeFileTypes = excludeBox.Text;
            AppSettings.Save();
        };
        compress.Children.Add(excludeBox);
        compress.Children.Add(MakeSettingRow("压缩后测试压缩文件",
            "压缩完成后做一次 CRC 完整性检查；校验失败会明确提示。",
            s.VerifyAfterCompress, v => { s.VerifyAfterCompress = v; AppSettings.Save(); }));

        compress.Children.Add(new TextBlock { Text = "默认保存位置", FontSize = 14, Margin = new Thickness(0, 10, 0, 0) });
        var outputModeBox = new ComboBox { Width = 300, SelectedIndex = s.RememberLastOutputFolder ? 0 : 1 };
        outputModeBox.Items.Add("使用上次新建压缩包时的文件夹");
        outputModeBox.Items.Add("使用自定义默认文件夹");
        compress.Children.Add(outputModeBox);
        var customFolderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var customFolderBox = new TextBox
        {
            Header = "默认文件夹",
            Text = s.CustomOutputFolder,
            IsEnabled = !s.RememberLastOutputFolder,
            PlaceholderText = "留空则使用桌面",
            Width = 320
        };
        outputModeBox.SelectionChanged += (_, _) =>
        {
            s.RememberLastOutputFolder = outputModeBox.SelectedIndex == 0;
            customFolderBox.IsEnabled = !s.RememberLastOutputFolder;
            AppSettings.Save();
        };
        customFolderBox.TextChanged += (_, _) =>
        {
            s.CustomOutputFolder = customFolderBox.Text;
            AppSettings.Save();
        };
        var browseFolder = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
        browseFolder.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker { CommitButtonText = "选择默认文件夹" };
                picker.FileTypeFilter.Add("*");
                InitializePicker(picker);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) customFolderBox.Text = folder.Path;
            }
            catch { /* 对话框期间选择器不可用时保留手动输入 */ }
        };
        customFolderRow.Children.Add(customFolderBox);
        customFolderRow.Children.Add(browseFolder);
        compress.Children.Add(customFolderRow);

        var defaultLevelBox = new ComboBox { Header = "默认压缩级别", Width = 220, SelectedIndex = s.DefaultCompressionLevel };
        foreach (var lv in new[] { "快速", "均衡", "较高", "极限" }) defaultLevelBox.Items.Add(lv);
        defaultLevelBox.SelectionChanged += (_, _) =>
        {
            s.DefaultCompressionLevel = defaultLevelBox.SelectedIndex;
            AppSettings.Save();
        };
        compress.Children.Add(defaultLevelBox);

        var view = new StackPanel { Spacing = 6 };
        view.Children.Add(MakeSettingRow("显示网格线", "在文件列表每行之间绘制分隔线。",
            s.ShowGridLines, v => { s.ShowGridLines = v; AppSettings.Save(); ApplyListOptions(); }));
        view.Children.Add(MakeSettingRow("整行选择", "行内容撑满宽度，整行均可点选；关闭后仅文本区域可点。",
            s.FullRowSelect, v => { s.FullRowSelect = v; AppSettings.Save(); ApplyListOptions(); }));
        view.Children.Add(MakeSettingRow("单击打开项目", "单击条目即预览内容；关闭时沿用双击预览。",
            s.SingleClickOpen, v => { s.SingleClickOpen = v; AppSettings.Save(); ApplyListOptions(); }));
        var resetSidebar = new Button
        {
            Content = "恢复侧栏默认宽度",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        resetSidebar.Click += (_, _) =>
        {
            s.SidebarWidth = DefaultSidebarWidth;
            AppSettings.Save();
            ApplySidebarWidth();
        };
        view.Children.Add(resetSidebar);

        view.Children.Add(new TextBlock { Text = "列设置", FontSize = 14, Margin = new Thickness(0, 10, 0, 0) });
        view.Children.Add(SecondaryText(
            "勾选文件列表中显示的额外列；「名称」列始终显示，设置随程序重启保留。",
            wrap: TextWrapping.Wrap));
        var columnPanel = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
        for (var c = 0; c < 2; c++) columnPanel.ColumnDefinitions.Add(new ColumnDefinition());
        for (var r = 0; r < 4; r++) columnPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var visibleSet = new HashSet<string>(s.VisibleColumns, StringComparer.Ordinal);
        for (var i = 0; i < AppSettings.KnownColumns.Length; i++)
        {
            var key = AppSettings.KnownColumns[i];
            var cb = new CheckBox { Content = ColumnLabels[i], IsChecked = visibleSet.Contains(key) };
            void Toggle(bool on)
            {
                var list = s.VisibleColumns.ToList();
                if (on && !list.Contains(key)) list.Add(key);
                if (!on) list.Remove(key);
                s.VisibleColumns = AppSettings.NormalizeColumns(list).ToList();
                AppSettings.Save();
                ApplyListOptions();
            }
            cb.Checked += (_, _) => Toggle(true);
            cb.Unchecked += (_, _) => Toggle(false);
            Grid.SetColumn(cb, i / 4);
            Grid.SetRow(cb, i % 4);
            columnPanel.Children.Add(cb);
        }
        view.Children.Add(columnPanel);

        var advanced = new StackPanel { Spacing = 8 };
        advanced.Children.Add(new TextBlock { Text = "配置文件", FontSize = 14 });
        var configPathText = SecondaryText(AppSettings.ConfigPath, wrap: TextWrapping.Wrap);
        configPathText.IsTextSelectionEnabled = true;
        advanced.Children.Add(configPathText);
        advanced.Children.Add(SecondaryText(
            "配置只写在上述路径：安装版写用户本地目录，便携版写程序目录；配置读写不写注册表、不联网。",
            wrap: TextWrapping.Wrap));
        var openConfig = new Button { Content = "打开配置目录", HorizontalAlignment = HorizontalAlignment.Left };
        openConfig.Click += (_, _) =>
        {
            var dir = Path.GetDirectoryName(AppSettings.ConfigPath);
            if (dir is null || !Directory.Exists(dir)) return;
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); }
            catch { }
        };
        advanced.Children.Add(openConfig);

        var panels = new[] { general, extract, compress, view, advanced, BuildAssociationPanel() };
        var nav = new ListView { Width = 160, SelectionMode = ListViewSelectionMode.Single };
        foreach (var name in new[] { "常规", "解压", "压缩", "查看", "高级", "文件关联" }) nav.Items.Add(name);
        var right = new ScrollViewer
        {
            Padding = new Thickness(20, 4, 8, 4),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            RenderTransform = new TranslateTransform()
        };
        // 切换左侧分类时淡入 + 轻微右滑（150ms），由系统管理动画生命周期，连点会先停旧动画。
        var slideIn = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0, To = 1,
            Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, right);
        Storyboard.SetTargetProperty(fade, "Opacity");
        slideIn.Children.Add(fade);
        var slide = new DoubleAnimation
        {
            From = 12, To = 0,
            Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(slide, right);
        Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(TranslateTransform.X)");
        slideIn.Children.Add(slide);

        nav.SelectionChanged += (_, _) =>
        {
            slideIn.Stop();
            right.Content = panels[Math.Clamp(nav.SelectedIndex, 0, panels.Length - 1)];
            right.ChangeView(null, 0, null);
            if (right.IsLoaded) slideIn.Begin();
        };
        nav.SelectedIndex = 0;

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(nav, 0);
        Grid.SetColumn(right, 1);
        body.Children.Add(nav);
        body.Children.Add(right);

        // 固定弹窗高度：切换左侧分类时不再整体伸缩/跳动，超出部分在右侧区域上下滚动。
        // 高度按当前主窗口可用空间收敛，保证小屏也能完整显示标题与底部按钮。
        var height = Math.Clamp(RootGrid.ActualHeight - 140, 440, 600);
        body.Height = height - 166; // 标题 24+26+12 + 内容下边距 24 + 底部按钮区 80

        var dialog = new ContentDialog
        {
            Title = "设置",
            PrimaryButtonText = "完成",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = body,
            XamlRoot = RootGrid.XamlRoot
        };
        var width = Math.Min(780.0, Math.Max(560.0, RootGrid.ActualWidth - 160));
        dialog.Resources["ContentDialogMinWidth"] = width;
        dialog.Resources["ContentDialogMaxWidth"] = width;
        dialog.Resources["ContentDialogMinHeight"] = height;
        dialog.Resources["ContentDialogMaxHeight"] = height;

        var result = await ShowThemedAsync(dialog);
        slideIn.Stop();
        if (result != ContentDialogResult.Primary)
        {
            var restored = JsonSerializer.Deserialize<AppSettings>(snapshot);
            if (restored is not null)
            {
                AppSettings.Current = restored;
                s = restored;
            }
            ApplyAll();
            LoadRecentHistory();
        }
        AppSettings.Save();
    }

    private async Task ShowAboutAsync()
    {
        var version = UpdateChecker.CurrentVersion;
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        panel.Children.Add(new TextBlock { Text = "BaleZip", FontSize = 20 });
        panel.Children.Add(new TextBlock
        {
            Text = "干净、无广告的 Windows 压缩工具；默认不联网，仅在主动检查更新时访问项目发布页",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock { Text = $"版本：{version}" });
        panel.Children.Add(new TextBlock { Text = $"压缩内核：{SevenZipRunner.KernelVersion()}调用" });
        panel.Children.Add(new TextBlock
        {
            Text = $"项目主页：{UpdateChecker.ProjectPage}",
            FontSize = 12,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        });
        var homeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var openHome = new Button { Content = "打开项目主页" };
        openHome.Click += (_, _) => OpenProjectHome();
        var copyHome = new Button { Content = "复制项目地址" };
        copyHome.Click += (_, _) =>
        {
            try
            {
                var package = new DataPackage();
                package.SetText(UpdateChecker.ProjectPage);
                Clipboard.SetContent(package);
                StatusRight.Text = "已复制项目地址";
            }
            catch { }
        };
        homeRow.Children.Add(openHome);
        homeRow.Children.Add(copyHome);
        panel.Children.Add(homeRow);
        panel.Children.Add(new TextBlock
        {
            Text = "第三方组件与许可证：随包 THIRD-PARTY-NOTICES.md",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = App.ThemeBrush("TextFillColorSecondaryBrush")
        });
        var license = new Button { Content = "打开许可证文件" };
        license.Click += (_, _) =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
            if (!File.Exists(path)) return;
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch { }
        };
        panel.Children.Add(license);

        await ShowThemedAsync(new ContentDialog
        {
            Title = "关于 BaleZip",
            Content = panel,
            CloseButtonText = "好",
            XamlRoot = RootGrid.XamlRoot
        });
    }

    // 仅 --demo 参数触发：生成示例加密包并在界面中打开，用于无人值守验收
    public async Task RunDemoAsync()
    {
        var log = Path.Combine(Path.GetTempPath(), "BaleZip_demo.log");
        void Trace(string s) => File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\n");
        try
        {
            File.WriteAllText(log, "");
            Trace("start");
            var dir = Path.Combine(Path.GetTempPath(), "BaleZipDemo");
            Directory.CreateDirectory(dir);
            var src = Path.Combine(dir, "示例文件");
            Directory.CreateDirectory(src);
            await File.WriteAllTextAsync(Path.Combine(src, "封面说明.txt"), "BaleZip 示例素材包", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(src, "配色规范.css"), "body { color: #2563eb; }", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(src, "preview.js"), "console.log('BaleZip');", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(src, "授权说明.md"), "# BaleZip\n无广告 · 默认不联网", Encoding.UTF8);
            Trace("files written");
            var archive = Path.Combine(dir, "示例素材包.zip");
            var created = await SevenZipRunner.CreateAsync(new CreateOptions(
                archive, new[] { src }, "zip", 5, "balezip", null), null, CancellationToken.None);
            Trace($"create ok={created.Success} err={created.FriendlyError}");
            if (created.Success)
            {
                Trace("open archive");
                await OpenArchiveAsync(archive, "balezip");
                Trace("done");
            }
        }
        catch (Exception ex)
        {
            Trace("EXCEPTION: " + ex);
            await ShowErrorAsync("演示失败", ex.Message);
        }
    }
}

public sealed class ArchiveFileItem
{
    // 扩展名表放在静态字段里：超大包要构造几万个视图模型，
    // 每次 Classify 都 new 三个数组会白白制造十几万次分配。
    private static readonly string[] ImageExts =
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".svg" };
    private static readonly string[] CodeExts =
        { ".cs", ".js", ".ts", ".css", ".html", ".py", ".cpp", ".c", ".h", ".java", ".go", ".rs", ".json", ".xml" };
    private static readonly string[] DocExts =
        { ".pdf", ".txt", ".md", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".csv" };

    public ArchiveFileItem(ArchiveEntry entry)
    {
        Name = Path.GetFileName(entry.Path.TrimEnd('/', '\\'));
        FullPath = entry.Path;
        SizeText = entry.SizeText;
        PackedText = entry.PackedSize > 0 ? entry.PackedText : "—";
        DateText = entry.Modified.Length >= 16 ? entry.Modified[..16] : entry.Modified;
        CrcText = entry.Crc.Length > 8 ? entry.Crc[..8] : entry.Crc;
        LockGlyph = entry.Encrypted ? "\uE72E" : "";
        // 分类只算一次，图标与类型文案共用结果。
        var type = entry.IsFolder ? "文件夹" : Classify(Name);
        TypeText = type;
        IconGlyph = entry.IsFolder ? "\uE8B7" : type == "图片" ? "\uE8B3" : "\uE8A5";
        AttributesText = string.IsNullOrEmpty(entry.Attributes) ? "—" : entry.Attributes;
        MethodText = string.IsNullOrEmpty(entry.Method) ? "—" : entry.Method;
        IsReparsePoint = entry.IsReparsePoint;
    }

    private static string Classify(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (Array.IndexOf(ImageExts, ext) >= 0) return "图片";
        if (Array.IndexOf(CodeExts, ext) >= 0) return "代码";
        if (Array.IndexOf(DocExts, ext) >= 0) return "文档";
        return "其他";
    }

    public string Name { get; }
    public string? FullPath { get; }
    public string SizeText { get; }
    public string PackedText { get; }
    public string DateText { get; }
    public string CrcText { get; }
    public string LockGlyph { get; }
    public string IconGlyph { get; }
    public string TypeText { get; }
    public string AttributesText { get; }
    public string MethodText { get; }
    public bool IsReparsePoint { get; }
}
