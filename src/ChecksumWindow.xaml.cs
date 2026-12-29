using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BaleZip;

/// <summary>
/// 多算法文件校验和窗口：多选/拖入文件，单遍流式计算 CRC32 / SHA-1 / SHA-256 / MD5，
/// 结果表格可一键复制。纯本地只读，不联网、不改动源文件。
/// </summary>
public sealed partial class ChecksumWindow : Window
{
    private const int MaxFiles = 500;
    private static readonly double[] ColumnWidths = { 0, 112, 184, 248, 148 };

    private readonly List<string> _paths = new();
    private readonly Dictionary<string, TextBlock[]> _rowCells = new(StringComparer.OrdinalIgnoreCase);
    private ChecksumAlgorithms _algorithms = new();
    private CancellationTokenSource? _cts;
    private int _runId;

    public ChecksumWindow(string? initialPath = null)
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ApplyColumns();
        if (!string.IsNullOrEmpty(initialPath) && File.Exists(initialPath))
            AddPaths(new[] { initialPath });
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
        var widths = new[]
        {
            ColumnWidths[1], ColumnWidths[2], ColumnWidths[3], ColumnWidths[4]
        };
        var enabled = new[] { _algorithms.Crc32, _algorithms.Sha1, _algorithms.Sha256, _algorithms.Md5 };
        var cols = TableHeader.ColumnDefinitions;
        var heads = new[] { HeadCrc32, HeadSha1, HeadSha256, HeadMd5 };
        for (int i = 0; i < 4; i++)
        {
            var width = new GridLength(enabled[i] ? widths[i] : 0);
            cols[i + 1].Width = width;
            heads[i].Visibility = enabled[i] ? Visibility.Visible : Visibility.Collapsed;
            foreach (var child in RowsPanel.Children.OfType<Grid>())
                child.ColumnDefinitions[i + 1].Width = width;
        }
    }

    private void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var p in paths)
        {
            if (_paths.Count >= MaxFiles) break;
            if (!File.Exists(p)) continue;
            if (_paths.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) continue;
            _paths.Add(p);
            added++;
        }
        if (added > 0) _ = RecomputeAsync();
        else StatusText.Text = $"共 {_paths.Count} 个文件（无新增可计算文件）";
    }

    private static Grid MakeRowGrid()
    {
        var grid = new Grid { Padding = new Thickness(12, 8, 12, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(248) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        return grid;
    }

    private static TextBlock MakeCell(string text = "", bool mono = false)
    {
        var cell = new TextBlock
        {
            Text = text,
            FontSize = 11,
            IsTextSelectionEnabled = true,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        };
        if (mono) cell.FontFamily = new FontFamily("Consolas");
        return cell;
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
                grid.Children.Add(cells[c]);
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
            StatusText.Text = $"已完成 {done} / {snapshot.Count} 个文件";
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
            var names = new[] { "CRC32", "SHA-1", "SHA-256", "MD5" };
            for (int i = 0; i < 4; i++) if (flags[i]) headers.Add(names[i]);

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
                    if (flags[i]) cols.Add(cells[i + 1].Text);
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
