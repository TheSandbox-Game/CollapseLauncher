using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace TheSandbox.Plugin.News;

internal enum LauncherNewsKind { News, Event, Update, Announcement }

internal sealed record NewsMedia(string Name, string Sha256, string ContentType);

internal sealed record NewsArticle(string Id, LauncherNewsKind Kind, string Title, string Summary, Uri ArticleUrl,
    DateTimeOffset PublishedAt, DateTimeOffset? DisplayUntil, bool Featured, NewsMedia? Media);

internal sealed record NewsFeedReply(string? ETag, IReadOnlyList<NewsArticle> Items);

internal sealed class LauncherNewsClient : IDisposable
{
    internal const int MaximumMediaBytes = 2 * 1024 * 1024;
    internal const string MediaRoute = "/game/v1/news/media/";
    private const int MaximumFeedBytes = 128 * 1024;
    private const string FeedRoute = "/game/v1/news";
    private const int MaximumFeedItems = 32;
    private readonly Uri _origin;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    internal LauncherNewsClient(Uri origin) : this(origin, new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None
    }, TimeSpan.FromSeconds(4)) { }

    internal LauncherNewsClient(Uri origin, HttpMessageHandler handler, TimeSpan timeout)
    {
        if (!IsHttps(origin) || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new ArgumentException("An HTTPS AuthServer origin is required.", nameof(origin));
        _origin = origin;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _timeout = timeout;
    }

    internal async Task<NewsFeedReply?> GetFeedAsync(string? previousEtag, CancellationToken token)
    {
        using var timeout = NewTimeout(token);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_origin, FeedRoute + "?limit=32"));
        if (previousEtag != null && EntityTagHeaderValue.TryParse(previousEtag, out var validator))
            request.Headers.IfNoneMatch.Add(validator);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified && request.Headers.IfNoneMatch.Count != 0) return null;
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("The public news feed returned an unexpected response.");

        byte[] bytes = await ReadBoundedAsync(response.Content, MaximumFeedBytes, timeout.Token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var schema)
            || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int version) || version != 1
            || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
            || items.GetArrayLength() > MaximumFeedItems)
            throw new InvalidDataException("The public news feed has an unsupported schema or size.");

        var parsed = new List<NewsArticle>(items.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (TryReadArticle(item) is { } article && seen.Add(article.Id)) parsed.Add(article);
        }

        string? etag = response.Headers.ETag?.ToString();
        return new NewsFeedReply(etag is { Length: <= 128 } ? etag : null, parsed.AsReadOnly());
    }

    internal async Task<byte[]> GetMediaAsync(NewsMedia media, CancellationToken token)
    {
        if (TryParseMediaPath(MediaRoute + media.Name) != media)
            throw new ArgumentException("A managed news media reference is required.", nameof(media));
        using var timeout = NewTimeout(token);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_origin, MediaRoute + media.Name));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != media.ContentType)
            throw new InvalidDataException("The public news image returned an unexpected response.");
        byte[] bytes = await ReadBoundedAsync(response.Content, MaximumMediaBytes, timeout.Token).ConfigureAwait(false);
        if (!IsExpectedMedia(bytes, media)) throw new InvalidDataException("The public news image has an invalid type or digest.");
        return bytes;
    }

    internal static bool IsExpectedMedia(ReadOnlySpan<byte> bytes, NewsMedia media) =>
        bytes.Length is > 0 and <= MaximumMediaBytes && HasMediaSignature(bytes, media.ContentType)
        && Convert.ToHexString(SHA256.HashData(bytes)) == media.Sha256;

    private static bool HasMediaSignature(ReadOnlySpan<byte> bytes, string contentType) => contentType switch
    {
        "image/png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
        "image/webp" => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
        _ => false
    };

    private NewsArticle? TryReadArticle(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        string? id = ReadValue(item, "id");
        if (!IsArticleId(id)) return null;
        string? title = ReadValue(item, "title");
        string? summary = ReadValue(item, "summary");
        if (string.IsNullOrWhiteSpace(title) || title.Length > 160 || title.Any(char.IsControl)
            || summary is not { Length: <= 800 } || summary.Any(value => char.IsControl(value) && value is not ('\r' or '\n' or '\t'))
            || !TryReadDate(item, "publishedAt", out var publishedAt)) return null;
        var kind = ReadValue(item, "type") switch
        {
            "news" => LauncherNewsKind.News,
            "event" => LauncherNewsKind.Event,
            "update" => LauncherNewsKind.Update,
            "announcement" => LauncherNewsKind.Announcement,
            _ => (LauncherNewsKind?)null
        };
        if (kind == null) return null;

        string? articleLink = ReadValue(item, "articleUrl");
        Uri article = ValidHttpsLink(articleLink) ?? new Uri(_origin, FeedRoute + "/" + id);
        bool featured = item.TryGetProperty("featured", out var featuredValue) && featuredValue.ValueKind == JsonValueKind.True;
        DateTimeOffset? displayUntil = TryReadDate(item, "displayUntil", out var date) ? date : null;
        return new NewsArticle(id!, kind.Value, title, summary, article, publishedAt, displayUntil, featured,
            TryParseMediaPath(ReadValue(item, "imageUrl")));
    }

    internal static Uri? ValidHttpsLink(string? value)
    {
        if (value is not { Length: > 0 and <= 2048 } || value.Any(character => char.IsWhiteSpace(character)
            || char.IsControl(character) || character == '\\') || !Uri.IsWellFormedUriString(value, UriKind.Absolute)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        return IsHttps(uri) ? uri : null;
    }

    private static bool IsHttps(Uri value) => value.IsAbsoluteUri && value.Scheme == Uri.UriSchemeHttps && value.Host.Length > 0
        && value.GetComponents(UriComponents.UserInfo | UriComponents.KeepDelimiter, UriFormat.UriEscaped).Length == 0;

    internal static NewsMedia? TryParseMediaPath(string? path)
    {
        if (path == null || !path.StartsWith(MediaRoute, StringComparison.Ordinal)) return null;
        string name = path[MediaRoute.Length..];
        if (name.Length is not (68 or 69) || !name[..64].All(char.IsAsciiHexDigitUpper)) return null;
        string? type = name[64..] switch { ".png" => "image/png", ".jpg" => "image/jpeg", ".webp" => "image/webp", _ => null };
        return type == null ? null : new NewsMedia(name, name[..64], type);
    }

    private static bool IsArticleId(string? value) => value is { Length: > 0 and <= 64 } and not ("." or "..")
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static string? ReadValue(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadDate(JsonElement item, string name, out DateTimeOffset result)
    {
        result = default;
        return item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.TryGetDateTimeOffset(out result);
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken token)
    {
        if (content.Headers.ContentLength > maximum || content.Headers.ContentEncoding.Count != 0)
            throw new InvalidDataException("The public news response is too large or compressed.");
        await using var source = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (true)
            {
                int count = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum + 1 - (int)output.Length)), token)
                    .ConfigureAwait(false);
                if (count == 0) break;
                if (output.Length + count > maximum) throw new InvalidDataException("The public news response is too large.");
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private CancellationTokenSource NewTimeout(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_timeout);
        return timeout;
    }

    public void Dispose() => _http.Dispose();
}
