using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using TypeWhisper.Core.Services;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class PluginDownloadFoldersTests
{
    // Plugins keep downloads in PluginAssetDirectory. One that uses it and is missing from the model
    // storage service leaves its downloads behind when the storage moves.
    [Fact]
    public void EveryBundledPluginWithDownloads_MovesWithTheModelStorage()
    {
        var withDownloads = new List<string>();
        foreach (var plugin in PluginCatalogTestData.Catalog.Plugins)
        {
            var directory = Path.GetDirectoryName(PluginCatalogTestData.GetFullPath(plugin.ProjectPath))!;
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Join(directory, "manifest.json")));
            var assembly = manifest.RootElement.GetProperty("assemblyName").GetString();
            if (UsesPluginAssetDirectory(Path.Join(AppContext.BaseDirectory, assembly)))
            {
                withDownloads.Add(plugin.Id);
            }
        }

        Assert.Contains("com.typewhisper.whisper-cpp", withDownloads);
        Assert.Empty(withDownloads.Except(LocalModelStorageService.s_pluginAssetEntries.Keys));
    }

    private static bool UsesPluginAssetDirectory(string assemblyPath)
    {
        using var file = new PEReader(File.OpenRead(assemblyPath));
        var metadata = file.GetMetadataReader();
        return metadata.MemberReferences.Any(handle =>
            metadata.GetString(metadata.GetMemberReference(handle).Name)
            == "get_" + nameof(IPluginHostServices.PluginAssetDirectory));
    }
}
