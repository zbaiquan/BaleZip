using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace BaleZip;

/// <summary>
/// 校验和表列宽边界：路径 / CRC32 / SHA-1 / SHA-256 / MD5。
/// 拖动只调整单列，且受每列上下限与总宽上限约束，避免拖到离谱宽度。
/// </summary>
internal static class ChecksumColumnLayout
{
    // 默认宽度按实际内容排布：路径留足，CRC32 窄，SHA-1 / SHA-256 / MD5 完整显示不溢出
    internal static readonly double[] Min = { 240, 80, 220, 340, 180 };
    internal static readonly double[] Max = { 800, 150, 360, 620, 320 };
    internal static readonly double[] Default = { 460, 96, 280, 440, 230 };
    internal const double MaxTotal = 2400;

    internal static double[] Resize(double[] current, int index, double requested)
    {
        var next = (double[])current.Clone();
        var others = next.Where((_, i) => i != index).Sum();
        var upper = Math.Min(Max[index], MaxTotal - others);
        next[index] = Math.Clamp(requested, Min[index], Math.Max(Min[index], upper));
        return next;
    }

    /// <summary>纯逻辑自检：默认列宽在边界内、拖动上下限生效、总宽不越界。</summary>
    public static string SelfTest()
    {
        var ok = Default.Length == 5 && Min.Length == 5 && Max.Length == 5
            && Default.Zip(Min, (d, m) => d >= m).All(x => x)
            && Default.Zip(Max, (d, m) => d <= m).All(x => x)
            && Default.Sum() <= MaxTotal
            && Math.Abs(Resize(Default, 3, 9999)[3] - Max[3]) < 0.01
            && Math.Abs(Resize(Default, 3, 1)[3] - Min[3]) < 0.01
            && Math.Abs(Resize(Default, 2, 300)[2] - 300) < 0.01
            && Resize(Default, 0, 9999).Sum() <= MaxTotal
            && Resize(Max, 4, 9999).Sum() <= MaxTotal;
        return $"checksum column-bounds: {ok}";
    }
}

/// <summary>
/// 右键「校验和信息」的分流规则：仅选中一个压缩包时保留旧的包信息 + CRC 完整性弹窗；
/// 多选 / 普通文件 / 文件夹一律走多算法哈希表，避免误报「请选择压缩包文件」。
/// </summary>
internal static class ChecksumCommandRouter
{
    internal const string ArchiveInfo = "archive-info";
    internal const string HashTable = "hash-table";

    internal static string SelectMode(IReadOnlyList<string> paths, Func<string, bool> isArchive) =>
        paths.Count == 1 && isArchive(paths[0]) ? ArchiveInfo : HashTable;

    public static string SelfTest()
    {
        var isZip = (string p) => p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var ok = SelectMode(new[] { @"C:\a.zip" }, isZip) == ArchiveInfo
              && SelectMode(new[] { @"C:\a.xlsx" }, isZip) == HashTable
              && SelectMode(new[] { @"C:\a.zip", @"C:\b.xlsx" }, isZip) == HashTable
              && SelectMode(new[] { @"C:\a.xlsx", @"C:\b.xlsx" }, isZip) == HashTable
              && SelectMode(Array.Empty<string>(), isZip) == HashTable;
        return $"checksum shell-route: {ok}";
    }
}

/// <summary>
/// 多算法文件校验和窗口：多选/拖入文件，单遍流式计算 CRC32 / SHA-1 / SHA-256 / MD5，
/// 表格支持横向滚动与有界列宽拖动，双击哈希值即可复制，也可一键复制整表 TSV。
/// 纯本地只读，不联网、不改动源文件。
/// </summary>
public sealed partial class ChecksumWindow : Window
{
    private const int MaxFiles = 500;
    private static readonly string[] AlgorithmNames = { "CRC32", "SHA-1", "SHA-256", "MD5" };

    private double[] _widths = (double[])ChecksumColumnLayout.Default.Clone();
    private readonly List<string> _paths = new();
    private readonly Dictionary<string, TextBlock[]> _rowCells = new(StringComparer.OrdinalIgnoreCase);
    private ChecksumAlgorithms _algorithms = new();
    private CancellationTokenSource? _cts;
    private int _runId;
    private double? _dragStartX;
    private double[]? _dragStartWidths;
    private int _dragColumn = -1;

    public ChecksumWindow(IEnumerable<string>? initialPaths = null)
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ApplyColumns();
        if (initialPaths is not null)
            AddPaths(initialPaths);
    }

    private void ReadAlgorithms()
    {
        _algorithms = new ChecksumAlgorithms
        {
            Crc32 = Crc32Check.IsChecked == true,
            Sha1 = Sha1Check.IsChecked == true,
            Sha256 = Sha256Check.IsChecked == true,
            Md5 = Md5Check.IsChecked == true
        };
    }

    private void ApplyColumns()
    {
        var enabled = new[] { _algorithms.Crc32, _algorithms.Sha1, _algorithms.Sha256, _algorithms.Md5 };
        var widths = new[]
        {
            _widths[0],
            enabled[0] ? _widths[1] : 0,
            enabled[1] ? _widths[2] : 0,
            enabled[2] ? _widths[3] : 0,
            enabled[3] ? _widths[4] : 0
        };
        var heads = new[] { HeadCrc32, HeadSha1, HeadSha256, HeadMd5 };
        for (int i = 0; i < 4; i++)
        {
            heads[i].Visibility = enabled[i] ? Visibility.Visible : Visibility.Collapsed;
            foreach (var splitter in TableHeader.Children.OfType<Border>())
                if (splitter.Tag is int tag && tag == i + 1)
                    splitter.Visibility = enabled[i] ? Visibility.Visible : Visibility.Collapsed;
        }
        for (int c = 0; c < 5; c++)
        {
            var width = new GridLength(widths[c]);
            TableHeader.ColumnDefinitions[c].Width = width;
            foreach (var child in RowsPanel.Children.OfType<Grid>())
                child.ColumnDefinitions[c].Width = width;
        }
        TableContent.MinWidth = widths.Sum() + 24;
    }

    private static void SetSplitterHighlight(object sender, bool active)
    {
        if (sender is not Border outer || outer.Child is not Border line) return;
        var key = active ? "AccentFillColorDefaultBrush" : "DividerStrokeColorDefaultBrush";
        if (Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush)
            line.Background = brush;
    }

    private void OnSplitterEntered(object sender, PointerRoutedEventArgs e) =>
        SetSplitterHighlight(sender, true);

    private void OnSplitterExited(object sender, PointerRoutedEventArgs e)
    {
        if (_dragColumn < 0) SetSplitterHighlight(sender, false);
    }

    private void OnSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
        {
            _dragColumn = idx;
            // 以不随表格宽度变化的 Root 为坐标基准，避免拖动中布局变化导致坐标跳变
            _dragStartX = e.GetCurrentPoint(Root).Position.X;
            _dragStartWidths = (double[])_widths.Clone();
            fe.CapturePointer(e.Pointer);
            SetSplitterHighlight(fe, true);
            e.Handled = true;
        }
    }

    private void OnSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragColumn < 0 || _dragStartX is null || _dragStartWidths is null) return;
        var x = e.GetCurrentPoint(Root).Position.X;
        _widths = ChecksumColumnLayout.Resize(
            _dragStartWidths, _dragColumn, _dragStartWidths[_dragColumn] + (x - _dragStartX.Value));
        ApplyColumns();
        e.Handled = true;
    }

    private void OnSplitterReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragColumn >= 0 && sender is FrameworkElement fe)
        {
            try { fe.ReleasePointerCapture(e.Pointer); } catch { }
            SetSplitterHighlight(fe, false);
        }
        _dragColumn = -1;
        _dragStartX = null;
        _dragStartWidths = null;
    }

    private void OnValueDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not Border cell || cell.Tag is not string algorithm) return;
        var value = (cell.Child as TextBlock)?.Text;
        if (string.IsNullOrEmpty(value) || value == "读取失败") return;
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(value);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            StatusText.Text = $"已复制 {algorithm}：{value}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
        e.Handled = true;
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var p in paths)
        {
            if (_paths.Count >= MaxFiles) break;
            if (Directory.Exists(p))
            {
                // 右键选中文件夹时递归展开其中的文件；受 MaxFiles 约束，避免大目录卡界面
                try
                {
                    foreach (var file in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                    {
                        if (_paths.Count >= MaxFiles) break;
                        if (_paths.Any(x => string.Equals(x, file, StringComparison.OrdinalIgnoreCase))) continue;
                        _paths.Add(file);
                        added++;
                    }
                }
                catch { /* 无权限子目录跳过 */ }
                continue;
            }
            if (!File.Exists(p)) continue;
            if (_paths.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) continue;
            _paths.Add(p);
            added++;
        }
        if (added > 0) _ = RecomputeAsync();
        else StatusText.Text = _paths.Count >= MaxFiles
            ? $"最多支持 {MaxFiles} 个文件"
            : $"共 {_paths.Count} 个文件（无新增可计算文件）";
    }

    private Grid MakeRowGrid()
    {
        var grid = new Grid { Padding = new Thickness(12, 8, 12, 8) };
        for (int c = 0; c < 5; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_widths[c]) });
        return grid;
    }

    private static TextBlock MakeCell(string text = "", bool mono = false)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = 11,
            IsTextSelectionEnabled = !mono,
            // 统一裁切，避免窄列时哈希值溢出到相邻列
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        };
    }

    private void RenderPlaceholderRows()
    {
        _rowCells.Clear();
        RowsPanel.Children.Clear();
        foreach (var path in _paths)
        {
            var grid = MakeRowGrid();
            var cells = new TextBlock[5];
            for (int c = 0; c < 5; c++)
            {
                cells[c] = MakeCell(c == 0 ? path : "", c > 0);
                Grid.SetColumn(cells[c], c);
                if (c == 0)
                {
                    grid.Children.Add(cells[c]);
                }
                else
                {
                    var cell = new Border
                    {
                        Style = (Style)Root.Resources["HashCell"],
                        Child = cells[c],
                        Tag = AlgorithmNames[c - 1],
                        IsDoubleTapEnabled = true
                    };
                    ToolTipService.SetToolTip(cell, $"双击复制 {AlgorithmNames[c - 1]} 值");
                    cell.DoubleTapped += OnValueDoubleTapped;
                    Grid.SetColumn(cell, c);
                    grid.Children.Add(cell);
                }
            }
            _rowCells[path] = cells;
            RowsPanel.Children.Add(grid);
            RowsPanel.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
            });
        }
        ApplyColumns();
    }

    private async Task RecomputeAsync()
    {
        ReadAlgorithms();
        ApplyColumns();
        if (!_algorithms.AnyEnabled)
        {
            StatusText.Text = "请至少勾选一种校验算法";
            Progress.Visibility = Visibility.Collapsed;
            return;
        }
        if (_paths.Count == 0)
        {
            StatusText.Text = "拖入文件，或点「添加文件」开始";
            Progress.Visibility = Visibility.Collapsed;
            return;
        }

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var run = ++_runId;
        var alg = _algorithms;
        var snapshot = _paths.ToList();

        RenderPlaceholderRows();
        StatusText.Text = "准备计算…";
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        AddButton.IsEnabled = false;
        ClearButton.IsEnabled = false;
        CopyButton.IsEnabled = false;

        var done = 0;
        foreach (var path in snapshot)
        {
            if (token.IsCancellationRequested || run != _runId) break;
            var row = await Task.Run(() => ChecksumCalculator.ComputeFileAsync(path, alg, token), token);
            if (token.IsCancellationRequested || run != _runId) break;
            if (_rowCells.TryGetValue(path, out var cells))
            {
                cells[0].Text = string.IsNullOrEmpty(row.Error) ? path : $"{path}  ·  读取失败：{row.Error}";
                cells[1].Text = row.Crc32;
                cells[2].Text = row.Sha1;
                cells[3].Text = row.Sha256;
                cells[4].Text = row.Md5;
            }
            done++;
            Progress.Value = 100.0 * done / snapshot.Count;
            StatusText.Text = $"计算中… {done} / {snapshot.Count}";
        }
        if (run == _runId && !token.IsCancellationRequested)
        {
            Progress.Visibility = Visibility.Collapsed;
            StatusText.Text = $"已完成 {done} / {snapshot.Count} 个文件（双击哈希值可复制）";
            AddButton.IsEnabled = true;
            ClearButton.IsEnabled = true;
            CopyButton.IsEnabled = true;
        }
    }

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
                CommitButtonText = "计算校验和"
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var picked = await picker.PickMultipleFilesAsync();
            if (picked.Count > 0) AddPaths(picked.Select(f => f.Path));
        }
        catch (Exception ex)
        {
            StatusText.Text = "选择文件失败：" + ex.Message;
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _runId++;
        _paths.Clear();
        _rowCells.Clear();
        RowsPanel.Children.Clear();
        Progress.Visibility = Visibility.Collapsed;
        AddButton.IsEnabled = true;
        ClearButton.IsEnabled = true;
        CopyButton.IsEnabled = true;
        StatusText.Text = "拖入文件，或点「添加文件」开始";
    }

    private void OnRecalcClick(object sender, RoutedEventArgs e) => _ = RecomputeAsync();

    private void OnAlgorithmChanged(object sender, RoutedEventArgs e) => _ = RecomputeAsync();

    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            ReadAlgorithms();
            var headers = new List<string> { "路径" };
            var flags = new[] { _algorithms.Crc32, _algorithms.Sha1, _algorithms.Sha256, _algorithms.Md5 };
            for (int i = 0; i < 4; i++) if (flags[i]) headers.Add(AlgorithmNames[i]);

            var sb = new StringBuilder();
            sb.AppendLine(string.Join("\t", headers));
            foreach (var path in _paths)
            {
                var cols = new List<string> { path };
                if (!_rowCells.TryGetValue(path, out var cells))
                {
                    for (int i = 0; i < 4; i++) if (flags[i]) cols.Add("读取失败");
                    sb.AppendLine(string.Join("\t", cols));
                    continue;
                }
                for (int i = 0; i < 4; i++)
                    if (flags[i]) cols.Add(string.IsNullOrEmpty(cells[i + 1].Text) ? "读取失败" : cells[i + 1].Text);
                sb.AppendLine(string.Join("\t", cols));
            }
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(sb.ToString());
            Clipboard.SetContent(package);
            Clipboard.Flush();
            StatusText.Text = $"已复制 {_paths.Count} 个文件的校验结果";
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = new List<string>();
        foreach (var item in items)
        {
            if (item is StorageFile file) paths.Add(file.Path);
            else if (item is StorageFolder folder)
            {
                try
                {
                    foreach (var f in await folder.GetFilesAsync())
                        paths.Add(f.Path);
                }
                catch { /* 无权限目录跳过 */ }
            }
        }
        if (paths.Count > 0) AddPaths(paths);
    }
}
