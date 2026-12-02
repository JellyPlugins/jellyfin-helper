using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Uninstall-only exact artifact cleanup; no recursive deletes or traversal through links.</summary>
/// <param name="logger">Best-effort deletion diagnostics.</param>
internal sealed class PluginDataCleaner(ILogger logger)
{
    internal void Clean(string dataRoot, string? pluginRoot, string? configurationFile, string pluginsRoot)
    {
        CleanRoot(dataRoot, dataRoot);
        if (pluginRoot is not null && Path.IsPathFullyQualified(pluginRoot) && Path.IsPathFullyQualified(pluginsRoot)
            && string.Equals(Path.GetFullPath(pluginRoot), Path.GetFullPath(Path.Join(pluginsRoot, PluginDataManifest.PluginDirectoryName)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            CleanRoot(pluginRoot, pluginsRoot);
        }

        var fallback = Path.Join(dataRoot, "plugins", PluginDataManifest.PluginDirectoryName);
        if (!string.Equals(fallback, pluginRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            CleanRoot(fallback, dataRoot);
        }

        if (configurationFile is not null && Path.IsPathFullyQualified(configurationFile) && Path.GetFileName(configurationFile) == "Jellyfin.Plugin.JellyfinHelper.xml")
        {
            DeleteFile(configurationFile, Path.GetDirectoryName(configurationFile)!);
        }
    }

    private void CleanRoot(string root, string boundary)
    {
        try
        {
            CleanRootCore(root, boundary);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            logger.LogWarning(exception, "Owned plugin data root could not be inspected during uninstall");
        }
    }

    private void CleanRootCore(string root, string boundary)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root) || !PluginDataManifest.HasNoReparseParents(root, boundary))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(root).Where(file => PluginDataManifest.IsOwnedFile(Path.GetFileName(file))))
        {
            DeleteFile(file, boundary);
        }

        foreach (var name in PluginDataManifest.Directories)
        {
            var directory = Path.Join(root, name);
            if (!Directory.Exists(directory) || !PluginDataManifest.HasNoReparseParents(directory, boundary))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(directory).Where(file => PluginDataManifest.IsOwnedDirectoryFile(name, Path.GetFileName(file))))
            {
                DeleteFile(file, boundary);
            }

            TryRemoveEmpty(directory);
        }

        if (!string.Equals(root, boundary, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            TryRemoveEmpty(root);
        }
    }

    private void DeleteFile(string path, string boundary)
    {
        try
        {
            if (File.Exists(path) && PluginDataManifest.HasNoReparseParents(path, boundary) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            logger.LogWarning(exception, "Owned plugin data artifact could not be removed during uninstall");
        }
    }

    private void TryRemoveEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            logger.LogWarning(exception, "Owned plugin data directory could not be removed during uninstall");
        }
    }
}
