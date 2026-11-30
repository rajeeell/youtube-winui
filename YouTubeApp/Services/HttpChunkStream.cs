using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace YouTubeApp.Services;

/// <summary>
/// Downloads one remote file in bounded chunks with read-ahead and exposes it as a seekable stream
/// for Media Foundation. YouTube's servers cut off long open-ended range requests, which is what
/// Windows' built-in HTTP source makes, so we fetch 2 MB ranges ourselves.
/// </summary>
public sealed class ChunkCache
{
    public const int ChunkSize = 2 * 1024 * 1024;
    const int MaxChunks = 12;
    const int ReadAhead = 3;

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = System.Net.DecompressionMethods.None,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return c;
    }

    readonly string _url;
    readonly Dictionary<long, Task<byte[]>> _chunks = new();
    readonly LinkedList<long> _lru = new();
    readonly object _lock = new();
    volatile bool _disposed;

    public ChunkCache(string url, ulong size)
    {
        _url = url;
        Size = size;
#if TESTHOOKS
        TestHooks.Track(this);
#endif
    }

    public ulong Size { get; }
    long ChunkCount => (long)((Size + ChunkSize - 1) / ChunkSize);

    public Task<byte[]> GetChunk(long index)
    {
        lock (_lock)
        {
            if (_chunks.TryGetValue(index, out var t) && !t.IsFaulted && !t.IsCanceled)
            {
                _lru.Remove(index);
                _lru.AddFirst(index);
                return t;
            }
            t = FetchAsync(index);
            _chunks[index] = t;
            _lru.Remove(index);
            _lru.AddFirst(index);
            while (_lru.Count > MaxChunks)
            {
                var victim = _lru.Last!.Value;
                _lru.RemoveLast();
                _chunks.Remove(victim);
            }
            return t;
        }
    }

    public void Prefetch(long index)
    {
        for (var i = 1; i <= ReadAhead; i++)
            if (index + i < ChunkCount) _ = GetChunk(index + i);
    }

    async Task<byte[]> FetchAsync(long index)
    {
        var start = index * ChunkSize;
        var end = Math.Min(start + ChunkSize, (long)Size) - 1;
        Exception? last = null;
        for (var attempt = 0; attempt < 4 && !_disposed; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _url);
                req.Headers.Range = new RangeHeaderValue(start, end);
                using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);                
                if (res.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
                {
                    last = new HttpRequestException($"The stream's link was refused ({(int)res.StatusCode})");
                    break;   // asking again won't help
                }
                res.EnsureSuccessStatusCode();
                var bytes = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length == end - start + 1) return bytes;
                if (res.StatusCode == System.Net.HttpStatusCode.OK && bytes.Length > end)
                    return bytes.AsSpan((int)start, (int)(end - start + 1)).ToArray();
                last = new IOException($"Short read: {bytes.Length} of {end - start + 1} bytes");
            }
            catch (Exception ex) { last = ex; }
            await Task.Delay(400 * (attempt + 1)).ConfigureAwait(false);
        }
        if (_disposed) throw new OperationCanceledException();
        Settings.Log($"Chunk {index} failed: {last?.Message}");
        throw last ?? new IOException("Download failed");
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_lock) { _chunks.Clear(); _lru.Clear(); }
    }
}

public sealed partial class HttpChunkStream : IRandomAccessStream
{
    readonly ChunkCache _cache;
    ulong _position;

    public HttpChunkStream(string url, ulong size) : this(new ChunkCache(url, size), 0) { }

    HttpChunkStream(ChunkCache cache, ulong position)
    {
        _cache = cache;
        _position = position;
    }

    public ChunkCache Cache => _cache;

    public bool CanRead => true;
    public bool CanWrite => false;
    public ulong Position => _position;
    public ulong Size
    {
        get => _cache.Size;
        set => throw new NotSupportedException();
    }

    public IRandomAccessStream CloneStream() => new HttpChunkStream(_cache, 0);
    public IInputStream GetInputStreamAt(ulong position) => new HttpChunkStream(_cache, position);
    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
    public void Seek(ulong position) => _position = position;

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options) =>
        AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
        {
            var pos = (long)_position;
            var size = (long)_cache.Size;
            if (pos >= size || count == 0) return Array.Empty<byte>().AsBuffer();

            var toRead = (int)Math.Min(count, size - pos);
            // Move on now, not when the data arrives: the player may seek while this is still downloading, and
            // finishing late must not drag the position back (it would then be fed bytes from the wrong place).
            _position = (ulong)(pos + toRead);
            var dest = new byte[toRead];
            var filled = 0;
            long index = 0;
            while (filled < toRead)
            {
                ct.ThrowIfCancellationRequested();
                var at = pos + filled;
                index = at / ChunkCache.ChunkSize;
                var chunk = await _cache.GetChunk(index).ConfigureAwait(false);
                var offset = (int)(at - index * ChunkCache.ChunkSize);
                var n = Math.Min(chunk.Length - offset, toRead - filled);
                if (n <= 0) break;
                Array.Copy(chunk, offset, dest, filled, n);
                filled += n;
            }
            _cache.Prefetch(index);
            return dest.AsBuffer(0, filled);
        });

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => AsyncInfo.Run(_ => Task.FromResult(true));

    public void Dispose() { }
}
