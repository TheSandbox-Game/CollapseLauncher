using System.Security;
using System.Text.Json;

namespace TheSandbox.Plugin.News;

internal sealed record DisplayedNews(NewsArticle Article, Uri? LocalImage);

internal sealed class LauncherNewsFeed(LauncherNewsClient client, LauncherNewsMediaCache mediaCache, TimeProvider time)
    : IDisposable
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(1);
    private const int MaximumImages = 4;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private NewsFeedReply? _cached;
    private DisplayedNews[] _displayed = [];
    private DateTimeOffset _lastConfirmed;
    private int _disposed;

    internal IReadOnlyList<DisplayedNews> Current
    {
        get
        {
            var now = time.GetUtcNow();
            return Volatile.Read(ref _displayed).Where(entry => entry.Article.DisplayUntil is not { } end || end > now).ToArray();
        }
    }

    internal async Task RefreshAsync(CancellationToken token)
    {
        await _refresh.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                var response = await client.GetFeedAsync(_cached?.ETag, token).ConfigureAwait(false);
                if (response != null) _cached = response;
                _lastConfirmed = time.GetUtcNow();
            }
            catch (Exception error) when (IsPublicNewsFailure(error, token))
            {
                if (time.GetUtcNow() - _lastConfirmed > CacheLifetime)
                {
                    _cached = null;
                    Volatile.Write(ref _displayed, []);
                }
                return;
            }

            var now = time.GetUtcNow();
            var visible = (_cached?.Items ?? []).Where(item => item.DisplayUntil is not { } end || end > now).ToArray();
            var media = visible.OrderByDescending(item => item.Featured).Select(item => item.Media).OfType<NewsMedia>()
                .DistinctBy(image => image.Name).Take(MaximumImages).ToArray();
            var downloaded = await Task.WhenAll(media.Select(image => LoadMediaAsync(image, token))).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0) return;

            var local = downloaded.OfType<LocalMedia>().ToDictionary(image => image.Name, image => image.Uri, StringComparer.Ordinal);
            var display = visible.Select(item => new DisplayedNews(item,
                item.Media != null ? local.GetValueOrDefault(item.Media.Name) : null)).ToArray();
            var previous = Interlocked.Exchange(ref _displayed, display);
            var retained = local.Keys.Concat(previous.Where(item => item.LocalImage != null)
                .Select(item => item.Article.Media!.Name)).Distinct(StringComparer.Ordinal).ToArray();
            try { mediaCache.Trim(retained); }
            catch (Exception error) when (IsPublicNewsFailure(error, token)) { }
        }
        finally { _refresh.Release(); }
    }

    private async Task<LocalMedia?> LoadMediaAsync(NewsMedia media, CancellationToken token)
    {
        try
        {
            Uri? uri = await mediaCache.GetOrDownloadAsync(client, media, token).ConfigureAwait(false);
            return uri == null ? null : new LocalMedia(media.Name, uri);
        }
        catch (Exception error) when (IsPublicNewsFailure(error, token)) { return null; }
    }

    internal static bool IsPublicNewsFailure(Exception error, CancellationToken token) => !token.IsCancellationRequested
        && error is HttpRequestException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException or SecurityException
            or ArgumentException or ObjectDisposedException or OperationCanceledException or NotSupportedException;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        client.Dispose();
    }

    private sealed record LocalMedia(string Name, Uri Uri);
}
