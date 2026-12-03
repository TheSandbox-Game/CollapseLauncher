using System.Globalization;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;

namespace TheSandbox.Plugin.News;

internal static class LauncherNewsInterop
{
    private delegate void WriteEntry<TEntry>(ref TEntry target, DisplayedNews item);

    internal static void GetNews(IReadOnlyList<DisplayedNews> articles, out nint handle, out int count, out bool disposable,
        out bool allocated) => Export<LauncherNewsEntry>(articles, static (ref LauncherNewsEntry entry, DisplayedNews item) =>
    {
        var article = item.Article;
        entry.Write(article.Title, article.Summary, article.ArticleUrl.AbsoluteUri,
            article.PublishedAt.ToString("dd/MM", CultureInfo.InvariantCulture), article.Kind switch
            {
                LauncherNewsKind.Event => LauncherNewsEntryType.Event,
                LauncherNewsKind.Announcement => LauncherNewsEntryType.Notice,
                _ => LauncherNewsEntryType.Info
            });
    }, out handle, out count, out disposable, out allocated);

    internal static void GetCarousel(IReadOnlyList<DisplayedNews> articles, out nint handle, out int count, out bool disposable,
        out bool allocated) => Export<LauncherCarouselEntry>(articles.Where(item => item.LocalImage != null).ToArray(),
        static (ref LauncherCarouselEntry entry, DisplayedNews item) => entry.Write(item.Article.Title,
            item.LocalImage!.AbsoluteUri, item.Article.ArticleUrl.AbsoluteUri), out handle, out count, out disposable, out allocated);

    internal static DisplayedNews? GetBackground(IReadOnlyList<DisplayedNews> articles) =>
        articles.FirstOrDefault(item => item.Article.Featured && item.LocalImage != null);

    internal static void GetBackground(IReadOnlyList<DisplayedNews> articles, out nint handle, out int count, out bool disposable,
        out bool allocated) => Export<LauncherPathEntry>(GetBackground(articles) is { } item ? [item] : [],
        static (ref LauncherPathEntry entry, DisplayedNews article) => entry.Write(article.LocalImage!.AbsoluteUri, []),
        out handle, out count, out disposable, out allocated);

    private static void Export<TEntry>(IReadOnlyList<DisplayedNews> source, WriteEntry<TEntry> write,
        out nint handle, out int count, out bool disposable, out bool allocated) where TEntry : unmanaged, IDisposable
    {
        count = source.Count;
        if (count == 0)
        {
            handle = 0;
            disposable = allocated = false;
            return;
        }

        var memory = PluginDisposableMemory<TEntry>.Alloc(count);
        try
        {
            for (int index = 0; index < count; index++) write(ref memory[index], source[index]);
        }
        catch
        {
            for (int index = 0; index < count; index++) memory[index].Dispose();
            memory.Dispose();
            throw;
        }

        handle = memory.AsSafePointer();
        disposable = allocated = true;
    }
}
