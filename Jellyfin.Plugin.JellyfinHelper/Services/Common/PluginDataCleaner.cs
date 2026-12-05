using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Uninstall-only exact artifact cleanup; no recursive deletes or traversal through links.</summary>
/// <param name="logger">Best-effort deletion diagnostics.</param>
internal sealed class PluginDataCleaner(ILogger logger)
{
    internal Func<string, IEnumerable<string>> EnumerateFiles { get; init; } = Directory.EnumerateFiles;

    internal Action<string> DeleteArtifact { get; init; } = File.Delete;

    internal void Clean(string dataRoot, string? pluginRoot, string? configurationFile, string pluginsRoot, IReadOnlySet<Guid>? retainedPlaylistOwners = null)
    {
        CleanRoot(dataRoot, dataRoot, privateRoot: false, retainedPlaylistOwners);
        if (pluginRoot is not null && Path.IsPathFullyQualified(pluginRoot) && Path.IsPathFullyQualified(pluginsRoot)
            && string.Equals(Path.GetFullPath(pluginRoot), Path.GetFullPath(Path.Join(pluginsRoot, PluginDataManifest.PluginDirectoryName)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            CleanRoot(pluginRoot, pluginsRoot, privateRoot: true, retainedPlaylistOwners);
        }

        var fallback = Path.Join(dataRoot, "plugins", PluginDataManifest.PluginDirectoryName);
        if (!string.Equals(fallback, pluginRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            CleanRoot(fallback, dataRoot, privateRoot: true, retainedPlaylistOwners);
        }

        if (configurationFile is not null && Path.IsPathFullyQualified(configurationFile) && Path.GetFileName(configurationFile) == "Jellyfin.Plugin.JellyfinHelper.xml")
        {
            DeleteFile(configurationFile, Path.GetDirectoryName(configurationFile)!);
        }
    }

    private void CleanRoot(string root, string boundary, bool privateRoot, IReadOnlySet<Guid>? retainedPlaylistOwners)
    {
        try
        {
            CleanRootCore(root, boundary, privateRoot, retainedPlaylistOwners);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            logger.LogWarning(exception, "Owned plugin data root could not be inspected during uninstall");
        }
    }

    private void CleanRootCore(string root, string boundary, bool privateRoot, IReadOnlySet<Guid>? retainedPlaylistOwners)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root) || !PluginDataManifest.HasNoReparseParents(root, boundary))
        {
            return;
        }

        foreach (var file in EnumerateFiles(root).Where(file => PluginDataManifest.IsOwnedFile(Path.GetFileName(file))))
        {
            DeleteFile(file, boundary);
        }

        foreach (var name in PluginDataManifest.Directories.Where(name => privateRoot || name != "keys"))
        {
            CleanDirectory(Path.Join(root, name), name, boundary, retainedPlaylistOwners);
        }

        if (!string.Equals(root, boundary, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            TryRemoveEmpty(root);
        }
    }

    private void CleanDirectory(string directory, string name, string boundary, IReadOnlySet<Guid>? retainedPlaylistOwners)
    {
        try
        {
            if (!Directory.Exists(directory) || !PluginDataManifest.HasNoReparseParents(directory, boundary))
            {
                return;
            }

            foreach (var file in EnumerateFiles(directory).Where(file => PluginDataManifest.IsOwnedDirectoryFile(name, Path.GetFileName(file))))
            {
                if (RetainPlaylistEvidence(name, Path.GetFileName(file), retainedPlaylistOwners))
                {
                    continue;
                }

                DeleteFile(file, boundary);
            }

            TryRemoveEmpty(directory);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            logger.LogWarning(exception, "Owned plugin data directory could not be inspected during uninstall; other directories remain independent");
        }
    }

    private static bool RetainPlaylistEvidence(string directory, string file, IReadOnlySet<Guid>? owners)
    {
        if (!PluginDataManifest.IsPlaylistEvidenceDirectory(directory))
        {
            return false;
        }

        return owners is null || file.Length < 32 || !Guid.TryParseExact(file[..32], "N", out var owner) || owners.Contains(owner);
    }

    private void DeleteFile(string path, string boundary)
    {
        try
        {
            if (File.Exists(path) && PluginDataManifest.HasNoReparseParents(path, boundary) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                DeleteArtifact(path);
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
