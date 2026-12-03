using System.Text.Json;

namespace TheSandbox.Plugin.News;

internal static class LauncherNewsOrigin
{
    private static readonly Uri OfficialOrigin = new("https://auth.game.spark108.ru/");
    private const int MaximumConfigBytes = 4096;

    internal static Uri Read(string applicationDirectory)
    {
        string path = Path.Combine(applicationDirectory, "auth.json");
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw InvalidConfiguration();
            using var stream = File.OpenRead(path);
            byte[] bytes = new byte[MaximumConfigBytes + 1];
            int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length is 0 or > MaximumConfigBytes) throw InvalidConfiguration();
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 8 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw InvalidConfiguration();

            string? server = null;
            string? protocol = null;
            foreach (var property in json.RootElement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "serverUrl" when server is null && property.Value.ValueKind == JsonValueKind.String:
                        server = property.Value.GetString();
                        break;
                    case "protocol" when protocol is null && property.Value.ValueKind == JsonValueKind.String:
                        protocol = property.Value.GetString();
                        break;
                    case "serverUrl" or "protocol":
                        throw InvalidConfiguration();
                }
            }

            if (protocol != "game-api-v1" || LauncherNewsClient.ValidHttpsLink(server) is not { } origin
                || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
                throw InvalidConfiguration();
            return origin;
        }
        catch (FileNotFoundException) { return OfficialOrigin; }
    }

    private static InvalidDataException InvalidConfiguration() => new("Invalid public news origin.");
}
