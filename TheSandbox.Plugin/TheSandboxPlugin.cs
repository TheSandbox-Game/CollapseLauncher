using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
using Hi3Helper.Plugin.Core.Update;
using TheSandbox.Plugin.Installation;

namespace TheSandbox.Plugin;

internal sealed class PluginExports : SharedStaticV1Ext<PluginExports>
{
    static PluginExports() => Load<TheSandboxPlugin>();

    public PluginExports() { }

    [UnmanagedCallersOnly(EntryPoint = "TryGetApiExport", CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe int TryGetApiExport(char* name, void** export)
    {
        if (name == null || export == null)
            return unchecked((int)0x80004003); // E_POINTER

        *export = null;
        return TryGetApiExportPointer(name, export);
    }
}

[GeneratedComClass]
internal sealed partial class TheSandboxPlugin : PluginBase
{
    private readonly TheSandboxPresetConfig _preset = new();

    public TheSandboxPlugin() { }

    public override void GetPluginName(out string? result) => result = "TheSandbox";
    public override void GetPluginDescription(out string? result) => result = "TheSandbox game integration";
    public override void GetPluginAuthor(out string? result) => result = "TheSandbox Game";
    public override unsafe void GetPluginCreationDate(out DateTime* result) => result = null;
    public override void GetPluginAppIconUrl(out string result) => result = string.Empty;
    public override void GetNotificationPosterUrl(out string result) => result = string.Empty;
    public override void GetPluginSelfUpdater(out IPluginSelfUpdate? selfUpdate) => selfUpdate = null;
    public override void GetPresetConfigCount(out int count) => count = 1;

    public override void GetPresetConfig(int index, out IPluginPresetConfig result)
    {
        if (index != 0)
            throw new ArgumentOutOfRangeException(nameof(index));

        result = _preset;
    }
}

[GeneratedComClass]
internal sealed partial class TheSandboxPresetConfig : PluginPresetConfigBase
{
    internal const string Title = "TheSandbox";

    private readonly Lazy<DistributionInstallation?> distribution = new(DistributionInstallation.Open);

    public TheSandboxPresetConfig()
    {
        var manager = new LocalGameManager(distribution);
        GameManager = manager;
        GameInstaller = new TheSandboxGameInstaller(manager, distribution);
        var launcherApi = new TheSandboxLauncherApi();
        LauncherApiMedia = launcherApi;
        LauncherApiNews = launcherApi;
    }

    public override string GameName => Title;
    public override string GameExecutableName => LocalGameManager.ExecutableName;
    public override string GameAppDataPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "DefaultCompany", Title);
    public override string GameLogFileName => "Player.log";
    public override string GameVendorName => "TheSandbox Game";
    public override string GameRegistryKeyName => @"Software\DefaultCompany\TheSandbox";
    public override string ProfileName => Title;
    public override string ZoneName => "Default";
    public override string ZoneFullName => Title;
    public override string ZoneDescription => string.Empty;
    public override string ZoneLogoUrl => string.Empty;
    public override string ZonePosterUrl => string.Empty;
    public override string ZoneHomePageUrl => string.Empty;
    public override string GameMainLanguage => "ru-RU";
    public override string LauncherGameDirectoryName => "Game";
    public override List<string> SupportedLanguages { get; } = ["ru-RU", "en-US"];
    public override GameReleaseChannel ReleaseChannel => GameReleaseChannel.ClosedBeta;
    public override IGameManager? GameManager { get; set; }
    public override IGameInstaller? GameInstaller { get; set; }
    public override ILauncherApiMedia? LauncherApiMedia { get; set; }
    public override ILauncherApiNews? LauncherApiNews { get; set; }

    protected override Task<int> InitAsync(CancellationToken token) =>
        token.IsCancellationRequested ? Task.FromCanceled<int>(token) : Task.FromResult(0);

    public override void Dispose()
    {
        using (ThisInstanceLock.EnterScope())
        {
            if (IsDisposed)
                return;

            GameInstaller?.Free();
            GameInstaller = null;
            if (distribution.IsValueCreated) distribution.Value?.Dispose();
            base.Dispose();
        }
    }
}
