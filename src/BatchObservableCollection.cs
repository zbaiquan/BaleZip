using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace BaleZip;

/// <summary>
/// 支持一次性批量替换的 ObservableCollection：把 N 次 CollectionChanged
/// 压成一次 Reset。超大包（数万条目）逐条 Add 会让 UI 线程处理数万次通知，
/// 这是「打开大包像卡死」的主要来源之一。
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    private static readonly PropertyChangedEventArgs CountArgs = new("Count");
    private static readonly PropertyChangedEventArgs IndexerArgs = new("Item[]");

    /// <summary>清空并装入全部条目，只发一次 Reset 通知。</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        NotifyReset();
    }

    /// <summary>追加一批条目，只发一次 Reset 通知。</summary>
    public void AddRange(IEnumerable<T> items)
    {
        foreach (var item in items) Items.Add(item);
        NotifyReset();
    }

    private void NotifyReset()
    {
        OnPropertyChanged(CountArgs);
        OnPropertyChanged(IndexerArgs);
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>自检：5 万条批量替换应只产生 1 次集合变更通知。</summary>
    public static string SelfTest()
    {
        var c = new BatchObservableCollection<int>();
        var events = 0;
        c.CollectionChanged += (_, _) => events++;
        c.ReplaceAll(Enumerable.Range(0, 50000));
        return $"batch-collection: count={c.Count} events={events}";
    }
}
