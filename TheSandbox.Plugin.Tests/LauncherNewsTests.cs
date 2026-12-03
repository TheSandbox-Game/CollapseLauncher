using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using TheSandbox.Plugin.News;
using Xunit;

namespace TheSandbox.Plugin.Tests;

public sealed class LauncherNewsTests : IDisposable
{
    private static readonly Uri Origin = new("https://news-fixture.invalid:8443/");
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Cover = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jYqsAAAAASUVORK5CYII=");
    private static readonly string MediaPath = LauncherNewsClient.MediaRoute + Convert.ToHexString(SHA256.HashData(Cover)) + ".png";
    private readonly string fixtures = Path.Combine(AppContext.BaseDirectory, "NewsVerificationData", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MapsPublicArticleKindsWithoutSendingCredentialsOrUsingExternalCoverUrls()
    {
        using var client = Client((request, _) =>
        {
            AssertRequest(request, "/game/v1/news?limit=32");
            return Task.FromResult(Feed(Item("general", "news", article: "https://example.invalid/article"),
                Item("event", "event", cover: "https://other.invalid/tracking.png"), Item("update", "update"),
                Item("announcement", "announcement", article: "file:///C:/test.exe"), Item("..", "news"),
                Item("update", "update"), Item("unknown", "unknown")));
        });

        var result = Assert.IsType<NewsFeedReply>(await client.GetFeedAsync(null, default));
        Assert.Equal([LauncherNewsKind.News, LauncherNewsKind.Event, LauncherNewsKind.Update, LauncherNewsKind.Announcement],
            result.Items.Select(item => item.Kind));
        Assert.Equal("https://example.invalid/article", result.Items[0].ArticleUrl.AbsoluteUri);
        Assert.Null(result.Items[1].Media);
        Assert.Equal(new Uri(Origin, "/game/v1/news/announcement"), result.Items[3].ArticleUrl);
    }

    [Fact]
    public async Task ConditionalRefreshReusesCheckedLocalMediaAndRetainsLastGoodFeedOnOutage()
    {
        int listRequests = 0;
        int coverRequests = 0;
        var clock = new TestClock();
        using var client = Client((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath == MediaPath)
            {
                AssertRequest(request, MediaPath);
                coverRequests++;
                return Task.FromResult(Media(Cover));
            }
            AssertRequest(request, "/game/v1/news?limit=32");
            listRequests++;
            if (listRequests == 1)
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                return Task.FromResult(Feed(Item("first", "announcement", cover: MediaPath, displayUntil: Now.AddHours(1))));
            }
            Assert.Equal("\"news-1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return Task.FromResult(new HttpResponseMessage(listRequests == 2 ? HttpStatusCode.NotModified : HttpStatusCode.ServiceUnavailable));
        });
        using var feed = new LauncherNewsFeed(client, new LauncherNewsMediaCache(fixtures), clock);

        Assert.Empty(feed.Current);
        await feed.RefreshAsync(default);
        var first = Assert.Single(feed.Current);
        Uri local = Assert.IsType<Uri>(first.LocalImage);
        Assert.True(local.IsFile);
        Assert.Equal(Path.GetFullPath(fixtures), Path.GetDirectoryName(local.LocalPath));
        Assert.Equal(Cover, File.ReadAllBytes(local.LocalPath));
        await feed.RefreshAsync(default);
        Assert.Equal(local, Assert.Single(feed.Current).LocalImage);
        Assert.Equal(1, coverRequests);

        await feed.RefreshAsync(default);
        Assert.Single(feed.Current);
        clock.Now += TimeSpan.FromHours(2);
        Assert.Empty(feed.Current);
        clock.Now += TimeSpan.FromDays(2);
        await feed.RefreshAsync(default);
        Assert.Empty(feed.Current);
    }

    [Theory]
    [InlineData("wrong-digest")]
    [InlineData("wrong-type")]
    [InlineData("oversized")]
    [InlineData("redirect")]
    public async Task KeepsTextWhenImageIsRejectedWithoutWritingUnverifiedBytes(string failure)
    {
        int calls = 0;
        using var client = Client((request, _) =>
        {
            calls++;
            if (request.RequestUri?.AbsolutePath != MediaPath) return Task.FromResult(Feed(Item("test", "update", cover: MediaPath)));
            return Task.FromResult(failure switch
            {
                "wrong-digest" => Media([.. Cover, 1]),
                "wrong-type" => Media(Cover, "image/jpeg"),
                "oversized" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekable(new byte[LauncherNewsClient.MaximumMediaBytes + 1]))
                    { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } },
                _ => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://other.invalid/path") } }
            });
        });
        using var feed = new LauncherNewsFeed(client, new LauncherNewsMediaCache(fixtures), new TestClock());

        await feed.RefreshAsync(default);
        Assert.Null(Assert.Single(feed.Current).LocalImage);
        Assert.Equal(2, calls);
        Assert.False(Directory.Exists(fixtures));
    }

    [Fact]
    public async Task InvalidFeedAndCallerCancellationDoNotExposePartialContent()
    {
        using var unavailable = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
        {
            schemaVersion = 2, items = new[] { Item("bad", "announcement") }
        }) }));
        using var empty = new LauncherNewsFeed(unavailable, new LauncherNewsMediaCache(fixtures), new TestClock());
        await empty.RefreshAsync(default);
        Assert.Empty(empty.Current);

        using var cancellable = Client(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        using var cancelled = new LauncherNewsFeed(cancellable, new LauncherNewsMediaCache(fixtures), new TestClock());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.RefreshAsync(cancellation.Token));
        Assert.Empty(cancelled.Current);
    }

    [Fact]
    public void ReadsExistingAuthConfigurationAndRejectsAnUnsafeOrigin()
    {
        Directory.CreateDirectory(fixtures);
        string configuration = Path.Combine(fixtures, "auth.json");
        File.WriteAllText(configuration, """{"serverUrl":"https://news-fixture.invalid:8443/","protocol":"game-api-v1"}""");
        Assert.Equal(Origin, LauncherNewsOrigin.Read(fixtures));
        File.WriteAllText(configuration, """{"serverUrl":"http://news-fixture.invalid/","protocol":"game-api-v1"}""");
        Assert.Throws<InvalidDataException>(() => LauncherNewsOrigin.Read(fixtures));
    }

    public void Dispose()
    {
        if (Directory.Exists(fixtures)) Directory.Delete(fixtures, recursive: true);
    }

    private static LauncherNewsClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(Origin, new TestTransport(send), TimeSpan.FromSeconds(4));

    private static void AssertRequest(HttpRequestMessage request, string path)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri(Origin, path), request.RequestUri);
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains("Cookie"));
    }

    private static object Item(string id, string type, string? article = null, string? cover = null, DateTimeOffset? displayUntil = null) =>
        new { id, type, title = "Fixture news", summary = "Offline fixture", publishedAt = Now, articleUrl = article,
            imageUrl = cover, featured = true, displayUntil };

    private static HttpResponseMessage Feed(params object[] entries) => new(HttpStatusCode.OK)
    {
        Headers = { ETag = new EntityTagHeaderValue("\"news-1\"") },
        Content = JsonContent.Create(new { schemaVersion = 1, revision = 1, items = entries })
    };

    private static HttpResponseMessage Media(byte[] bytes, string contentType = "image/png") => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } }
    };

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = LauncherNewsTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class NonSeekable(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
