using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Shared.Region;
using TheSandbox.Plugin.Authentication;

namespace CollapseLauncher.Helper;

#nullable enable

/// <summary>One optional account per launcher process, independent of game installation and downloads.</summary>
internal static class TheSandboxLauncherAccount
{
    internal static readonly Uri OfficialOrigin = new("https://auth.game.spark108.ru/");
    private const int ConfigByteLimit = 4096;
    private static readonly CancellationTokenSource ShutdownToken = new();
    private static readonly Lazy<Task<Uri>> AuthOrigin = new(() => Task.Run(ReadConfiguredOrigin));
    private static readonly Lazy<Task<AccountLifetime?>> Initialization = new(() => Task.Run(Open));

    internal static void WarmUp() => _ = Initialization.Value;

    internal static async Task<LauncherAuthSession?> GetSessionAsync(CancellationToken token) =>
        (await Initialization.Value.WaitAsync(token).ConfigureAwait(false))?.Session;

    // The game can launch as soon as the local origin is known, without waiting for account restoration.
    internal static Task<Uri> GetLaunchOriginAsync(CancellationToken token) => AuthOrigin.Value.WaitAsync(token);

    internal static CancellationToken LaunchLifetime => ShutdownToken.Token;

    internal static LauncherAuthSession? ReadySession =>
        !ShutdownToken.IsCancellationRequested && Initialization.IsValueCreated && Initialization.Value.IsCompletedSuccessfully
            ? Initialization.Value.Result?.Session
            : null;

    internal static Task Restoration =>
        Initialization.IsValueCreated && Initialization.Value.IsCompletedSuccessfully
            ? Initialization.Value.Result?.Restoration ?? Task.CompletedTask
            : Task.CompletedTask;

    internal static void ShutDown()
    {
        if (!Initialization.IsValueCreated)
            return;

        ShutdownToken.Cancel();
        _ = CloseAsync(Initialization.Value);
    }

    private static async Task<AccountLifetime?> Open()
    {
        LauncherAuthClient? client = null;
        DpapiRefreshTokenStore? store = null;
        try
        {
            if (ShutdownToken.IsCancellationRequested)
                return null;

            Uri origin = await AuthOrigin.Value.ConfigureAwait(false);
            client = new LauncherAuthClient(origin);
            try
            {
                store = DpapiRefreshTokenStore.TryOpen(LauncherConfig.AppDataFolder, origin);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or SecurityException or CryptographicException)
            {
                // In-memory sign-in stays available if the optional remembered-account store cannot be opened.
            }

            var account = new AccountLifetime(client, store);
            if (ShutdownToken.IsCancellationRequested)
            {
                account.Dispose();
                return null;
            }

            account.Restoration = RestoreAsync(account.Session);
            return account;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
            UnauthorizedAccessException or ArgumentException or SecurityException or HttpRequestException)
        {
            store?.Dispose();
            client?.Dispose();
            return null;
        }
    }

    private static Uri ReadConfiguredOrigin()
    {
        try { return ReadOrigin(LauncherConfig.AppExecutableDir); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
            UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            throw new InvalidDataException("Could not read the launcher AuthServer configuration.", ex);
        }
    }

    internal static Uri ReadOrigin(string applicationDirectory)
    {
        string path = Path.Combine(applicationDirectory, "auth.json");
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw InvalidConfiguration();

            using var stream = File.OpenRead(path);
            var bytes = new byte[ConfigByteLimit + 1];
            int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length is 0 or > ConfigByteLimit)
                throw InvalidConfiguration();

            using var document = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw InvalidConfiguration();

            string? serverUrl = null;
            string? protocol = null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "serverUrl" when serverUrl is null && property.Value.ValueKind == JsonValueKind.String:
                        serverUrl = property.Value.GetString();
                        break;
                    case "protocol" when protocol is null && property.Value.ValueKind == JsonValueKind.String:
                        protocol = property.Value.GetString();
                        break;
                    case "serverUrl" or "protocol":
                        throw InvalidConfiguration();
                }
            }

            if (protocol != "game-api-v1" || !Uri.TryCreate(serverUrl, UriKind.Absolute, out Uri? address))
                throw InvalidConfiguration();

            return AuthWire.NormalizeOrigin(address);
        }
        catch (FileNotFoundException)
        {
            return OfficialOrigin;
        }
    }

    private static InvalidDataException InvalidConfiguration() => new("Invalid launcher authentication configuration.");

    private static async Task CloseAsync(Task<AccountLifetime?> opening)
    {
        var account = await opening.ConfigureAwait(false);
        account?.Dispose();
    }

    private static async Task RestoreAsync(LauncherAuthSession session)
    {
        try
        {
            await session.RestoreRememberedAsync(ShutdownToken.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LauncherAuthException or OperationCanceledException or ObjectDisposedException)
        {
            // The account remains optional. Login and public Distribution can still be used separately.
        }
    }

    private sealed class AccountLifetime(LauncherAuthClient client, DpapiRefreshTokenStore? store) : IDisposable
    {
        internal LauncherAuthSession Session { get; } = new(client, store);
        internal Task Restoration { get; set; } = Task.CompletedTask;

        public void Dispose()
        {
            client.Dispose();
            store?.Dispose();
        }
    }
}
