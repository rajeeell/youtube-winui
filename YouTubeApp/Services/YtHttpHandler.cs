using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace YouTubeApp.Services;

/// <summary>
/// HTTP for YoutubeExplode. Two jobs:
/// 1. YoutubeExplode asks YouTube's servers about every single stream, one after another, before returning
///    the list. Dubbed videos have 100+ streams and YouTube slows those requests down, so that took up to a
///    minute. The size it wants is already in each stream's URL (clen), so answer from that. A stream that
///    turns out not to work is skipped when the player tries to open it.
/// 2. YouTube sometimes leaves a request hanging: give up on it after a few seconds and ask once more.
/// </summary>
public sealed partial class YtHttpHandler() : DelegatingHandler(new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    ConnectTimeout = TimeSpan.FromSeconds(6),
    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
})
{
    // it normally answers within half a second
    static TimeSpan AttemptTimeout(int attempt) => TimeSpan.FromSeconds(attempt == 1 ? 6 : 12);

    [GeneratedRegex(@"[?&]clen=(\d+)")]
    private static partial Regex ContentLength();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is { } uri && uri.AbsolutePath == "/videoplayback"
            && uri.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase)
            && ContentLength().Match(uri.Query) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var size) && size > 0)
        {
            var known = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent([]) };
            known.Content.Headers.ContentLength = size;
            return known;
        }

        if (request.Content != null) await request.Content.LoadIntoBufferAsync(ct).ConfigureAwait(false);   // so it can be sent again
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AttemptTimeout(attempt));
            try
            {
                var res = await base.SendAsync(attempt == 1 ? request : await CloneAsync(request, ct).ConfigureAwait(false), timeout.Token).ConfigureAwait(false);
                // the body counts towards the time limit too
                await res.Content.LoadIntoBufferAsync(timeout.Token).ConfigureAwait(false);
                return res;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or HttpRequestException or IOException)
            {
                if (ct.IsCancellationRequested) throw;
                if (attempt >= 2) throw new HttpRequestException("YouTube didn't respond. Check your connection and try again.", ex);
            }
        }
    }

    static async Task<HttpRequestMessage> CloneAsync(HttpRequestMessage r, CancellationToken ct)
    {
        var copy = new HttpRequestMessage(r.Method, r.RequestUri) { Version = r.Version, VersionPolicy = r.VersionPolicy };
        foreach (var h in r.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
        if (r.Content != null)
        {
            copy.Content = new ByteArrayContent(await r.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            foreach (var h in r.Content.Headers) copy.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
        }
        return copy;
    }
}
