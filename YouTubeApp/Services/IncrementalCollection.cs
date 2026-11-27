using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Data;
using Windows.Foundation;

namespace YouTubeApp.Services;

public delegate Task<(IReadOnlyList<object> Items, bool HasMore)> PageFetcher(CancellationToken ct);

/// <summary>Collection that GridView/ListView fill page by page as you scroll (infinite scroll).</summary>
public sealed partial class IncrementalCollection : ObservableCollection<object>, ISupportIncrementalLoading
{
    readonly PageFetcher _fetch;
    readonly CancellationToken _ct;

    public IncrementalCollection(PageFetcher fetch, CancellationToken ct)
    {
        _fetch = fetch;
        _ct = ct;
    }

    public bool HasMoreItems { get; private set; } = true;
    public bool IsLoading { get; private set; }
    public event EventHandler? LoadingChanged;
    public event EventHandler<Exception>? Failed;

    /// <summary>Builds a collection that pages through an in-memory list.</summary>
    public static IncrementalCollection FromList(IReadOnlyList<object> all, int pageSize, CancellationToken ct)
    {
        var index = 0;
        return new IncrementalCollection(_ =>
        {
            var page = all.Skip(index).Take(pageSize).ToList();
            index += page.Count;
            return Task.FromResult<(IReadOnlyList<object>, bool)>((page, index < all.Count));
        }, ct);
    }

    /// <summary>Builds a collection that pulls from an async stream.</summary>
    public static IncrementalCollection FromAsyncEnumerable<T>(IAsyncEnumerable<T> source, Func<T, object?> map, int pageSize,
        CancellationToken ct, Func<List<object>, CancellationToken, Task>? enrich = null)
    {
        IAsyncEnumerator<T>? e = null;
        return new IncrementalCollection(async token =>
        {
            e ??= source.GetAsyncEnumerator(token);
            var list = new List<object>();
            var more = true;
            while (list.Count < pageSize)
            {
                if (!await e.MoveNextAsync()) { more = false; break; }
                if (map(e.Current) is { } item) list.Add(item);
            }
            if (enrich != null && list.Count > 0) await enrich(list, token);
            return (list, more);
        }, ct);
    }

    public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count) => AsyncInfo.Run(async _ =>
    {
        if (IsLoading || !HasMoreItems) return new LoadMoreItemsResult { Count = 0 };
        SetLoading(true);
        try
        {
            var (items, more) = await _fetch(_ct);
            if (_ct.IsCancellationRequested) { HasMoreItems = false; return new LoadMoreItemsResult { Count = 0 }; }
            foreach (var i in items) Add(i);
            HasMoreItems = more && items.Count > 0;
            return new LoadMoreItemsResult { Count = (uint)items.Count };
        }
        catch (Exception ex)
        {
            HasMoreItems = false;
            if (ex is not OperationCanceledException) Failed?.Invoke(this, ex);
            return new LoadMoreItemsResult { Count = 0 };
        }
        finally { SetLoading(false); }
    });

    void SetLoading(bool v)
    {
        IsLoading = v;
        LoadingChanged?.Invoke(this, EventArgs.Empty);
    }
}
