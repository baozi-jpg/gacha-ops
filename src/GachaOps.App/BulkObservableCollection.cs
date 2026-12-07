using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace GachaOps.App;

internal sealed class BulkObservableCollection<T>(Action? onClearing = null) : ObservableCollection<T>
{
    private static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChanged = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs CollectionReset = new(NotifyCollectionChangedAction.Reset);

    public void ReplaceAll(IReadOnlyList<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        NotifyReset();
    }

    public void AppendCapped(IReadOnlyList<T> items, int maxCount)
    {
        if (items.Count == 0) return;
        if (items.Count == 1 && Count < maxCount)
        {
            Add(items[0]);
            return;
        }

        CheckReentrancy();
        var removeCount = Math.Clamp(Count + items.Count - maxCount, 0, Count);
        for (var index = 0; index < removeCount; index++) Items.RemoveAt(0);
        for (var index = Math.Max(0, items.Count - maxCount); index < items.Count; index++)
            Items.Add(items[index]);
        NotifyReset();
    }

    protected override void ClearItems()
    {
        CheckReentrancy();
        onClearing?.Invoke();
        base.ClearItems();
    }

    private void NotifyReset()
    {
        OnPropertyChanged(CountChanged);
        OnPropertyChanged(IndexerChanged);
        OnCollectionChanged(CollectionReset);
    }
}
