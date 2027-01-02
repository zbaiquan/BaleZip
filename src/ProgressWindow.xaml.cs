using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BaleZip;

/// <summary>
/// 压缩 / 解压的进度弹窗：显示百分比、当前条目、已用时，并提供「取消」。
/// 取消走内核的条目边界中断，弹窗关闭等同于取消，不会留下无主的后台任务。
/// </summary>
public sealed partial class ProgressWindow : Window
{
    private readonly DispatcherQueueTimer _timer;
    private readonly DateTime _startedAt = DateTime.Now;
    private bool _allowClose;
    private bool _cancelPending;
    private int _maxPercent;

    /// <summary>用户点了取消，或直接关掉了本窗口。</summary>
    public event Action? CancelRequested;

    public ProgressWindow(string operationTitle)
    {
        InitializeComponent();
        App.ApplyTheme(Root);
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        OperationText.Text = operationTitle;
        Title = $"BaleZip · {operationTitle}";
        StageText.Text = $"正在{operationTitle}…";

        // 关掉进度窗等同取消：不允许把操作丢在后台不管。
        try { AppWindow.Closing += OnAppWindowClosing; }
        catch { /* 拿不到 AppWindow 时退化为只能点取消 */ }

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    /// <summary>报告进度；可从后台线程调用。进度条只增不减，避免倒退。</summary>
    public void Report(int percent, string currentFile)
    {
        var value = Math.Clamp(percent, 0, 100);
        if (value < _maxPercent) value = _maxPercent;
        _maxPercent = value;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                Progress.Value = value;
                PercentText.Text = $"{value}%";
                if (!string.IsNullOrEmpty(currentFile))
                {
                    FileText.Text = "当前文件：" + currentFile;
                    ToolTipService.SetToolTip(FileText, currentFile);
                }
            });
        }
        catch { /* 窗口已关闭时忽略 */ }
    }

    /// <summary>切换阶段文案（例如「正在生成列表…」）：只改文字，不动进度值。</summary>
    public void SetStage(string stage)
    {
        if (string.IsNullOrEmpty(stage)) return;
        try
        {
            DispatcherQueue.TryEnqueue(() => StageText.Text = stage);
        }
        catch { /* 窗口已关闭时忽略 */ }
    }

    /// <summary>复位进度显示（同一个窗口接着跑下一个包时用）。</summary>
    public void Reset()
    {
        _maxPercent = 0;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                Progress.Value = 0;
                PercentText.Text = "0%";
                FileText.Text = string.Empty;
                StageText.Text = "正在准备…";
            });
        }
        catch { /* 窗口已关闭时忽略 */ }
    }

    /// <summary>标记取消已请求：按钮置灰并说明正在收尾。</summary>
    public void SetCancelPending()
    {
        if (_cancelPending) return;
        _cancelPending = true;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                CancelButton.IsEnabled = false;
                CancelButton.Content = "正在取消…";
                StageText.Text = "正在取消，等待当前文件处理完…";
                HintText.Text = "取消请求已提交";
            });
        }
        catch { /* 窗口已关闭时忽略 */ }
    }

    /// <summary>操作结束：允许窗口被真正关闭（不再当作取消）。</summary>
    public void Finish()
    {
        _allowClose = true;
        try { _timer.Stop(); } catch { /* ignore */ }
    }

    private void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        var span = DateTime.Now - _startedAt;
        ElapsedText.Text = $"已用时 {span.Minutes:00}:{span.Seconds:00}";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => RequestCancel();

    private void RequestCancel()
    {
        if (_cancelPending) return;
        SetCancelPending();
        try { CancelRequested?.Invoke(); } catch { /* ignore */ }
    }

    private void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        // 拦下关闭动作，转成取消；操作真正结束后由 Finish() 放行。
        args.Cancel = true;
        RequestCancel();
    }
}
