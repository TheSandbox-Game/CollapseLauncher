using CollapseLauncher.Helper.Metadata;
using Hi3Helper.Log;
using Hi3Helper.Plugin.Core.Update;
using Hi3Helper.Shared.Region;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

#nullable enable
namespace CollapseLauncher.Plugins;

internal static partial class PluginManager
{
    private const string BundledPluginName = "TheSandbox.Plugin";
    private const string BundledLibraryName = BundledPluginName + ".dll";

    internal static async Task LoadBundledProductAsync(
        Dictionary<string, Dictionary<string, PresetConfig>> catalog,
        Dictionary<string, Stamp> stamps)
    {
        if (PluginInstances.TryGetValue(BundledPluginName, out PluginInfo? loaded))
        {
            RegisterPreset(loaded, catalog, stamps);
            return;
        }

        // A packaged DLL is trusted as part of the launcher installation. User-managed
        // plugin folders and their pending updates are never inspected in product mode.
        string pluginsRoot = Path.Combine(AppContext.BaseDirectory, "Plugins");
        string directory = Path.Combine(pluginsRoot, BundledPluginName);
        string manifestPath = Path.Combine(directory, ManifestPrefix);
        string libraryPath = Path.Combine(directory, BundledLibraryName);

        PluginInfo? candidate = null;
        try
        {
            if (!File.Exists(manifestPath) || !File.Exists(libraryPath))
            {
                Logger.WriteLine($"The bundled game component is missing from {directory}.", LogType.Warning, true);
                return;
            }

            if (IsReparsePoint(pluginsRoot) || IsReparsePoint(directory) ||
                IsReparsePoint(manifestPath) || IsReparsePoint(libraryPath))
                throw new InvalidDataException("The bundled game component must be a regular part of the launcher package.");

            await using var manifestStream = File.OpenRead(manifestPath);
            if (manifestStream.Length is 0 or > 1024 * 1024)
                throw new InvalidDataException("The bundled plugin manifest has an invalid size.");

            PluginManifest? manifest = await manifestStream.DeserializeAsync(PluginManifestContext.Default.PluginManifest);
            if (manifest is null || !string.Equals(manifest.MainLibraryName, BundledLibraryName, StringComparison.Ordinal))
                throw new InvalidDataException("The bundled plugin manifest names an unexpected library.");

            candidate = new PluginInfo(libraryPath, Path.Combine(BundledPluginName, BundledLibraryName), manifest, load: true);
            if (candidate is not { IsLoaded: true, PresetConfigs: [var preset] })
                throw new InvalidDataException("The bundled plugin must provide exactly one game preset.");

            await candidate.Initialize();
            if (preset.GameName != LauncherProduct.GameTitle || preset.ZoneName != LauncherProduct.GameRegion)
                throw new InvalidDataException("The bundled preset does not identify TheSandbox/Default.");

            RegisterPreset(candidate, catalog, stamps);
            PluginInstances.Add(BundledPluginName, candidate);
            candidate = null;
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"Could not load the bundled TheSandbox component: {ex}", LogType.Error, true);
        }
        finally
        {
            candidate?.Dispose();
        }
    }

    private static void RegisterPreset(PluginInfo plugin, Dictionary<string, Dictionary<string, PresetConfig>> catalog,
        Dictionary<string, Stamp> stamps)
    {
        const string title = LauncherProduct.GameTitle;
        const string region = LauncherProduct.GameRegion;
        catalog[title] = new Dictionary<string, PresetConfig>(StringComparer.OrdinalIgnoreCase)
        {
            [region] = plugin.PresetConfigs[0]
        };
        stamps[$"{title} - {region}"] = new Stamp
        {
            GameName = title,
            GameRegion = region,
            MetadataType = MetadataType.PresetConfigPlugin,
            MetadataPath = "",
            PresetConfigVersion = plugin.StandardVersion.ToString()
        };
    }

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
